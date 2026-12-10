using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Temporalio.Client;

namespace Vigil.AppHost;

/// <summary>
/// The Temporal CLI dev server (<c>temporalio/temporal</c>) as a plain container, in both <c>aspire run</c> and
/// <c>aspire deploy</c> (Docker Compose).
/// Services that reference Temporal get <c>TEMPORAL_ADDRESS</c> and <c>TEMPORAL_NAMESPACE</c> and start only after
/// the gRPC frontend answers a health check.
/// </summary>
internal static class TemporalResources
{
    public const string ResourceName = "temporal";

    public const string ImageTag = "1.10.1";

    public const string GrpcEndpointName = "grpc";
    public const string UiEndpointName = "ui";

    private const string Namespace = "default";

    /// <summary>Configuration flag that publishes the dev server's Web UI (off by default, in <c>aspire run</c> and in Docker).</summary>
    public const string PublishUiSetting = "Vigil:Temporal:PublishUi";

    public static IResourceBuilder<ContainerResource> Add(IDistributedApplicationBuilder builder)
    {
        // The dev server's Web UI has no authentication, no host check and no read-only mode: whoever reaches
        // it, also a web page through DNS rebinding, can start, signal, update and terminate workflows, bypassing the API.
        // The server runs headless unless Vigil:Temporal:PublishUi is true, in `aspire run` as in a Docker deployment.
        var withUi = string.Equals(builder.Configuration[PublishUiSetting], "true", StringComparison.OrdinalIgnoreCase);
        var container = builder.AddContainer(ResourceName, "temporalio/temporal", ImageTag)
            .WithArgs(withUi
                ? ["server", "start-dev", "--ip", "0.0.0.0", "--ui-ip", "0.0.0.0", "--namespace", Namespace]
                : ["server", "start-dev", "--ip", "0.0.0.0", "--headless", "--namespace", Namespace])
            .WithEndpoint(targetPort: 7233, name: GrpcEndpointName, scheme: "tcp");
        if (withUi)
        {
            container.WithHttpEndpoint(targetPort: 8233, name: UiEndpointName).WithExternalHttpEndpoints();
        }

        // Healthy only when the gRPC frontend answers, so the worker never starts against a booting server.
        var healthCheckKey = $"{ResourceName}_grpc_check";
        var grpc = container.GetEndpoint(GrpcEndpointName);
        builder.Services.AddHealthChecks().Add(new HealthCheckRegistration(
            healthCheckKey,
            _ => new TemporalGrpcHealthCheck(grpc),
            failureStatus: HealthStatus.Unhealthy,
            tags: null,
            timeout: TimeSpan.FromSeconds(5)));

        return container.WithHealthCheck(healthCheckKey);
    }

    /// <summary>Gives <paramref name="service"/> the Temporal connection settings and starts it after Temporal is healthy.</summary>
    public static IResourceBuilder<T> WithTemporal<T>(this IResourceBuilder<T> service, IResourceBuilder<ContainerResource> temporal)
        where T : IResourceWithEnvironment, IResourceWithWaitSupport
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(temporal);

        return service
            .WithEnvironment("TEMPORAL_ADDRESS", temporal.GetEndpoint(GrpcEndpointName).Property(EndpointProperty.HostAndPort))
            .WithEnvironment("TEMPORAL_NAMESPACE", Namespace)
            .WaitFor(temporal);
    }

    /// <summary>Connects to the allocated gRPC endpoint and calls Temporal's gRPC health service.</summary>
    private sealed class TemporalGrpcHealthCheck(EndpointReference endpoint) : IHealthCheck
    {
        private TemporalClient? _client;

        public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
        {
            try
            {
                _client ??= await TemporalClient.ConnectAsync(new TemporalClientConnectOptions($"{endpoint.Host}:{endpoint.Port}")
                {
                    Namespace = Namespace,
                });

                return await _client.Connection.CheckHealthAsync(options: new RpcOptions { CancellationToken = cancellationToken })
                    ? HealthCheckResult.Healthy()
                    : HealthCheckResult.Unhealthy("Temporal frontend reported not serving.");
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _client = null;
                return HealthCheckResult.Unhealthy("Temporal frontend not reachable.", exception);
            }
        }
    }
}
