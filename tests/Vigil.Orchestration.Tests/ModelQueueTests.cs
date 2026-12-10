using Microsoft.Extensions.Configuration;
using Temporalio.Api.History.V1;
using Vigil.Contracts;
using Vigil.Orchestration.Agents;
using Vigil.Orchestration.Tests.Support;
using Vigil.Simulation.Scenarios;
using Vigil.Worker.Models;

namespace Vigil.Orchestration.Tests;

/// <summary>
/// Model calls run on their own task queue, named after the workflow queue, with a capped number of
/// attempts, and a queue-wide rate limit set on the model worker is enforced by the server.
/// </summary>
public sealed class ModelQueueTests(TemporalServerFixture server)
{
    [Fact]
    public async Task Model_calls_run_on_the_model_queue_with_capped_attempts_and_tools_stay_on_the_workflow_queue()
    {
        var run = await ScenarioRunner.RunAsync(server, SuspiciousLaptopScenario.Create());
        var histories = await HistoriesAsync(run);
        var workflowQueue = run.History[0].WorkflowExecutionStartedEventAttributes.TaskQueue.Name;

        var scheduled = histories.SelectMany(h => h).Select(e => e.ActivityTaskScheduledEventAttributes).Where(a => a is not null).ToList();
        var models = scheduled.Where(a => a.ActivityType.Name == VigilWorkerHarness.InvokeModel).ToList();
        var others = scheduled.Where(a => a.ActivityType.Name != VigilWorkerHarness.InvokeModel).ToList();

        histories.Should().HaveCountGreaterThan(1, "the investigation and its specialist children");
        models.Should().NotBeEmpty();
        models.Should().OnlyContain(a => a.TaskQueue.Name == TaskQueues.ModelsFor(workflowQueue) && a.RetryPolicy.MaximumAttempts == ModelCalls.MaximumAttempts);
        others.Should().NotBeEmpty().And.OnlyContain(a => a.TaskQueue.Name == workflowQueue);
    }

    [Fact]
    public async Task The_server_holds_model_calls_to_the_queue_rate_limit()
    {
        // This scenario makes about 28 model calls, about 9 per second without a limit. The server may dispatch calls in
        // pairs, so the test checks the average rate, not each gap.
        const double perSecond = 4;
        var run = await ScenarioRunner.RunAsync(server, SuspiciousLaptopScenario.Create(), limits: new ModelCallLimits(perSecond));

        var starts = StartTimes(await HistoriesAsync(run));
        var span = (starts[^1] - starts[0]).TotalSeconds;

        starts.Should().HaveCountGreaterThan(20);
        ((starts.Count - 1) / span).Should().BeLessThanOrEqualTo(perSecond, "the queue dispatches at most the configured rate");
    }

    [Fact]
    public void Limits_come_from_configuration_and_unset_means_no_limit()
    {
        ModelCallLimitsConfiguration.FromConfiguration(Configuration()).Should().Be(ModelCallLimits.None);
        ModelCallLimitsConfiguration.FromConfiguration(Configuration(("CallsPerSecond", "0.6"), ("MaxConcurrentCalls", "8")))
            .Should().Be(new ModelCallLimits(0.6, 8));
    }

    [Theory]
    [InlineData("CallsPerSecond", "0")]
    [InlineData("CallsPerSecond", "-1")]
    [InlineData("MaxConcurrentCalls", "0")]
    public void A_limit_that_is_not_positive_is_refused(string key, string value) =>
        FluentActions.Invoking(() => ModelCallLimitsConfiguration.FromConfiguration(Configuration((key, value))))
            .Should().Throw<InvalidOperationException>().WithMessage($"*{key}*");

    private static IConfiguration Configuration(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(
            values.ToDictionary(v => $"{ModelCallLimitsConfiguration.Section}:{v.Key}", v => (string?)v.Value)).Build();

    private async Task<List<IReadOnlyList<HistoryEvent>>> HistoriesAsync(ScenarioRunner.Run run)
    {
        var histories = new List<IReadOnlyList<HistoryEvent>> { run.History };
        foreach (var child in run.ChildWorkflowIds)
        {
            histories.Add([.. (await server.Environment.Client.GetWorkflowHandle(child).FetchHistoryAsync()).Events]);
        }

        return histories;
    }

    /// <summary>When each model activity was dispatched to a worker, in order, across all histories.</summary>
    private static List<DateTime> StartTimes(IEnumerable<IReadOnlyList<HistoryEvent>> histories) =>
        [.. histories.SelectMany(history =>
        {
            var models = history.Where(e => e.ActivityTaskScheduledEventAttributes?.ActivityType.Name == VigilWorkerHarness.InvokeModel)
                .Select(e => e.EventId).ToHashSet();
            return history.Where(e => e.ActivityTaskStartedEventAttributes is { } started && models.Contains(started.ScheduledEventId))
                .Select(e => e.EventTime.ToDateTime());
        }).Order()];
}
