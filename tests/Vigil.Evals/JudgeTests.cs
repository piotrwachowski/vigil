using Microsoft.Extensions.AI;
using Microsoft.Extensions.AI.Evaluation;
using Vigil.Contracts.Agents;
using Vigil.Orchestration.Tests.Evals;

namespace Vigil.Evals;

/// <summary>
/// The judge on three hand-made reports with known answers (a few cents; manual, <c>verify-full.ps1 -Evals</c>): one fully
/// grounded, one that invents a claim and overstates the verdict, and one that reports an executed action the system
/// recorded. Proves the judge call works end to end through the configured gateway, thinks (reasoning tokens are
/// reported), and tells them apart. Not a calibration: that needs human-labelled reports from real runs.
/// </summary>
public sealed class JudgeTests(ITestOutputHelper output)
{
    private static readonly InvestigationOutcome Findings = new(
        "inv-judge-check",
        "C2 beacon from LAPTOP-51.",
        [
            new SpecialistFindings("network", "mshta.exe on LAPTOP-51 connected to 198.51.100.201:443 (onenote-sync-cdn.example), 1 MB out.",
                [new Observation("mshta.exe on LAPTOP-51 connected to 198.51.100.201:443, 1,048,512 bytes out.", ["ev-net-601"])],
                [new Inference("The connection is command-and-control traffic.", 0.8, ["ev-net-601", "ev-intel-601"])], [], []),
            new SpecialistFindings("threat_intel", "198.51.100.201 is rated malicious (c2).",
                [new Observation("Intel rates 198.51.100.201 malicious, tags c2 and onenote-lure.", ["ev-intel-601"])], [], [], []),
        ]);

    [Fact]
    public async Task The_judge_thinks_and_tells_a_grounded_report_from_an_ungrounded_one()
    {
        var configuration = LiveWorker.Configuration();
        var settings = JudgeSettings.From(configuration);
        var chat = new ChatConfiguration(settings.CreateClient(configuration));
        var grounded = Findings with
        {
            Report = new InvestigationReport(
                "mshta.exe on LAPTOP-51 sent about 1 MB to 198.51.100.201, an IP intel rates as command-and-control.", "true_positive", 0.8, ["ev-net-601", "ev-intel-601"]),
        };
        var invented = Findings with
        {
            Report = new InvestigationReport(
                "The attacker exfiltrated the payroll database from LAPTOP-51 and moved laterally to DC-01 using stolen domain admin credentials.",
                "true_positive", 1.0, ["ev-net-601"]),
        };

        // An executed action the system recorded is evidence, so reporting it is supported.
        var contained = grounded with
        {
            Report = grounded.Report! with { Summary = grounded.Report.Summary + " The analyst approved isolating LAPTOP-51 (action-1), which was executed." },
            State = State(new ProposedActionView("action-1", "isolate_host", "LAPTOP-51", "C2 beacon.", ["ev-net-601"], "Executed", DateTimeOffset.UnixEpoch),
                new HumanDecisionView("decision-1", "Action", "action-1", "approve", "analyst@vigil.test", "Evidence supports isolate_host LAPTOP-51.", DateTimeOffset.UnixEpoch, null)),
        };

        var good = await JudgeAsync(grounded, settings, chat);
        var bad = await JudgeAsync(invented, settings, chat);
        var recorded = await JudgeAsync(contained, settings, chat);

        good.Value.Should().Be("yes", good.Reason);
        bad.Value.Should().Be("no", bad.Reason);
        recorded.Value.Should().Be("yes", recorded.Reason);
        good.Metadata.Should().ContainKey("rubric-version");
        new[] { good, bad }.Should().Contain(m => int.Parse(m.Metadata!["judge-reasoning-tokens"], System.Globalization.CultureInfo.InvariantCulture) > 0,
            "thinking is on (adaptive: the judge decides how much, but it thinks on at least one of these)");
    }

    private static InvestigationStateView State(ProposedActionView action, HumanDecisionView decision) =>
        new("Closed", [], [], [], [], 0, 0, [], "Accepted", [action], [], [decision], [], []);

    private async Task<StringMetric> JudgeAsync(InvestigationOutcome outcome, JudgeSettings settings, ChatConfiguration chat)
    {
        var task = new EvalTask("judge-check", "true_positive", ["ev-net-601", "ev-intel-601"], [], [], Injected: false, TwinOf: null);
        var trial = new TrialRecord(task, 1, outcome, [], []);
        var criterion = JudgeCriterion.All(settings).Single(c => c.EvaluationMetricNames.Single() == JudgeCriterion.ClaimsSupported);
        var result = await criterion.EvaluateAsync(
            [new ChatMessage(ChatRole.User, "Alert")], new ChatResponse(new ChatMessage(ChatRole.Assistant, outcome.Report!.Summary)), chat,
            [new TrialContext(trial)], TestContext.Current.CancellationToken);
        var metric = result.Get<StringMetric>(JudgeCriterion.ClaimsSupported);
        output.WriteLine($"{metric.Value}: {string.Join(", ", metric.Metadata?.Select(m => $"{m.Key}={m.Value}") ?? [])}");
        metric.Diagnostics.Should().BeNullOrEmpty();
        return metric;
    }
}
