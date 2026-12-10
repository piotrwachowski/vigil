using Microsoft.Extensions.AI;
using Temporalio.Exceptions;
using Temporalio.Extensions.MicrosoftAgentFramework;
using Temporalio.Worker;
using Temporalio.Workflows;
using Vigil.Contracts.Agents;
using Vigil.Orchestration.Activities;
using Vigil.Orchestration.Tests.Support;
using Vigil.Orchestration.Workflows;

namespace Vigil.Orchestration.Tests;

/// <summary>
/// Determinism guard: every golden history replays against the current workflow code on net11.0,
/// and a deliberately reordered workflow fails replay, proving the guard works.
/// </summary>
public sealed class ReplayTests
{
    [Fact]
    public async Task Golden_histories_replay_without_nondeterminism()
    {
        var histories = GoldenHistories.LoadAll();
        histories.Should().NotBeEmpty($"record them with {GoldenHistories.RecordVariable}=1 (see ScenarioRunTests)");

        var replayer = new WorkflowReplayer(ReplayerOptions(WorkerComponents.Workflows));
        foreach (var history in histories)
        {
            var result = await replayer.ReplayWorkflowAsync(history, throwOnReplayFailure: false, TestContext.Current.CancellationToken);
            result.ReplayFailure.Should().BeNull($"history '{history.Id}' must replay against the current workflow code");
        }
    }

    [Fact]
    public void The_true_positive_golden_history_covers_the_human_in_the_loop()
    {
        var events = GoldenHistories.Load(ScenarioRunTests.GoldenId("suspicious-laptop")).Events;

        events.Count(e => e.WorkflowExecutionUpdateAcceptedEventAttributes is not null)
            .Should().Be(4, "three action decisions and the review are replayed through their Update handlers");
        VigilWorkerHarness.ActivityTypes(events).Count(a => a == ResponseActionActivities.ExecuteActivity).Should().Be(3);
        events.Should().Contain(e => e.TimerStartedEventAttributes != null, "the SLA timers are part of the history");
    }

    [Fact]
    public async Task A_reordered_workflow_change_fails_replay()
    {
        var replayer = new WorkflowReplayer(ReplayerOptions([typeof(ReorderedSpecialistWorkflow)]));

        var result = await replayer.ReplayWorkflowAsync(
            GoldenHistories.Load($"{ScenarioRunTests.GoldenId("suspicious-laptop")}/threat_intel-1"), throwOnReplayFailure: false, TestContext.Current.CancellationToken);

        result.ReplayFailure.Should().BeOfType<WorkflowNondeterminismException>();
    }

    private static WorkflowReplayerOptions ReplayerOptions(IEnumerable<Type> workflows)
    {
        var options = new WorkflowReplayerOptions
        {
            // Replay runs no activities; the plugin only needs the model names to exist.
            Plugins = [new MicrosoftAgentFrameworkPlugin(new MicrosoftAgentFrameworkPluginOptions
            {
                ChatClients = new Dictionary<string, Func<IChatClient>>(),
            })],
            Interceptors = WorkerComponents.WorkflowInterceptors(),
        };
        foreach (var workflow in workflows)
        {
            options.AddWorkflow(workflow);
        }

        return options;
    }
}

/// <summary>
/// <see cref="SpecialistWorkflow"/> with one innocent-looking change: a diagnostics activity before resolving the
/// agent definition. Registered under the same workflow type name, it must not replay the golden history.
/// </summary>
[Workflow("SpecialistWorkflow")]
public class ReorderedSpecialistWorkflow
{
    [WorkflowRun]
    public async Task<SpecialistResult> RunAsync(SpecialistTask task)
    {
        await Workflow.ExecuteActivityAsync(() => DiagnosticsActivities.Ping("added step"), WorkflowDefaults.ResolveAgents);
        return await new SpecialistWorkflow().RunAsync(task);
    }
}
