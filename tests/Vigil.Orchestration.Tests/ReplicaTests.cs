using Temporalio.Api.Enums.V1;
using Temporalio.Api.History.V1;
using Temporalio.Client;
using Temporalio.Runtime;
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
/// Several identical workers on one task queue, in process, sharing the stores as replicas share PostgreSQL. Every built-in
/// scenario runs three times at once on three workers: each closes with its expected classification; all three workers ran
/// workflow tasks or activities, and investigations moved between workers; no task failed or ran twice (a workflow task
/// may leave a busy worker's sticky queue for the task queue, which is how Temporal hands it to another); every investigation
/// made as many model and tool calls as the same scenario on one worker.
/// </summary>
[Collection(nameof(SerialTemporalTests))]
public sealed class ReplicaTests(TemporalServerFixture server, ITestOutputHelper output)
{
    private const int Replicas = 3;
    private const int RunsPerScenario = 3;
    private static readonly TimeSpan ModelLatency = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan Budget = TimeSpan.FromMinutes(5);

    [Fact]
    public async Task Investigations_on_three_workers_close_as_on_one_and_nothing_runs_twice()
    {
        var scenarios = AllScenarios.Create();
        var baseline = (await RunAsync(1, scenarios)).ToDictionary(r => r.Scenario.Name, StringComparer.Ordinal);
        var replicated = await RunAsync(Replicas, [.. Enumerable.Repeat(scenarios, RunsPerScenario).SelectMany(s => s)]);

        // The identity check sees one worker when there is one.
        baseline.Values.SelectMany(r => r.Workers).Distinct().Should().Equal(Replica(0));

        foreach (var run in replicated)
        {
            var single = baseline[run.Scenario.Name];
            run.Outcome.Report!.Classification.Should().Be(run.Scenario.ExpectedClassification, run.Id);
            run.Outcome.State!.Disposition.Should().Be("Accepted", run.Id);
            WorkflowTrees.FailedTasks(run.Events).Where(e => !WorkflowTrees.IsStickyFallback(e))
                .Should().BeEmpty($"{run.Id}: no activity failed or timed out, and no workflow task that started failed or timed out");
            WorkflowTrees.RepeatedActivities(run.Events).Should().BeEmpty($"{run.Id}: every activity ran once");
            run.ModelCallEvents.Should().Be(run.ModelActivities, $"{run.Id}: one MODEL_CALL per model activity");
            run.ModelActivities.Should().Be(single.ModelActivities, $"{run.Id}: the same model calls as on one worker");
            run.ToolCalls.Should().Be(single.ToolCalls, $"{run.Id}: the same tool calls as on one worker");
        }

        var moved = replicated.Count(r => r.Workers.Count > 1);
        var fallbacks = replicated.Sum(r => r.Events.Count(WorkflowTrees.IsStickyFallback));
        output.WriteLine($"{replicated.Count} investigations on {Replicas} workers; {moved} ran on more than one worker; " +
            $"{fallbacks} workflow task(s) left a sticky queue for the task queue.");
        foreach (var worker in Enumerable.Range(0, Replicas).Select(Replica))
        {
            output.WriteLine($"{worker}: {replicated.Count(r => r.Workers.Contains(worker))} investigations");
        }

        replicated.SelectMany(r => r.Workers).Distinct().Order(StringComparer.Ordinal)
            .Should().Equal(Enumerable.Range(0, Replicas).Select(Replica), "every worker took part");
        moved.Should().BePositive("investigations continue on whichever worker picks up the next task");
    }

    [Fact]
    public void The_checks_catch_failed_and_repeated_tasks_and_tell_workers_apart()
    {
        HistoryEvent[] events =
        [
            new() { WorkflowTaskStartedEventAttributes = new() { Identity = Replica(0) } },
            new() { ActivityTaskStartedEventAttributes = new() { Attempt = 1, Identity = Replica(1) } },
            new() { ActivityTaskStartedEventAttributes = new() { Attempt = 2, Identity = Replica(2) } },
            new() { WorkflowTaskTimedOutEventAttributes = new() { TimeoutType = TimeoutType.StartToClose } },
            new() { WorkflowTaskTimedOutEventAttributes = new() { TimeoutType = TimeoutType.ScheduleToStart } },
            new() { ActivityTaskFailedEventAttributes = new() },
            new() { ActivityTaskCompletedEventAttributes = new() },
        ];

        WorkflowTrees.RepeatedActivities(events).Should().ContainSingle().Which.ActivityTaskStartedEventAttributes.Identity.Should().Be(Replica(2));
        WorkflowTrees.FailedTasks(events).Should().HaveCount(3);
        WorkflowTrees.FailedTasks(events).Where(e => !WorkflowTrees.IsStickyFallback(e)).Should().HaveCount(2, "a workflow task that started and timed out still counts");
        WorkflowTrees.WorkerIdentities(events).Should().BeEquivalentTo([Replica(0), Replica(1), Replica(2)]);
    }

    private static string Replica(int index) => $"replica-{index}";

    private sealed record InvestigationRun(
        string Id,
        Scenario Scenario,
        InvestigationOutcome Outcome,
        IReadOnlyList<HistoryEvent> Events,
        IReadOnlySet<string> Workers,
        int ModelActivities,
        int ModelCallEvents,
        int ToolCalls);

    /// <summary>
    /// A client of its own, as a replica process has: the SDK refuses a second worker for the same task queue on one
    /// runtime.
    /// </summary>
    private async Task<TemporalClient> ReplicaClientAsync(string identity)
    {
        var shared = server.Environment.Client;
        return await TemporalClient.ConnectAsync(new(shared.Connection.Options.TargetHost!)
        {
            Namespace = shared.Options.Namespace,
            Identity = identity,
            Runtime = new TemporalRuntime(new()),
        });
    }

    /// <summary>Runs <paramref name="scenarios"/> at once on <paramref name="replicas"/> workers sharing one task queue and the stores.</summary>
    private async Task<IReadOnlyList<InvestigationRun>> RunAsync(int replicas, IReadOnlyList<Scenario> scenarios)
    {
        var client = server.Environment.Client;
        var taskQueue = TemporalServerFixture.NewTaskQueue();
        var stores = new InMemoryStores();
        var models = new RecordingChatClient(ScenarioScripts.CreateClient(ModelLatency), stores, TimeProvider.System, "scripted");
        var analyst = new Analyst { PollInterval = TimeSpan.FromMilliseconds(250) };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(Budget);
        using var stopWorkers = new CancellationTokenSource();

        var workers = new List<VigilWorkers>();
        var running = new List<Task>();
        try
        {
            for (var i = 0; i < replicas; i++)
            {
                workers.Add(new VigilWorkers(await ReplicaClientAsync(Replica(i)), ScenarioRunner.WorkerOptions(taskQueue, models, stores)));
                running.Add(workers[^1].ExecuteAsync(stopWorkers.Token));
            }

            var investigations = Task.WhenAll(scenarios.Select(async (scenario, i) =>
            {
                var id = $"inv-replica-{replicas}-{i:00}-{Guid.NewGuid():N}";
                var handle = await client.StartWorkflowAsync(
                    (InvestigationWorkflow wf) => wf.RunAsync(new InvestigationRequest(id, scenario.Name, scenario.Alert)),
                    new WorkflowOptions(id, taskQueue));
                return (Id: id, Scenario: scenario, handle.FirstExecutionRunId, Outcome: await analyst.AttendAsync(handle, timeout.Token));
            }));

            // A worker that stops early fails the run instead of leaving the investigations waiting.
            var first = await Task.WhenAny(investigations, Task.WhenAny(running));
            if (first != investigations)
            {
                await await (Task<Task>)first;
                throw new InvalidOperationException("A worker stopped before the investigations finished.");
            }

            var runs = new List<InvestigationRun>();
            var events = stores.AllEvents;
            events.Select(e => e.Event.EventId).Should().OnlyHaveUniqueItems();
            foreach (var (id, scenario, runId, outcome) in await investigations)
            {
                var history = (await WorkflowTrees.HistoriesAsync(client, [(id, runId)])).SelectMany(h => h).ToList();
                var own = events.Where(e => e.Event.InvestigationId == id).ToList();
                runs.Add(new InvestigationRun(
                    id,
                    scenario,
                    outcome,
                    history,
                    WorkflowTrees.WorkerIdentities(history),
                    history.Count(e => e.ActivityTaskScheduledEventAttributes?.ActivityType.Name == VigilWorkerHarness.InvokeModel),
                    own.Count(e => e.Event.Type == EventTypes.ModelCall),
                    own.Count(e => e.Event.Type == EventTypes.ToolCallEnd)));
            }

            return runs;
        }
        finally
        {
            await stopWorkers.CancelAsync();
            foreach (var run in running)
            {
                try
                {
                    await run;
                }
                catch (OperationCanceledException)
                {
                    // Stopped.
                }
            }

            foreach (var worker in workers)
            {
                worker.Dispose();
            }
        }
    }
}
