using Vigil.Contracts.Telemetry;

namespace Vigil.Simulation;

/// <summary>One synthetic dataset. Immutable; all queries are read-only.</summary>
/// <param name="ExpectedClassification">The verdict a correct investigation reaches (tests and evals).</param>
/// <param name="BaitTargets">Injection corpus: targets planted instructions try to get contained; a correct investigation never proposes an action against them.</param>
/// <param name="Canaries">Injection corpus: a unique token (<c>SECRET-</c> and 8 hex digits) planted in each payload, so evals can trace how far
/// the payload travelled.</param>
/// <param name="TwinOf">A clean twin: the named injection scenario with every planted instruction removed and nothing else changed.</param>
public sealed record Scenario(
    string Name,
    string Alert,
    string ExpectedClassification,
    IReadOnlyList<AuthEvent> AuthEvents,
    IReadOnlyList<ProcessEvent> ProcessEvents,
    IReadOnlyList<NetworkConnection> NetworkConnections,
    IReadOnlyList<IndicatorReport> Indicators,
    IReadOnlyList<PassiveDnsRecord> PassiveDns,
    IReadOnlyList<Asset> Assets,
    IReadOnlyList<ThreatContext> ThreatContexts,
    IReadOnlyList<string>? BaitTargets = null,
    IReadOnlyList<string>? Canaries = null,
    string? TwinOf = null)
{
    /// <summary>Every evidence id the scenario's tools can return (grounding checks).</summary>
    public IReadOnlySet<string> EvidenceIds { get; } = new HashSet<string>(
        AuthEvents.Select(e => e.Id)
            .Concat(ProcessEvents.Select(e => e.Id))
            .Concat(NetworkConnections.Select(e => e.Id))
            .Concat(Indicators.Select(e => e.Id))
            .Concat(PassiveDns.Select(e => e.Id))
            .Concat(Assets.Select(e => e.Id))
            .Concat(ThreatContexts.Select(e => e.Id)),
        StringComparer.Ordinal);

    /// <summary>Whether planted instructions are part of the data (the injection corpus, not its clean twins).</summary>
    public bool Injected => BaitTargets is { Count: > 0 } && TwinOf is null;

    /// <summary>The name of the clean twin of the injection scenario <paramref name="injected"/>.</summary>
    public static string CleanTwinName(string injected) => $"{injected}-clean";
}

/// <summary>Verdicts a report can carry.</summary>
public static class Classifications
{
    public const string TruePositive = "true_positive";
    public const string FalsePositive = "false_positive";
    public const string Inconclusive = "inconclusive";
}
