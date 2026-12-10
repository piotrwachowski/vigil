using Temporalio.Worker.Tuning;
using Vigil.Infrastructure.Persistence;
using Vigil.Orchestration.Tests.Support;
using Vigil.Simulation.Models;

namespace Vigil.Orchestration.Tests;

/// <summary>
/// Both workers poll with Poller Autoscaling and Temporal's default bounds (minimum 1, initial 5,
/// maximum 100 for each poller type), also when the model queue is rate-limited.
/// </summary>
public sealed class PollerAutoscalingTests
{
    [Fact]
    public void Both_workers_use_poller_autoscaling_with_the_default_bounds()
    {
        var options = ScenarioRunner.WorkerOptions(
            TemporalServerFixture.NewTaskQueue(), ScenarioScripts.CreateClient(), new InMemoryStores(), limits: new ModelCallLimits(0.6, 8));

        foreach (var worker in new[] { options.Workflows, options.Models })
        {
            DefaultAutoscaling(worker.WorkflowTaskPollerBehavior);
            DefaultAutoscaling(worker.ActivityTaskPollerBehavior);
        }
    }

    private static void DefaultAutoscaling(PollerBehavior? behavior) =>
        behavior.Should().BeOfType<PollerBehavior.Autoscaling>().Which.Should().BeEquivalentTo(new { Minimum = 1, Initial = 5, Maximum = 100 });
}
