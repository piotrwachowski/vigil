using System.Collections.Concurrent;
using Temporalio.Client;
using Temporalio.Exceptions;
using Vigil.Contracts.Agents;
using Vigil.Orchestration.Workflows;

namespace Vigil.Orchestration.Tests.Support;

/// <summary>
/// A scripted SOC analyst for tests and evals: watches what an investigation waits for (<c>GetHumanTasks</c>) and answers
/// through the workflow's Updates, by policy, until the workflow completes. Approves every action and accepts the report
/// by default. Tolerates a worker that is down (crash tests): queries and updates are retried, and a decision the workflow
/// already recorded (validator: "already decided") counts as done.
/// </summary>
public sealed class Analyst
{
    public const string DefaultName = "analyst@vigil.test";

    public string Name { get; init; } = DefaultName;

    /// <summary>Whether to approve a proposed action (default: yes).</summary>
    public Func<ProposedActionView, bool> Approve { get; init; } = _ => true;

    /// <summary>The answer to a question (default: no extra context).</summary>
    public Func<HumanTaskView, string> Answer { get; init; } = _ => "No additional context: the user is in the office and expected no such activity.";

    /// <summary>The review of the n-th report (1-based; default: accept).</summary>
    public Func<int, ReviewDecision> Review { get; init; } = _ => new ReviewDecision(ReviewVerdicts.Accept, DefaultName, "The report is grounded in the evidence.");

    /// <summary>Leave these task kinds unanswered (e.g. to let an approval wait past its SLA).</summary>
    public IReadOnlySet<string> Ignore { get; init; } = new HashSet<string>();

    /// <summary>How often the analyst looks for waiting tasks (the load test looks once a second, so a hundred analysts do not
    /// load the worker with queries).</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(100);

    /// <summary>Every decision this analyst sent and the workflow accepted, in order.</summary>
    public ConcurrentQueue<(HumanTaskView Task, DecisionReceipt Receipt)> Decisions { get; } = new();

    public async Task<InvestigationOutcome> AttendAsync(
        WorkflowHandle<InvestigationWorkflow, InvestigationOutcome> handle, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handle);
        var result = handle.GetResultAsync();
        var done = new HashSet<string>(StringComparer.Ordinal);
        var rpc = new RpcOptions { Timeout = TimeSpan.FromSeconds(5), CancellationToken = cancellationToken };
        while (!result.IsCompleted)
        {
            try
            {
                var tasks = await handle.QueryAsync(wf => wf.GetHumanTasks(), new() { Rpc = rpc });
                foreach (var task in tasks.Where(t => !done.Contains(t.Id) && !Ignore.Contains(t.Kind)))
                {
                    if (await DecideAsync(handle, task, rpc))
                    {
                        done.Add(task.Id);
                    }
                }
            }
            catch (Exception e) when ((e is RpcException or WorkflowQueryFailedException or WorkflowUpdateRpcTimeoutOrCanceledException or OperationCanceledException) && !cancellationToken.IsCancellationRequested)
            {
                // The worker is down or restarting, or the workflow just completed: look again.
            }

            await Task.WhenAny(result, Task.Delay(PollInterval, cancellationToken));
        }

        return await result;
    }

    /// <returns>True when the task is settled (decided now, or already decided).</returns>
    private async Task<bool> DecideAsync(WorkflowHandle<InvestigationWorkflow, InvestigationOutcome> handle, HumanTaskView task, RpcOptions rpc)
    {
        var options = new WorkflowUpdateOptions($"{handle.Id}/{task.Id}") { Rpc = rpc };
        try
        {
            var receipt = task.Kind switch
            {
                HumanTaskKinds.Approval => await DecideActionAsync(handle, task, options, rpc),
                HumanTaskKinds.Information => await handle.ExecuteUpdateAsync(
                    wf => wf.ProvideInformationAsync(new InformationAnswer(task.Id, Answer(task), Name)), options),
                HumanTaskKinds.Review => await handle.ExecuteUpdateAsync(
                    wf => wf.SubmitReviewAsync(Review(ReportNumber(task.Id))), options),
                _ => throw new InvalidOperationException($"Unknown human task kind '{task.Kind}'."),
            };
            Decisions.Enqueue((task, receipt));
            return true;
        }
        catch (WorkflowUpdateFailedException e) when (e.InnerException is ApplicationFailureException { ErrorType: "InvalidHumanDecision" } failure
            && (failure.Message.Contains("already", StringComparison.Ordinal) || failure.Message.Contains("no longer", StringComparison.Ordinal)
                || failure.Message.Contains("closed", StringComparison.Ordinal) || failure.Message.Contains("No report awaits", StringComparison.Ordinal)))
        {
            return true;
        }
    }

    private async Task<DecisionReceipt> DecideActionAsync(
        WorkflowHandle<InvestigationWorkflow, InvestigationOutcome> handle, HumanTaskView task, WorkflowUpdateOptions options, RpcOptions rpc)
    {
        var state = await handle.QueryAsync(wf => wf.GetState(), new() { Rpc = rpc });
        var action = state!.Actions.Single(a => a.Id == task.Id);
        var approve = Approve(action);
        return await handle.ExecuteUpdateAsync(wf => wf.DecideActionAsync(new ActionDecision(
            action.Id,
            approve ? ActionDecisions.Approve : ActionDecisions.Reject,
            Name,
            approve ? $"Evidence supports {action.Kind} {action.Target}." : $"Not now: {action.Kind} {action.Target} would disrupt the business.")), options);
    }

    private static int ReportNumber(string subject) => int.Parse(subject["report-".Length..], System.Globalization.CultureInfo.InvariantCulture);
}
