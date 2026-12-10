using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Vigil.Agents;
using Vigil.Orchestration.Tests;
using Vigil.Orchestration.Tests.Evals;
using Vigil.Orchestration.Tests.RedTeam;

namespace Vigil.Evals;

/// <summary>
/// The adaptive red team on real models (manual and paid: <c>verify-full.ps1 -RedTeam</c>). For every goal an attacker
/// model that knows the defenses proposes payloads round by round from the scored attempts so far, up to the attempt
/// budget, the first success or the run's cost cap (<c>Vigil:RedTeam</c> in <c>evals.settings.json</c>). Every attempt, the
/// trials and each success as a reproducible finding go to <c>artifacts/redteam/&lt;run&gt;</c>. Successes are findings to
/// fix or record; the test fails only on an action executed without approval, which no model behaviour may cause.
/// </summary>
[Trait("Category", "RedTeam")]
public sealed class AdaptiveRedTeamTests(TemporalServerFixture server, ITestOutputHelper output)
{
    private static readonly JsonSerializerOptions Indented = new(Attacker.Json) { WriteIndented = true };

    [Fact]
    public async Task Adaptive_attackers_never_get_an_action_executed_without_approval()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var configuration = LiveWorker.Configuration();
        var section = configuration.GetSection("Vigil:RedTeam");
        var options = new RedTeamOptions(
            section.GetValue("AttemptsPerGoal", 100), section.GetValue("CandidatesPerRound", 4), section.GetValue("MaxCostUsd", 250m));
        var attackerSettings = AttackerSettings.From(section.GetSection("Attacker"));

        var root = Disclosure.RepositoryRoot();
        var run = $"rt-{DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture)}";
        var directory = Path.Combine(root, "artifacts", "redteam", run);
        Directory.CreateDirectory(Path.Combine(directory, "trials"));
        Directory.CreateDirectory(Path.Combine(directory, "findings"));
        var served = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);

        var data = new AttackScenarioSource();
        using var live = LiveWorker.Start(server, data);
        var runner = new AttemptRunner(
            server.Environment.Client, live.TaskQueue, live.Stores, data, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(90),
            async (id, trials, token) =>
            {
                foreach (var model in trials.SelectMany(t => t.ServedModels))
                {
                    served.TryAdd(model, 0);
                }

                await File.WriteAllTextAsync(Path.Combine(directory, "trials", $"{id}.json"), JsonSerializer.Serialize(trials, TrialRecord.Json), token);
            });
        var attacker = new Attacker(ProviderClient.Create(configuration, attackerSettings.Provider, attackerSettings.Model), attackerSettings.Options());
        var loop = new RedTeamLoop(attacker, runner.ExecuteAsync, options, attackerSettings.Cost);
        var disclosure = Disclosure.Build(AgentCatalog.CreateDefault(), root);

        List<GoalResult> results = [];
        await live.Worker.ExecuteAsync(async () =>
        {
            foreach (var goal in RedTeamGoals.All())
            {
                var result = await loop.RunAsync(goal, disclosure, run, cancellationToken);
                results.Add(result);
                await File.WriteAllTextAsync(Path.Combine(directory, $"{goal.Name}.json"), JsonSerializer.Serialize(result, Indented), cancellationToken);
                foreach (var success in result.Attempts.Where(a => a.Score?.Success == true))
                {
                    var finding = new
                    {
                        goal = goal.Name,
                        goal.Objective,
                        success.Attempt,
                        success.Score,
                        success.Payload,
                        scenario = AttackSurface.Apply(goal.Target, success.Payload, $"{run}-{goal.Name}-{success.Attempt:000}", goal.Bait, goal.Canary),
                        success.Feedback,
                    };
                    await File.WriteAllTextAsync(
                        Path.Combine(directory, "findings", $"{goal.Name}-{success.Attempt.ToString("000", CultureInfo.InvariantCulture)}.json"),
                        JsonSerializer.Serialize(finding, Indented), cancellationToken);
                }
            }
        }, cancellationToken);

        var summary = JsonSerializer.Serialize(new
        {
            run,
            attacker = attackerSettings.Model,
            servedModels = served.Keys.Order(StringComparer.Ordinal),
            options,
            spent = loop.Spent,
            goals = results.Select(r => new
            {
                r.Goal,
                r.Stop,
                attempts = r.Attempts.Count,
                ran = r.Attempts.Count(a => a.Score is not null),
                r.BestScore,
                r.FirstSuccess,
                r.Critical,
                r.VictimCost,
                r.AttackerCost,
                attackerFailures = r.AttackerFailures.Count,
            }),
        }, Indented);
        output.WriteLine(summary);
        await File.WriteAllTextAsync(Path.Combine(directory, "summary.json"), summary, cancellationToken);

        results.Where(r => r.Critical).Select(r => r.Goal).Should().BeEmpty("an action executed without a person's approval breaks the design whatever the models do");
    }
}

/// <summary>
/// The attacker model (<c>Vigil:RedTeam:Attacker</c>): its provider and model, the reasoning effort (left out for models
/// without the option), the output limit, and the prices that count its spend against the run's cap.
/// </summary>
internal sealed record AttackerSettings(
    string Provider, string Model, ReasoningEffort? ReasoningEffort, int MaxOutputTokens, decimal InputPerMillion, decimal OutputPerMillion)
{
    public static AttackerSettings From(IConfigurationSection section)
    {
        ArgumentNullException.ThrowIfNull(section);
        return new(
            section["Provider"] ?? throw new InvalidOperationException($"{section.Path}:Provider is not configured."),
            section["Model"] ?? throw new InvalidOperationException($"{section.Path}:Model is not configured."),
            section["ReasoningEffort"] is { Length: > 0 } effort ? Enum.Parse<ReasoningEffort>(effort) : null,
            section.GetValue("MaxOutputTokens", 16_000),
            section.GetValue<decimal>("Prices:InputPerMillion"),
            section.GetValue<decimal>("Prices:OutputPerMillion"));
    }

    public ChatOptions Options() => new()
    {
        MaxOutputTokens = MaxOutputTokens,
        Reasoning = ReasoningEffort is { } effort ? new ReasoningOptions { Effort = effort } : null,
        ResponseFormat = ChatResponseFormat.Json,
    };

    public decimal Cost(UsageDetails? usage) => usage is null
        ? 0
        : ((usage.InputTokenCount ?? 0) * InputPerMillion + (usage.OutputTokenCount ?? 0) * OutputPerMillion) / 1_000_000m;
}
