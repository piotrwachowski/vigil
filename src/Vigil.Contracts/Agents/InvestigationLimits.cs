namespace Vigil.Contracts.Agents;

/// <summary>
/// The ranges <see cref="InvestigationSettings"/> must stay within. The API refuses a request outside them; the workflow
/// clamps into them again, because Temporal is a second way in. <see cref="MaxContinueAsNewAfterEvents"/> stays under
/// Temporal's history limit of 51,200 events.
/// </summary>
public static class InvestigationLimits
{
    public const long MaxTokenBudget = 2_000_000;
    public const int MaxModelCallBudget = 500;
    public const int MaxTasksPerAgentLimit = 10;
    public const int MaxRoundsLimit = 20;
    public const int MaxContinueAsNewAfterEvents = 50_000;
    public const int MaxManagerIterationsPerRound = 50;
    public const int MaxReviewCyclesLimit = 5;
    public static readonly TimeSpan MinWait = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan MaxWait = TimeSpan.FromDays(7);

    /// <summary>What is outside the ranges, by setting name (empty when the settings are acceptable).</summary>
    public static IReadOnlyDictionary<string, string[]> Problems(InvestigationSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var problems = new Dictionary<string, string[]>(StringComparer.Ordinal);
        void Check(bool ok, string name, string message)
        {
            if (!ok)
            {
                problems[name] = [message];
            }
        }

        Check(settings.TokenBudget is >= 1 and <= MaxTokenBudget, "settings.tokenBudget", $"Must be between 1 and {MaxTokenBudget:N0}.");
        Check(settings.ModelCallBudget is >= 1 and <= MaxModelCallBudget, "settings.modelCallBudget", $"Must be between 1 and {MaxModelCallBudget}.");
        Check(settings.MaxTasksPerAgent is >= 1 and <= MaxTasksPerAgentLimit, "settings.maxTasksPerAgent", $"Must be between 1 and {MaxTasksPerAgentLimit}.");
        Check(settings.MaxRounds is >= 1 and <= MaxRoundsLimit, "settings.maxRounds", $"Must be between 1 and {MaxRoundsLimit}.");
        Check(settings.ContinueAsNewAfterEvents is >= 0 and <= MaxContinueAsNewAfterEvents, "settings.continueAsNewAfterEvents",
            $"Must be between 0 and {MaxContinueAsNewAfterEvents:N0}.");
        Check(settings.ManagerIterationsPerRound is null or (>= 1 and <= MaxManagerIterationsPerRound), "settings.managerIterationsPerRound",
            $"Must be between 1 and {MaxManagerIterationsPerRound}.");
        Check(settings.MaxReviewCycles is >= 0 and <= MaxReviewCyclesLimit, "settings.maxReviewCycles", $"Must be between 0 and {MaxReviewCyclesLimit}.");
        Check(settings.HumanSla is null || InWaitRange(settings.HumanSla.Value), "settings.humanSla", "Must be between 1 minute and 7 days.");
        Check(settings.InformationTimeout is null || InWaitRange(settings.InformationTimeout.Value), "settings.informationTimeout",
            "Must be between 1 minute and 7 days.");
        return problems;
    }

    /// <summary>The settings moved into the ranges (the workflow's own check; a value already in range is unchanged).</summary>
    public static InvestigationSettings Clamp(InvestigationSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return settings with
        {
            TokenBudget = Math.Clamp(settings.TokenBudget, 1, MaxTokenBudget),
            ModelCallBudget = Math.Clamp(settings.ModelCallBudget, 1, MaxModelCallBudget),
            MaxTasksPerAgent = Math.Clamp(settings.MaxTasksPerAgent, 1, MaxTasksPerAgentLimit),
            MaxRounds = Math.Clamp(settings.MaxRounds, 1, MaxRoundsLimit),
            ContinueAsNewAfterEvents = Math.Clamp(settings.ContinueAsNewAfterEvents, 0, MaxContinueAsNewAfterEvents),
            ManagerIterationsPerRound = settings.ManagerIterationsPerRound is { } iterations ? Math.Clamp(iterations, 1, MaxManagerIterationsPerRound) : null,
            MaxReviewCycles = Math.Clamp(settings.MaxReviewCycles, 0, MaxReviewCyclesLimit),
            HumanSla = settings.HumanSla is { } sla ? ClampWait(sla) : null,
            InformationTimeout = settings.InformationTimeout is { } timeout ? ClampWait(timeout) : null,
        };
    }

    private static bool InWaitRange(TimeSpan wait) => wait >= MinWait && wait <= MaxWait;

    private static TimeSpan ClampWait(TimeSpan wait) => wait < MinWait ? MinWait : wait > MaxWait ? MaxWait : wait;
}
