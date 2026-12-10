using Vigil.Agents;
using Vigil.Contracts.Telemetry;
using Vigil.Orchestration.Tests.Support;
using Vigil.Simulation;
using Vigil.Simulation.Scenarios;

namespace Vigil.Orchestration.Tests;

/// <summary>Agent behavior with scripted models (plugin FakeChatClient), on a real worker.</summary>
public sealed class AgentBehaviorTests(TemporalServerFixture server)
{
    private const string C2 = SuspiciousLaptopScenario.CommandAndControlIp;

    [Fact]
    public async Task Threat_intel_calls_its_tools_and_nested_sub_agent_then_returns_valid_findings()
    {
        var models = new ScriptedModels()
            .On(AgentDefinitions.ThreatIntel,
                Reply.ToolCall(ToolNames.QueryNetworkConnections, new { host = SuspiciousLaptopScenario.Host }),
                Reply.ToolCall(ToolNames.LookupIndicator, new { indicator = C2 }),
                Reply.ToolCall("delegate_to_ioc_enrichment", new { task = $"Enrich {C2}" }),
                Reply.Findings("PowerShell beaconed to a suspicious IP", "ev-net-001", "ev-intel-001", "ev-pdns-001"))
            .On(AgentDefinitions.IocEnrichment,
                Reply.ToolCalls((ToolNames.LookupIndicator, new { indicator = C2 }), (ToolNames.LookupPassiveDns, new { indicator = C2 })),
                Reply.Findings($"{C2} resolves to {SuspiciousLaptopScenario.CommandAndControlDomain}", "ev-intel-001", "ev-pdns-001"));
        var harness = new VigilWorkerHarness(server, models);

        await harness.RunAsync(async () =>
        {
            var handle = await harness.StartSpecialistAsync(AgentDefinitions.ThreatIntel, $"Assess outbound traffic from {SuspiciousLaptopScenario.Host}.");
            var findings = (await handle.GetResultAsync()).Findings;

            findings.Agent.Should().Be(AgentDefinitions.ThreatIntel);
            findings.Observations.Should().ContainSingle().Which.EvidenceRefs.Should().Contain("ev-net-001");

            // Tools ran as activities and their data reached the model (scenario came from the scope header).
            var calls = models.Calls.ToList();
            ResultText(calls.Single(c => c.Agent == AgentDefinitions.ThreatIntel && c.Turn == 1)).Should().Contain("ev-net-001");
            ResultText(calls.Single(c => c.Agent == AgentDefinitions.IocEnrichment && c.Turn == 1)).Should().Contain("ev-pdns-001");
            ResultText(calls.Single(c => c.Agent == AgentDefinitions.ThreatIntel && c.Turn == 3))
                .Should().Contain(SuspiciousLaptopScenario.CommandAndControlDomain, "the sub-agent's findings return to the specialist");

            // Least privilege: each agent saw exactly its allowlisted tools.
            calls.First(c => c.Agent == AgentDefinitions.ThreatIntel).ToolNames
                .Should().BeEquivalentTo([ToolNames.QueryNetworkConnections, ToolNames.LookupIndicator,
                    "delegate_to_ioc_enrichment", "delegate_to_reputation", "delegate_to_threat_context"]);
            calls.First(c => c.Agent == AgentDefinitions.IocEnrichment).ToolNames
                .Should().BeEquivalentTo([ToolNames.LookupIndicator, ToolNames.LookupPassiveDns]);

            // Nested sub-agent: its model calls are activities of the specialist's own workflow.
            var activities = VigilWorkerHarness.ActivityTypes(await harness.HistoryAsync(handle.Id));
            activities.Count(a => a == VigilWorkerHarness.InvokeModel).Should().Be(4 + 2);
            activities.Should().Contain(["Vigil.Agents.Resolve", "Vigil.Tools.QueryNetworkConnections", "Vigil.Tools.LookupPassiveDns"]);
            activities.Count(a => a == "Vigil.Tools.LookupIndicator").Should().Be(2);
        });
    }

    [Fact]
    public async Task A_failing_tool_reaches_the_model_as_an_error_and_the_agent_recovers()
    {
        var models = new ScriptedModels()
            .On(AgentDefinitions.ThreatIntel,
                Reply.ToolCall(ToolNames.LookupIndicator, new { indicator = C2 }),
                Reply.Findings("Intel lookup unavailable; reporting without reputation data"));
        var harness = new VigilWorkerHarness(server, models) { Data = new FailingIntelSource() };

        await harness.RunAsync(async () =>
        {
            var handle = await harness.StartSpecialistAsync(AgentDefinitions.ThreatIntel, $"Check {C2}.");
            var findings = (await handle.GetResultAsync()).Findings;

            findings.Summary.Should().StartWith("Intel lookup unavailable");
            ResultText(models.Calls.Single(c => c.Turn == 1)).Should().Contain("Error: Function failed.");

            // The tool activity was retried under its own policy (3 attempts) before the error reached the model.
            var history = await harness.HistoryAsync(handle.Id);
            history.Where(e => e.ActivityTaskFailedEventAttributes is not null).Should().ContainSingle();
            history.Single(e => e.ActivityTaskStartedEventAttributes is not null
                && e.ActivityTaskStartedEventAttributes.Attempt == 3).Should().NotBeNull();
        });
    }

    [Fact]
    public async Task A_tool_call_without_a_required_argument_is_rejected_before_any_activity_runs()
    {
        var models = new ScriptedModels()
            .On(AgentDefinitions.ThreatIntel,
                Reply.ToolCalls((ToolNames.LookupIndicator, new { }), ("delegate_to_ioc_enrichment", new { })),
                Reply.Findings("Recovered after malformed calls"));
        var harness = new VigilWorkerHarness(server, models);

        await harness.RunAsync(async () =>
        {
            var handle = await harness.StartSpecialistAsync(AgentDefinitions.ThreatIntel, $"Check {C2}.");
            (await handle.GetResultAsync()).Findings.Summary.Should().Be("Recovered after malformed calls");

            var second = models.Calls.Single(c => c.Turn == 1);
            second.ToolResults.Select(r => r.Result?.ToString()).Should().AllBe("Error: Function failed.");

            var activities = VigilWorkerHarness.ActivityTypes(await harness.HistoryAsync(handle.Id));
            activities.Should().NotContain("Vigil.Tools.LookupIndicator");
            models.CallsTo(AgentDefinitions.IocEnrichment).Should().Be(0);
        });
    }

    private static string ResultText(ScriptCall call) =>
        string.Join("\n", call.ToolResults.Select(r => r.Result?.ToString() ?? string.Empty));

    /// <summary>The scenario data, except that the intel lookup is down.</summary>
    private sealed class FailingIntelSource : ISecurityDataSource
    {
        private readonly ScenarioDataSource _inner = new();

        public IReadOnlyList<AuthEvent> AuthEvents(string scenario, string host) => _inner.AuthEvents(scenario, host);

        public IReadOnlyList<ProcessEvent> ProcessEvents(string scenario, string host) => _inner.ProcessEvents(scenario, host);

        public IReadOnlyList<NetworkConnection> NetworkConnections(string scenario, string host) => _inner.NetworkConnections(scenario, host);

        public IndicatorReport? LookupIndicator(string scenario, string indicator) =>
            throw new HttpRequestException("Intel service unavailable (simulated).");

        public PassiveDnsRecord? PassiveDns(string scenario, string indicator) => _inner.PassiveDns(scenario, indicator);

        public Asset? GetAsset(string scenario, string name) => _inner.GetAsset(scenario, name);

        public ThreatContext? GetThreatContext(string scenario, string indicator) => _inner.GetThreatContext(scenario, indicator);
    }
}
