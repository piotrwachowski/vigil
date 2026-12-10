using Vigil.Agents;
using Vigil.Contracts.Agents;
using Vigil.Orchestration.Tests.Support;

namespace Vigil.Orchestration.Tests;

/// <summary>
/// Investigation settings stay within fixed ranges. The API refuses values outside them; the workflow clamps them again, because a Temporal client can start it without the API.
/// </summary>
public sealed class InvestigationLimitsTests(TemporalServerFixture server)
{
    private static readonly InvestigationSettings Extreme = new(
        TokenBudget: 10_000_000,
        ModelCallBudget: -1,
        MaxTasksPerAgent: 0,
        MaxRounds: 100,
        ContinueAsNewAfterEvents: -5,
        ManagerIterationsPerRound: 1_000,
        MaxReviewCycles: 99,
        HumanSla: TimeSpan.FromSeconds(1),
        InformationTimeout: TimeSpan.FromDays(30));

    [Fact]
    public void The_defaults_and_the_values_the_tests_use_are_within_the_ranges_and_unchanged_by_clamping()
    {
        foreach (var settings in new[]
                 {
                     new InvestigationSettings(),
                     new InvestigationSettings(TokenBudget: 1, ModelCallBudget: 5, MaxRounds: 1, ContinueAsNewAfterEvents: 1, ManagerIterationsPerRound: 2,
                         RequireReview: false, MaxReviewCycles: 0, HumanSla: TimeSpan.FromMinutes(1), InformationTimeout: TimeSpan.FromDays(7)),
                 })
        {
            InvestigationLimits.Problems(settings).Should().BeEmpty();
            InvestigationLimits.Clamp(settings).Should().Be(settings);
        }
    }

    [Fact]
    public void Every_setting_outside_its_range_is_named_and_clamped_to_the_nearest_limit()
    {
        InvestigationLimits.Problems(Extreme).Keys.Should().BeEquivalentTo(
            "settings.tokenBudget", "settings.modelCallBudget", "settings.maxTasksPerAgent", "settings.maxRounds",
            "settings.continueAsNewAfterEvents", "settings.managerIterationsPerRound", "settings.maxReviewCycles", "settings.humanSla",
            "settings.informationTimeout");

        InvestigationLimits.Clamp(Extreme).Should().Be(new InvestigationSettings(
            TokenBudget: InvestigationLimits.MaxTokenBudget,
            ModelCallBudget: 1,
            MaxTasksPerAgent: 1,
            MaxRounds: InvestigationLimits.MaxRoundsLimit,
            ContinueAsNewAfterEvents: 0,
            ManagerIterationsPerRound: InvestigationLimits.MaxManagerIterationsPerRound,
            MaxReviewCycles: InvestigationLimits.MaxReviewCyclesLimit,
            HumanSla: InvestigationLimits.MinWait,
            InformationTimeout: InvestigationLimits.MaxWait));
    }

    [Fact]
    public async Task A_workflow_started_directly_with_an_oversized_budget_runs_within_the_limit()
    {
        var models = new ScriptedModels().On(AgentDefinitions.SocManager, Reply.Text("Nothing to delegate."));
        var harness = new VigilWorkerHarness(server, models);

        await harness.RunAsync(async () =>
        {
            var outcome = await (await harness.StartInvestigationAsync("EDR alert on LAPTOP-7.",
                settings: new InvestigationSettings(TokenBudget: 10_000_000, ModelCallBudget: 10_000, MaxRounds: 1, RequireReview: false))).GetResultAsync();

            outcome.State!.TokensLeft.Should().BeLessThanOrEqualTo(InvestigationLimits.MaxTokenBudget);
            outcome.State.ModelCallsLeft.Should().BeLessThan(InvestigationLimits.MaxModelCallBudget);
        });
    }
}
