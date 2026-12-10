using Temporalio.Common;
using Temporalio.Workflows;
using Vigil.Contracts;

namespace Vigil.Orchestration.Agents;

/// <summary>
/// Options of the plugin's model activity (<c>TemporalAgentOptions.ModelActivityOptions</c>) for agents built inside a
/// workflow. The plugin keeps its own defaults for every field left unset (5-minute start-to-close, 10-second heartbeat).
/// </summary>
public static class ModelCalls
{
    /// <summary>
    /// Attempts per model call. The plugin sets no retry policy, and Temporal's default retries without limit. The plugin
    /// waits for the provider's Retry-After before the next attempt.
    /// </summary>
    public const int MaximumAttempts = 5;

    /// <summary>
    /// The model queue named after the running workflow's queue (deterministic: the workflow's queue is in its history),
    /// with the attempt cap. Null outside a workflow, where no model activity is scheduled.
    /// </summary>
    public static ActivityOptions? Options() => Workflow.InWorkflow
        ? new ActivityOptions
        {
            TaskQueue = TaskQueues.ModelsFor(Workflow.Info.TaskQueue),
            RetryPolicy = new RetryPolicy { MaximumAttempts = MaximumAttempts },
        }
        : null;
}
