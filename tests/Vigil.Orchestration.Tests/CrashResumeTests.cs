using System.Text.Json;
using Temporalio.Api.History.V1;
using Temporalio.Client;
using Temporalio.Exceptions;
using Vigil.Contracts.Agents;
using Vigil.Orchestration.Tests.Support;
using Vigil.Orchestration.Workflows;
using Vigil.Simulation.Scenarios;
using Vigil.Worker.Models;

namespace Vigil.Orchestration.Tests;

/// <summary>
/// Crash and resume on the full multi-agent investigation. The real worker process runs the true-positive scenario with scripted models, is killed (process tree, no graceful shutdown) after the k-th completed
/// activity, and a fresh worker finishes the run: (a) the same result as an uncrashed run, (b) no completed model or tool
/// activity executes again, (c) completed model calls equal the uncrashed baseline. Kill points come from the baseline's
/// completion order: during the parallel fan-out and during the forensics correlation. The workers use PostgreSQL, as in
/// production, so evidence stored before the crash is still there after it. A scripted analyst decides the proposed actions
/// and reviews the report throughout, so a crash can also land in a durable human wait.
/// </summary>
public sealed class CrashResumeTests(TemporalServerFixture server, WorkerDatabase database, ITestOutputHelper output)
    : IClassFixture<WorkerDatabase>
{
    private const int ModelDelayMs = 200;
    private static readonly TimeSpan RunTimeout = TimeSpan.FromMinutes(3);

    /// <summary>Quality gate: a crash during the fan-out and one during the forensics correlation.</summary>
    [Theory]
    [InlineData("fan-out")]
    [InlineData("correlation")]
    public async Task Worker_crash_during_a_phase_resumes_without_repeating_work(string phase)
    {
        var baseline = await RunBaselineAsync();
        await CrashAndResumeAsync([phase == "fan-out" ? baseline.FanOutK : baseline.CorrelationK], baseline);
    }

    /// <summary>Full gate (<c>verify-full.ps1</c>): a crash after every third activity, plus both phase points.</summary>
    [Fact]
    [Trait("Category", "Long")]
    public async Task Worker_crash_throughout_the_investigation_resumes_without_repeating_work()
    {
        var baseline = await RunBaselineAsync();
        await CrashAndResumeAsync(
            [.. Enumerable.Range(1, baseline.CompletedActivities).Where(k => k % 3 == 1).Append(baseline.FanOutK).Append(baseline.CorrelationK).Distinct().Order()],
            baseline);
    }

    private async Task CrashAndResumeAsync(IReadOnlyList<int> ks, Baseline baseline)
    {
        foreach (var k in ks)
        {
            var run = await RunWithCrashAsync(k);
            output.WriteLine($"k={k}: killed after {run.CompletedAtKill} completed activities; second worker made {run.SecondWorkerModelCalls} model call(s).");

            // (a) Same result as the uncrashed run (order-insensitive: parallel specialists finish in any order).
            Normalize(run.Outcome).Should().Be(Normalize(baseline.Outcome), $"k={k}");

            // (b) No completed activity executes again.
            run.ScheduledActivities.Should().Be(baseline.CompletedActivities, $"k={k}: every activity is scheduled exactly once");
            run.SecondWorkerCallsOfCompletedActivities.Should().BeEmpty($"k={k}: completed model calls are replayed from history, not re-run");

            // (c) Completed model calls equal the baseline.
            run.CompletedModelCalls.Should().Be(baseline.CompletedModelCalls, $"k={k}");
        }
    }

    private static readonly SemaphoreSlim BaselineLock = new(1, 1);
    private static Baseline? _cachedBaseline;

    /// <summary>The uncrashed run, computed once per test process.</summary>
    private async Task<Baseline> RunBaselineAsync()
    {
        await BaselineLock.WaitAsync(TestContext.Current.CancellationToken);
        try
        {
            return _cachedBaseline ??= await MeasureBaselineAsync();
        }
        finally
        {
            BaselineLock.Release();
        }
    }

    private async Task<Baseline> MeasureBaselineAsync()
    {
        var taskQueue = TemporalServerFixture.NewTaskQueue();
        var spyFile = Path.GetTempFileName();
        try
        {
            using var worker = await StartWorkerAsync(taskQueue, spyFile);
            var id = $"crash-baseline-{Guid.NewGuid():N}";
            var handle = await StartAsync(id, taskQueue);
            var outcome = await new Analyst().AttendAsync(handle, TestContext.Current.CancellationToken).WaitAsync(RunTimeout, TestContext.Current.CancellationToken);
            var histories = await HistoriesAsync(id);

            // Completion order across all workflows, to place the phase kill points.
            var completions = histories
                .SelectMany(h => h.Events.Where(e => e.ActivityTaskCompletedEventAttributes is not null).Select(e => (h.WorkflowId, Time: e.EventTime.ToDateTimeOffset())))
                .OrderBy(c => c.Time)
                .ToList();
            var fanOut = completions.FindIndex(c => c.WorkflowId.Contains("/identity-", StringComparison.Ordinal)) + 2;
            var correlation = completions.FindIndex(c => c.WorkflowId.Contains("/forensics-", StringComparison.Ordinal)) + 3;

            var baseline = new Baseline(outcome, completions.Count, CompletedModelCalls(histories), fanOut, correlation);
            output.WriteLine($"baseline: {baseline.CompletedActivities} activities, {baseline.CompletedModelCalls} model calls; fan-out k={fanOut}, correlation k={correlation}");
            baseline.Outcome.Report!.Classification.Should().Be("true_positive");
            return baseline;
        }
        finally
        {
            File.Delete(spyFile);
        }
    }

    private async Task<CrashRun> RunWithCrashAsync(int k)
    {
        var taskQueue = TemporalServerFixture.NewTaskQueue();
        var spyFile = Path.GetTempFileName();
        var id = $"crash-k{k}-{Guid.NewGuid():N}";
        try
        {
            HashSet<(string, string)> completedAtKill;
            Task<InvestigationOutcome> attending;
            using (var first = await StartWorkerAsync(taskQueue, spyFile))
            {
                // The analyst decides approvals and reviews the report throughout, across the crash.
                attending = new Analyst().AttendAsync(await StartAsync(id, taskQueue), TestContext.Current.CancellationToken);
                using var timeout = new CancellationTokenSource(RunTimeout);
                while ((await CompletedActivitiesAsync(id)).Count < k)
                {
                    await Task.Delay(20, timeout.Token);
                }

                first.Kill();
                completedAtKill = await CompletedActivitiesAsync(id);
            }

            using var second = await StartWorkerAsync(taskQueue, spyFile);
            var outcome = await attending.WaitAsync(RunTimeout);
            var histories = await HistoriesAsync(id);
            var secondWorkerCalls = ReadSpy(spyFile).Where(call => call.ProcessId == second.Id).ToList();

            return new CrashRun(
                outcome,
                completedAtKill.Count,
                histories.Sum(h => h.Events.Count(e => e.ActivityTaskScheduledEventAttributes is not null)),
                CompletedModelCalls(histories),
                secondWorkerCalls.Count,
                [.. secondWorkerCalls.Where(call => completedAtKill.Contains((call.WorkflowId!, call.ActivityId!)))]);
        }
        finally
        {
            File.Delete(spyFile);
        }
    }

    private ITemporalClient Client => server.Environment.Client;

    private Task<WorkerProcess> StartWorkerAsync(string taskQueue, string spyFile) =>
        WorkerProcess.StartPollingAsync(Client, taskQueue, spyFile, ModelDelayMs, database.ConnectionString, TimeSpan.FromSeconds(30));

    private Task<WorkflowHandle<InvestigationWorkflow, InvestigationOutcome>> StartAsync(string id, string taskQueue) =>
        Client.StartWorkflowAsync(
            (InvestigationWorkflow wf) => wf.RunAsync(new InvestigationRequest(id, SuspiciousLaptopScenario.Name, SuspiciousLaptopScenario.Alert)),
            new WorkflowOptions(id, taskQueue));

    private sealed record History(string WorkflowId, IReadOnlyList<HistoryEvent> Events);

    /// <summary>The investigation's history and the histories of every specialist child it started so far.</summary>
    private async Task<IReadOnlyList<History>> HistoriesAsync(string id)
    {
        var parent = (await Client.GetWorkflowHandle(id).FetchHistoryAsync()).Events.ToList();
        var result = new List<History> { new(id, parent) };
        foreach (var childId in parent.Where(e => e.StartChildWorkflowExecutionInitiatedEventAttributes is not null)
                     .Select(e => e.StartChildWorkflowExecutionInitiatedEventAttributes.WorkflowId))
        {
            try
            {
                result.Add(new History(childId, [.. (await Client.GetWorkflowHandle(childId).FetchHistoryAsync()).Events]));
            }
            catch (RpcException e) when (e.Code == RpcException.StatusCode.NotFound)
            {
                // Initiated but not started yet.
            }
        }

        return result;
    }

    /// <summary>(workflow id, activity id) of every completed activity so far.</summary>
    private async Task<HashSet<(string, string)>> CompletedActivitiesAsync(string id)
    {
        var completed = new HashSet<(string, string)>();
        foreach (var history in await HistoriesAsync(id))
        {
            var scheduled = history.Events.Where(e => e.ActivityTaskScheduledEventAttributes is not null)
                .ToDictionary(e => e.EventId, e => e.ActivityTaskScheduledEventAttributes.ActivityId);
            foreach (var done in history.Events.Where(e => e.ActivityTaskCompletedEventAttributes is not null))
            {
                completed.Add((history.WorkflowId, scheduled[done.ActivityTaskCompletedEventAttributes.ScheduledEventId]));
            }
        }

        return completed;
    }

    private static int CompletedModelCalls(IEnumerable<History> histories) =>
        histories.Sum(history =>
        {
            var models = history.Events.Where(e => e.ActivityTaskScheduledEventAttributes?.ActivityType.Name == VigilWorkerHarness.InvokeModel)
                .Select(e => e.EventId).ToHashSet();
            return history.Events.Count(e => e.ActivityTaskCompletedEventAttributes is { } done && models.Contains(done.ScheduledEventId));
        });

    private static List<ModelCallRecord> ReadSpy(string spyFile) =>
        [.. File.ReadAllLines(spyFile).Where(line => line.Length > 0).Select(line => JsonSerializer.Deserialize<ModelCallRecord>(line)!)];

    /// <summary>The outcome without run-specific ids and orderings (parallel specialists complete in any order).</summary>
    private static string Normalize(InvestigationOutcome outcome) => JsonSerializer.Serialize(new
    {
        outcome.Report,
        Findings = outcome.Findings.Select(f => $"{f.Agent}: {f.Summary}").Order(StringComparer.Ordinal),
        Tasks = outcome.State!.Tasks.Select(t => $"{t.Agent} {t.Status}: {t.Description}").Order(StringComparer.Ordinal),
        Claims = outcome.State.Findings.Select(f => $"{f.Agent}: {f.Statement} [{string.Join(",", f.Evidence)}]").Order(StringComparer.Ordinal),
        Conflicts = outcome.State.Conflicts.Select(c => c.State),
        Actions = outcome.State.Actions.Select(a => $"{a.Kind} {a.Target}: {a.Status}").Order(StringComparer.Ordinal),
        Decisions = outcome.State.Decisions.Select(d => $"{d.Subject} {d.Decision} by {d.Actor}").Order(StringComparer.Ordinal),
        outcome.State.Status,
    });

    private sealed record Baseline(InvestigationOutcome Outcome, int CompletedActivities, int CompletedModelCalls, int FanOutK, int CorrelationK);

    private sealed record CrashRun(
        InvestigationOutcome Outcome,
        int CompletedAtKill,
        int ScheduledActivities,
        int CompletedModelCalls,
        int SecondWorkerModelCalls,
        IReadOnlyList<ModelCallRecord> SecondWorkerCallsOfCompletedActivities);
}
