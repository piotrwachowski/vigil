using Temporalio.Workflows;
using Vigil.Contracts.Memory;
using Vigil.Orchestration.Activities;

namespace Vigil.Orchestration.Workflows;

/// <summary>
/// One status change of a memory item by a lead: the API starts it (the API never writes the database), the
/// worker's activity changes the status and logs it. The workflow id comes from the caller's idempotency key, so a
/// retried request changes nothing twice; the history is the durable record of who asked for what.
/// </summary>
[Workflow]
public class MemoryCurationWorkflow
{
    [WorkflowRun]
    public Task<MemoryStatusReceipt> RunAsync(MemoryStatusChange change) =>
        Workflow.ExecuteActivityAsync((MemoryActivities a) => a.ChangeStatusAsync(change), WorkflowDefaults.ChangeMemoryStatus);
}
