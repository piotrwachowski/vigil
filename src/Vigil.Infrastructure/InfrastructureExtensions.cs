using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Vigil.Contracts.Memory;
using Vigil.Contracts.Persistence;
using Vigil.Infrastructure.Persistence;

namespace Vigil.Infrastructure;

public static class InfrastructureExtensions
{
    /// <summary>Name of the PostgreSQL database resource in the AppHost (and of its connection string).</summary>
    public const string DatabaseName = "vigildb";

    /// <summary>
    /// Registers the pooled Npgsql data source (<c>Aspire.Npgsql</c>: health check, tracing, metrics), an EF Core
    /// <see cref="VigilDbContext"/> on top of it, and the PostgreSQL stores behind every persistence port.
    /// </summary>
    public static TBuilder AddVigilPersistence<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.AddNpgsqlDataSource(DatabaseName);
        builder.Services.AddVigilStores();
        return builder;
    }

    /// <summary>
    /// The PostgreSQL <c>LISTEN</c> fan-out (<see cref="IEventNotifications"/>) as a hosted service. For processes that
    /// stream events to clients (the API); the worker only appends.
    /// </summary>
    public static IServiceCollection AddVigilEventNotifications(this IServiceCollection services)
    {
        services.AddSingleton<PostgresEventListener>();
        services.AddSingleton<IEventNotifications>(provider => provider.GetRequiredService<PostgresEventListener>());
        services.AddHostedService(provider => provider.GetRequiredService<PostgresEventListener>());
        return services;
    }

    /// <summary>The DbContext and stores over an already registered <see cref="NpgsqlDataSource"/>.</summary>
    public static IServiceCollection AddVigilStores(this IServiceCollection services)
    {
        // UseVector: the memory table's vector column (the EF model and migrations; the store passes vectors as text).
        services.AddDbContext<VigilDbContext>((provider, options) =>
            options.UseNpgsql(provider.GetRequiredService<NpgsqlDataSource>(), npgsql => npgsql.UseVector()));
        services.AddSingleton<PostgresStores>();
        services.AddSingleton<IInvestigationStore>(provider => provider.GetRequiredService<PostgresStores>());
        services.AddSingleton<IEventLog>(provider => provider.GetRequiredService<PostgresStores>());
        services.AddSingleton<IArtifactStore>(provider => provider.GetRequiredService<PostgresStores>());
        services.AddSingleton<IContextPacketStore>(provider => provider.GetRequiredService<PostgresStores>());
        services.AddSingleton<IAgentDefinitionStore>(provider => provider.GetRequiredService<PostgresStores>());
        services.AddSingleton<IMemoryStore, PostgresMemoryStore>();
        return services;
    }

    /// <summary>
    /// Applies pending migrations. Run it from one process at a time (the migration service, or a test's setup): with
    /// Npgsql, EF Core's migration lock ends with each migration's transaction, so concurrent runs can apply a migration
    /// twice.
    /// </summary>
    public static async Task MigrateVigilDatabaseAsync(this IServiceProvider services, CancellationToken cancellationToken = default)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<VigilDbContext>().Database.MigrateAsync(cancellationToken);
    }

    /// <summary>Throws when the database lacks a migration this build has, so a process never runs on an older schema.</summary>
    public static async Task EnsureVigilDatabaseMigratedAsync(this IServiceProvider services, CancellationToken cancellationToken = default)
    {
        await using var scope = services.CreateAsyncScope();
        var pending = (await scope.ServiceProvider.GetRequiredService<VigilDbContext>().Database.GetPendingMigrationsAsync(cancellationToken)).ToList();
        if (pending.Count > 0)
        {
            throw new InvalidOperationException(
                $"The Vigil database lacks {pending.Count} migration(s) ({string.Join(", ", pending)}). Run Vigil.MigrationService first.");
        }
    }
}
