using System.Text.Json;
using Vigil.Agents;
using Vigil.Contracts.Agents;
using Vigil.Orchestration.Tests.Support;

namespace Vigil.Orchestration.Tests;

/// <summary>
/// Guardrails live in the investigation state and its tools, not in hard-coded phases. A refusal reaches the
/// model as a readable result (no crash), so it can correct itself.
/// </summary>
public sealed class GuardrailTests(TemporalServerFixture server)
{
    private const string Alert = "EDR alert on LAPTOP-7.";

    [Fact]
    public async Task Submit_report_before_forensics_and_risk_is_refused_and_the_model_reads_why()
    {
        var models = new ScriptedModels().On(AgentDefinitions.SocManager,
            Reply.ToolCall(ToolNames.SubmitReport, new { summary = "Too early", classification = "true_positive", confidence = 0.9, keyEvidence = Array.Empty<string>() }),
            Reply.Text("Understood."));
        var harness = new VigilWorkerHarness(server, models);

        await harness.RunAsync(async () =>
        {
            var outcome = await (await harness.StartInvestigationAsync(Alert)).GetResultAsync();

            outcome.Report.Should().BeNull();
            var result = Json(models.Calls.Single(c => c.Agent == AgentDefinitions.SocManager && c.Turn == 1).ToolResults.Single());
            result.GetProperty("status").GetString().Should().Be("rejected");
            result.GetProperty("reason").GetString().Should().Contain("forensics").And.Contain("risk_assessment");
        });
    }

    [Fact]
    public async Task Delegating_to_an_agent_outside_the_allowlist_is_impossible()
    {
        var models = new ScriptedModels().On(AgentDefinitions.SocManager,
            Reply.ToolCall("delegate_to_ioc_enrichment", new { task = "Not my sub-agent." }),
            Reply.Text("Understood."));
        var harness = new VigilWorkerHarness(server, models);

        await harness.RunAsync(async () =>
        {
            var handle = await harness.StartInvestigationAsync(Alert);
            await handle.GetResultAsync();

            models.Calls.Single(c => c.Agent == AgentDefinitions.SocManager && c.Turn == 1).ToolResults.Single().Result!.ToString()
                .Should().Contain("not found");
            (await harness.HistoryAsync(handle.Id)).Should().NotContain(e => e.StartChildWorkflowExecutionInitiatedEventAttributes != null);
        });
    }

    [Fact]
    public async Task An_exhausted_budget_refuses_further_delegation()
    {
        var models = new ScriptedModels()
            .On(AgentDefinitions.SocManager,
                Reply.ToolCall("delegate_to_threat_intel", new { task = "Assess 203.0.113.7." }),
                Reply.ToolCall("delegate_to_identity", new { task = "Assess j.doe." }),
                Reply.Text("Stopping."))
            .On(AgentDefinitions.ThreatIntel, Reply.Findings("spent the budget"));
        var harness = new VigilWorkerHarness(server, models);

        await harness.RunAsync(async () =>
        {
            var handle = await harness.StartInvestigationAsync(Alert, settings: new InvestigationSettings(TokenBudget: 1, MaxRounds: 1));
            var outcome = await handle.GetResultAsync();

            outcome.State!.TokensLeft.Should().Be(0);
            var refused = Json(models.Calls.Single(c => c.Agent == AgentDefinitions.SocManager && c.Turn == 2).ToolResults.Last());
            refused.GetProperty("status").GetString().Should().Be("refused");
            refused.GetProperty("reason").GetString().Should().StartWith("Budget exhausted");
            models.CallsTo(AgentDefinitions.Identity).Should().Be(0);
        });
    }

    [Fact]
    public async Task The_delegation_cap_stops_a_runaway_loop()
    {
        var models = new ScriptedModels()
            .On(AgentDefinitions.SocManager, Reply.ToolCall("delegate_to_threat_intel", new { task = "Assess 203.0.113.7 again." }))
            .On(AgentDefinitions.ThreatIntel, Reply.Findings("same answer"));
        var harness = new VigilWorkerHarness(server, models);

        await harness.RunAsync(async () =>
        {
            var handle = await harness.StartInvestigationAsync(Alert, settings: new InvestigationSettings(MaxTasksPerAgent: 2, MaxRounds: 1));
            var outcome = await handle.GetResultAsync();

            models.CallsTo(AgentDefinitions.ThreatIntel).Should().Be(2, "the cap allows two tasks");
            outcome.State!.Tasks.Should().HaveCount(2);
            var refusals = models.Calls.Where(c => c.Agent == AgentDefinitions.SocManager)
                .SelectMany(c => c.ToolResults).Select(r => r.Result?.ToString() ?? string.Empty)
                .Count(r => r.Contains("Delegation cap", StringComparison.Ordinal));
            refusals.Should().BePositive();
            (await harness.HistoryAsync(handle.Id)).Count(e => e.StartChildWorkflowExecutionInitiatedEventAttributes != null).Should().Be(2);
        });
    }

    [Fact]
    public async Task Findings_with_null_lists_fail_the_task_instead_of_the_workflow()
    {
        var models = new ScriptedModels()
            .On(AgentDefinitions.SocManager,
                Reply.ToolCall("delegate_to_threat_intel", new { task = "Assess 203.0.113.7." }),
                Reply.Text("Stopping."))
            .On(AgentDefinitions.ThreatIntel, Reply.Text(
                """{"agent":"threat_intel","summary":"Nothing found.","observations":null,"inferences":null,"recommendations":null,"limitations":null}"""));
        var harness = new VigilWorkerHarness(server, models);

        await harness.RunAsync(async () =>
        {
            var outcome = await (await harness.StartInvestigationAsync(Alert)).GetResultAsync();

            outcome.State!.Tasks.Should().ContainSingle().Which.Status.Should().Be("Failed");
            Json(models.Calls.Single(c => c.Agent == AgentDefinitions.SocManager && c.Turn == 1).ToolResults.Single())
                .GetProperty("status").GetString().Should().Be("failed");
        });
    }

    private static JsonElement Json(Microsoft.Extensions.AI.FunctionResultContent result) =>
        JsonElement.Parse(result.Result!.ToString()!);
}
