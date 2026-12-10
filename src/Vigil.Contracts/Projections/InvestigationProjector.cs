using System.Globalization;
using System.Text.Json;
using Vigil.Contracts.Events;

namespace Vigil.Contracts.Projections;

/// <summary>
/// Folds an investigation's events into its <see cref="InvestigationProjection"/>. Pure and deterministic: the result
/// depends only on the events and their order, so a projection updated live, event by event or page by page, equals one
/// rebuilt from the full log. Unknown event types are counted and otherwise ignored, so new event types never break
/// old read models.
/// </summary>
public static class InvestigationProjector
{
    private const string Manager = "soc_manager";

    public static InvestigationProjection Fold(string investigationId, IEnumerable<StoredEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        return events.Aggregate(InvestigationProjection.Empty(investigationId), Apply);
    }

    public static InvestigationProjection Apply(InvestigationProjection state, StoredEvent stored)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(stored);
        var e = stored.Event;
        if (e.InvestigationId != state.Id || stored.Seq <= state.LastSeq)
        {
            return state;
        }

        using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(e.Payload) ? "{}" : e.Payload);
        var p = document.RootElement;
        var next = state with { LastSeq = stored.Seq, EventCount = state.EventCount + 1, UpdatedAt = e.OccurredAt };

        next = e.Type switch
        {
            EventTypes.InvestigationStarted => next with
            {
                Scenario = Str(p, "scenario"),
                Alert = Str(p, "alert"),
                StartedAt = e.OccurredAt,
                Graph = Upsert(next.Graph, new GraphNode(state.Id, Manager, "manager", state.Id, null, "running", null, 0, 0, 0, e.OccurredAt, e.OccurredAt)),
            },
            EventTypes.RunStarted => next with { Graph = SetState(next.Graph, Node(next.Graph, e.WorkflowId, e.Actor), "running", e.OccurredAt) },
            EventTypes.RunFinished => next with { Graph = SetState(next.Graph, Node(next.Graph, e.WorkflowId, e.Actor), "completed", e.OccurredAt) },
            EventTypes.TaskRequested => Requested(next, e, p),
            EventTypes.TaskResult => Result(next, e, p),
            EventTypes.ModelCall => ModelCall(next, e, p),
            EventTypes.ToolCallEnd => ToolCall(next, e),
            EventTypes.HumanApprovalRequired => next with
            {
                Actions = [.. next.Actions, new ProjectedAction(Str(p, "actionId") ?? "?", Str(p, "kind") ?? "?", Str(p, "target") ?? "?",
                    Str(p, "reason"), Strings(p, "evidence"), "pending", null, null)],
                Pending = [.. next.Pending, new ProjectedHumanTask(Str(p, "actionId") ?? "?", "approval",
                    $"{Str(p, "kind")} {Str(p, "target")}: {Str(p, "reason")}", e.OccurredAt, Time(p, "dueAt"), false)],
            },
            EventTypes.ActionRefused => next with
            {
                Actions = [.. next.Actions, new ProjectedAction($"refused-{next.Actions.Count(a => a.Status == "refused") + 1}",
                    Str(p, "kind") ?? "?", Str(p, "target") ?? "?", Str(p, "reason"), Strings(p, "evidence"), "refused", null, Str(p, "refusal"))],
            },
            EventTypes.ActionExecuted => next with
            {
                Actions = [.. next.Actions.Select(a => a.Id == Str(p, "actionId") ? a with { Status = "executed" } : a)],
            },
            EventTypes.InformationRequest => next with
            {
                Pending = [.. next.Pending, new ProjectedHumanTask(Str(p, "requestId") ?? "?", "information", Str(p, "question") ?? string.Empty,
                    e.OccurredAt, Time(p, "dueAt"), false)],
            },
            EventTypes.InformationExpired => next with { Pending = [.. next.Pending.Where(t => t.Id != Str(p, "requestId"))] },
            EventTypes.ReviewRequested => next with
            {
                Report = new ProjectedReport(Str(p, "subject") ?? "report", Str(p, "classification"), Number(p, "confidence"), Str(p, "summary")),
                Pending = [.. next.Pending, new ProjectedHumanTask(Str(p, "subject") ?? "report", "review",
                    string.Create(CultureInfo.InvariantCulture, $"{Str(p, "classification")} ({Number(p, "confidence"):0.00}): {Str(p, "summary")}"),
                    e.OccurredAt, Time(p, "dueAt"), false)],
            },
            EventTypes.Escalation => next with { Pending = [.. next.Pending.Select(t => t.Id == Str(p, "subject") ? t with { Escalated = true } : t)] },
            EventTypes.HumanDecision => Decision(next, e, p),
            EventTypes.ConflictDetected => next with
            {
                Conflicts = [.. next.Conflicts, new ProjectedConflict(Str(p, "conflictId") ?? "?", Str(p, "first") ?? "?", Str(p, "firstAgent"),
                    Str(p, "second") ?? "?", Str(p, "secondAgent"), Str(p, "reason") ?? string.Empty, "open", null)],
            },
            EventTypes.ConflictResolved => next with
            {
                Conflicts = [.. next.Conflicts.Select(c => c.Id == Str(p, "conflictId")
                    ? c with { State = Str(p, "resolved") == "true" ? "resolved" : "unresolved", Resolution = Str(p, "resolution") }
                    : c)],
            },
            EventTypes.InvestigationReopened => next with
            {
                PreviousReports = next.Report is { } report ? [.. next.PreviousReports, report] : next.PreviousReports,
                Report = null,
            },
            EventTypes.InvestigationCompleted => next with
            {
                Disposition = Str(p, "disposition"),
                Report = next.Report is { } current
                    ? current with { Classification = Str(p, "classification") ?? current.Classification, Confidence = Number(p, "confidence") ?? current.Confidence }
                    : Str(p, "classification") is { } classification ? new ProjectedReport("report", classification, Number(p, "confidence"), null) : null,
                Pending = [],
                Graph = SetState(next.Graph, state.Id, "completed", e.OccurredAt),
            },
            _ => next,
        };

        next = next with { Status = StatusOf(next, e.Type), Timeline = Timeline(next.Timeline, stored, p) };
        return next;
    }

    private static string StatusOf(InvestigationProjection state, string type)
    {
        if (type == EventTypes.InvestigationCompleted || state.Status is InvestigationStatuses.Closed or InvestigationStatuses.Completed)
        {
            return state.Disposition is null ? InvestigationStatuses.Completed : InvestigationStatuses.Closed;
        }

        return state.Pending.Any(t => t.Kind == "approval") ? InvestigationStatuses.AwaitingApproval
            : state.Pending.Any(t => t.Kind == "information") ? InvestigationStatuses.AwaitingAnswer
            : state.Pending.Any(t => t.Kind == "review") ? InvestigationStatuses.AwaitingReview
            : InvestigationStatuses.Running;
    }

    private static InvestigationProjection Decision(InvestigationProjection state, InvestigationEvent e, JsonElement p)
    {
        var subject = Str(p, "subject") ?? "?";
        var decision = Str(p, "decision") ?? "?";
        var record = new ProjectedDecision(Str(p, "decisionId") ?? "?", Str(p, "kind") ?? "?", subject, decision, Str(p, "actor") ?? e.Actor,
            Str(p, "reason") ?? string.Empty, Str(p, "detail"), e.OccurredAt);
        return state with
        {
            Decisions = [.. state.Decisions, record],
            Pending = [.. state.Pending.Where(t => t.Id != subject)],
            Actions = [.. state.Actions.Select(a => a.Id == subject && a.Status == "pending"
                ? a with { Status = decision == "approve" ? "approved" : "rejected", DecisionId = record.Id }
                : a)],
        };
    }

    private static InvestigationProjection Requested(InvestigationProjection state, InvestigationEvent e, JsonElement p)
    {
        var caller = e.WorkflowId ?? state.Id;
        var to = Str(p, "to") ?? "?";
        var placement = Str(p, "placement") ?? "ChildWorkflow";
        var parent = Node(state.Graph, caller, Str(p, "from") ?? e.Actor);
        string id;
        GraphNode node;
        if (placement == "InWorkflow")
        {
            var prefix = $"{caller}/{to}#";
            id = prefix + (state.Graph.Nodes.Count(n => n.Id.StartsWith(prefix, StringComparison.Ordinal)) + 1).ToString(CultureInfo.InvariantCulture);
            node = new GraphNode(id, to, "subagent", caller, parent, "running", Str(p, "task"), 0, 0, 0, e.OccurredAt, e.OccurredAt);
        }
        else
        {
            id = Str(p, "workflowId") ?? $"{caller}/{to}";
            node = new GraphNode(id, to, "specialist", id, parent, "requested", Str(p, "task"), 0, 0, 0, e.OccurredAt);
        }

        return state with
        {
            Counters = state.Counters with { Delegations = state.Counters.Delegations + 1 },
            Graph = new ExecutionGraph(
                [.. state.Graph.Nodes.Where(n => n.Id != id), node],
                [.. state.Graph.Edges, new GraphEdge(id, parent ?? caller, id, caller, Str(p, "taskId"), placement, "requested")]),
        };
    }

    private static InvestigationProjection Result(InvestigationProjection state, InvestigationEvent e, JsonElement p)
    {
        var caller = e.WorkflowId ?? state.Id;
        var agent = Str(p, "from") ?? e.Actor;
        var edge = state.Graph.Edges.LastOrDefault(x => x.CallerWorkflowId == caller && x.State == "requested"
            && state.Graph.Nodes.Any(n => n.Id == x.To && n.Agent == agent));
        var graph = state.Graph;
        if (edge is not null)
        {
            graph = SetState(graph with { Edges = [.. graph.Edges.Select(x => x == edge ? x with { State = "completed" } : x)] }, edge.To, "completed", e.OccurredAt);
        }

        return state with { Graph = graph, Counters = state.Counters with { Results = state.Counters.Results + 1 } };
    }

    private static InvestigationProjection ModelCall(InvestigationProjection state, InvestigationEvent e, JsonElement p)
    {
        var tokens = (long)(Number(p, "totalTokens") ?? 0);
        var counters = state.Counters with { ModelCalls = state.Counters.ModelCalls + 1, Tokens = state.Counters.Tokens + tokens };
        var id = Node(state.Graph, e.WorkflowId, Str(p, "agent") ?? e.Actor);
        return state with
        {
            Counters = counters,
            Graph = id is null ? state.Graph : Update(state.Graph, id, n => n with { ModelCalls = n.ModelCalls + 1, Tokens = n.Tokens + tokens }),
        };
    }

    private static InvestigationProjection ToolCall(InvestigationProjection state, InvestigationEvent e)
    {
        var counters = state.Counters with { ToolCalls = state.Counters.ToolCalls + 1 };
        var root = state.Graph.Nodes.Any(n => n.Id == e.WorkflowId) ? e.WorkflowId : null;
        return state with
        {
            Counters = counters,
            Graph = root is null ? state.Graph : Update(state.Graph, root, n => n with { ToolCalls = n.ToolCalls + 1 }),
        };
    }

    /// <summary>The node of <paramref name="agent"/> in <paramref name="workflowId"/>: the workflow's own node, else its latest sub-agent node.</summary>
    private static string? Node(ExecutionGraph graph, string? workflowId, string agent)
    {
        if (workflowId is null)
        {
            return null;
        }

        var own = graph.Nodes.FirstOrDefault(n => n.Id == workflowId && n.Agent == agent);
        return own?.Id
            ?? graph.Nodes.LastOrDefault(n => n.WorkflowId == workflowId && n.Agent == agent && n.State != "completed")?.Id
            ?? graph.Nodes.LastOrDefault(n => n.WorkflowId == workflowId && n.Agent == agent)?.Id;
    }

    private static ExecutionGraph Upsert(ExecutionGraph graph, GraphNode node) =>
        graph.Nodes.Any(n => n.Id == node.Id) ? graph : graph with { Nodes = [.. graph.Nodes, node] };

    /// <summary>Moves a node on (a completed node stays completed); notes when it first ran and when it completed.</summary>
    private static ExecutionGraph SetState(ExecutionGraph graph, string? id, string nodeState, DateTimeOffset at) =>
        id is null ? graph : Update(graph, id, n => n.State == "completed" ? n : n with
        {
            State = nodeState,
            StartedAt = n.StartedAt ?? at,
            FinishedAt = nodeState == "completed" ? at : n.FinishedAt,
        });

    private static ExecutionGraph Update(ExecutionGraph graph, string id, Func<GraphNode, GraphNode> change) =>
        graph with { Nodes = [.. graph.Nodes.Select(n => n.Id == id ? change(n) : n)] };

    private static IReadOnlyList<TimelineEntry> Timeline(IReadOnlyList<TimelineEntry> timeline, StoredEvent stored, JsonElement p)
    {
        var e = stored.Event;
        string? summary = e.Type switch
        {
            EventTypes.InvestigationStarted => $"Investigation started: {Str(p, "alert")}",
            EventTypes.TaskRequested => $"{Str(p, "from")} → {Str(p, "to")}: {Str(p, "task")}",
            EventTypes.TaskResult => $"{Str(p, "from")}: {Str(p, "summary")}",
            EventTypes.HumanApprovalRequired => $"Approval required for {Str(p, "actionId")}: {Str(p, "kind")} {Str(p, "target")}",
            EventTypes.ActionRefused => $"Refused by policy: {Str(p, "kind")} {Str(p, "target")} ({Str(p, "refusal")})",
            EventTypes.ActionExecuted => $"Executed (simulated) {Str(p, "actionId")}: {Str(p, "kind")} {Str(p, "target")}",
            EventTypes.InformationRequest => $"Question {Str(p, "requestId")}: {Str(p, "question")}",
            EventTypes.InformationExpired => $"Question {Str(p, "requestId")} expired unanswered",
            EventTypes.ReviewRequested => $"Report {Str(p, "subject")} awaits review: {Str(p, "classification")}",
            EventTypes.Escalation => $"Escalated {Str(p, "subject")} (SLA missed)",
            EventTypes.HumanDecision => $"{Str(p, "actor")}: {Str(p, "decision")} {Str(p, "subject")} ({Str(p, "reason")})",
            EventTypes.InvestigationReopened => $"Reopened: {Str(p, "instructions")}",
            EventTypes.ConflictDetected => $"Conflict {Str(p, "conflictId")}: {Str(p, "firstAgent")} and {Str(p, "secondAgent")} disagree: {Str(p, "reason")}",
            EventTypes.ConflictResolved => Str(p, "resolved") == "true"
                ? $"Resolved {Str(p, "conflictId")}: {Str(p, "resolution")}"
                : $"{Str(p, "conflictId")} left unresolved: {Str(p, "resolution")}",
            EventTypes.InvestigationCompleted => $"Completed: {Str(p, "classification") ?? "no report"}{(Str(p, "disposition") is { } d ? $", {d}" : string.Empty)}",
            _ => null,
        };
        return summary is null ? timeline : [.. timeline, new TimelineEntry(stored.Seq, e.OccurredAt, e.Type, e.Actor, summary)];
    }

    private static string? Str(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
            _ => null,
        } : null;

    private static double? Number(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            ? value.GetDouble()
            : null;

    private static DateTimeOffset? Time(JsonElement element, string name) =>
        Str(element, name) is { } text && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var time)
            ? time
            : null;

    private static string[] Strings(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? [.. value.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!)]
            : [];
}
