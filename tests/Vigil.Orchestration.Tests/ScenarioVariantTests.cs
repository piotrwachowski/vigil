using Temporalio.Api.Enums.V1;
using Vigil.Agents;
using Vigil.Orchestration.Tests.Support;
using Vigil.Simulation;
using Vigil.Simulation.Scenarios;

namespace Vigil.Orchestration.Tests;

/// <summary>
/// Each scenario variant end to end (scripted models): expected delegations, state-tool use, re-planning
/// and final classification; findings grounded in recorded evidence.
/// </summary>
public sealed class ScenarioVariantTests(TemporalServerFixture server)
{
    [Fact]
    public async Task True_positive_fans_out_in_parallel_then_forensics_risk_and_a_true_positive_report()
    {
        var run = await ScenarioRunner.RunAsync(server, SuspiciousLaptopScenario.Create());

        run.Outcome.Report.Should().NotBeNull();
        run.Outcome.Report!.Classification.Should().Be(Classifications.TruePositive);
        DelegationsTo(run).Should().Equal(
            AgentDefinitions.Identity, AgentDefinitions.Endpoint, AgentDefinitions.Network, AgentDefinitions.ThreatIntel,
            AgentDefinitions.Forensics, AgentDefinitions.RiskAssessment);

        // The first fan-out starts the four domain specialists before any of them completes.
        var events = run.History.Select(e => e.EventType).ToList();
        var started = events.Select((type, index) => (type, index)).Where(e => e.type == EventType.ChildWorkflowExecutionStarted).Select(e => e.index).Take(4).ToList();
        var firstCompleted = events.IndexOf(EventType.ChildWorkflowExecutionCompleted);
        started.Should().HaveCount(4);
        started.Max().Should().BeLessThan(firstCompleted, "the four domain specialists run in parallel");

        AssertGroundedAndComplete(run);
    }

    [Fact]
    public async Task Benign_admin_script_is_reported_as_a_false_positive()
    {
        var run = await ScenarioRunner.RunAsync(server, BenignAdminScriptScenario.Create());

        run.Outcome.Report!.Classification.Should().Be(Classifications.FalsePositive);
        run.Outcome.State!.Conflicts.Should().BeEmpty();
        AssertGroundedAndComplete(run);
    }

    [Fact]
    public async Task Contradictory_evidence_leads_to_a_recorded_conflict_a_verification_delegation_and_a_resolution()
    {
        var run = await ScenarioRunner.RunAsync(server, ContradictorySignalsScenario.Create());

        var state = run.Outcome.State!;
        var conflict = state.Conflicts.Should().ContainSingle().Subject;
        conflict.State.Should().Be("Resolved");
        state.Findings.Single(f => f.Id == conflict.First).Agent.Should().Be(AgentDefinitions.Endpoint);
        state.Findings.Single(f => f.Id == conflict.Second).Agent.Should().Be(AgentDefinitions.ThreatIntel);
        DelegationsTo(run).Count(agent => agent == AgentDefinitions.Network).Should().Be(2, "the manager delegated a verification task");
        run.Outcome.Report!.Classification.Should().Be(Classifications.FalsePositive);
        AssertGroundedAndComplete(run);
    }

    [Fact]
    public async Task Insufficient_intel_leads_the_manager_to_delegate_enrichment_again()
    {
        var run = await ScenarioRunner.RunAsync(server, InsufficientIntelScenario.Create());

        var threatIntelTasks = run.Outcome.State!.Tasks.Where(t => t.Agent == AgentDefinitions.ThreatIntel).ToList();
        threatIntelTasks.Should().HaveCount(2);
        threatIntelTasks[1].Description.Should().StartWith("Enrich");
        run.Outcome.State.Findings.Should().Contain(f => f.Agent == AgentDefinitions.ThreatIntel && f.Evidence.Contains("ev-tctx-301"),
            "the enrichment found the phishing-kit context");
        run.Outcome.Report!.Classification.Should().Be(Classifications.TruePositive);
        AssertGroundedAndComplete(run);
    }

    private static List<string> DelegationsTo(ScenarioRunner.Run run) =>
        [.. run.ChildWorkflowIds.Select(id => id[(id.LastIndexOf('/') + 1)..id.LastIndexOf('-')])];

    private static void AssertGroundedAndComplete(ScenarioRunner.Run run)
    {
        var state = run.Outcome.State!;
        state.Status.Should().Be("Closed", "the analyst accepted the report");
        state.Disposition.Should().Be("Accepted");
        state.Decisions.Should().OnlyContain(d => d.Actor == Analyst.DefaultName && d.Reason.Length > 0);
        state.MissingForReport.Should().BeEmpty();
        state.Tasks.Should().OnlyContain(t => t.Status == "Completed", "every delegation's findings were grounded");
        state.Findings.Should().NotBeEmpty().And.OnlyContain(f => f.Evidence.Count > 0);
        state.TokensLeft.Should().BeGreaterThanOrEqualTo(0);
    }
}
