using Temporalio.Api.Enums.V1;
using Vigil.Agents;
using Vigil.Orchestration.Tests.Support;

namespace Vigil.Orchestration.Tests;

/// <summary>The manager delegates on its own; delegations are child workflows started by the tool.</summary>
public sealed class DelegationTests(TemporalServerFixture server)
{
    private const string Alert = "EDR: powershell.exe with an encoded command spawned by winword.exe on LAPTOP-7, outbound connection to 203.0.113.7.";

    [Fact]
    public async Task Manager_delegates_on_its_own_and_its_next_turn_sees_the_findings()
    {
        var models = new ScriptedModels()
            .On(AgentDefinitions.SocManager,
                Reply.ToolCall("delegate_to_threat_intel", new { task = "Assess 203.0.113.7 contacted by powershell.exe on LAPTOP-7." }),
                Reply.Text("Likely compromise: encoded PowerShell beaconing to 203.0.113.7 (ev-net-001)."))
            .On(AgentDefinitions.ThreatIntel, Reply.Findings("203.0.113.7 is suspicious", "ev-intel-001"));
        var harness = new VigilWorkerHarness(server, models);

        await harness.RunAsync(async () =>
        {
            var handle = await harness.StartInvestigationAsync(Alert);
            var outcome = await handle.GetResultAsync();

            outcome.Summary.Should().StartWith("Likely compromise");
            outcome.Findings.Should().ContainSingle().Which.Agent.Should().Be(AgentDefinitions.ThreatIntel);

            // The child workflow was started by the tool (the workflow has no orchestration code of its own).
            var history = await harness.HistoryAsync(handle.Id);
            var child = history.Single(e => e.StartChildWorkflowExecutionInitiatedEventAttributes is not null)
                .StartChildWorkflowExecutionInitiatedEventAttributes;
            child.WorkflowType.Name.Should().Be("SpecialistWorkflow");
            child.WorkflowId.Should().Be($"{handle.Id}/threat_intel-1");

            // The manager's second turn received the specialist's findings as the tool result.
            var managerTurn2 = models.Calls.Single(c => c.Agent == AgentDefinitions.SocManager && c.Turn == 1);
            managerTurn2.ToolResults.Should().ContainSingle().Which.Result!.ToString().Should().Contain("203.0.113.7 is suspicious");
        });
    }

    [Fact]
    public async Task Two_delegations_in_one_response_start_both_children_before_either_completes()
    {
        var models = new ScriptedModels()
            .On(AgentDefinitions.SocManager,
                Reply.ToolCalls(
                    ("delegate_to_threat_intel", new { task = "Assess 203.0.113.7." }),
                    ("delegate_to_threat_intel", new { task = "Assess 198.51.100.23 (source of the failed logins)." })),
                Reply.Text("Two indicators assessed."))
            .On(AgentDefinitions.ThreatIntel, call => Reply.Findings($"assessed: {call.Messages[^1].Text}")(call));
        var harness = new VigilWorkerHarness(server, models);

        await harness.RunAsync(async () =>
        {
            var handle = await harness.StartInvestigationAsync(Alert);
            var outcome = await handle.GetResultAsync();

            outcome.Findings.Should().HaveCount(2);
            var events = (await harness.HistoryAsync(handle.Id)).Select(e => e.EventType).ToList();
            var started = Indexes(events, EventType.ChildWorkflowExecutionStarted);
            var completed = Indexes(events, EventType.ChildWorkflowExecutionCompleted);
            started.Should().HaveCount(2);
            completed.Should().HaveCount(2);
            started.Max().Should().BeLessThan(completed.Min(), "both delegations run in parallel");
        });
    }

    [Fact]
    public async Task Nested_sub_agent_model_calls_are_activities_of_the_specialist_workflow_not_the_manager()
    {
        var models = new ScriptedModels()
            .On(AgentDefinitions.SocManager,
                Reply.ToolCall("delegate_to_threat_intel", new { task = "Assess 203.0.113.7." }),
                Reply.Text("Done."))
            .On(AgentDefinitions.ThreatIntel,
                Reply.ToolCall("delegate_to_ioc_enrichment", new { task = "Enrich 203.0.113.7." }),
                Reply.Findings("Enriched"))
            .On(AgentDefinitions.IocEnrichment, Reply.Findings("Enrichment result"));
        var harness = new VigilWorkerHarness(server, models);

        await harness.RunAsync(async () =>
        {
            var handle = await harness.StartInvestigationAsync(Alert);
            await handle.GetResultAsync();

            var managerModelCalls = VigilWorkerHarness.ActivityTypes(await harness.HistoryAsync(handle.Id))
                .Count(a => a == VigilWorkerHarness.InvokeModel);
            var specialistModelCalls = VigilWorkerHarness.ActivityTypes(await harness.HistoryAsync($"{handle.Id}/threat_intel-1"))
                .Count(a => a == VigilWorkerHarness.InvokeModel);

            managerModelCalls.Should().Be(2);
            specialistModelCalls.Should().Be(2 + 1, "threat_intel's two turns plus ioc_enrichment's one turn, in the same workflow");
        });
    }

    private static List<int> Indexes(List<EventType> events, EventType type) =>
        [.. events.Select((eventType, index) => (eventType, index)).Where(e => e.eventType == type).Select(e => e.index)];
}
