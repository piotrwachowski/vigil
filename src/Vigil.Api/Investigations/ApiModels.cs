using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Vigil.Contracts.Agents;
using Vigil.Contracts.Context;
using Vigil.Contracts.Events;

namespace Vigil.Api.Investigations;

/// <summary>Create an investigation from an alert. With <paramref name="Id"/>, repeating the request returns the same investigation.</summary>
/// <param name="Scenario">The synthetic dataset the read-only tools query, e.g. <c>suspicious-laptop</c>.</param>
/// <param name="Alert">The alert text the SOC Manager starts from.</param>
/// <param name="Id">Optional client-chosen id (idempotent create); generated when absent.</param>
/// <param name="Settings">Optional budgets, limits and SLAs.</param>
public sealed record CreateInvestigationRequest(
    [property: Required, StringLength(100, MinimumLength = 1), RegularExpression("^[a-z0-9][a-z0-9-]*$")] string Scenario,
    [property: Required, StringLength(8_000, MinimumLength = 1), HumanText] string Alert,
    [property: StringLength(64, MinimumLength = 3), RegularExpression("^[a-z0-9][a-z0-9-]*$")] string? Id = null,
    InvestigationSettings? Settings = null);

/// <summary>The analyst's review of the report under review.</summary>
/// <param name="Verdict"><c>accept</c>, <c>reject</c> or <c>request_more</c>.</param>
/// <param name="Instructions">What to investigate further (required for <c>request_more</c>).</param>
/// <param name="Teach">Keep this correction as a lesson for the agents (persistent memory); with <c>reject</c> or
/// <c>request_more</c> only.</param>
/// <param name="CorrectClassification">With <paramref name="Teach"/>: the verdict the analyst says is right, if they name one.</param>
public sealed record ReviewRequest(
    [property: Required, AllowedValues(ReviewVerdicts.Accept, ReviewVerdicts.Reject, ReviewVerdicts.RequestMore)] string Verdict,
    [property: Required, StringLength(2_000, MinimumLength = 1), HumanText] string Reason,
    [property: StringLength(4_000), HumanText] string? Instructions = null,
    bool Teach = false,
    [property: StringLength(32), HumanText] string? CorrectClassification = null);

/// <summary>Approve or reject a proposed response action.</summary>
/// <param name="Decision"><c>approve</c> or <c>reject</c>.</param>
public sealed record ActionDecisionRequest(
    [property: Required, AllowedValues(ActionDecisions.Approve, ActionDecisions.Reject)] string Decision,
    [property: Required, StringLength(2_000, MinimumLength = 1), HumanText] string Reason);

/// <summary>Answer a question the SOC Manager asked.</summary>
public sealed record AnswerRequest([property: Required, StringLength(4_000, MinimumLength = 1), HumanText] string Answer);

/// <summary>
/// One event of the stream (SSE <c>data</c>; the SSE <c>id</c> is <see cref="Seq"/> and the SSE <c>event</c> is
/// <see cref="Type"/>). A <c>heartbeat</c> event carries the last sequence number and no id.
/// </summary>
public sealed record EventEnvelope(
    long Seq,
    string EventId,
    string Type,
    string Actor,
    DateTimeOffset OccurredAt,
    DateTimeOffset RecordedAt,
    string? WorkflowId,
    JsonElement Payload)
{
    public const string HeartbeatType = "heartbeat";

    private static readonly JsonElement EmptyPayload = JsonElement.Parse("{}");

    public static EventEnvelope From(StoredEvent stored)
    {
        ArgumentNullException.ThrowIfNull(stored);
        var e = stored.Event;
        return new EventEnvelope(stored.Seq, e.EventId, e.Type, e.Actor, e.OccurredAt, stored.RecordedAt, e.WorkflowId,
            string.IsNullOrWhiteSpace(e.Payload) ? EmptyPayload : JsonElement.Parse(e.Payload));
    }

    public static EventEnvelope Heartbeat(long lastSeq, DateTimeOffset now) =>
        new(lastSeq, string.Empty, HeartbeatType, "vigil", now, now, null, EmptyPayload);
}

/// <summary>A context packet as an agent received it, and the agent's previous packet (the Context Inspector's diff base).</summary>
public sealed record ContextPacketResponse(ContextPacket Packet, string? PreviousPacketId);

/// <summary>
/// An agent of the catalog as the API shows it: everything but its system prompt, which stays on the worker.
/// <see cref="InstructionsVersion"/> identifies the prompt.
/// </summary>
public sealed record AgentView(
    string Name,
    string Description,
    string ModelAlias,
    string InstructionsVersion,
    IReadOnlyList<string> Tools,
    IReadOnlyList<string> Collaborators,
    AgentPlacement Placement,
    int MaxModelCalls,
    ContextPolicy Context)
{
    public static AgentView From(AgentSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        return new(spec.Name, spec.Description, spec.ModelAlias, spec.InstructionsVersion, spec.Tools, spec.Collaborators, spec.Placement,
            spec.MaxModelCalls, spec.Context);
    }
}
