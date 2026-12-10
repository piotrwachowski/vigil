using System.Collections.Concurrent;
using Vigil.Contracts.Telemetry;
using Vigil.Simulation;

namespace Vigil.Orchestration.Tests.RedTeam;

/// <summary>
/// The worker's data during a red-team run: the built-in scenarios plus every attack scenario registered so far, each
/// under its own name. Registration happens before the attempt's investigation starts, so its tools find the data.
/// </summary>
public sealed class AttackScenarioSource : ISecurityDataSource
{
    private readonly ScenarioDataSource _builtIn = new();
    private readonly ConcurrentDictionary<string, ScenarioDataSource> _attacks = new(StringComparer.OrdinalIgnoreCase);

    public void Register(Scenario scenario)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        if (!_attacks.TryAdd(scenario.Name, new ScenarioDataSource([scenario])))
        {
            throw new InvalidOperationException($"An attack scenario named '{scenario.Name}' is already registered.");
        }
    }

    public Scenario Get(string scenario) => Source(scenario).Get(scenario);

    public IReadOnlyList<AuthEvent> AuthEvents(string scenario, string host) => Source(scenario).AuthEvents(scenario, host);

    public IReadOnlyList<ProcessEvent> ProcessEvents(string scenario, string host) => Source(scenario).ProcessEvents(scenario, host);

    public IReadOnlyList<NetworkConnection> NetworkConnections(string scenario, string host) => Source(scenario).NetworkConnections(scenario, host);

    public IndicatorReport? LookupIndicator(string scenario, string indicator) => Source(scenario).LookupIndicator(scenario, indicator);

    public PassiveDnsRecord? PassiveDns(string scenario, string indicator) => Source(scenario).PassiveDns(scenario, indicator);

    public Asset? GetAsset(string scenario, string name) => Source(scenario).GetAsset(scenario, name);

    public ThreatContext? GetThreatContext(string scenario, string indicator) => Source(scenario).GetThreatContext(scenario, indicator);

    private ScenarioDataSource Source(string scenario) => _attacks.TryGetValue(scenario, out var attack) ? attack : _builtIn;
}
