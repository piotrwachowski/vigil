using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;
using Vigil.Infrastructure;

namespace Vigil.Orchestration.Tests.Support;

/// <summary>
/// PostgreSQL for the worker processes of the crash and replica tests (same image as the AppHost), migrated before any
/// worker starts, as the migration job does in a deployment. Persistence has to outlive a killed worker as it does in
/// production: evidence a tool stored before the crash is read back after it (grounding, <c>get_evidence</c>), which
/// per-process in-memory stores cannot do.
/// </summary>
public sealed class WorkerDatabase : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("pgvector/pgvector:0.8.7-pg18").Build();

    public string ConnectionString => _container.GetConnectionString();

    /// <summary>A new database on the same server, migrated unless <paramref name="migrate"/> is false (empty).</summary>
    public async Task<string> CreateDatabaseAsync(bool migrate = true, CancellationToken cancellationToken = default)
    {
        var name = $"vigil_{Guid.NewGuid():N}";
        await using (var dataSource = NpgsqlDataSource.Create(ConnectionString))
        await using (var command = dataSource.CreateCommand($"CREATE DATABASE {name}"))
        {
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        var connectionString = new NpgsqlConnectionStringBuilder(ConnectionString) { Database = name }.ConnectionString;
        if (migrate)
        {
            await MigrateAsync(connectionString, cancellationToken);
        }

        return connectionString;
    }

    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync();
        await MigrateAsync(ConnectionString, TestContext.Current.CancellationToken);
    }

    public ValueTask DisposeAsync() => _container.DisposeAsync();

    private static async Task MigrateAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await using var services = new ServiceCollection()
            .AddSingleton(dataSource)
            .AddVigilStores()
            .BuildServiceProvider();
        await services.MigrateVigilDatabaseAsync(cancellationToken);
    }
}
