using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Vigil.Api.Auth;
using Vigil.Contracts.Agents;
using Vigil.Contracts.Artifacts;
using Vigil.Contracts.Persistence;
using Vigil.Contracts.Projections;

namespace Vigil.Api.Investigations;

/// <summary>
/// The investigation API: create (Update-with-Start), dashboard and workspace read models, the SSE
/// event stream, context packets, and the human decisions (Updates). Reads need <see cref="VigilPolicies.Read"/>,
/// commands <see cref="VigilPolicies.Decide"/>; the actor of a decision is the authenticated user.
/// </summary>
public static class InvestigationEndpoints
{
    public const string IdempotencyHeader = "Idempotency-Key";

    public static IEndpointRouteBuilder MapVigilApi(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        // Every endpoint needs a user (401 without one); commands need the analyst role (403 without it).
        var investigations = app.MapGroup("/api/investigations").WithTags("Investigations").RequireAuthorization(VigilPolicies.Read)
            .ProducesProblem(StatusCodes.Status401Unauthorized);

        investigations.MapPost("/", CreateAsync).WithName("CreateInvestigation")
            .WithSummary("Creates an investigation from an alert; repeating it with the same id returns the same investigation.")
            .RequireAuthorization(VigilPolicies.Decide).ProducesProblem(StatusCodes.Status403Forbidden).ProducesProblem(StatusCodes.Status409Conflict);
        investigations.MapGet("/", ListAsync).WithName("ListInvestigations").WithSummary("The dashboard: one summary per investigation.");
        investigations.MapGet("/{id}", GetAsync).WithName("GetInvestigation").WithSummary("The workspace read model of one investigation.");
        investigations.MapGet("/{id}/events", StreamAsync).WithName("StreamInvestigationEvents")
            .WithSummary("The investigation's events as Server-Sent Events; resume with Last-Event-ID or fromSeq. Ends after INVESTIGATION_COMPLETED.");
        investigations.MapGet("/{id}/context/{*packetId}", GetContextPacketAsync).WithName("GetContextPacket")
            .WithSummary("A context packet an agent received, with the agent's previous packet as the diff base.");
        investigations.MapGet("/{id}/findings", ListFindingsAsync).WithName("ListFindings")
            .WithSummary("Every agent's findings: observations and inferences with the evidence ids they cite.");
        investigations.MapGet("/{id}/evidence", ListEvidenceAsync).WithName("ListEvidence")
            .WithSummary("The evidence the agents' tools collected, with provenance and an integrity check.");
        investigations.MapPost("/{id}/review", ReviewAsync).WithName("SubmitReview")
            .WithSummary("Reviews the report under review: accept, reject or request_more.")
            .RequireAuthorization(VigilPolicies.Decide).ProducesProblem(StatusCodes.Status403Forbidden).ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status422UnprocessableEntity);
        investigations.MapPost("/{id}/actions/{actionId}/decision", DecideActionAsync).WithName("DecideAction")
            .WithSummary("Approves or rejects a proposed response action.")
            .RequireAuthorization(VigilPolicies.Decide).ProducesProblem(StatusCodes.Status403Forbidden).ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status422UnprocessableEntity);
        investigations.MapPost("/{id}/questions/{requestId}/answer", AnswerAsync).WithName("AnswerQuestion")
            .WithSummary("Answers a question the SOC Manager asked.")
            .RequireAuthorization(VigilPolicies.Decide).ProducesProblem(StatusCodes.Status403Forbidden).ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        app.MapGet("/api/agents", ListAgentsAsync).WithTags("Agents").WithName("ListAgents")
            .WithSummary("The agent catalog as the worker published it (latest version of each agent), without the system prompts.")
            .RequireAuthorization(VigilPolicies.Read).ProducesProblem(StatusCodes.Status401Unauthorized);
        return app;
    }

    private static async Task<Results<Created<InvestigationTicket>, ValidationProblem>> CreateAsync(
        CreateInvestigationRequest request, InvestigationCommands commands, IHostEnvironment environment, CancellationToken cancellationToken)
    {
        if (request.Settings is { } settings)
        {
            // Budgets and waits must stay within bounds. Skipping the analyst's review is for
            // development and tests only: anywhere else a report always waits for a human.
            var problems = InvestigationLimits.Problems(settings).ToDictionary();
            if (!settings.RequireReview && !environment.IsDevelopment() && !environment.IsEnvironment("Testing"))
            {
                problems["settings.requireReview"] = ["Only development and test deployments may skip the analyst's review."];
            }

            if (problems.Count > 0)
            {
                return TypedResults.ValidationProblem(problems);
            }
        }

        var ticket = await commands.CreateAsync(request, cancellationToken);
        return TypedResults.Created($"/api/investigations/{ticket.InvestigationId}", ticket);
    }

    private static async Task<Ok<IReadOnlyList<InvestigationSummary>>> ListAsync(ReadModels readModels, CancellationToken cancellationToken) =>
        TypedResults.Ok(await readModels.ListAsync(cancellationToken));

    private static async Task<Results<Ok<InvestigationProjection>, NotFound>> GetAsync(string id, ReadModels readModels, CancellationToken cancellationToken) =>
        await readModels.GetAsync(id, cancellationToken) is { } projection ? TypedResults.Ok(projection) : TypedResults.NotFound();

    private static async Task<Results<ServerSentEventsResult<EventEnvelope>, NotFound>> StreamAsync(
        string id,
        [FromHeader(Name = "Last-Event-ID")] string? lastEventId,
        long? fromSeq,
        ReadModels readModels,
        EventFeed feed,
        CancellationToken cancellationToken)
    {
        if (!await readModels.ExistsAsync(id, cancellationToken))
        {
            return TypedResults.NotFound();
        }

        return TypedResults.ServerSentEvents(feed.ReadAsync(id, EventFeed.ResumeAfter(lastEventId, fromSeq), cancellationToken));
    }

    private static async Task<Results<Ok<ContextPacketResponse>, NotFound>> GetContextPacketAsync(
        string id, string packetId, IContextPacketStore packets, CancellationToken cancellationToken)
    {
        var all = await packets.ListAsync(id, cancellationToken);
        var packet = all.FirstOrDefault(p => p.Id == packetId);
        if (packet is null)
        {
            return TypedResults.NotFound();
        }

        var previous = all.Where(p => p.Agent == packet.Agent && p.Id != packet.Id && p.CreatedAt <= packet.CreatedAt)
            .OrderBy(p => p.CreatedAt).ThenBy(p => p.Id, StringComparer.Ordinal).LastOrDefault();
        return TypedResults.Ok(new ContextPacketResponse(packet, previous?.Id));
    }

    private static readonly JsonSerializerOptions ArtifactJson = new(JsonSerializerDefaults.Web);

    // The same views the agents' read-only artifact tools return (Vigil.Orchestration ArtifactToolActivities), read
    // here from the artifact store: the API reaches stored artifacts, never workflow code.
    private static async Task<Results<Ok<IReadOnlyList<FindingsRecord>>, NotFound>> ListFindingsAsync(
        string id, ReadModels readModels, IArtifactStore artifacts, CancellationToken cancellationToken)
    {
        if (!await readModels.ExistsAsync(id, cancellationToken))
        {
            return TypedResults.NotFound();
        }

        var stored = await artifacts.ListAsync(id, [ArtifactKinds.Finding], cancellationToken);
        IReadOnlyList<FindingsRecord> records = [.. stored.OrderBy(a => a.CreatedAt).ThenBy(a => a.Id, StringComparer.Ordinal).Select(artifact =>
        {
            var findings = JsonSerializer.Deserialize<SpecialistFindings>(artifact.Content, ArtifactJson)!.Normalized(artifact.CreatedBy);
            return new FindingsRecord(artifact.Id, findings.Agent, findings.Summary, findings.Observations, findings.Inferences, findings.Limitations);
        })];
        return TypedResults.Ok(records);
    }

    private static async Task<Results<Ok<IReadOnlyList<EvidenceRecord>>, NotFound>> ListEvidenceAsync(
        string id, ReadModels readModels, IArtifactStore artifacts, CancellationToken cancellationToken)
    {
        if (!await readModels.ExistsAsync(id, cancellationToken))
        {
            return TypedResults.NotFound();
        }

        var prefix = id + "/";
        var stored = await artifacts.ListAsync(id, [ArtifactKinds.Evidence], cancellationToken);
        IReadOnlyList<EvidenceRecord> records = [.. stored.OrderBy(a => a.CreatedAt).ThenBy(a => a.Id, StringComparer.Ordinal).Select(artifact =>
            new EvidenceRecord(
                artifact.Id.StartsWith(prefix, StringComparison.Ordinal) ? artifact.Id[prefix.Length..] : artifact.Id,
                artifact.CreatedBy,
                artifact.Source,
                artifact.CreatedAt,
                artifact.Sha256,
                Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(artifact.Content))) == artifact.Sha256,
                artifact.Content))];
        return TypedResults.Ok(records);
    }

    private static async Task<Ok<DecisionReceipt>> ReviewAsync(
        string id, ReviewRequest request, ClaimsPrincipal user, [FromHeader(Name = IdempotencyHeader)] string? idempotencyKey,
        InvestigationCommands commands, CancellationToken cancellationToken) =>
        TypedResults.Ok(await commands.ReviewAsync(
            id, new ReviewDecision(request.Verdict, user.Actor(), request.Reason, request.Instructions, request.Teach, request.CorrectClassification),
            idempotencyKey, cancellationToken));

    private static async Task<Ok<DecisionReceipt>> DecideActionAsync(
        string id, string actionId, ActionDecisionRequest request, ClaimsPrincipal user, [FromHeader(Name = IdempotencyHeader)] string? idempotencyKey,
        InvestigationCommands commands, CancellationToken cancellationToken) =>
        TypedResults.Ok(await commands.DecideActionAsync(id, new ActionDecision(actionId, request.Decision, user.Actor(), request.Reason),
            idempotencyKey, cancellationToken));

    private static async Task<Ok<DecisionReceipt>> AnswerAsync(
        string id, string requestId, AnswerRequest request, ClaimsPrincipal user, [FromHeader(Name = IdempotencyHeader)] string? idempotencyKey,
        InvestigationCommands commands, CancellationToken cancellationToken) =>
        TypedResults.Ok(await commands.AnswerAsync(id, new InformationAnswer(requestId, request.Answer, user.Actor()), idempotencyKey, cancellationToken));

    private static async Task<Ok<IReadOnlyList<AgentView>>> ListAgentsAsync(IAgentDefinitionStore agents, CancellationToken cancellationToken) =>
        TypedResults.Ok<IReadOnlyList<AgentView>>([.. (await agents.ListAsync(cancellationToken)).DistinctBy(a => a.Name).Select(AgentView.From)]);
}

/// <summary>Turns a refused command into ProblemDetails with its status (404, 409).</summary>
public sealed class CommandRejectedHandler(IProblemDetailsService problemDetails) : Microsoft.AspNetCore.Diagnostics.IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        if (exception is not CommandRejectedException rejected)
        {
            return false;
        }

        httpContext.Response.StatusCode = rejected.Status;
        return await problemDetails.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = httpContext,
            Exception = exception,
            ProblemDetails = new ProblemDetails { Status = rejected.Status, Title = rejected.Title, Detail = rejected.Message },
        });
    }
}
