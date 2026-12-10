using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Microsoft.Extensions.Logging.Abstractions;

namespace Vigil.EndToEnd.Tests;

/// <summary>
/// The AppHost model as `aspire deploy` (publish mode) and `aspire run` build it, without starting anything: a Docker
/// deployment runs Temporal headless with no Web UI endpoint and gives the API one analyst-only identity; `aspire run` keeps the local lead role; the Temporal UI is published only when asked for.
/// </summary>
public sealed class AppHostModelTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_docker_deployment_runs_temporal_headless_without_a_ui_endpoint_and_the_api_as_analyst_only()
    {
        using var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.Vigil_AppHost>(["--operation", "publish"], Ct);

        var temporal = builder.Resources.Single(r => r.Name == "temporal");
        (await ArgumentsAsync(temporal)).Should().Contain("--headless").And.NotContain("--ui-ip");
        temporal.Annotations.OfType<EndpointAnnotation>().Select(e => e.Name).Should().Equal("grpc");

        var api = builder.Resources.Single(r => r.Name == "api");
        var environment = await EnvironmentAsync(api);
        environment["Vigil__Auth__Mode"].Should().Be("Dev");
        environment["Vigil__Auth__DevRoles"].Should().Be("analyst");
    }

    [Fact]
    public async Task A_docker_deployment_gives_the_api_its_read_only_login()
    {
        using var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.Vigil_AppHost>(["--operation", "publish"], Ct);

        var api = await EnvironmentAsync(builder.Resources.Single(r => r.Name == "api"));
        api["ConnectionStrings__vigildb"].Should().Contain("Username=vigil_api").And.Contain("{api-db-password.value}")
            .And.NotContain("postgres-password", "the API never gets the superuser's password");
        (await EnvironmentAsync(builder.Resources.Single(r => r.Name == "migrations")))["Vigil__Database__ApiPassword"]
            .Should().Be("{api-db-password.value}", "the migration job creates the login with that password");
        (await EnvironmentAsync(builder.Resources.Single(r => r.Name == "worker"))).Should().NotContainKey("Vigil__Database__ApiPassword");

        // The Compose dashboard is not a public resource of the model; scripts/smoke-docker.ps1 checks its pinned image.
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Workers_and_the_api_start_only_after_the_migration_job_completed(bool publish)
    {
        using var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.Vigil_AppHost>(publish ? ["--operation", "publish"] : [], Ct);

        foreach (var name in new[] { "worker", "api" })
        {
            builder.Resources.Single(r => r.Name == name).Annotations.OfType<WaitAnnotation>()
                .Should().ContainSingle(w => w.Resource.Name == "migrations", name)
                .Which.WaitType.Should().Be(WaitType.WaitForCompletion, $"{name} replicas never migrate the database themselves");
        }

        builder.Resources.Single(r => r.Name == "migrations").Annotations.OfType<WaitAnnotation>()
            .Should().ContainSingle(w => w.Resource.Name == "vigildb").Which.WaitType.Should().Be(WaitType.WaitUntilHealthy);
    }

    [Fact]
    public async Task Aspire_run_runs_temporal_headless_too_and_keeps_the_local_lead_role()
    {
        // The dev server's UI has no authentication and no host check, so a web page could reach it by
        // DNS rebinding during development too.
        using var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.Vigil_AppHost>([], Ct);

        var temporal = builder.Resources.Single(r => r.Name == "temporal");
        (await ArgumentsAsync(temporal)).Should().Contain("--headless").And.NotContain("--ui-ip");
        temporal.Annotations.OfType<EndpointAnnotation>().Select(e => e.Name).Should().Equal("grpc");

        (await EnvironmentAsync(builder.Resources.Single(r => r.Name == "api")))["Vigil__Auth__DevRoles"]
            .Should().Be("analyst,lead");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_temporal_ui_is_published_only_when_asked_for(bool publish)
    {
        string[] args = publish ? ["--operation", "publish", "Vigil:Temporal:PublishUi=true"] : ["Vigil:Temporal:PublishUi=true"];
        using var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.Vigil_AppHost>(args, Ct);

        var temporal = builder.Resources.Single(r => r.Name == "temporal");
        (await ArgumentsAsync(temporal)).Should().Contain("--ui-ip").And.NotContain("--headless");
        temporal.Annotations.OfType<EndpointAnnotation>().Select(e => e.Name).Should().BeEquivalentTo("grpc", "ui");
    }

    // Values are read in publish context in both tests: references to endpoints stay
    // expressions instead of waiting for an allocation that never comes (nothing is started). The model itself was built
    // in the mode under test (`--operation publish` or none), which is what decides these values.
    private static async Task<IReadOnlyList<string>> ArgumentsAsync(IResource resource)
    {
        var configuration = await ExecutionConfigurationBuilder.Create(resource).WithArgumentsConfig()
            .BuildAsync(new(DistributedApplicationOperation.Publish), NullLogger.Instance, Ct);
        return [.. configuration.Arguments.Select(a => a.Value)];
    }

    private static async Task<Dictionary<string, string>> EnvironmentAsync(IResource resource)
    {
        var configuration = await ExecutionConfigurationBuilder.Create(resource).WithEnvironmentVariablesConfig()
            .BuildAsync(new(DistributedApplicationOperation.Publish), NullLogger.Instance, Ct);
        return configuration.EnvironmentVariables.ToDictionary();
    }
}
