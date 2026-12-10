using System.Net;
using System.Net.Http.Headers;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Vigil.Api.Investigations;
using Vigil.Contracts.Agents;
using Vigil.Contracts.Projections;

namespace Vigil.Api.Tests.Support;

/// <summary>Typed calls to the Vigil API over HTTP, as a client would make them (cancelled with the test).</summary>
public sealed class ApiClient(HttpClient http)
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public HttpClient Http => http;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async Task<InvestigationTicket> CreateAsync(CreateInvestigationRequest request)
    {
        using var response = await http.PostAsJsonAsync("/api/investigations", request, Json, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<InvestigationTicket>(Json, Ct))!;
    }

    public async Task<InvestigationProjection?> GetAsync(string id)
    {
        using var response = await http.GetAsync(new Uri($"/api/investigations/{id}", UriKind.Relative), Ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<InvestigationProjection>(Json, Ct);
    }

    public async Task<IReadOnlyList<InvestigationSummary>> ListAsync() =>
        (await http.GetFromJsonAsync<List<InvestigationSummary>>("/api/investigations", Json, Ct))!;

    public Task<HttpResponseMessage> DecideAsync(string id, string actionId, string decision, string reason, string? idempotencyKey = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/investigations/{id}/actions/{actionId}/decision")
        {
            Content = JsonContent.Create(new ActionDecisionRequest(decision, reason), options: Json),
        };
        if (idempotencyKey is not null)
        {
            request.Headers.Add(InvestigationEndpoints.IdempotencyHeader, idempotencyKey);
        }

        return http.SendAsync(request, Ct);
    }

    public Task<HttpResponseMessage> ReviewAsync(string id, string verdict, string reason, string? instructions = null) =>
        http.PostAsJsonAsync($"/api/investigations/{id}/review", new ReviewRequest(verdict, reason, instructions), Json, Ct);

    public Task<HttpResponseMessage> AnswerAsync(string id, string requestId, string answer) =>
        http.PostAsJsonAsync($"/api/investigations/{id}/questions/{requestId}/answer", new AnswerRequest(answer), Json, Ct);

    /// <summary>Polls the workspace until <paramref name="condition"/> holds.</summary>
    public async Task<InvestigationProjection> WaitAsync(string id, Func<InvestigationProjection, bool> condition, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromMinutes(2));
        while (true)
        {
            if (await GetAsync(id) is { } projection && condition(projection))
            {
                return projection;
            }

            DateTime.UtcNow.Should().BeBefore(deadline, $"investigation {id} did not reach the expected state in time");
            await Task.Delay(100, Ct);
        }
    }

    /// <summary>The event stream of <paramref name="id"/> as parsed SSE items (heartbeats included), from <paramref name="lastEventId"/>.</summary>
    public async IAsyncEnumerable<SseItem<string>> StreamAsync(
        string id, long? lastEventId = null, string? query = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/investigations/{id}/events{query}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (lastEventId is { } last)
        {
            request.Headers.Add("Last-Event-ID", last.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        response.Content.Headers.ContentType!.MediaType.Should().Be("text/event-stream");
        await using var body = await response.Content.ReadAsStreamAsync(cancellationToken);
        await foreach (var item in SseParser.Create(body).EnumerateAsync(cancellationToken))
        {
            yield return item;
        }
    }

    public static EventEnvelope Envelope(SseItem<string> item) => JsonSerializer.Deserialize<EventEnvelope>(item.Data, Json)!;
}

/// <summary>
/// A scripted analyst acting through the API only: watches the workspace and approves (or rejects) proposed actions,
/// answers questions and reviews reports until the investigation finishes.
/// </summary>
public sealed class ApiAnalyst(ApiClient api)
{
    public Func<ProjectedAction, bool> Approve { get; init; } = _ => true;

    public Func<ProjectedHumanTask, (string Verdict, string? Instructions)> Review { get; init; } = _ => (ReviewVerdicts.Accept, null);

    public async Task<InvestigationProjection> AttendAsync(string id, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromMinutes(3));
        var done = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            var projection = await api.GetAsync(id);
            if (projection is { Status: InvestigationStatuses.Closed or InvestigationStatuses.Completed })
            {
                return projection;
            }

            foreach (var task in projection?.Pending.Where(t => !done.Contains(t.Id)) ?? [])
            {
                using var response = task.Kind switch
                {
                    "approval" => await DecideAsync(projection!, task),
                    "information" => await api.AnswerAsync(id, task.Id, "No additional context."),
                    _ => await ReviewAsync(id, task),
                };
                if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.Conflict)
                {
                    done.Add(task.Id);
                }
            }

            DateTime.UtcNow.Should().BeBefore(deadline, $"investigation {id} did not finish in time");
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
    }

    private Task<HttpResponseMessage> DecideAsync(InvestigationProjection projection, ProjectedHumanTask task)
    {
        var approve = Approve(projection.Actions.Single(a => a.Id == task.Id));
        return api.DecideAsync(projection.Id, task.Id, approve ? ActionDecisions.Approve : ActionDecisions.Reject,
            approve ? "Evidence supports containment." : "Not now.");
    }

    private Task<HttpResponseMessage> ReviewAsync(string id, ProjectedHumanTask task)
    {
        var (verdict, instructions) = Review(task);
        return api.ReviewAsync(id, verdict, "Reviewed the report.", instructions);
    }
}
