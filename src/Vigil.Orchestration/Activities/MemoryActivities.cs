using System.ComponentModel;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Temporalio.Activities;
using Temporalio.Exceptions;
using Vigil.Contracts.Events;
using Vigil.Contracts.Memory;
using Vigil.Orchestration.Context;
using Vigil.Orchestration.Events;
using Vigil.Orchestration.Interceptors;
using Vigil.Orchestration.Memory;

namespace Vigil.Orchestration.Activities;

/// <summary>
/// Persistent memory writes: embeds the item, stores it (idempotent by id; conflict marking in the store's
/// transaction) and logs <c>MEMORY_RECORDED</c>. Called by the investigation workflow after a human decision only.
/// </summary>
public sealed class MemoryActivities(MemoryServices memory, VigilWorkerServices services)
{
    [Activity("Vigil.Memory.Record")]
    public async Task<MemoryReceipt> RecordAsync(MemoryWrite write)
    {
        ArgumentNullException.ThrowIfNull(write);
        var cancellationToken = ActivityExecutionContext.Current.CancellationToken;
        var options = memory.Options;

        ReadOnlyMemory<float> embedding;
        try
        {
            embedding = await memory.Embeddings.GenerateVectorAsync(
                MemoryOptions.EmbeddingInput(write.Text), new EmbeddingGenerationOptions { Dimensions = options.Dimensions }, cancellationToken);
        }
        catch (EmbeddingRefusedException refused)
        {
            // Retried forever this would stall the workflow after the review; outages still retry.
            throw new ApplicationFailureException($"The embedding model refused the memory item: {refused.Message}", refused, "EmbeddingRefused", nonRetryable: true);
        }

        if (embedding.Length != options.Dimensions)
        {
            // A wrong configuration, not a transient failure: retrying cannot fix it.
            throw new ApplicationFailureException(
                $"The embedding model returned {embedding.Length} dimensions; memory expects {options.Dimensions}.", nonRetryable: true);
        }

        var item = new MemoryItem(
            write,
            MemoryStatuses.InUse,
            write.Kind == MemoryKinds.IncidentCase ? write.DecidedAt + options.EffectiveCaseRetention : null,
            write.Kind == MemoryKinds.Lesson ? write.DecidedAt + options.EffectiveLessonReviewAfter : null,
            options.EmbeddingModel,
            options.Dimensions,
            []);
        MemoryReceipt receipt;
        try
        {
            receipt = await memory.Store.RecordAsync(item, embedding, cancellationToken);
        }
        catch (MemoryRefusedException refused)
        {
            // The item's data cannot be stored: retried, it would stall the workflow after the review.
            throw new ApplicationFailureException(refused.Message, refused, "MemoryRefused", nonRetryable: true);
        }

        await services.Events.AppendAsync([new InvestigationEvent(
            $"{write.Id}#recorded", write.InvestigationId, EventTypes.MemoryRecorded, write.Actor, write.DecidedAt,
            JsonSerializer.Serialize(new
            {
                memoryId = receipt.Id,
                kind = receipt.Kind,
                status = receipt.Status,
                decision = write.DecisionId,
                entities = write.Entities,
                classification = write.Classification,
                disposition = write.Disposition,
                conflictsWith = receipt.ConflictsWith,
            }, WorkflowEvents.Json),
            write.InvestigationId)], cancellationToken);
        return receipt;
    }

    /// <summary>
    /// A lead takes a memory item out of use or puts it back (the <c>MemoryCuration</c> workflow). The store records who,
    /// why and when; the change is logged as <c>MEMORY_STATUS_CHANGED</c> on the investigation the item came from. A refusal
    /// (unknown item, a lesson still contradicting one in use) is non-retryable, with the reason for the person.
    /// </summary>
    [Activity("Vigil.Memory.ChangeStatus")]
    public async Task<MemoryStatusReceipt> ChangeStatusAsync(MemoryStatusChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var context = ActivityExecutionContext.Current;
        if (string.IsNullOrWhiteSpace(change.Actor) || string.IsNullOrWhiteSpace(change.Reason))
        {
            throw new ApplicationFailureException("A status change needs the person and a reason.", Contracts.WorkflowNames.InvalidMemoryChange, nonRetryable: true);
        }

        var at = services.Time.GetUtcNow();
        MemoryStatusReceipt receipt;
        try
        {
            receipt = await memory.Store.ChangeStatusAsync(change, at, context.CancellationToken);
        }
        catch (MemoryChangeRefusedException refused)
        {
            throw new ApplicationFailureException(
                refused.Message, refused.UnknownItem ? Contracts.WorkflowNames.UnknownMemoryItem : Contracts.WorkflowNames.InvalidMemoryChange, nonRetryable: true);
        }

        await services.Events.AppendAsync([new InvestigationEvent(
            $"{change.ItemId}#status-{context.Info.WorkflowId}", receipt.InvestigationId, EventTypes.MemoryStatusChanged, change.Actor, at,
            JsonSerializer.Serialize(new { memoryId = change.ItemId, kind = receipt.Kind, previous = receipt.Previous, status = receipt.Status, reason = change.Reason },
                WorkflowEvents.Json),
            context.Info.WorkflowId)], context.CancellationToken);
        return receipt;
    }

    /// <summary>The most a <c>search_memory</c> call returns.</summary>
    public const int SearchLimit = 5;

    /// <summary>
    /// The SOC Manager's read-only memory tool. The scope is the investigation's registered one (the tool has no scope
    /// argument); the results are past decisions, marked as data that is not evidence.
    /// </summary>
    [Activity("Vigil.Tools.SearchMemory")]
    [Description("Searches past incident cases and the lessons analysts taught (persistent memory) for ones like the query: matching hosts, users, IPs, domains and processes count most. Results are past decisions, not evidence for this investigation.")]
    public Task<MemorySearchResult> SearchMemory(
        [Description("What to look for: identifiers (host, user, IP, domain, process) and a short description")] string query,
        [Description("Optional: 'incident_case' or 'lesson'; both when omitted")] string? kind = null) =>
        SearchAsync(InvestigationContext.Required.InvestigationId, query, kind, ActivityExecutionContext.Current.CancellationToken);

    /// <summary>The tool's work for one investigation (the activity resolves the investigation from its scope header).</summary>
    public async Task<MemorySearchResult> SearchAsync(string investigationId, string query, string? kind, CancellationToken cancellationToken)
    {
        if (kind is not null && !MemoryKinds.All.Contains(kind))
        {
            throw new ApplicationFailureException(
                $"kind must be one of: {string.Join(", ", MemoryKinds.All)}.", nonRetryable: true);
        }

        var investigation = await services.Investigations.GetAsync(investigationId, cancellationToken)
            ?? throw new ApplicationFailureException($"Unknown investigation '{investigationId}'.", nonRetryable: true);
        var hits = await memory.SearchAsync(
            investigation.MemoryScope, query ?? string.Empty, kind is null ? MemoryKinds.All : [kind], sharedEntityOnly: false,
            SearchLimit, services.Time.GetUtcNow(), cancellationToken);
        return new MemorySearchResult([.. hits.Select(h => new MemorySearchItem(
            h.Item.Write.Id, h.Item.Write.Kind, h.Item.Write.DecidedAt, h.Item.Write.Actor, h.Item.Write.Classification,
            h.Item.Write.Disposition, h.SharedEntities, h.Item.Write.Text))]);
    }
}

/// <summary>What <c>search_memory</c> returns, with the notice that memory is data and not evidence.</summary>
public sealed record MemorySearchResult(IReadOnlyList<MemorySearchItem> Items, string Data = ContextBroker.MemoryNote);

/// <summary>One remembered case or lesson as the tool returns it.</summary>
public sealed record MemorySearchItem(
    string Ref, string Kind, DateTimeOffset DecidedAt, string DecidedBy, string? Classification, string? Disposition,
    IReadOnlyList<string> SharedEntities, string Text);
