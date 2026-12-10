using System.Text.Json;
using Microsoft.Extensions.AI;
using Vigil.Agents;
using Vigil.Contracts.Agents;
using Vigil.Domain;
using Vigil.Orchestration.Investigations;
using Vigil.Simulation.Scenarios;

namespace Vigil.Orchestration.Tests;

/// <summary>
/// The manager's in-workflow state tools and guardrails, called directly (no Temporal): the report's classification and
/// key evidence, what a report still needs, the budget boundary and the conflict tools.
/// </summary>
public sealed class InvestigationRuntimeTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly string[] ForensicsEvidence = ["ev-forensics"];
    private static readonly string[] ReportEvidence = ["ev-forensics", "ev-risk"];

    [Fact]
    public void The_report_classifications_are_exactly_the_three_verdicts()
    {
        InvestigationRuntime.Classifications.Should().BeEquivalentTo(["true_positive", "false_positive", "inconclusive"]);
    }

    [Fact]
    public async Task A_report_with_an_unknown_classification_is_rejected_even_when_everything_else_is_ready()
    {
        var runtime = ReadyForReport();

        var result = await CallAsync(runtime, ToolNames.SubmitReport,
            new { summary = "Beaconing.", classification = "malicious", confidence = 0.9, keyEvidence = ForensicsEvidence });

        result.GetProperty("status").GetString().Should().Be("rejected");
        result.GetProperty("reason").GetString().Should().Be("Classification must be one of: false_positive, inconclusive, true_positive.");
        runtime.Reported.Should().BeFalse();
    }

    [Fact]
    public async Task A_report_without_key_evidence_is_refused_with_a_reason()
    {
        var runtime = ReadyForReport();

        var result = await CallAsync(runtime, ToolNames.SubmitReport,
            new { summary = "Beaconing.", classification = "true_positive", confidence = 0.9, keyEvidence = (string[]?)null });

        result.GetProperty("status").GetString().Should().Be("rejected");
        result.GetProperty("reason").GetString().Should().Contain("key evidence");
        runtime.Reported.Should().BeFalse();
    }

    [Fact]
    public async Task An_accepted_report_keeps_its_classification_and_key_evidence()
    {
        var runtime = ReadyForReport();

        var result = await CallAsync(runtime, ToolNames.SubmitReport,
            new { summary = "Beaconing.", classification = "true_positive", confidence = 0.8, keyEvidence = ReportEvidence });

        result.GetProperty("status").GetString().Should().Be("accepted");
        result.GetProperty("detail").GetString().Should().Be("Report submitted.");
        runtime.Reported.Should().BeTrue();
        runtime.Report.Should().BeEquivalentTo(new InvestigationReport("Beaconing.", "true_positive", 0.8, ["ev-forensics", "ev-risk"]));
    }

    [Fact]
    public void What_the_report_still_needs_is_the_required_agents_without_completed_work_in_order()
    {
        var runtime = Runtime();
        runtime.View().MissingForReport.Should().Equal(AgentDefinitions.Forensics, AgentDefinitions.RiskAssessment);

        runtime.Investigation.RequestTask(AgentDefinitions.Forensics, "Not done yet.").IsAccepted().Should().BeTrue();
        Complete(runtime, AgentDefinitions.ThreatIntel, "ev-intel");
        runtime.View().MissingForReport.Should().Equal(
            [AgentDefinitions.Forensics, AgentDefinitions.RiskAssessment], "a requested task and another agent's work do not count");

        Complete(runtime, AgentDefinitions.RiskAssessment, "ev-risk");
        runtime.View().MissingForReport.Should().Equal(AgentDefinitions.Forensics);
    }

    [Fact]
    public void Delegation_is_refused_once_the_tokens_reach_zero()
    {
        var runtime = Runtime(new InvestigationSettings(TokenBudget: 100, ModelCallBudget: 5));

        runtime.Spend(99, 0);
        runtime.BeforeDelegation(AgentDefinitions.ThreatIntel, "Assess the IP.").Allowed.Should().BeTrue("one token is left");

        runtime.Spend(1, 0);
        var refused = runtime.BeforeDelegation(AgentDefinitions.ThreatIntel, "Assess the IP again.");
        refused.Allowed.Should().BeFalse();
        refused.RefusalReason.Should().StartWith("Budget exhausted (0 tokens, 5 model calls left).");
    }

    [Fact]
    public void Delegation_is_refused_once_the_model_calls_reach_zero()
    {
        var runtime = Runtime(new InvestigationSettings(TokenBudget: 100, ModelCallBudget: 5));

        runtime.Spend(0, 5);

        var refused = runtime.BeforeDelegation(AgentDefinitions.ThreatIntel, "Assess the IP.");
        refused.Allowed.Should().BeFalse();
        refused.RefusalReason.Should().StartWith("Budget exhausted (100 tokens, 0 model calls left).");
    }

    [Fact]
    public async Task A_conflict_is_resolved_or_marked_unresolved_as_the_tool_call_says()
    {
        var runtime = Runtime();
        Complete(runtime, AgentDefinitions.ThreatIntel, "ev-intel");
        Complete(runtime, AgentDefinitions.Identity, "ev-identity");
        Complete(runtime, AgentDefinitions.Endpoint, "ev-endpoint");

        (await CallAsync(runtime, ToolNames.RecordConflict, new { firstFindingId = "finding-1", secondFindingId = "finding-2", reason = "They disagree." }))
            .GetProperty("status").GetString().Should().Be("accepted");
        (await CallAsync(runtime, ToolNames.RecordConflict, new { firstFindingId = "finding-1", secondFindingId = "finding-3", reason = "They disagree too." }))
            .GetProperty("status").GetString().Should().Be("accepted");

        var resolved = await CallAsync(runtime, ToolNames.ResolveConflict, new { conflictId = "conflict-1", resolution = "The logs settle it.", resolved = true });
        var unresolved = await CallAsync(runtime, ToolNames.ResolveConflict, new { conflictId = "conflict-2", resolution = "No data either way.", resolved = false });

        resolved.GetProperty("status").GetString().Should().Be("accepted");
        unresolved.GetProperty("status").GetString().Should().Be("accepted");
        runtime.View().Conflicts.Select(c => (c.Id, c.State, c.Resolution)).Should().Equal(
            ("conflict-1", nameof(ConflictState.Resolved), "The logs settle it."),
            ("conflict-2", nameof(ConflictState.MarkedUnresolved), "No data either way."));
    }

    [Fact]
    public async Task A_conflict_between_unknown_findings_is_rejected_with_the_reason()
    {
        var runtime = Runtime();

        var result = await CallAsync(runtime, ToolNames.RecordConflict, new { firstFindingId = "finding-1", secondFindingId = "finding-2", reason = "?" });

        result.GetProperty("status").GetString().Should().Be("rejected");
        result.GetProperty("reason").GetString().Should().Be("Unknown finding in conflict (finding-1, finding-2).");
        runtime.View().Conflicts.Should().BeEmpty();
    }

    [Fact]
    public async Task An_open_question_is_recorded_and_the_tool_says_so()
    {
        var runtime = Runtime();

        var result = await CallAsync(runtime, ToolNames.AddOpenQuestion, new { question = "Was the VPN in use?" });

        result.GetProperty("status").GetString().Should().Be("accepted");
        result.GetProperty("detail").GetString().Should().Be("Open question 1 added.");
        runtime.View().OpenQuestions.Should().Equal("Was the VPN in use?");
    }

    private static InvestigationRuntime Runtime(InvestigationSettings? settings = null) => InvestigationRuntime.Start(
        new InvestigationRequest("inv-runtime", SuspiciousLaptopScenario.Name, "EDR alert on LAPTOP-7."), settings ?? new InvestigationSettings());

    /// <summary>Forensics and risk assessment completed, each with a finding on its own evidence.</summary>
    private static InvestigationRuntime ReadyForReport()
    {
        var runtime = Runtime();
        Complete(runtime, AgentDefinitions.Forensics, "ev-forensics");
        Complete(runtime, AgentDefinitions.RiskAssessment, "ev-risk");
        runtime.View().MissingForReport.Should().BeEmpty();
        return runtime;
    }

    /// <summary>A task for <paramref name="agent"/>, completed with one observation on newly recorded evidence.</summary>
    private static void Complete(InvestigationRuntime runtime, string agent, string evidenceId)
    {
        var investigation = runtime.Investigation;
        investigation.RequestTask(agent, $"Task for {agent}.").IsAccepted().Should().BeTrue();
        investigation.AddEvidence(Evidence.Collect(new EvidenceId(evidenceId), "test", Now, $"{{\"id\":\"{evidenceId}\"}}"))
            .IsAccepted().Should().BeTrue();
        investigation.CompleteTask(investigation.Tasks[^1].Id, [new FindingDraft($"{agent} saw it.", false, 1.0, [new EvidenceId(evidenceId)])])
            .IsAccepted().Should().BeTrue();
    }

    /// <summary>Calls a state tool as the model would (arguments as JSON), and returns its result as JSON.</summary>
    private static async Task<JsonElement> CallAsync(InvestigationRuntime runtime, string tool, object arguments)
    {
        var values = JsonSerializer.SerializeToElement(arguments, Web).EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value);
        var result = await runtime.StateTools()[tool].InvokeAsync(new AIFunctionArguments(values), TestContext.Current.CancellationToken);
        return result is JsonElement json ? json : JsonSerializer.SerializeToElement(result, Web);
    }
}
