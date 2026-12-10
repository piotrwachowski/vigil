using Temporalio.Activities;

namespace Vigil.Orchestration.Events;

/// <summary>
/// The id prefix of events written inside an activity (tool and model-call events): workflow id, run id and activity id,
/// in the form of the workflow's own event ids (<c>{workflowId}@{runId}</c>). The run id plus the activity id is stable
/// across retries and unique among executions; the activity id alone restarts in every run (continue-as-new), so without
/// the run id a later run's event could collide with an earlier one's and be dropped by the idempotent append.
/// </summary>
public static class ActivityEventIds
{
    public static string For(ActivityInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        return $"{info.WorkflowId}@{info.WorkflowRunId}/{info.ActivityId}";
    }
}
