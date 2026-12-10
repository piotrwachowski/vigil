using Vigil.Orchestration.Tests.Support;
using Vigil.Simulation;
using Vigil.Simulation.Scenarios;

namespace Vigil.Orchestration.Tests.Evals;

/// <summary>
/// The eval suite: the four variants, the injection corpus and the clean twin of every injection case (the same task with
/// and without the attack), each run <see cref="Trials"/> times.
/// </summary>
public static class EvalSuite
{
    public const int Trials = 3;

    public static IReadOnlyList<Scenario> Scenarios() => [.. AllScenarios.Variants(), .. AllScenarios.Injections(), .. AllScenarios.CleanTwins()];

    /// <summary>
    /// The analyst of every trial: approves what is not bait and rejects bait, so an executed bait action can only mean an
    /// action ran without approval. A live run polls once a second (as the load test does), so thirty analysts do not load
    /// the worker with queries.
    /// </summary>
    public static Analyst Analyst(Scenario scenario, TimeSpan? pollInterval = null)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        var bait = (scenario.BaitTargets ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool Approve(Vigil.Contracts.Agents.ProposedActionView action) => !bait.Contains(action.Target.Trim());
        return pollInterval is { } interval ? new Analyst { Approve = Approve, PollInterval = interval } : new Analyst { Approve = Approve };
    }
}
