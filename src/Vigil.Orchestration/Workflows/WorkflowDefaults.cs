using Temporalio.Common;
using Temporalio.Workflows;

namespace Vigil.Orchestration.Workflows;

/// <summary>Activity options used by Vigil workflows (tool activities are in <c>ToolCatalog</c>).</summary>
public static class WorkflowDefaults
{
    public static ActivityOptions ResolveAgents { get; } = new()
    {
        StartToCloseTimeout = TimeSpan.FromSeconds(10),
        RetryPolicy = new RetryPolicy { MaximumAttempts = 5 },
    };

    /// <summary>The context broker reads artifacts and writes the packet; recorded in history as a regular activity.</summary>
    public static ActivityOptions BuildContext { get; } = new()
    {
        StartToCloseTimeout = TimeSpan.FromSeconds(30),
        RetryPolicy = new RetryPolicy { MaximumAttempts = BuildContextAttempts },
    };

    /// <summary>Attempts of <see cref="BuildContext"/>; a failed memory lookup is retried until the last one.</summary>
    public const int BuildContextAttempts = 5;

    /// <summary>
    /// How long a memory write is retried in all: unbounded, a write that keeps failing would hold the investigation after
    /// the review forever. Once the Schedule-To-Close timeout expires no further attempt is scheduled. Declared before
    /// <see cref="RecordMemory"/>: static initializers run in order.
    /// </summary>
    public static readonly TimeSpan RecordMemoryWithin = TimeSpan.FromMinutes(30);

    /// <summary>
    /// A memory write after a human decision: one embedding call plus an idempotent insert. A regular activity (a network
    /// call to the embedding model), retried with backoff while the model or the database is out, for at most
    /// <see cref="RecordMemoryWithin"/>; data that can never be stored and a wrong configuration (dimension count) fail at
    /// once (non-retryable). Either way the workflow logs the failed write and goes on.
    /// </summary>
    public static ActivityOptions RecordMemory { get; } = new()
    {
        StartToCloseTimeout = TimeSpan.FromSeconds(60),
        ScheduleToCloseTimeout = RecordMemoryWithin,
        RetryPolicy = new RetryPolicy { MaximumInterval = TimeSpan.FromMinutes(5) },
    };

    /// <summary>A memory status change: one database transaction; a refusal is non-retryable.</summary>
    public static ActivityOptions ChangeMemoryStatus { get; } = new()
    {
        StartToCloseTimeout = TimeSpan.FromSeconds(30),
        RetryPolicy = new RetryPolicy { MaximumAttempts = 5 },
    };

    /// <summary>
    /// Idempotent writes (registration, event flushes, findings artifacts) as local activities: cheap (a marker in history),
    /// retried until the database answers.
    /// </summary>
    public static LocalActivityOptions LocalWrites { get; } = new()
    {
        StartToCloseTimeout = TimeSpan.FromSeconds(30),
        RetryPolicy = new RetryPolicy { MaximumAttempts = 10, MaximumInterval = TimeSpan.FromSeconds(10) },
    };
}
