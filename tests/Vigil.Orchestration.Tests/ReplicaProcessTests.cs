using System.Reflection;
using System.Text.Json;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Temporalio.Api.History.V1;
using Temporalio.Client;
using Vigil.Agents;
using Vigil.Contracts.Agents;
using Vigil.Contracts.Events;
using Vigil.Infrastructure.Persistence;
using Vigil.Orchestration.Tests.Support;
using Vigil.Orchestration.Workflows;
using Vigil.Simulation;
using Vigil.Simulation.Scenarios;
using Vigil.Worker.Models;

namespace Vigil.Orchestration.Tests;

/// <summary>
/// Several real <c>Vigil.Worker</c> processes on one task queue and one PostgreSQL database, as replicas run: one is
/// killed mid-run and the others finish every investigation without repeating completed work; after the migration job
/// set up an empty database, several start on it at once; the model-call rate limit holds for all of them together. Part
/// of the full gate (Category=Long).
/// </summary>
[Collection(nameof(SerialTemporalTests))]
public sealed class ReplicaProcessTests(TemporalServerFixture server, WorkerDatabase database, ITestOutputHelper output)
    : IClassFixture<WorkerDatabase>
{
    private const int ModelDelayMs = 200;
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan RunTimeout = TimeSpan.FromMinutes(5);

    private ITemporalClient Client => server.Environment.Client;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Category", "Long")]
    public async Task Killing_one_of_three_workers_mid_run_loses_and_repeats_nothing()
    {
        var scenarios = AllScenarios.Create();
        var baseline = await BaselineAsync(scenarios);
        var connectionString = await database.CreateDatabaseAsync(cancellationToken: Ct);
        var taskQueue = TemporalServerFixture.NewTaskQueue();
        using var spies = new SpyFiles(3);
        using var workers = new WorkerSet(await Task.WhenAll(Enumerable.Range(0, 3).Select(i =>
            WorkerProcess.StartPollingAsync(Client, taskQueue, spies[i], ModelDelayMs, connectionString, StartTimeout))));
        var victim = workers[0];

        using var timeout = new CancellationTokenSource(RunTimeout);
        var analyst = new Analyst();
        var runs = scenarios.Select(scenario => (Scenario: scenario, Id: $"inv-kill-{scenario.Name}-{Guid.NewGuid():N}")).ToList();
        var attending = await Task.WhenAll(runs.Select(async run => analyst.AttendAsync(await StartAsync(run.Id, run.Scenario, taskQueue), timeout.Token)));

        // Kill the first worker about a third of the way through the model calls.
        var killAt = baseline.Values.Sum(b => b.ModelActivities) / 3;
        while (await CountEventsAsync(connectionString, EventTypes.ModelCall) < killAt)
        {
            await Task.Delay(50, timeout.Token);
        }

        victim.Kill();
        output.WriteLine($"killed pid {victim.Id} after {killAt} model calls");
        var outcomes = await Task.WhenAll(attending);

        var victimCompleted = new HashSet<(string, string)>();
        var survivorCalls = spies.Read(1).Concat(spies.Read(2)).ToList();
        var retried = 0;
        foreach (var ((scenario, id), outcome) in runs.Zip(outcomes))
        {
            outcome.Report!.Classification.Should().Be(scenario.ExpectedClassification, id);
            outcome.State!.Disposition.Should().Be("Accepted", id);

            var histories = await WorkflowTrees.RunsAsync(Client, [(id, null)]);
            var events = histories.SelectMany(h => h.Events).ToList();
            var deviations = Deviations(histories, id, baseline[scenario.Name]);
            if (deviations.Length > 0)
            {
                output.WriteLine($"{id} ({scenario.Name}):{System.Environment.NewLine}{deviations}");
            }

            CompletedModelActivities(histories).Should().Be(baseline[scenario.Name].ModelActivities, $"{id}: the same model calls as an uncrashed run{System.Environment.NewLine}{deviations}");
            (await CountEventsAsync(connectionString, EventTypes.ModelCall, id)).Should().Be(baseline[scenario.Name].ModelActivities, $"{id}: one MODEL_CALL per model call");
            (await CountEventsAsync(connectionString, EventTypes.ToolCallEnd, id)).Should().Be(baseline[scenario.Name].ToolCalls, $"{id}: the same tool calls as an uncrashed run");
            (await CountEventsAsync(connectionString, EventTypes.InvestigationCompleted, id)).Should().Be(1, id);
            retried += WorkflowTrees.RepeatedActivities(events).Count;
            victimCompleted.UnionWith(CompletedBy(histories, victim.IdentityPrefix));
        }

        output.WriteLine($"the killed worker completed {victimCompleted.Count} activities; {retried} activities were retried after the kill");
        victimCompleted.Should().NotBeEmpty("the killed worker was doing work");
        spies.Read(0).Should().NotBeEmpty("the killed worker made model calls");
        survivorCalls.Where(call => victimCompleted.Contains((call.WorkflowId!, call.ActivityId!)))
            .Should().BeEmpty("no model call the killed worker completed runs again");
        survivorCalls.GroupBy(call => (call.WorkflowId, call.ActivityId)).Where(g => g.Count() > 1)
            .Should().BeEmpty("the surviving workers run each model call once");
        workers[1].HasExited.Should().BeFalse(workers[1].RecentOutput);
        workers[2].HasExited.Should().BeFalse(workers[2].RecentOutput);
    }

    [Fact]
    [Trait("Category", "Long")]
    public async Task The_migration_job_sets_up_an_empty_database_and_four_workers_then_start_on_it_at_once()
    {
        var connectionString = await database.CreateDatabaseAsync(migrate: false, Ct);
        (await ScalarAsync(connectionString, "SELECT to_regclass('public.agent_definitions') IS NULL")).Should().Be(true, "the database starts empty");
        var taskQueue = TemporalServerFixture.NewTaskQueue();
        using var spies = new SpyFiles(4);

        // A worker never migrates: on a database without the migrations it refuses to start.
        var refused = async () => (await WorkerProcess.StartPollingAsync(Client, taskQueue, spies[0], ModelDelayMs, connectionString, StartTimeout)).Dispose();
        (await refused.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("Run Vigil.MigrationService first");
        (await ScalarAsync(connectionString, "SELECT to_regclass('public.agent_definitions') IS NULL")).Should().Be(true, "the refused worker changed nothing");

        // The deployment's one-shot job, run again as a second `docker compose up` would: the second run changes nothing.
        var apiPassword = $"pw-{Guid.NewGuid():N}";
        foreach (var run in new[] { "first", "second" })
        {
            var job = await MigrationJob.RunAsync(connectionString, apiPassword, StartTimeout, Ct);
            job.ExitCode.Should().Be(0, $"{run} run:{System.Environment.NewLine}{job.Output}");
        }

        using var workers = new WorkerSet(await Task.WhenAll(Enumerable.Range(0, 4).Select(i =>
            WorkerProcess.StartPollingAsync(Client, taskQueue, spies[i], ModelDelayMs, connectionString, StartTimeout))));

        foreach (var worker in workers)
        {
            worker.RecentOutput.Should().NotContainAny(["fail:", "crit:", "Exception"], "every worker started cleanly");
        }

        var migrations = typeof(VigilDbContext).Assembly.GetTypes().Count(t => t.GetCustomAttribute<MigrationAttribute>() is not null);
        (await ScalarAsync(connectionString, "SELECT count(*) FROM \"__EFMigrationsHistory\"")).Should().Be((long)migrations, "every migration applied once");
        (await ScalarAsync(connectionString, "SELECT count(*) FROM agent_definitions")).Should().Be((long)AgentCatalog.CreateDefault().Definitions.Count,
            "each agent definition published once");
        var apiLogin = new NpgsqlConnectionStringBuilder(connectionString) { Username = ApiDatabaseRole.Name, Password = apiPassword }.ConnectionString;
        (await ScalarAsync(apiLogin, "SELECT count(*) FROM agent_definitions")).Should().Be((long)AgentCatalog.CreateDefault().Definitions.Count,
            "the API's read-only login the job created reads the tables");

        var id = $"inv-cold-{Guid.NewGuid():N}";
        var outcome = await new Analyst().AttendAsync(await StartAsync(id, SuspiciousLaptopScenario.Create(), taskQueue), Ct).WaitAsync(RunTimeout, Ct);
        outcome.Report!.Classification.Should().Be("true_positive", "the workers run investigations on the database they set up");
    }

    [Fact]
    [Trait("Category", "Long")]
    public async Task The_model_call_rate_limit_holds_for_all_workers_together()
    {
        const double limit = 4;
        var limited = await ModelCallStartsAsync(new Dictionary<string, string> { ["Vigil__Models__RateLimit__CallsPerSecond"] = "4" });
        var unlimited = await ModelCallStartsAsync(new Dictionary<string, string>());

        output.WriteLine($"limited: {limited.Calls} calls on {limited.Workers} workers, {limited.MeanPerSecond:0.00}/s overall, " +
            $"at most {limited.PeakInWindow} in {Window.TotalSeconds} s; unlimited: {unlimited.MeanPerSecond:0.00}/s, at most {unlimited.PeakInWindow} in {Window.TotalSeconds} s");

        // The server keeps the rate as an average over time and may dispatch a short burst of roughly the rate above it
        // Any window may hold the rate's share plus one such burst; twice the
        // rate leaves room for "roughly".
        var allowed = (limit * Window.TotalSeconds) + (2 * limit);

        // The checks see a violation when there is one.
        unlimited.MeanPerSecond.Should().BeGreaterThan(limit * 2, "without the limit the same workload calls the models faster");
        unlimited.PeakInWindow.Should().BeGreaterThan((int)allowed, "without the limit some window holds more than allowed");

        limited.Workers.Should().BeGreaterThan(1, "several workers made model calls");
        limited.Calls.Should().BeLessThanOrEqualTo((int)((limit * limited.Span.TotalSeconds) + (2 * limit)), "the queue-wide rate holds across the workers over the whole run");
        limited.PeakInWindow.Should().BeLessThanOrEqualTo((int)allowed, $"no {Window.TotalSeconds} s window exceeds the rate plus one burst");
    }

    private static readonly TimeSpan Window = TimeSpan.FromSeconds(10);

    private sealed record ModelCallRate(int Calls, int Workers, TimeSpan Span, int PeakInWindow)
    {
        public double MeanPerSecond => (Calls - 1) / Span.TotalSeconds;
    }

    /// <summary>Four true-positive investigations on three workers; the start times of their model calls.</summary>
    private async Task<ModelCallRate> ModelCallStartsAsync(IReadOnlyDictionary<string, string> settings)
    {
        var connectionString = await database.CreateDatabaseAsync(cancellationToken: Ct);
        var taskQueue = TemporalServerFixture.NewTaskQueue();
        using var spies = new SpyFiles(3);
        using var workers = new WorkerSet(await Task.WhenAll(Enumerable.Range(0, 3).Select(i =>
            WorkerProcess.StartPollingAsync(Client, taskQueue, spies[i], 20, connectionString, StartTimeout, settings))));

        using var timeout = new CancellationTokenSource(RunTimeout);
        var ids = Enumerable.Range(0, 4).Select(i => $"inv-rate-{i}-{Guid.NewGuid():N}").ToList();
        await Task.WhenAll(ids.Select(async id =>
            await new Analyst().AttendAsync(await StartAsync(id, SuspiciousLaptopScenario.Create(), taskQueue), timeout.Token)));

        var starts = new List<(DateTime At, string Worker)>();
        foreach (var id in ids)
        {
            starts.AddRange((await WorkflowTrees.HistoriesAsync(Client, [(id, null)])).SelectMany(ModelStarts));
        }

        var times = starts.Select(s => s.At).Order().ToList();
        var peak = times.Select((t, i) => times.Skip(i).TakeWhile(u => u - t < Window).Count()).Max();
        return new ModelCallRate(times.Count, starts.Select(s => s.Worker).Distinct().Count(), times[^1] - times[0], peak);
    }

    private sealed record ScenarioCounts(int ModelActivities, int ToolCalls, IReadOnlyDictionary<string, int> ModelsByWorkflow);

    /// <summary>Model and tool calls of each scenario on one in-process worker, nothing killed.</summary>
    private async Task<Dictionary<string, ScenarioCounts>> BaselineAsync(IReadOnlyList<Scenario> scenarios)
    {
        var runs = await Task.WhenAll(scenarios.Select(scenario => ScenarioRunner.RunAsync(server, scenario)));
        var baseline = new Dictionary<string, ScenarioCounts>(StringComparer.Ordinal);
        foreach (var (scenario, run) in scenarios.Zip(runs))
        {
            var histories = await WorkflowTrees.RunsAsync(Client, [(run.Outcome.InvestigationId, null)]);
            baseline[scenario.Name] = new ScenarioCounts(
                CompletedModelActivities(histories),
                run.Stores.AllEvents.Count(e => e.Event.Type == EventTypes.ToolCallEnd),
                ModelsByWorkflow(histories, run.Outcome.InvestigationId));
        }

        return baseline;
    }

    /// <summary>Completed model calls per workflow of an investigation, keyed by the workflow id without the investigation id.</summary>
    private static IReadOnlyDictionary<string, int> ModelsByWorkflow(IEnumerable<WorkflowTrees.WorkflowRun> runs, string investigationId) =>
        runs.GroupBy(r => r.WorkflowId.Replace(investigationId, "<id>", StringComparison.Ordinal), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Sum(r => CompletedModelActivities(r.Events)), StringComparer.Ordinal);

    /// <summary>What differs from the baseline, and every task that failed, timed out or ran again (for failure messages).</summary>
    private static string Deviations(IReadOnlyList<WorkflowTrees.WorkflowRun> runs, string investigationId, ScenarioCounts baseline)
    {
        var lines = new List<string>();
        var models = ModelsByWorkflow(runs, investigationId);
        foreach (var workflow in models.Keys.Union(baseline.ModelsByWorkflow.Keys).Order(StringComparer.Ordinal))
        {
            var (now, before) = (models.GetValueOrDefault(workflow), baseline.ModelsByWorkflow.GetValueOrDefault(workflow));
            if (now != before)
            {
                lines.Add($"{workflow}: {now} model calls, baseline {before}");
            }
        }

        foreach (var (workflowId, events) in runs)
        {
            var types = events.Where(e => e.ActivityTaskScheduledEventAttributes is not null)
                .ToDictionary(e => e.EventId, e => e.ActivityTaskScheduledEventAttributes.ActivityType.Name);
            foreach (var e in WorkflowTrees.FailedTasks(events).Concat(WorkflowTrees.RepeatedActivities(events)).OrderBy(e => e.EventId))
            {
                var scheduled = e.ActivityTaskStartedEventAttributes?.ScheduledEventId ?? e.ActivityTaskFailedEventAttributes?.ScheduledEventId
                    ?? e.ActivityTaskTimedOutEventAttributes?.ScheduledEventId;
                var activity = scheduled is { } id && types.TryGetValue(id, out var type) ? type : "workflow task";
                var detail = e.ActivityTaskStartedEventAttributes is { } started ? $"attempt {started.Attempt}"
                    : e.ActivityTaskFailedEventAttributes?.Failure?.Message ?? e.ActivityTaskTimedOutEventAttributes?.Failure?.Message
                    ?? e.WorkflowTaskTimedOutEventAttributes?.TimeoutType.ToString() ?? e.WorkflowTaskFailedEventAttributes?.Failure?.Message;
                lines.Add($"{workflowId.Replace(investigationId, "<id>", StringComparison.Ordinal)} #{e.EventId} {e.EventType} {activity}: {detail}");
            }
        }

        return string.Join(System.Environment.NewLine, lines);
    }

    private Task<WorkflowHandle<InvestigationWorkflow, InvestigationOutcome>> StartAsync(string id, Scenario scenario, string taskQueue) =>
        Client.StartWorkflowAsync(
            (InvestigationWorkflow wf) => wf.RunAsync(new InvestigationRequest(id, scenario.Name, scenario.Alert)),
            new WorkflowOptions(id, taskQueue));

    /// <summary>Completed model calls of one workflow history (event ids are numbered per history).</summary>
    private static int CompletedModelActivities(IReadOnlyList<HistoryEvent> history)
    {
        var models = ModelActivityIds(history);
        return history.Count(e => e.ActivityTaskCompletedEventAttributes is { } done && models.Contains(done.ScheduledEventId));
    }

    private static int CompletedModelActivities(IEnumerable<WorkflowTrees.WorkflowRun> runs) => runs.Sum(r => CompletedModelActivities(r.Events));

    /// <summary>When each model call of one workflow history started, and on which worker.</summary>
    private static IEnumerable<(DateTime At, string Worker)> ModelStarts(IReadOnlyList<HistoryEvent> history)
    {
        var models = ModelActivityIds(history);
        return history.Where(e => e.ActivityTaskStartedEventAttributes is { } started && models.Contains(started.ScheduledEventId))
            .Select(e => (e.EventTime.ToDateTime(), e.ActivityTaskStartedEventAttributes.Identity));
    }

    private static HashSet<long> ModelActivityIds(IReadOnlyList<HistoryEvent> history) =>
        [.. history.Where(e => e.ActivityTaskScheduledEventAttributes?.ActivityType.Name == VigilWorkerHarness.InvokeModel).Select(e => e.EventId)];

    /// <summary>(workflow id, activity id) of every activity a worker with this identity prefix completed.</summary>
    private static IEnumerable<(string, string)> CompletedBy(IEnumerable<WorkflowTrees.WorkflowRun> runs, string identityPrefix)
    {
        foreach (var (workflowId, history) in runs)
        {
            var scheduled = history.Where(e => e.ActivityTaskScheduledEventAttributes is not null)
                .ToDictionary(e => e.EventId, e => e.ActivityTaskScheduledEventAttributes.ActivityId);
            var startedBy = history.Where(e => e.ActivityTaskStartedEventAttributes is not null)
                .ToDictionary(e => e.ActivityTaskStartedEventAttributes.ScheduledEventId, e => e.ActivityTaskStartedEventAttributes.Identity);
            foreach (var done in history.Where(e => e.ActivityTaskCompletedEventAttributes is not null).Select(e => e.ActivityTaskCompletedEventAttributes))
            {
                if (startedBy[done.ScheduledEventId].StartsWith(identityPrefix, StringComparison.Ordinal))
                {
                    yield return (workflowId, scheduled[done.ScheduledEventId]);
                }
            }
        }
    }

    private static async Task<long> CountEventsAsync(string connectionString, string type, string? investigationId = null) =>
        (long)(await ScalarAsync(connectionString,
            "SELECT count(*) FROM investigation_events WHERE type = $1 AND ($2::text IS NULL OR investigation_id = $2)", type, investigationId))!;

    private static async Task<object?> ScalarAsync(string connectionString, string sql, params object?[] parameters)
    {
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await using var command = dataSource.CreateCommand(sql);
        foreach (var parameter in parameters)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = parameter ?? DBNull.Value });
        }

        return await command.ExecuteScalarAsync(Ct);
    }

    /// <summary>Worker processes killed together when the test ends, however it ends.</summary>
    private sealed class WorkerSet(IReadOnlyList<WorkerProcess> workers) : IDisposable, IEnumerable<WorkerProcess>
    {
        public WorkerProcess this[int index] => workers[index];

        public void Dispose()
        {
            foreach (var worker in workers)
            {
                worker.Dispose();
            }
        }

        public IEnumerator<WorkerProcess> GetEnumerator() => workers.GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>One spy file per worker process (each process appends to its own).</summary>
    private sealed class SpyFiles(int count) : IDisposable
    {
        private readonly string[] _files = [.. Enumerable.Range(0, count).Select(_ => Path.GetTempFileName())];

        public string this[int index] => _files[index];

        public IReadOnlyList<ModelCallRecord> Read(int index) =>
            [.. File.ReadAllLines(_files[index]).Where(line => line.Length > 0).Select(line => JsonSerializer.Deserialize<ModelCallRecord>(line)!)];

        public void Dispose()
        {
            foreach (var file in _files)
            {
                File.Delete(file);
            }
        }
    }
}
