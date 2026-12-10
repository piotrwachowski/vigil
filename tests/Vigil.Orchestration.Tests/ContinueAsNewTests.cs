using Temporalio.Client;
using Vigil.Contracts.Agents;
using Vigil.Contracts.Events;
using Vigil.Infrastructure.Persistence;
using Vigil.Orchestration.Tests.Support;
using Vigil.Orchestration.Workflows;
using Vigil.Simulation;
using Vigil.Simulation.Models;
using Vigil.Simulation.Scenarios;
using Vigil.Worker.Models;

namespace Vigil.Orchestration.Tests;

/// <summary>
/// With a forced low threshold the investigation continues as new between manager rounds and carries on
/// seamlessly: the manager's session (its transcript) and the investigation state are restored, nothing is delegated
/// twice, and the report matches an uninterrupted run.
/// </summary>
public sealed class ContinueAsNewTests(TemporalServerFixture server)
{
    [Fact]
    public async Task A_forced_continue_as_new_keeps_the_session_and_state()
    {
        var scenario = SuspiciousLaptopScenario.Create();
        var normal = await ScenarioRunner.RunAsync(server, scenario);
        var continued = await ScenarioRunner.RunAsync(server, scenario,
            new InvestigationSettings(ContinueAsNewAfterEvents: 1, ManagerIterationsPerRound: 2));

        var runs = new List<string>();
        await foreach (var execution in server.Environment.Client.ListWorkflowsAsync(
            $"WorkflowId = '{continued.Outcome.InvestigationId}'"))
        {
            runs.Add(execution.RunId);
        }

        runs.Count.Should().BeGreaterThan(1, "the investigation continued as new at least once");

        continued.Outcome.Report.Should().NotBeNull();
        continued.Outcome.Report!.Classification.Should().Be(Classifications.TruePositive);
        continued.Outcome.Report.Should().BeEquivalentTo(normal.Outcome.Report);

        // Restored session and state: every specialist was delegated exactly once, as in the uninterrupted run.
        Agents(continued.Outcome).Should().BeEquivalentTo(Agents(normal.Outcome));
        continued.Outcome.State!.Tasks.Should().OnlyContain(t => t.Status == "Completed");
        continued.Outcome.State.Tasks.Select(t => t.Id).Should().OnlyHaveUniqueItems();
        continued.Outcome.Findings.Select(f => f.Agent).Should().BeEquivalentTo(normal.Outcome.Findings.Select(f => f.Agent));
    }

    [Fact]
    public async Task Every_run_records_its_own_model_calls_under_its_run_id()
    {
        // Activity ids restart at 1 in every run, so an event id without the run id could repeat an earlier run's and be
        // dropped by the idempotent append. Each run's model calls must all be in the event log, under its id.
        var client = server.Environment.Client;
        var taskQueue = TemporalServerFixture.NewTaskQueue();
        var stores = new InMemoryStores();
        var scenario = SuspiciousLaptopScenario.Create();
        var models = new RecordingChatClient(ScenarioScripts.CreateClient(), stores, TimeProvider.System, "scripted");
        var settings = new InvestigationSettings(ContinueAsNewAfterEvents: 1, ManagerIterationsPerRound: 2);
        var id = $"inv-can-ids-{Guid.NewGuid():N}";
        string? firstRun = null;
        using var workers = new VigilWorkers(client, ScenarioRunner.WorkerOptions(taskQueue, models, stores));
        await workers.ExecuteAsync(async () =>
        {
            var handle = await client.StartWorkflowAsync(
                (InvestigationWorkflow wf) => wf.RunAsync(new InvestigationRequest(id, scenario.Name, scenario.Alert, settings)),
                new WorkflowOptions(id, taskQueue));
            firstRun = handle.FirstExecutionRunId;
            await new Analyst().AttendAsync(handle, TestContext.Current.CancellationToken);
        }, TestContext.Current.CancellationToken);

        var calls = stores.AllEvents.Select(e => e.Event).Where(e => e.WorkflowId == id && e.Type == EventTypes.ModelCall).ToList();
        var runs = 0;
        for (var run = firstRun; run is not null; runs++)
        {
            var history = (await client.GetWorkflowHandle(id, run).FetchHistoryAsync()).Events.ToList();
            var scheduled = history.Count(e => e.ActivityTaskScheduledEventAttributes?.ActivityType.Name == VigilWorkerHarness.InvokeModel);
            calls.Count(e => e.EventId.StartsWith($"{id}@{run}/", StringComparison.Ordinal)).Should().Be(scheduled, $"run {run}");
            run = history[^1].WorkflowExecutionContinuedAsNewEventAttributes?.NewExecutionRunId;
        }

        runs.Should().BeGreaterThan(1, "the investigation continued as new");
    }

    private static IEnumerable<string> Agents(InvestigationOutcome outcome) => outcome.State!.Tasks.Select(t => t.Agent);
}
