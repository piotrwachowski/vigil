using Aspire.Hosting.Docker.Resources;
using Aspire.Hosting.Docker.Resources.ComposeNodes;
using Microsoft.Extensions.Configuration;
using Vigil.AppHost;

namespace Vigil.EndToEnd.Tests;

/// <summary>
/// <c>Vigil:Deploy:Replicas</c> sets <c>deploy.replicas</c> on the worker and the API in the Docker deployment; any other
/// service, or a count below one, is refused, and without the setting the Compose file is left as generated.
/// </summary>
public sealed class ComposeReplicasTests
{
    [Fact]
    public void The_worker_and_the_api_run_as_many_replicas_as_configured()
    {
        var file = File();

        ComposeReplicas.Apply(file, Settings(("worker", "3"), ("api", "2")));

        file.Services["worker"].Deploy!.Replicas.Should().Be(3);
        file.Services["api"].Deploy!.Replicas.Should().Be(2);
        file.Services["migrations"].Deploy.Should().BeNull("the migration job runs once");
        file.Services["postgres"].Deploy.Should().BeNull();
    }

    [Fact]
    public void Without_the_setting_the_compose_file_is_left_as_generated()
    {
        var file = File();

        ComposeReplicas.Apply(file, Settings());

        file.Services.Values.Should().OnlyContain(s => s.Deploy == null);
    }

    [Theory]
    [InlineData("migrations", "2", "only api and worker")]
    [InlineData("postgres", "2", "only api and worker")]
    [InlineData("temporal", "3", "only api and worker")]
    [InlineData("worker", "0", "at least 1")]
    [InlineData("api", "two", "at least 1")]
    public void Other_services_and_counts_below_one_are_refused(string service, string value, string message)
    {
        var apply = () => ComposeReplicas.Apply(File(), Settings((service, value)));

        apply.Should().Throw<InvalidOperationException>().WithMessage($"*{message}*");
    }

    private static ComposeFile File()
    {
        var file = new ComposeFile();
        foreach (var name in new[] { "postgres", "temporal", "migrations", "worker", "api" })
        {
            file.Services[name] = new Service { Name = name };
        }

        return file;
    }

    private static IConfiguration Settings(params (string Service, string Value)[] replicas) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(replicas.ToDictionary(r => $"{ComposeReplicas.Section}:{r.Service}", r => (string?)r.Value))
            .Build();
}
