using Temporalio.Testing;
using Vigil.Orchestration.Activities;

namespace Vigil.Orchestration.Tests;

public sealed class DiagnosticsActivitiesTests
{
    [Fact]
    public async Task Ping_echoes_the_message()
    {
        var environment = new ActivityEnvironment();

        var result = await environment.RunAsync(() => DiagnosticsActivities.Ping("worker"));

        result.Should().Be("pong: worker");
    }
}
