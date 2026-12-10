using Temporalio.Client;
using Vigil.Contracts.Agents;
using Vigil.Orchestration.Workflows;

namespace Vigil.Orchestration.Tests.Support;

/// <summary>Waiting on what an investigation asks of humans (its <c>GetHumanTasks</c> query).</summary>
public static class HumanTasks
{
    /// <summary>Polls until the pending human tasks satisfy <paramref name="condition"/>, and returns them.</summary>
    public static async Task<IReadOnlyList<HumanTaskView>> WaitAsync(
        WorkflowHandle<InvestigationWorkflow, InvestigationOutcome> handle, Func<IReadOnlyList<HumanTaskView>, bool> condition, TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(handle);
        ArgumentNullException.ThrowIfNull(condition);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(timeout ?? TimeSpan.FromSeconds(60));
        while (true)
        {
            var tasks = await handle.QueryAsync(wf => wf.GetHumanTasks());
            if (condition(tasks))
            {
                return tasks;
            }

            await Task.Delay(50, deadline.Token);
        }
    }

    /// <summary>Workflow Updates the server accepted so far (a validator rejection records none).</summary>
    public static async Task<int> AcceptedUpdatesAsync(WorkflowHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        return (await handle.FetchHistoryAsync()).Events.Count(e => e.WorkflowExecutionUpdateAcceptedEventAttributes is not null);
    }
}
