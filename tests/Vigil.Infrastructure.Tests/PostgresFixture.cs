using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;

[assembly: AssemblyFixture(typeof(Vigil.Infrastructure.Tests.PostgresFixture))]

namespace Vigil.Infrastructure.Tests;

/// <summary>One PostgreSQL 18 + pgvector container for the assembly, migrated from empty by the Vigil migrations.</summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    /// <summary>Same image as the AppHost.</summary>
    public const string Image = "pgvector/pgvector:0.8.7-pg18";

    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder(Image).Build();
    private ServiceProvider? _services;

    public IServiceProvider Services => _services ?? throw new InvalidOperationException("Not started.");

    public string ConnectionString => _container.GetConnectionString();

    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync();
        _services = new ServiceCollection()
            .AddSingleton(NpgsqlDataSource.Create(_container.GetConnectionString()))
            .AddVigilStores()
            .BuildServiceProvider();
        await _services.MigrateVigilDatabaseAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_services is not null)
        {
            await _services.DisposeAsync();
        }

        await _container.DisposeAsync();
    }

    public T Get<T>()
        where T : notnull => Services.GetRequiredService<T>();
}
