using System.Diagnostics;
using Npgsql;
using OpenTelemetry.Trace;
using Vigil.Infrastructure;
using Vigil.Infrastructure.Persistence;

var builder = Host.CreateApplicationBuilder(args);

builder.AddServiceDefaults();
builder.Services.ConfigureOpenTelemetryTracerProvider(tracing => tracing.AddSource(MigrationTelemetry.SourceName));
builder.AddVigilPersistence();

using var host = builder.Build();
await host.StartAsync();
var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Vigil.MigrationService");

using (var activity = MigrationTelemetry.Source.StartActivity("Migrate the Vigil database"))
{
    try
    {
        await host.Services.MigrateVigilDatabaseAsync(lifetime.ApplicationStopping);
        if (builder.Configuration["Vigil:Database:ApiPassword"] is { Length: > 0 } apiPassword)
        {
            await ApiDatabaseRole.EnsureAsync(host.Services.GetRequiredService<NpgsqlDataSource>(), apiPassword, lifetime.ApplicationStopping);
        }

        MigrationLog.UpToDate(logger);
    }
    catch (Exception e)
    {
        activity?.AddException(e);
        activity?.SetStatus(ActivityStatusCode.Error);
        MigrationLog.Failed(logger, e);
        await host.StopAsync();
        return 1;
    }
}

await host.StopAsync();
return 0;

internal static class MigrationTelemetry
{
    public const string SourceName = "Vigil.MigrationService";

    public static readonly ActivitySource Source = new(SourceName);
}

internal static partial class MigrationLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "The Vigil database is up to date.")]
    public static partial void UpToDate(ILogger logger);

    [LoggerMessage(Level = LogLevel.Critical, Message = "Migrating the Vigil database failed.")]
    public static partial void Failed(ILogger logger, Exception exception);
}
