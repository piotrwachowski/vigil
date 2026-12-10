using Microsoft.Extensions.AI;
using Temporalio.Api.History.V1;
using Temporalio.Client;
using Vigil.Contracts.Agents;
using Vigil.Infrastructure.Persistence;
using Vigil.Orchestration.Tests.Support;
using Vigil.Orchestration.Workflows;
using Vigil.Simulation.Models;
using Vigil.Simulation.Scenarios;

namespace Vigil.Orchestration.Tests;

/// <summary>
/// Worker Versioning. Two builds of one deployment poll the same task queues at once (a rainbow
/// deployment). An investigation that started on build 1 finishes there, specialists, tools and model calls included,
/// while a new investigation runs on build 2. An investigation moves to the current build only where it continues as
/// new (Upgrade on Continue-as-New). Which build ran a task is read from the worker identity the server records on every
/// started workflow and activity task.
/// </summary>
/// <remarks>
/// Runs alone (<see cref="SerialTemporalTests"/>): making a version current waits for the server's internal
/// worker-deployment workflows to propagate the routing change, and with the rest of the suite running in parallel on the
/// shared dev server they are throttled (<c>ResourceExhausted</c>) past the 60-second wait.
/// </remarks>
[Collection(nameof(SerialTemporalTests))]
public sealed class WorkerVersioningTests(TemporalServerFixture server)
{
    private readonly string _taskQueue = TemporalServerFixture.NewTaskQueue();
    private readonly string _deployment = $"vigil-test-{Guid.NewGuid():N}";
    private readonly InMemoryStores _stores = new();

    private ITemporalClient Client => server.Environment.Client;

    [Fact]
    public async Task An_in_flight_investigation_finishes_on_its_build_while_a_new_one_runs_on_the_new_build()
    {
        var ct = TestContext.Current.CancellationToken;
        using var build1 = new VigilWorkers(Client, Options("1", ScenarioScripts.CreateClient()));
        await build1.ExecuteAsync(async () =>
        {
            await Deployments.SetCurrentAsync(Client, _deployment, "1");
            var first = await StartAsync("inv-first");
            // In flight: the manager proposed containment and waits for the analyst.
            await HumanTasks.WaitAsync(first, tasks => tasks.Any(t => t.Kind == HumanTaskKinds.Approval));

            using var build2 = new VigilWorkers(Client, Options("2", ScenarioScripts.CreateClient()));
            await build2.ExecuteAsync(async () =>
            {
                await Deployments.SetCurrentAsync(Client, _deployment, "2");
                var switchedAt = DateTime.UtcNow;

                var second = await StartAsync("inv-second");
                (await new Analyst().AttendAsync(second, ct)).Report.Should().NotBeNull();
                (await new Analyst().AttendAsync(first, ct)).Report.Should().NotBeNull();

                var firstTasks = await TasksAsync(first.Id);
                firstTasks.Should().OnlyContain(t => t.Identity.StartsWith("build-1/", StringComparison.Ordinal));
                firstTasks.Should().Contain(t => t.At > switchedAt, "the first investigation kept working after build 2 became current");
                firstTasks.Should().Contain(t => t.Identity == "build-1/models", "its model calls stayed on build 1");
                (await TasksAsync(second.Id)).Should().OnlyContain(t => t.Identity.StartsWith("build-2/", StringComparison.Ordinal));
            }, ct);
        }, ct);
    }

    [Fact]
    public async Task An_investigation_moves_to_the_current_build_where_it_continues_as_new()
    {
        var ct = TestContext.Current.CancellationToken;
        var gate = new GatedChatClient(ScenarioScripts.CreateClient());
        using var build1 = new VigilWorkers(Client, Options("1", gate));
        await build1.ExecuteAsync(async () =>
        {
            await Deployments.SetCurrentAsync(Client, _deployment, "1");
            // Continues as new after every manager round (as in ContinueAsNewTests).
            var investigation = await StartAsync("inv-upgrade", new InvestigationSettings(ContinueAsNewAfterEvents: 1, ManagerIterationsPerRound: 2));
            await gate.Entered.WaitAsync(ct);

            using var build2 = new VigilWorkers(Client, Options("2", ScenarioScripts.CreateClient()));
            await build2.ExecuteAsync(async () =>
            {
                await Deployments.SetCurrentAsync(Client, _deployment, "2");
                gate.Release();

                (await new Analyst().AttendAsync(investigation, ct)).Report.Should().NotBeNull();

                var firstRun = await RunTasksAsync(investigation.Id, investigation.ResultRunId);
                var lastRun = await RunTasksAsync(investigation.Id, runId: null);
                firstRun.Should().NotBeEmpty().And.OnlyContain(t => t.Identity.StartsWith("build-1/", StringComparison.Ordinal),
                    "a run stays on the build it started on");
                lastRun.Should().NotBeEmpty().And.OnlyContain(t => t.Identity.StartsWith("build-2/", StringComparison.Ordinal),
                    "the run after continue-as-new starts on the current build");
            }, ct);
        }, ct);
    }

    private VigilWorkerOptions Options(string buildId, IChatClient models)
    {
        var options = VigilWorkerOptions.Create(
            _taskQueue, TestServices.Create(stores: _stores), ScenarioRunner.Plugin(models), deployment: new VigilDeployment(_deployment, buildId));
        options.Workflows.Identity = $"build-{buildId}/workflows";
        options.Models.Identity = $"build-{buildId}/models";
        return options;
    }

    private Task<WorkflowHandle<InvestigationWorkflow, InvestigationOutcome>> StartAsync(string name, InvestigationSettings? settings = null)
    {
        var id = $"{name}-{Guid.NewGuid():N}";
        var scenario = SuspiciousLaptopScenario.Create();
        return Client.StartWorkflowAsync(
            (InvestigationWorkflow wf) => wf.RunAsync(new InvestigationRequest(id, scenario.Name, scenario.Alert, settings)),
            new WorkflowOptions(id, _taskQueue));
    }

    /// <summary>Every started workflow and activity task of the investigation's latest run and its specialists.</summary>
    private async Task<List<TaskStart>> TasksAsync(string workflowId)
    {
        var history = await HistoryAsync(workflowId, runId: null);
        var tasks = Starts(history);
        foreach (var child in history.Select(e => e.StartChildWorkflowExecutionInitiatedEventAttributes?.WorkflowId).OfType<string>())
        {
            tasks.AddRange(Starts(await HistoryAsync(child, runId: null)));
        }

        return tasks;
    }

    private async Task<List<TaskStart>> RunTasksAsync(string workflowId, string? runId) => Starts(await HistoryAsync(workflowId, runId));

    private async Task<IReadOnlyList<HistoryEvent>> HistoryAsync(string workflowId, string? runId) =>
        [.. (await Client.GetWorkflowHandle(workflowId, runId).FetchHistoryAsync()).Events];

    private static List<TaskStart> Starts(IEnumerable<HistoryEvent> history) =>
    [
        .. history.Select(e => (e.WorkflowTaskStartedEventAttributes?.Identity ?? e.ActivityTaskStartedEventAttributes?.Identity, e.EventTime))
            .Where(s => s.Item1 is not null)
            .Select(s => new TaskStart(s.Item1!, s.EventTime.ToDateTime())),
    ];

    private sealed record TaskStart(string Identity, DateTime At);

    /// <summary>Holds the first model calls until <see cref="Release"/>, so a test can change builds mid-run.</summary>
    private sealed class GatedChatClient(IChatClient inner) : DelegatingChatClient(inner)
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => _entered.Task;

        public void Release() => _released.TrySetResult();

        public override async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            _entered.TrySetResult();
            await _released.Task.WaitAsync(cancellationToken);
            return await base.GetResponseAsync(messages, options, cancellationToken);
        }
    }
}
