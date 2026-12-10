using Temporalio.Api.History.V1;
using Temporalio.Client;

namespace Vigil.Orchestration.Tests.Support;

/// <summary>Histories of investigations with everything they started, and checks over them.</summary>
public static class WorkflowTrees
{
    public sealed record WorkflowRun(string WorkflowId, IReadOnlyList<HistoryEvent> Events);

    /// <summary>
    /// Every run of every investigation (following continue-as-new) and of every specialist it started.
    /// </summary>
    public static async Task<List<IReadOnlyList<HistoryEvent>>> HistoriesAsync(ITemporalClient client, IEnumerable<(string Id, string? RunId)> investigations) =>
        [.. (await RunsAsync(client, investigations)).Select(run => run.Events)];

    /// <summary><see cref="HistoriesAsync"/> with the workflow id of each history.</summary>
    public static async Task<List<WorkflowRun>> RunsAsync(ITemporalClient client, IEnumerable<(string Id, string? RunId)> investigations)
    {
        var histories = new List<WorkflowRun>();
        var pending = new Queue<(string Id, string? RunId)>(investigations);
        while (pending.TryDequeue(out var run))
        {
            var history = (await client.GetWorkflowHandle(run.Id, run.RunId).FetchHistoryAsync()).Events.ToList();
            histories.Add(new WorkflowRun(run.Id, history));
            foreach (var e in history)
            {
                if (e.ChildWorkflowExecutionStartedEventAttributes is { } child)
                {
                    pending.Enqueue((child.WorkflowExecution.WorkflowId, child.WorkflowExecution.RunId));
                }
                else if (e.WorkflowExecutionContinuedAsNewEventAttributes is { } next)
                {
                    pending.Enqueue((run.Id, next.NewExecutionRunId));
                }
            }
        }

        return histories;
    }

    /// <summary>Workflow and activity tasks that failed or timed out.</summary>
    public static IReadOnlyList<HistoryEvent> FailedTasks(IEnumerable<HistoryEvent> events) =>
        [.. events.Where(e => e.WorkflowTaskFailedEventAttributes is not null || e.WorkflowTaskTimedOutEventAttributes is not null
            || e.ActivityTaskFailedEventAttributes is not null || e.ActivityTaskTimedOutEventAttributes is not null)];

    /// <summary>
    /// A workflow task no worker started within the Schedule-To-Start timeout: Temporal's fallback from a worker's sticky
    /// queue (5 s by default) to the task queue, where any worker takes it. The task never ran, so nothing is repeated.
    /// </summary>
    public static bool IsStickyFallback(HistoryEvent e) =>
        e.WorkflowTaskTimedOutEventAttributes is { TimeoutType: Temporalio.Api.Enums.V1.TimeoutType.ScheduleToStart };

    /// <summary>Activity attempts after the first (work done again).</summary>
    public static IReadOnlyList<HistoryEvent> RepeatedActivities(IEnumerable<HistoryEvent> events) =>
        [.. events.Where(e => e.ActivityTaskStartedEventAttributes is { Attempt: > 1 })];

    /// <summary>The identities of the workers that ran workflow tasks and activities.</summary>
    public static IReadOnlySet<string> WorkerIdentities(IEnumerable<HistoryEvent> events) =>
        events.Select(e => e.WorkflowTaskStartedEventAttributes?.Identity ?? e.ActivityTaskStartedEventAttributes?.Identity)
            .Where(identity => !string.IsNullOrEmpty(identity))
            .Select(identity => identity!)
            .ToHashSet(StringComparer.Ordinal);
}
