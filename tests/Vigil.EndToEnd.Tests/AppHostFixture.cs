using Aspire.Hosting;
using Aspire.Hosting.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Vigil.EndToEnd.Tests;

/// <summary>Starts the Vigil AppHost once for all smoke tests in the assembly.</summary>
public sealed class AppHostFixture : IAsyncLifetime
{
    /// <summary>First run pulls the Postgres and Temporal images and installs UI packages.</summary>
    public static readonly TimeSpan StartupTimeout = TimeSpan.FromMinutes(5);

    public static readonly IReadOnlyList<string> ResourceNames = ["postgres", "vigildb", "temporal", "worker", "api", "ui"];

    private DistributedApplication? _app;

    public DistributedApplication App => _app ?? throw new InvalidOperationException("The AppHost has not started.");

    public async ValueTask InitializeAsync()
    {
        using var timeout = new CancellationTokenSource(StartupTimeout);

        var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.Vigil_AppHost>(timeout.Token);
        builder.Services.AddLogging(logging =>
        {
            logging.SetMinimumLevel(LogLevel.Information);
            logging.AddFilter("Aspire.Hosting.Dcp", LogLevel.Warning);
            // Postgres/Temporal health probes fail while containers boot; that is expected noise.
            logging.AddFilter("Microsoft.Extensions.Diagnostics.HealthChecks", LogLevel.Critical);
        });

        _app = await builder.BuildAsync(timeout.Token);
        await _app.StartAsync(timeout.Token);
    }

    /// <summary>Temporal gRPC address (host:port) of the dev server container.</summary>
    public string TemporalAddress()
    {
        // Resource "temporal", endpoint "grpc" (Vigil.AppHost/TemporalResources.cs).
        var endpoint = App.GetEndpoint("temporal", "grpc");
        return $"{endpoint.Host}:{endpoint.Port}";
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }
    }
}
