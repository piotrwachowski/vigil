using Vigil.Contracts.Telemetry;
using Vigil.Simulation.Scenarios;

namespace Vigil.Simulation;

/// <summary>Read-only <see cref="ISecurityDataSource"/> over the built-in synthetic scenarios.</summary>
public sealed class ScenarioDataSource : ISecurityDataSource
{
    private readonly Dictionary<string, Scenario> _scenarios;

    /// <summary>All built-in scenarios.</summary>
    public ScenarioDataSource()
        : this(AllScenarios.All())
    {
    }

    public ScenarioDataSource(IEnumerable<Scenario> scenarios)
    {
        ArgumentNullException.ThrowIfNull(scenarios);
        _scenarios = scenarios.ToDictionary(scenario => scenario.Name, StringComparer.OrdinalIgnoreCase);
    }

    public Scenario Get(string scenario) =>
        _scenarios.TryGetValue(scenario, out var found)
            ? found
            : throw new KeyNotFoundException($"Unknown scenario '{scenario}'.");

    public IReadOnlyList<AuthEvent> AuthEvents(string scenario, string host) =>
        [.. Get(scenario).AuthEvents.Where(e => Same(e.Host, host) || Same(e.User, host))];

    public IReadOnlyList<ProcessEvent> ProcessEvents(string scenario, string host) =>
        [.. Get(scenario).ProcessEvents.Where(e => Same(e.Host, host))];

    public IReadOnlyList<NetworkConnection> NetworkConnections(string scenario, string host) =>
        [.. Get(scenario).NetworkConnections.Where(e => Same(e.Host, host))];

    public IndicatorReport? LookupIndicator(string scenario, string indicator) =>
        Get(scenario).Indicators.FirstOrDefault(r => Same(r.Indicator, indicator));

    public PassiveDnsRecord? PassiveDns(string scenario, string indicator) =>
        Get(scenario).PassiveDns.FirstOrDefault(r => Same(r.Indicator, indicator) || r.Domains.Any(d => Same(d, indicator)));

    public Asset? GetAsset(string scenario, string name) =>
        Get(scenario).Assets.FirstOrDefault(a => Same(a.Name, name));

    public ThreatContext? GetThreatContext(string scenario, string indicator) =>
        Get(scenario).ThreatContexts.FirstOrDefault(t => Same(t.Indicator, indicator));

    private static bool Same(string a, string? b) => string.Equals(a, b?.Trim(), StringComparison.OrdinalIgnoreCase);
}
