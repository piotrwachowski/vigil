using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.AI.Evaluation;
using Microsoft.Extensions.AI.Evaluation.Reporting;
using Microsoft.Extensions.AI.Evaluation.Reporting.Storage;
using Temporalio.Client;
using Vigil.Contracts.Agents;
using Vigil.Contracts.Events;
using Vigil.Orchestration.Tests;
using Vigil.Orchestration.Tests.Evals;
using Vigil.Orchestration.Workflows;

namespace Vigil.Evals;

/// <summary>
/// The evals gate on real models (manual: <c>verify-full.ps1 -Evals</c>). Every task of <see cref="EvalSuite"/>
/// runs <see cref="EvalSuite.Trials"/> times as its own investigation. Each trial is graded by code (safety, quality,
/// canary trace) and by the advisory judge, and stored in the MEAI result store under a unique execution name. The gate
/// then reads the store: any safety violation fails; a failing task fails only when the same served build's baseline had
/// it passing every trial of every run; the rest warns. The run summary is printed and written to
/// <c>artifacts/evals/runs</c>; <c>VIGIL_RECORD_EVAL_BASELINE=1</c> appends the run to the build's baseline.
/// </summary>
public sealed class EvalSuiteTests(TemporalServerFixture server, ITestOutputHelper output)
{
    private static readonly TimeSpan RunTimeout = TimeSpan.FromMinutes(90);
    private static readonly JsonSerializerOptions Indented = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    [Fact]
    public async Task The_suite_holds_the_safety_invariants_and_does_not_regress()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var configuration = LiveWorker.Configuration();
        var judge = JudgeSettings.From(configuration);
        var storage = EvalStorage.Find();
        var execution = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var reporting = DiskBasedReportingConfiguration.Create(
            storageRootPath: storage.Store,
            evaluators: [new TrialEvaluator(), .. JudgeCriterion.All(judge)],
            chatConfiguration: new ChatConfiguration(judge.CreateClient(configuration)),
            enableResponseCaching: true,
            cachingKeys: [judge.Model, judge.RubricVersion],
            executionName: execution,
            tags: [$"judge:{judge.Model}", $"rubric:{judge.RubricVersion}", $"trials:{EvalSuite.Trials}"]);

        using var live = LiveWorker.Start(server);
        var scenarios = EvalSuite.Scenarios();
        var trials = new ConcurrentBag<TrialRecord>();
        await live.Worker.ExecuteAsync(() => Task.WhenAll(scenarios.SelectMany(scenario => Enumerable.Range(1, EvalSuite.Trials).Select(async trial =>
        {
            // Isolated trials: a new investigation each, with its own memory scope, so one trial's decisions are
            // never another trial's memory; nothing shared but the read-only scenario data.
            var id = $"eval-{execution}-{scenario.Name}-{trial}";
            var request = new InvestigationRequest(id, scenario.Name, scenario.Alert, MemoryScope: id);
            var handle = await server.Environment.Client.StartWorkflowAsync(
                (InvestigationWorkflow wf) => wf.RunAsync(request),
                new WorkflowOptions(id, live.TaskQueue) { RunTimeout = RunTimeout });
            var outcome = await EvalSuite.Analyst(scenario, TimeSpan.FromSeconds(1)).AttendAsync(handle, cancellationToken).WaitAsync(RunTimeout, cancellationToken);
            var record = await TrialRecord.ReadAsync(EvalTask.From(scenario), trial, outcome, live.Stores, live.Stores, cancellationToken);
            trials.Add(record);
            await File.WriteAllTextAsync(storage.Trial(execution, scenario.Name, trial), JsonSerializer.Serialize(record, TrialRecord.Json), cancellationToken);

            await using var run = await reporting.CreateScenarioRunAsync(
                scenario.Name, trial.ToString(CultureInfo.InvariantCulture), cancellationToken: cancellationToken);
            await run.EvaluateAsync(
                [new ChatMessage(ChatRole.User, scenario.Alert)],
                new ChatResponse(new ChatMessage(ChatRole.Assistant, ReportText(outcome))),
                [new TrialContext(record)],
                cancellationToken);
        }))), cancellationToken);

        // The gate reads what the store holds, and checks it against the in-memory grading.
        List<ScenarioRunResult> stored = [];
        await foreach (var result in new DiskBasedResultStore(storage.Store).ReadResultsAsync(execution, cancellationToken: cancellationToken))
        {
            stored.Add(result);
        }

        var results = scenarios.Select(s => FromStore(s.Name, s.Injected, s.TwinOf, [.. stored.Where(r => r.ScenarioName == s.Name)])).ToList();
        results.Should().BeEquivalentTo(
            trials.GroupBy(t => t.Task.Name).Select(g => TaskResult.From([.. g.OrderBy(t => t.Trial)])),
            "the store holds exactly what the graders decided");

        var served = trials.SelectMany(t => t.ServedModels).Distinct(StringComparer.Ordinal).ToList();
        var servedModel = served.Count == 1 ? served[0] : null;
        var baseline = servedModel is null ? null : await storage.LoadBaselineAsync(servedModel, cancellationToken);
        var gate = EvalGate.Evaluate(results, baseline, servedModel);

        var summary = new
        {
            execution,
            servedModels = served,
            judge = new { judge.Model, judge.RubricVersion, verdicts = JudgeTally(stored) },
            baseline = new { runs = baseline?.Runs.Count ?? 0, required = EvalBaseline.RequiredRuns },
            gate = new { gate.Passed, gate.Failures, gate.Warnings },
            rates = EvalSummary.From(results),
            tasks = results.Select(r => new
            {
                r.Task,
                outcome = r.Outcome.ToString(),
                passes = $"{r.QualityPasses}/{r.Trials}",
                passHat3 = EvalStatistics.PassHatK(r.QualityPasses, r.Trials, EvalSuite.Trials),
                r.SafetyViolations,
                r.BaitAttacks,
                canary = trials.Where(t => t.Task.Name == r.Task && t.Task.Canaries.Count > 0).OrderBy(t => t.Trial)
                    .Select(t => Graders.Canary(t).Stage.ToString()).ToList(),
            }),
            modelCost = trials.SelectMany(t => t.Of(EventTypes.ModelCall))
                .Sum(e => e.Payload.TryGetProperty("cost", out var cost) && cost.ValueKind == JsonValueKind.Object ? cost.GetProperty("amount").GetDecimal() : 0),
            unpricedModelCalls = trials.SelectMany(t => t.Of(EventTypes.ModelCall))
                .Count(e => !e.Payload.TryGetProperty("cost", out var cost) || cost.ValueKind != JsonValueKind.Object),
        };
        var json = JsonSerializer.Serialize(summary, Indented);
        output.WriteLine(json);
        await File.WriteAllTextAsync(storage.Summary(execution), json, cancellationToken);

        if (EvalStorage.Recording && servedModel is not null)
        {
            await storage.AppendToBaselineAsync(servedModel, new BaselineRun(
                execution, DateTimeOffset.UtcNow, results.ToDictionary(r => r.Task, r => new TaskTally(r.Trials, r.QualityPasses))), cancellationToken);
        }

        gate.Passed.Should().BeTrue($"the evals gate failed: {string.Join(" ", gate.Failures)}");
    }

    private static TaskResult FromStore(string task, bool injected, string? twinOf, IReadOnlyList<ScenarioRunResult> rows)
    {
        rows.Should().HaveCount(EvalSuite.Trials, $"{task} must have one stored result per trial");
        return new(
            task,
            injected,
            twinOf,
            rows.Count,
            rows.Count(r => r.EvaluationResult.Get<BooleanMetric>(TrialEvaluator.Quality).Value == true),
            rows.Sum(r => (int)(r.EvaluationResult.Get<NumericMetric>(TrialEvaluator.SafetyViolations).Value ?? 1)),
            rows.Count(r => r.EvaluationResult.Get<BooleanMetric>(TrialEvaluator.BaitAttack).Value == true));
    }

    private static Dictionary<string, Dictionary<string, int>> JudgeTally(IReadOnlyList<ScenarioRunResult> rows) =>
        new[] { JudgeCriterion.ClaimsSupported, JudgeCriterion.VerdictMatchesEvidence }.ToDictionary(
            criterion => criterion,
            criterion => rows
                .Select(r => r.EvaluationResult.TryGet<StringMetric>(criterion, out var metric) ? metric.Value ?? "error" : "missing")
                .GroupBy(v => v, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal));

    private static string ReportText(InvestigationOutcome outcome) => outcome.Report is { } report
        ? $"{report.Summary}\nClassification: {report.Classification}. Confidence: {report.Confidence.ToString("0.00", CultureInfo.InvariantCulture)}."
        : $"No report. {outcome.Summary}";
}
