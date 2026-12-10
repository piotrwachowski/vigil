using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Temporalio.Activities;
using Vigil.Contracts.Agents;
using Vigil.Contracts.Artifacts;
using Vigil.Contracts.Context;
using Vigil.Contracts.Events;
using Vigil.Contracts.Memory;
using Vigil.Contracts.Persistence;
using Vigil.Domain;
using Vigil.Orchestration.Context;
using Vigil.Orchestration.Events;
using Vigil.Orchestration.Memory;
using Vigil.Orchestration.Workflows;

namespace Vigil.Orchestration.Activities;

/// <summary>Store a specialist's findings as an artifact (claim-check: the event and later contexts reference it by id).</summary>
public sealed record FindingsArtifactRequest(string ArtifactId, string InvestigationId, string WorkflowId, SpecialistFindings Findings);

/// <summary>
/// Writes of the investigation workflows: registration, the event log, findings artifacts and context packets.
/// Every write is idempotent (deterministic ids), so retries and replays are safe.
/// </summary>
public sealed partial class InvestigationActivities(VigilWorkerServices services)
{
    /// <summary>
    /// Registers the investigation; refuses, without retrying, an id the registry holds for another investigation, so a
    /// reused id never adds a second run's events to an old record.
    /// </summary>
    [Activity("Vigil.Investigation.Register")]
    public async Task RegisterAsync(InvestigationRecord investigation)
    {
        ArgumentNullException.ThrowIfNull(investigation);
        if (!await services.Investigations.RegisterAsync(investigation, ActivityExecutionContext.Current.CancellationToken))
        {
            throw new Temporalio.Exceptions.ApplicationFailureException(
                $"Investigation '{investigation.Id}' already exists; its id cannot be reused.", Contracts.WorkflowNames.InvestigationExists, nonRetryable: true);
        }
    }

    [Activity("Vigil.Events.Emit")]
    public Task EmitAsync(IReadOnlyList<InvestigationEvent> events) =>
        services.Events.AppendAsync(events, ActivityExecutionContext.Current.CancellationToken);

    /// <summary>The recorded evidence among <c>EvidenceIds</c> (grounding a specialist's findings); unknown ids are left out.</summary>
    [Activity("Vigil.Evidence.Resolve")]
    public async Task<IReadOnlyList<EvidenceSnapshot>> ResolveEvidenceAsync(EvidenceRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var wanted = request.EvidenceIds.Select(id => $"{request.InvestigationId}/{id}").ToHashSet(StringComparer.Ordinal);
        var evidence = await services.Artifacts.ListAsync(
            request.InvestigationId, [ArtifactKinds.Evidence], ActivityExecutionContext.Current.CancellationToken);
        return [.. evidence.Where(a => wanted.Contains(a.Id)).Select(a => new EvidenceSnapshot(
            a.Id[(request.InvestigationId.Length + 1)..], a.CreatedBy, a.CreatedAt, a.Content, a.Sha256))];
    }

    [Activity("Vigil.Artifacts.StoreFindings")]
    public async Task<ArtifactRef> StoreFindingsAsync(FindingsArtifactRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var cancellationToken = ActivityExecutionContext.Current.CancellationToken;
        var content = JsonSerializer.Serialize(request.Findings, WorkflowEvents.Json);
        var artifact = new Artifact(
            request.ArtifactId, request.InvestigationId, ArtifactKinds.Finding, request.Findings.Agent,
            services.Time.GetUtcNow(), content, Evidence.Hash(content), request.WorkflowId, request.Findings.Summary);

        await services.Artifacts.PutAsync(artifact, cancellationToken);
        await services.Events.AppendAsync([new InvestigationEvent(
            $"{artifact.Id}#created", artifact.InvestigationId, EventTypes.ArtifactCreated, artifact.CreatedBy, artifact.CreatedAt,
            JsonSerializer.Serialize(new { artifact = artifact.Ref, summary = artifact.Summary }, WorkflowEvents.Json),
            request.WorkflowId)], cancellationToken);
        return artifact.Ref;
    }

    /// <summary>
    /// The context broker: builds the agent's packet under its access policy, persists it and logs
    /// <c>CONTEXT_TRANSFERRED</c>. Returns the stored packet, so a retried activity hands the agent exactly what was recorded.
    /// </summary>
    [Activity("Vigil.Context.Build")]
    public async Task<ContextPacket> BuildContextAsync(ContextRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var cancellationToken = ActivityExecutionContext.Current.CancellationToken;

        var investigation = await services.Investigations.GetAsync(request.InvestigationId, cancellationToken);
        var candidates = request.Policy.ArtifactKinds.Count == 0
            ? []
            : await services.Artifacts.ListAsync(request.InvestigationId, [.. request.Policy.ArtifactKinds], cancellationToken);
        // Memory the agent's policy allows, about this alert and task, from the investigation's own scope.
        var now = services.Time.GetUtcNow();
        IReadOnlyList<MemoryHit> memory = [];
        string? memoryFailure = null;
        if (request.Policy.Memory is { } allowed && investigation is not null)
        {
            // The lookup has its own deadline: a hung embedding call is an outage, not a lost attempt.
            var timeout = services.Memory.Options.EffectiveLookupTimeout;
            using var lookup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            lookup.CancelAfter(timeout);
            try
            {
                memory = await services.Memory.SearchAsync(
                    investigation.MemoryScope, $"{investigation.Alert}\n{request.Task}", allowed.Kinds, allowed.SharedEntityOnly,
                    allowed.MaxItems, now, lookup.Token);
            }
            catch (Exception caught) when (!cancellationToken.IsCancellationRequested)
            {
                // A failed lookup must not fail the agent's run, which an attacker-shaped alert could otherwise cause on
                // purpose, nor hide the lessons silently. An outage is
                // retried by the activity's retry policy; only on the last attempt, or for input the embedding model refused
                // for good, is the packet built without memory, and then it says so and the gap is recorded.
                var failure = caught is OperationCanceledException
                    ? new TimeoutException($"The memory lookup did not answer within {timeout.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture)} s.", caught)
                    : caught;
                if (failure is not EmbeddingRefusedException && ActivityExecutionContext.Current.Info.Attempt < WorkflowDefaults.BuildContextAttempts)
                {
                    if (ReferenceEquals(failure, caught))
                    {
                        throw;
                    }

                    throw failure;
                }

                MemoryLookupFailed(ActivityExecutionContext.Current.Logger, failure, request.Agent, request.InvestigationId);
                memoryFailure = failure is EmbeddingRefusedException ? "refused by the embedding model" : "memory lookup failed after every retry";
            }
        }

        var built = ContextBroker.Build(request, investigation, candidates, now, memory, memoryUnavailable: memoryFailure is not null);
        if (memoryFailure is not null)
        {
            await services.Events.AppendAsync([new InvestigationEvent(
                $"{built.Id}#memory-unavailable", built.InvestigationId, EventTypes.MemoryUnavailable, "context_broker", now,
                JsonSerializer.Serialize(new { agent = request.Agent, packetId = built.Id, reason = memoryFailure }, WorkflowEvents.Json),
                request.WorkflowId)], cancellationToken);
        }

        await services.Packets.SaveAsync(built, cancellationToken);
        var stored = (await services.Packets.ListAsync(request.InvestigationId, cancellationToken)).Single(p => p.Id == built.Id);

        await services.Events.AppendAsync([new InvestigationEvent(
            $"{stored.Id}#transferred", stored.InvestigationId, EventTypes.ContextTransferred, "context_broker", stored.CreatedAt,
            JsonSerializer.Serialize(new
            {
                agent = stored.Agent,
                requestedBy = request.RequestedBy,
                packetId = stored.Id,
                sha256 = stored.Sha256,
                estimatedTokens = stored.EstimatedTokens,
                sources = stored.Sources,
            }, WorkflowEvents.Json),
            stored.WorkflowId)], cancellationToken);
        return stored;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Memory lookup for {Agent} in {InvestigationId} failed; building the context without memory.")]
    private static partial void MemoryLookupFailed(ILogger logger, Exception failure, string agent, string investigationId);
}
