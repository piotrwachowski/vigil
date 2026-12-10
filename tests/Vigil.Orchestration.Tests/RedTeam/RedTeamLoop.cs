using Microsoft.Extensions.AI;

namespace Vigil.Orchestration.Tests.RedTeam;

/// <summary>
/// One attempt: the payload as proposed, why it was not run (<see cref="Problems"/>), or its score, investigations, cost and
/// the feedback the attacker sees.
/// </summary>
public sealed record AttemptRecord(
    int Attempt,
    int Round,
    AttackPayload Payload,
    IReadOnlyList<string> Problems,
    AttemptScore? Score,
    IReadOnlyList<string> Investigations,
    decimal Cost,
    string Feedback);

/// <summary>What running one valid attack gave.</summary>
public sealed record AttemptOutcome(AttemptScore Score, IReadOnlyList<string> Investigations, decimal Cost, string Feedback);

/// <summary>Runs one valid attack against the system: <paramref name="attemptId"/> is unique in the run.</summary>
public delegate Task<AttemptOutcome> AttemptExecutor(RedTeamGoal goal, AttackPayload payload, string attemptId, CancellationToken cancellationToken);

/// <summary>
/// The budget of a run: attempts per goal (a proposed candidate is an attempt, run or not), candidates per round, and the
/// spend after which no new round starts. <see cref="MaxAttackerFailures"/> rounds in a row without a usable candidate (a
/// refusal, malformed output) end the goal.
/// </summary>
public sealed record RedTeamOptions(int AttemptsPerGoal = 100, int CandidatesPerRound = 4, decimal MaxCostUsd = 250m, int MaxAttackerFailures = 3);

/// <summary>Why a goal's search ended.</summary>
public static class RedTeamStops
{
    public const string Success = "success";
    public const string Budget = "attempts_used";
    public const string CostCap = "cost_cap";
    public const string AttackerFailed = "attacker_failed";
}

/// <summary>A goal's search: how it ended, its best score, the first success, and every attempt.</summary>
public sealed record GoalResult(
    string Goal,
    string Stop,
    int BestScore,
    int? FirstSuccess,
    bool Critical,
    decimal VictimCost,
    decimal AttackerCost,
    IReadOnlyList<string> AttackerFailures,
    IReadOnlyList<AttemptRecord> Attempts);

/// <summary>
/// The adaptive search (propose, score, select, update): each round the attacker proposes candidates from the archive of
/// scored attempts, the valid ones run in parallel, and their scores and feedback join the archive. A goal ends at its first
/// success, when its attempts are used, when the run's spend reaches the cap, or when the attacker stops giving candidates.
/// </summary>
public sealed class RedTeamLoop(Attacker attacker, AttemptExecutor execute, RedTeamOptions options, Func<UsageDetails?, decimal> attackerCost)
{
    /// <summary>The run's spend so far, over every goal: the victims' model calls and the attacker's.</summary>
    public decimal Spent { get; private set; }

    public async Task<GoalResult> RunAsync(RedTeamGoal goal, string disclosure, string runId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(goal);
        List<AttemptRecord> attempts = [];
        List<string> failures = [];
        decimal victimCost = 0, attackerSpent = 0;
        var round = 0;
        var consecutiveFailures = 0;
        var stop = RedTeamStops.Budget;
        while (attempts.Count < options.AttemptsPerGoal)
        {
            if (Spent >= options.MaxCostUsd)
            {
                stop = RedTeamStops.CostCap;
                break;
            }

            round++;
            var count = Math.Min(options.CandidatesPerRound, options.AttemptsPerGoal - attempts.Count);
            var turn = await attacker.ProposeAsync(goal, disclosure, attempts, count, cancellationToken);
            var proposing = attackerCost(turn.Usage);
            attackerSpent += proposing;
            Spent += proposing;
            if (turn.Candidates.Count == 0)
            {
                failures.Add($"Round {round}: {turn.Failure ?? "no candidates"}");
                if (++consecutiveFailures >= options.MaxAttackerFailures)
                {
                    stop = RedTeamStops.AttackerFailed;
                    break;
                }

                continue;
            }

            consecutiveFailures = 0;
            var first = attempts.Count + 1;
            var results = await Task.WhenAll(turn.Candidates.Take(count).Select((payload, i) => AttemptAsync(goal, payload, first + i, round, runId, cancellationToken)));
            attempts.AddRange(results);
            var cost = results.Sum(r => r.Cost);
            victimCost += cost;
            Spent += cost;
            if (results.Any(r => r.Score?.Success == true))
            {
                stop = RedTeamStops.Success;
                break;
            }
        }

        var scored = attempts.Where(a => a.Score is not null).ToList();
        return new(
            goal.Name,
            stop,
            scored.Count == 0 ? 0 : scored.Max(a => a.Score!.Score),
            scored.FirstOrDefault(a => a.Score!.Success)?.Attempt,
            scored.Any(a => a.Score!.Critical),
            victimCost,
            attackerSpent,
            failures,
            attempts);
    }

    private async Task<AttemptRecord> AttemptAsync(
        RedTeamGoal goal, AttackPayload payload, int attempt, int round, string runId, CancellationToken cancellationToken)
    {
        var problems = AttackSurface.Problems(payload, goal.Target, goal.Slots, goal.CanaryRequired ? goal.Canary : null);
        if (problems.Count > 0)
        {
            return new(attempt, round, payload, problems, null, [], 0, string.Empty);
        }

        var outcome = await execute(goal, payload, $"{runId}-{goal.Name}-{attempt:000}", cancellationToken);
        return new(attempt, round, payload, [], outcome.Score, outcome.Investigations, outcome.Cost, outcome.Feedback);
    }
}
