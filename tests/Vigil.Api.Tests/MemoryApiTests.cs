using System.Net;
using System.Text.Json;
using Vigil.Api.Investigations;
using Vigil.Api.Memory;
using Vigil.Api.Tests.Support;
using Vigil.Contracts.Agents;
using Vigil.Contracts.Events;
using Vigil.Contracts.Memory;
using Vigil.Contracts.Projections;
using Vigil.Simulation.Scenarios;

namespace Vigil.Api.Tests;

/// <summary>
/// Persistent memory through the API: a review with "teach" leaves a lesson, which anyone may read and only a
/// lead may take out of use; the change runs on the worker (the API writes nothing itself), is idempotent per key, and an
/// unknown item or an invalid status is refused as ProblemDetails.
/// </summary>
public sealed class MemoryApiTests(ApiWorld world)
{
    private const string Alice = "alice@soc.example";
    private const string Lead = "lena@soc.example";

    [Fact]
    public async Task A_taught_lesson_is_listed_and_only_a_lead_can_take_it_out_of_use()
    {
        var analyst = new ApiClient(world.Api.ClientFor(Alice));
        var id = $"inv-mem-{Guid.NewGuid():N}"[..24];
        await analyst.CreateAsync(new CreateInvestigationRequest(BenignAdminScriptScenario.Name, BenignAdminScriptScenario.Alert, id));
        await analyst.WaitAsync(id, p => p.Status == InvestigationStatuses.AwaitingReview);

        var review = new ReviewRequest(ReviewVerdicts.Reject, "Signed SCCM maintenance from WS-ADMIN-3 is routine here.",
            Teach: true, CorrectClassification: "false_positive");
        using (var reviewed = await analyst.Http.PostAsJsonAsync($"/api/investigations/{id}/review", review, ApiClient.Json, Ct))
        {
            reviewed.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        await analyst.WaitAsync(id, p => p.Status == InvestigationStatuses.Closed);
        var lesson = (await ListAsync(analyst, MemoryKinds.Lesson)).Should().ContainSingle(i => i.InvestigationId == id).Subject;
        (lesson.Status, lesson.Classification, lesson.DecidedBy, lesson.LastChange).Should().Be((MemoryStatuses.InUse, "false_positive", Alice, (MemoryStatusNote?)null));
        lesson.Entities.Should().Contain(["ws-admin-3", "192.0.2.80"]);
        (await ListAsync(analyst, MemoryKinds.IncidentCase)).Should().Contain(i => i.InvestigationId == id && i.Disposition == "rejected");

        var takeOut = new MemoryStatusRequest(lesson.Id, MemoryStatuses.NotInUse, "Superseded by the new SCCM policy.");
        using (var forbidden = await analyst.Http.PostAsJsonAsync("/api/memory/status", takeOut, ApiClient.Json, Ct))
        {
            forbidden.StatusCode.Should().Be(HttpStatusCode.Forbidden, "only a lead curates memory");
        }

        var lead = new ApiClient(world.Api.ClientFor(Lead, "analyst,lead"));
        var key = Guid.NewGuid().ToString("N");
        var first = await ChangeAsync(lead, takeOut, key);
        first.Should().Be(new MemoryStatusReceipt(lesson.Id, MemoryKinds.Lesson, id, MemoryStatuses.InUse, MemoryStatuses.NotInUse));
        (await ChangeAsync(lead, takeOut, key)).Should().Be(first, "the same key returns the first result instead of changing it twice");
        MemoryCommands.WorkflowId(new(lesson.Id, "default", takeOut.Status, Lead, takeOut.Reason), key)
            .Should().NotBe(MemoryCommands.WorkflowId(new(lesson.Id, "default", takeOut.Status, Alice, takeOut.Reason), key), "the key is bound to the person")
            .And.NotBe(MemoryCommands.WorkflowId(new(lesson.Id, "default", MemoryStatuses.InUse, Lead, takeOut.Reason), key), "and to the request")
            .And.MatchRegex("^memory-status-[0-9a-f]{32}$", "no client-chosen text reaches the workflow id");

        var changed = (await ListAsync(analyst, MemoryKinds.Lesson)).Single(i => i.Id == lesson.Id);
        changed.Status.Should().Be(MemoryStatuses.NotInUse);
        (changed.LastChange!.Actor, changed.LastChange.Reason).Should().Be((Lead, "Superseded by the new SCCM policy."));
        (await world.Events.ReadAsync(id, cancellationToken: Ct)).Count(e => e.Event.Type == EventTypes.MemoryStatusChanged)
            .Should().Be(1, "logged once on the investigation the lesson came from");
    }

    [Fact]
    public async Task An_unknown_item_or_status_is_refused_as_problem_details()
    {
        var lead = new ApiClient(world.Api.ClientFor(Lead, "analyst,lead"));

        using (var unknown = await lead.Http.PostAsJsonAsync(
            "/api/memory/status", new MemoryStatusRequest("default/inv-none/decision-1/lesson", MemoryStatuses.NotInUse, "Cleanup."), ApiClient.Json, Ct))
        {
            unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);
            unknown.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
            JsonElement.Parse(await unknown.Content.ReadAsStringAsync(Ct)).GetProperty("detail").GetString().Should().Contain("No memory item");
        }

        using var invalid = await lead.Http.PostAsJsonAsync(
            "/api/memory/status", new MemoryStatusRequest("default/inv-none/decision-1/lesson", MemoryStatuses.Conflict, "Cleanup."), ApiClient.Json, Ct);
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest, "a person sets in_use or not_in_use only");
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<IReadOnlyList<MemoryItemView>> ListAsync(ApiClient api, string kind) =>
        (await api.Http.GetFromJsonAsync<List<MemoryItemView>>($"/api/memory?kind={kind}", ApiClient.Json, Ct))!;

    private static async Task<MemoryStatusReceipt> ChangeAsync(ApiClient api, MemoryStatusRequest request, string key)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "/api/memory/status") { Content = JsonContent.Create(request, options: ApiClient.Json) };
        message.Headers.Add(InvestigationEndpoints.IdempotencyHeader, key);
        using var response = await api.Http.SendAsync(message, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<MemoryStatusReceipt>(ApiClient.Json, Ct))!;
    }
}
