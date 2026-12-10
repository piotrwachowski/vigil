using Npgsql;

namespace Vigil.Infrastructure.Persistence;

/// <summary>
/// The API's own database login: it only reads (the API never writes the database; every
/// command goes through Temporal) and listens for event notifications, so a compromised API cannot change the event log,
/// the evidence or memory. The worker, which owns the schema and runs the migrations, creates it at startup.
/// </summary>
/// <remarks>
/// Grants: <c>CONNECT</c> on the database, <c>USAGE</c> on schema <c>public</c>, <c>SELECT</c> on every
/// table, and the same <c>SELECT</c> by default on tables the migrating role creates later (<c>ALTER DEFAULT
/// PRIVILEGES</c> applies to objects created by the role that runs it). <c>LISTEN</c> needs no privilege. The password is
/// quoted by the server (<c>format('%L')</c>), never spliced into the SQL text.
/// </remarks>
public static class ApiDatabaseRole
{
    /// <summary>The API's login role.</summary>
    public const string Name = "vigil_api";

    /// <summary>Creates the role or brings it up to date (password, grants); safe to repeat and to run from several workers.</summary>
    public static async Task EnsureAsync(NpgsqlDataSource dataSource, string password, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        ArgumentException.ThrowIfNullOrWhiteSpace(password);

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        async Task<object?> ScalarAsync(string sql, params object[] parameters)
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            foreach (var parameter in parameters)
            {
                command.Parameters.Add(new NpgsqlParameter { Value = parameter });
            }

            return await command.ExecuteScalarAsync(cancellationToken);
        }

        async Task ExecuteAsync(string sql)
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        // Roles are cluster-wide and CREATE ROLE has no IF NOT EXISTS: one worker at a time.
        await ScalarAsync("SELECT pg_advisory_xact_lock(hashtext('vigil_api_role'))");
        if (await ScalarAsync("SELECT 1 FROM pg_roles WHERE rolname = $1", Name) is null)
        {
            await ExecuteAsync($"CREATE ROLE {Name} LOGIN");
        }

        await ExecuteAsync((string)(await ScalarAsync(
            $"SELECT format('ALTER ROLE {Name} WITH LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS PASSWORD %L', $1::text)",
            password))!);
        await ExecuteAsync((string)(await ScalarAsync($"SELECT format('GRANT CONNECT ON DATABASE %I TO {Name}', current_database())"))!);
        await ExecuteAsync($"GRANT USAGE ON SCHEMA public TO {Name}");
        await ExecuteAsync($"GRANT SELECT ON ALL TABLES IN SCHEMA public TO {Name}");
        await ExecuteAsync($"ALTER DEFAULT PRIVILEGES IN SCHEMA public GRANT SELECT ON TABLES TO {Name}");
        await transaction.CommitAsync(cancellationToken);
    }
}
