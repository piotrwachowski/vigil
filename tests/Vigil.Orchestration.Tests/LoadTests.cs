using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text.Json;
using Temporalio.Api.History.V1;
using Temporalio.Client;
using Temporalio.Extensions.DiagnosticSource;
using Temporalio.Runtime;
using Vigil.Contracts;
using Vigil.Contracts.Agents;
using Vigil.Contracts.Events;
using Vigil.Infrastructure.Persistence;
using Vigil.Orchestration.Tests.Support;
using Vigil.Orchestration.Workflows;
using Vigil.Simulation.Models;
using Vigil.Simulation.Scenarios;
using Vigil.Worker.Models;

namespace Vigil.Orchestration.Tests;

/// <summary>
/// 100 investigations at once on one worker set, every built-in scenario in turn, scripted models
/// answering after the real model's measured median latency, a scripted analyst approving and accepting. Asserts
/// correctness only: every investigation closes accepted, no workflow or activity task failed or timed out in any history,
/// every activity ran once, event ids are unique, and there is one MODEL_CALL per model activity. Throughput and Temporal's
/// schedule-to-start latencies are reported, not asserted: the dev server persists to SQLite, which is no performance
/// baseline. Part of the full gate (Category=Long).
/// </summary>
public sealed class LoadTests(TemporalServerFixture server, ITestOutputHelper output)
{
    private const int Investigations = 100;

    /// <summary>The median latency of a real model call.</summary>
    private static readonly TimeSpan ModelLatency = TimeSpan.FromSeconds(3.2);

    /// <summary>Catches a hang; the expected run is a few minutes.</summary>
    private static readonly TimeSpan Budget = TimeSpan.FromMinutes(15);

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    [Fact]
    [Trait("Category", "Long")]
    public async Task A_hundred_investigations_at_once_all_close_with_nothing_failed_or_repeated()
    {
        using var meter = new Meter($"Vigil.LoadTest.{Guid.NewGuid():N}");
        using var metrics = new SdkMetrics(meter);
        var client = await ConnectWithMetricsAsync(meter);
        var taskQueue = TemporalServerFixture.NewTaskQueue();
        var stores = new InMemoryStores();
        var scenarios = AllScenarios.Create();
        var analyst = new Analyst { PollInterval = TimeSpan.FromSeconds(1) };
        var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(Budget);

        // Model calls recorded as the worker host records them (MODEL_CALL events), so a repeated call would show.
        var models = new RecordingChatClient(ScenarioScripts.CreateClient(ModelLatency), stores, TimeProvider.System, "scripted");
        using var workers = new VigilWorkers(client, ScenarioRunner.WorkerOptions(taskQueue, models, stores));
        var runs = new ConcurrentBag<(string Id, string Scenario, string? FirstRunId, InvestigationOutcome Outcome, TimeSpan Duration)>();
        var clock = Stopwatch.StartNew();
        await workers.ExecuteAsync(() => Task.WhenAll(Enumerable.Range(0, Investigations).Select(async i =>
        {
            var scenario = scenarios[i % scenarios.Count];
            var id = $"inv-load-{stamp}-{i:000}";
            var started = clock.Elapsed;
            var handle = await client.StartWorkflowAsync(
                (InvestigationWorkflow wf) => wf.RunAsync(new InvestigationRequest(id, scenario.Name, scenario.Alert)),
                new WorkflowOptions(id, taskQueue));
            var outcome = await analyst.AttendAsync(handle, timeout.Token);
            runs.Add((id, scenario.Name, handle.FirstExecutionRunId, outcome, clock.Elapsed - started));
        })), timeout.Token);
        var wall = clock.Elapsed;

        // Every investigation closed, accepted by the analyst.
        runs.Should().HaveCount(Investigations).And.OnlyContain(r => r.Outcome.State!.Disposition == "Accepted");

        // Nothing failed, timed out or ran twice, in any run of any investigation or specialist.
        var histories = await WorkflowTrees.HistoriesAsync(client, runs.Select(r => (r.Id, r.FirstRunId)));
        var all = histories.SelectMany(h => h).ToList();
        WorkflowTrees.FailedTasks(all).Should().BeEmpty("no workflow or activity task failed or timed out");
        WorkflowTrees.RepeatedActivities(all).Should().BeEmpty("every activity ran once");
        var scheduled = all.Count(e => e.ActivityTaskScheduledEventAttributes is not null);
        all.Count(e => e.ActivityTaskCompletedEventAttributes is not null).Should().Be(scheduled, "every activity completed");

        var events = stores.AllEvents;
        events.Select(e => e.Event.EventId).Should().OnlyHaveUniqueItems();
        foreach (var run in runs)
        {
            events.Count(e => e.Event.InvestigationId == run.Id && e.Event.Type == EventTypes.InvestigationCompleted).Should().Be(1, run.Id);
        }

        var modelActivities = all.Count(e => e.ActivityTaskScheduledEventAttributes?.ActivityType.Name == VigilWorkerHarness.InvokeModel);
        events.Count(e => e.Event.Type == EventTypes.ModelCall).Should().Be(modelActivities, "one MODEL_CALL per model activity");

        // Reported, not asserted.
        var durations = runs.Select(r => r.Duration.TotalSeconds).Order().ToList();
        var report = new
        {
            investigations = Investigations,
            modelLatencySeconds = ModelLatency.TotalSeconds,
            wallSeconds = Math.Round(wall.TotalSeconds, 1),
            investigationsPerMinute = Math.Round(Investigations / wall.TotalMinutes, 1),
            investigationSeconds = new { p50 = Math.Round(Percentile(durations, 0.5), 1), p95 = Math.Round(Percentile(durations, 0.95), 1), max = Math.Round(durations[^1], 1) },
            scheduleToStartMs = new
            {
                workflowTasks = metrics.Latency("temporal_workflow_task_schedule_to_start_latency", taskQueue),
                workflowQueueActivities = metrics.Latency("temporal_activity_schedule_to_start_latency", taskQueue),
                modelActivities = metrics.Latency("temporal_activity_schedule_to_start_latency", TaskQueues.ModelsFor(taskQueue)),
            },
            // From the histories (server time): a new workflow's first task goes to the normal queue, later tasks to the
            // worker's sticky queue.
            workflowTaskWaitMs = WorkflowTaskWaits(histories),
            stickyCache = new { hits = metrics.Count("temporal_sticky_cache_hit"), misses = metrics.Count("temporal_sticky_cache_miss") },
            workflowRuns = histories.Count,
            modelCalls = modelActivities,
            toolCalls = events.Count(e => e.Event.Type == EventTypes.ToolCallEnd),
            events = events.Count,
            byScenario = runs.GroupBy(r => r.Scenario).OrderBy(g => g.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count()),
        };
        var json = JsonSerializer.Serialize(report, Indented);
        output.WriteLine(json);
        await File.WriteAllTextAsync(Path.Combine(AppContext.BaseDirectory, "load-test-report.json"), json, TestContext.Current.CancellationToken);
    }

    /// <summary>A client whose runtime records the SDK's metrics on <paramref name="meter"/>; workers built on it report theirs.</summary>
    private async Task<TemporalClient> ConnectWithMetricsAsync(Meter meter)
    {
        var runtime = new TemporalRuntime(new() { Telemetry = new() { Metrics = new() { CustomMetricMeter = new CustomMetricMeter(meter) } } });
        var shared = server.Environment.Client;
        return await TemporalClient.ConnectAsync(new(shared.Connection.Options.TargetHost!) { Namespace = shared.Options.Namespace, Runtime = runtime });
    }

    /// <summary>Workflow-task waits (scheduled to started, server time) from the histories: first tasks of new workflows and later tasks.</summary>
    private static object WorkflowTaskWaits(IReadOnlyList<IReadOnlyList<HistoryEvent>> histories)
    {
        var tasks = new List<(double WaitMs, bool First)>();
        foreach (var history in histories)
        {
            var first = true;
            for (var i = 0; i < history.Count; i++)
            {
                if (history[i].WorkflowTaskScheduledEventAttributes is null)
                {
                    continue;
                }

                var started = history.Skip(i + 1).FirstOrDefault(e => e.WorkflowTaskStartedEventAttributes is not null);
                if (started is not null)
                {
                    tasks.Add(((started.EventTime.ToDateTime() - history[i].EventTime.ToDateTime()).TotalMilliseconds, first));
                }

                first = false;
            }
        }

        return new
        {
            firstTasks = Summary(tasks.Where(t => t.First).Select(t => t.WaitMs)),
            laterTasks = Summary(tasks.Where(t => !t.First).Select(t => t.WaitMs)),
        };
    }

    private static object Summary(IEnumerable<double> values)
    {
        var sorted = values.Order().ToList();
        return sorted.Count == 0
            ? new { count = 0, p50 = 0d, p95 = 0d, max = 0d }
            : new { count = sorted.Count, p50 = Math.Round(Percentile(sorted, 0.5)), p95 = Math.Round(Percentile(sorted, 0.95)), max = Math.Round(sorted[^1]) };
    }

    private static double Percentile(IReadOnlyList<double> sorted, double p) =>
        sorted[Math.Clamp((int)Math.Ceiling(p * sorted.Count) - 1, 0, sorted.Count - 1)];

    /// <summary>
    /// Listens to the Temporal SDK's metrics on a meter (Temporalio.Extensions.DiagnosticSource: histograms are long
    /// milliseconds by default, names carry the <c>temporal_</c> prefix).
    /// </summary>
    private sealed class SdkMetrics : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly ConcurrentDictionary<(string Name, string? Queue), ConcurrentQueue<long>> _values = new();

        public SdkMetrics(Meter meter)
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (ReferenceEquals(instrument.Meter, meter))
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            {
                string? queue = null;
                foreach (var tag in tags)
                {
                    if (tag.Key == "task_queue")
                    {
                        queue = tag.Value?.ToString();
                    }
                }

                _values.GetOrAdd((instrument.Name, queue), _ => new()).Enqueue(value);
            });
            _listener.Start();
        }

        /// <summary>Count, p50, p95 and max of a duration histogram on one task queue.</summary>
        public object Latency(string name, string queue)
        {
            var values = _values.TryGetValue((name, queue), out var recorded) ? recorded.Select(v => (double)v).Order().ToList() : [];
            return values.Count == 0
                ? new { count = 0, p50 = 0d, p95 = 0d, max = 0d }
                : new { count = values.Count, p50 = Percentile(values, 0.5), p95 = Percentile(values, 0.95), max = values[^1] };
        }

        /// <summary>The sum of a counter over all task queues.</summary>
        public long Count(string name) => _values.Where(pair => pair.Key.Name == name).Sum(pair => pair.Value.Sum());

        public void Dispose() => _listener.Dispose();
    }
}
