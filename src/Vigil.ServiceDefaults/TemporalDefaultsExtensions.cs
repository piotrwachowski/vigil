using Microsoft.Extensions.Configuration;
using OpenTelemetry.Trace;
using Temporalio.Client;
using Temporalio.Extensions.OpenTelemetry;

namespace Microsoft.Extensions.Hosting;

/// <summary>Temporal client defaults shared by the API (client) and the worker.</summary>
public static class TemporalDefaultsExtensions
{
    /// <summary>Set by the AppHost (<c>WithTemporal</c> in <c>Vigil.AppHost/TemporalResources.cs</c>).</summary>
    public const string AddressKey = "TEMPORAL_ADDRESS";

    /// <inheritdoc cref="AddressKey"/>
    public const string NamespaceKey = "TEMPORAL_NAMESPACE";

    public const string DefaultAddress = "localhost:7233";
    public const string DefaultNamespace = "default";

    /// <summary>
    /// Builds client connect options from configuration and adds the OpenTelemetry tracing interceptor,
    /// so workflow starts, workflows and activities appear as spans linked to the calling request.
    /// </summary>
    public static TemporalClientConnectOptions CreateTemporalConnectOptions(this IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var address = configuration[AddressKey];
        var @namespace = configuration[NamespaceKey];

        return new TemporalClientConnectOptions(string.IsNullOrWhiteSpace(address) ? DefaultAddress : address)
        {
            Namespace = string.IsNullOrWhiteSpace(@namespace) ? DefaultNamespace : @namespace,
            Interceptors = [new TracingInterceptor()],
        };
    }

    /// <summary>Adds Temporal's client, workflow and activity activity sources to the tracer provider.</summary>
    public static TBuilder AddTemporalTracing<TBuilder>(this TBuilder builder) where TBuilder : IHostApplicationBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services.ConfigureOpenTelemetryTracerProvider(tracing => tracing.AddSource(
            TracingInterceptor.ClientSource.Name,
            TracingInterceptor.WorkflowsSource.Name,
            TracingInterceptor.ActivitiesSource.Name));

        return builder;
    }
}
