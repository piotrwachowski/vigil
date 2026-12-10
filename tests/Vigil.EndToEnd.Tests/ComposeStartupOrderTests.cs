using Aspire.Hosting.Docker.Resources;
using Aspire.Hosting.Docker.Resources.ComposeNodes;
using Vigil.AppHost;

namespace Vigil.EndToEnd.Tests;

/// <summary>
/// The Docker deployment starts a service only when the PostgreSQL and Temporal it depends on are healthy, not merely
/// started: the migration job migrates the database on start and would otherwise race it and fail.
/// </summary>
public sealed class ComposeStartupOrderTests
{
    [Fact]
    public void Postgres_and_temporal_get_a_healthcheck_and_their_dependents_wait_until_they_are_healthy()
    {
        var file = new ComposeFile();
        file.Services["postgres"] = new Service { Name = "postgres" };
        file.Services["temporal"] = new Service { Name = "temporal" };
        file.Services["worker"] = Dependent("worker", "postgres", "temporal");
        file.Services["api"] = Dependent("api", "postgres", "temporal");
        file.Services["ui"] = Dependent("ui", "api");

        ComposeStartupOrder.Apply(file);

        file.Services["postgres"].Healthcheck!.Test.Should().ContainInOrder("CMD", "pg_isready");
        file.Services["temporal"].Healthcheck!.Test.Should().ContainInOrder("CMD", "temporal", "operator", "cluster", "health");
        foreach (var name in new[] { "worker", "api" })
        {
            file.Services[name].DependsOn.Values.Select(d => d.Condition).Should().AllBe(ComposeStartupOrder.Healthy, name);
        }

        file.Services["ui"].DependsOn["api"].Condition.Should().Be("service_started", "other dependencies are left as generated");
        file.Services["worker"].Healthcheck.Should().BeNull();
    }

    private static Service Dependent(string name, params string[] dependencies)
    {
        var service = new Service { Name = name };
        foreach (var dependency in dependencies)
        {
            service.DependsOn[dependency] = new ServiceDependency { Condition = "service_started" };
        }

        return service;
    }
}
