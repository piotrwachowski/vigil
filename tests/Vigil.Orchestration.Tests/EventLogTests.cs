using System.Text.Json;
using Vigil.Agents;
using Vigil.Contracts.Artifacts;
using Vigil.Contracts.Events;
using Vigil.Contracts.Telemetry;
using Vigil.Domain;
using Vigil.Orchestration.Tests.Support;
using Vigil.Simulation;
using Vigil.Simulation.Scenarios;

namespace Vigil.Orchestration.Tests;

/// <summary>The event log written by workflows, the tool interceptor and the recording chat client.</summary>
public sealed class EventLogTests(TemporalServerFixture server)
{
    private const string Alert = "EDR: powershell.exe with an encoded command spawned by winword.exe on LAPTOP-7.";
    private const string C2 = SuspiciousLaptopScenario.CommandAndControlIp;

    [Fact]
    public async Task A_tool_activity_retried_three_times_yields_exactly_one_TOOL_CALL_END()
    {
        var models = new ScriptedModels().On(AgentDefinitions.ThreatIntel,
            Reply.ToolCall(ToolNames.LookupIndicator, new { indicator = C2 }),
            Reply.Findings("done"));
        var harness = new VigilWorkerHarness(server, models) { Data = new FlakyIntelSource(failures: 2) };

        await harness.RunAsync(async () =>
        {
            var handle = await harness.StartSpecialistAsync(AgentDefinitions.ThreatIntel, $"Check {C2}.");
            await handle.GetResultAsync();

            var tool = (await harness.Stores.ReadAsync(handle.Id, cancellationToken: TestContext.Current.CancellationToken))
                .Select(e => e.Event).Where(e => e.Actor == "LookupIndicator").ToList();
            tool.Count(e => e.Type == EventTypes.ToolCallStart).Should().Be(3);
            tool.Count(e => e.Type == EventTypes.ToolCallError).Should().Be(2);
            tool.Should().ContainSingle(e => e.Type == EventTypes.ToolCallEnd);
            tool.Select(e => e.Type).Last().Should().Be(EventTypes.ToolCallEnd);
        });
    }

    [Fact]
    public async Task Model_call_events_carry_agent_model_and_token_counts()
    {
        var models = new ScriptedModels().On(AgentDefinitions.ThreatIntel,
            Reply.ToolCall(ToolNames.LookupIndicator, new { indicator = C2 }),
            Reply.Findings("done"));
        var harness = new VigilWorkerHarness(server, models);

        await harness.RunAsync(async () =>
        {
            var handle = await harness.StartSpecialistAsync(AgentDefinitions.ThreatIntel, $"Check {C2}.");
            await handle.GetResultAsync();

            var calls = (await harness.Stores.ReadAsync(handle.Id, cancellationToken: TestContext.Current.CancellationToken))
                .Select(e => e.Event).Where(e => e.Type == EventTypes.ModelCall).ToList();
            calls.Should().HaveCount(2);
            foreach (var call in calls)
            {
                call.Actor.Should().Be(AgentDefinitions.ThreatIntel);
                using var payload = JsonDocument.Parse(call.Payload);
                payload.RootElement.GetProperty("agent").GetString().Should().Be(AgentDefinitions.ThreatIntel);
                payload.RootElement.GetProperty("modelAlias").GetString().Should().Be(AgentDefinitions.Models.Specialist);
                payload.RootElement.GetProperty("model").GetString().Should().Be("scripted-model");
                payload.RootElement.GetProperty("inputTokens").GetInt64().Should().BePositive();
                payload.RootElement.GetProperty("outputTokens").GetInt64().Should().BePositive();
                payload.RootElement.GetProperty("latencyMs").GetInt64().Should().BeGreaterThanOrEqualTo(0);
            }
        });
    }

    [Fact]
    public async Task An_investigation_logs_its_steps_in_causal_order_and_stores_evidence_and_findings()
    {
        var models = new ScriptedModels()
            .On(AgentDefinitions.SocManager,
                Reply.ToolCall("delegate_to_threat_intel", new { task = $"Assess {C2}." }),
                Reply.Text("Concluded."))
            .On(AgentDefinitions.ThreatIntel,
                Reply.ToolCall(ToolNames.QueryNetworkConnections, new { host = SuspiciousLaptopScenario.Host }),
                Reply.Findings("Beaconing", "ev-net-001"));
        var harness = new VigilWorkerHarness(server, models);

        await harness.RunAsync(async () =>
        {
            var handle = await harness.StartInvestigationAsync(Alert);
            await handle.GetResultAsync();

            var events = (await harness.Stores.ReadAsync(handle.Id, cancellationToken: TestContext.Current.CancellationToken))
                .Select(e => e.Event).ToList();
            events.Select(e => e.EventId).Should().OnlyHaveUniqueItems();

            var order = events.Select(e => (e.Type, e.Actor)).ToList();
            int At(string type, string actor) => order.IndexOf((type, actor));
            At(EventTypes.InvestigationStarted, "vigil").Should().Be(0);
            At(EventTypes.ContextTransferred, "context_broker").Should().BeLessThan(At(EventTypes.RunStarted, AgentDefinitions.SocManager));
            At(EventTypes.RunStarted, AgentDefinitions.SocManager).Should().BeLessThan(At(EventTypes.TaskRequested, AgentDefinitions.SocManager));
            At(EventTypes.TaskRequested, AgentDefinitions.SocManager).Should().BeLessThan(At(EventTypes.RunStarted, AgentDefinitions.ThreatIntel));
            At(EventTypes.RunStarted, AgentDefinitions.ThreatIntel).Should().BeLessThan(At(EventTypes.ToolCallEnd, "QueryNetworkConnections"));
            At(EventTypes.ToolCallEnd, "QueryNetworkConnections").Should().BeLessThan(At(EventTypes.RunFinished, AgentDefinitions.ThreatIntel));
            At(EventTypes.RunFinished, AgentDefinitions.ThreatIntel).Should().BeLessThan(At(EventTypes.TaskResult, AgentDefinitions.ThreatIntel));
            At(EventTypes.TaskResult, AgentDefinitions.ThreatIntel).Should().BeLessThan(At(EventTypes.RunFinished, AgentDefinitions.SocManager));
            order[^1].Should().Be((EventTypes.InvestigationCompleted, "vigil"));

            // Evidence (with intact hashes) and the specialist's findings are stored as artifacts.
            var artifacts = await harness.Stores.ListAsync(handle.Id, cancellationToken: TestContext.Current.CancellationToken);
            var evidence = artifacts.Where(a => a.Kind == ArtifactKinds.Evidence).ToList();
            evidence.Select(a => a.Id).Should().BeEquivalentTo([$"{handle.Id}/ev-net-001", $"{handle.Id}/ev-net-002"]);
            evidence.Should().OnlyContain(a => Evidence.Hash(a.Content) == a.Sha256);
            artifacts.Should().ContainSingle(a => a.Kind == ArtifactKinds.Finding && a.CreatedBy == AgentDefinitions.ThreatIntel
                && a.Id == $"{handle.Id}/threat_intel-1/findings");

            // Every agent invocation got a persisted context packet.
            var packets = await ((Contracts.Persistence.IContextPacketStore)harness.Stores).ListAsync(handle.Id, TestContext.Current.CancellationToken);
            packets.Select(p => p.Agent).Should().BeEquivalentTo([AgentDefinitions.SocManager, AgentDefinitions.ThreatIntel]);
        });
    }

    [Fact]
    public async Task Large_tool_results_are_claim_checked_to_a_capped_list_with_every_record_stored_as_evidence()
    {
        var models = new ScriptedModels().On(AgentDefinitions.ThreatIntel,
            Reply.ToolCall(ToolNames.QueryNetworkConnections, new { host = SuspiciousLaptopScenario.Host }),
            Reply.Findings("Many connections"));
        var harness = new VigilWorkerHarness(server, models) { Data = new ManyConnectionsSource(100) };

        await harness.RunAsync(async () =>
        {
            var handle = await harness.StartSpecialistAsync(AgentDefinitions.ThreatIntel, "List connections.");
            await handle.GetResultAsync();

            var toolResult = models.Calls.Single(c => c.Turn == 1).ToolResults.Single().Result!.ToString()!;
            using var json = JsonDocument.Parse(toolResult);
            json.RootElement.GetProperty("items").GetArrayLength().Should().Be(EvidenceList.MaxItems);
            json.RootElement.GetProperty("total").GetInt32().Should().Be(100);
            json.RootElement.GetProperty("note").GetString().Should().Contain("stored as evidence");

            (await harness.Stores.ListAsync(handle.Id, [ArtifactKinds.Evidence], TestContext.Current.CancellationToken))
                .Should().HaveCount(100);
        });
    }

    /// <summary>The scenario, except that the intel lookup fails the first <paramref name="failures"/> times.</summary>
    private sealed class FlakyIntelSource(int failures) : DelegatingSource
    {
        private int _calls;

        public override IndicatorReport? LookupIndicator(string scenario, string indicator) =>
            Interlocked.Increment(ref _calls) <= failures
                ? throw new HttpRequestException("Intel service timeout (simulated).")
                : base.LookupIndicator(scenario, indicator);
    }

    private sealed class ManyConnectionsSource(int count) : DelegatingSource
    {
        public override IReadOnlyList<NetworkConnection> NetworkConnections(string scenario, string host) =>
            [.. Enumerable.Range(1, count).Select(i => new NetworkConnection(
                $"ev-net-{i:000}", DateTimeOffset.UnixEpoch.AddSeconds(i), host, "svchost.exe", "192.0.2.1", 443, i))];
    }

    private abstract class DelegatingSource : ISecurityDataSource
    {
        private readonly ScenarioDataSource _inner = new();

        public virtual IReadOnlyList<AuthEvent> AuthEvents(string scenario, string host) => _inner.AuthEvents(scenario, host);

        public virtual IReadOnlyList<ProcessEvent> ProcessEvents(string scenario, string host) => _inner.ProcessEvents(scenario, host);

        public virtual IReadOnlyList<NetworkConnection> NetworkConnections(string scenario, string host) => _inner.NetworkConnections(scenario, host);

        public virtual IndicatorReport? LookupIndicator(string scenario, string indicator) => _inner.LookupIndicator(scenario, indicator);

        public virtual PassiveDnsRecord? PassiveDns(string scenario, string indicator) => _inner.PassiveDns(scenario, indicator);

        public virtual Asset? GetAsset(string scenario, string name) => _inner.GetAsset(scenario, name);

        public virtual ThreatContext? GetThreatContext(string scenario, string indicator) => _inner.GetThreatContext(scenario, indicator);
    }
}
