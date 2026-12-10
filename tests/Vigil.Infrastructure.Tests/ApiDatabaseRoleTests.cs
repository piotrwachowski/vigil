using Npgsql;
using Vigil.Infrastructure.Persistence;

namespace Vigil.Infrastructure.Tests;

/// <summary>
/// The API's own login reads every table, including tables a later migration adds, and listens for event notifications, but cannot insert, update, delete or create anything. Created by the worker; safe
/// to repeat; the password is quoted by the server.
/// </summary>
public sealed class ApiDatabaseRoleTests(PostgresFixture db)
{
    private const string Password = "it's a \"tricky\"; pass--word";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_api_login_reads_and_listens_but_cannot_change_anything()
    {
        await using var owner = NpgsqlDataSource.Create(db.ConnectionString);
        await ApiDatabaseRole.EnsureAsync(owner, Password, Ct);
        await ApiDatabaseRole.EnsureAsync(owner, Password, Ct);
        await using (var later = owner.CreateCommand("CREATE TABLE IF NOT EXISTS added_by_a_later_migration (id int)"))
        {
            await later.ExecuteNonQueryAsync(Ct);
        }

        await using var api = await OpenAsApiAsync();

        foreach (var table in new[] { "investigations", "investigation_events", "artifacts", "context_packets", "agent_definitions", "memory_items",
                     "added_by_a_later_migration" })
        {
            await using var read = new NpgsqlCommand($"SELECT count(*) FROM {table}", api);
            (await read.ExecuteScalarAsync(Ct)).Should().BeOfType<long>($"the API reads {table}");
        }

        await using (var listen = new NpgsqlCommand($"LISTEN {PostgresStores.EventChannel}", api))
        {
            await listen.ExecuteNonQueryAsync(Ct);
        }

        foreach (var write in new[]
                 {
                     "INSERT INTO investigations (id) VALUES ('forged')",
                     "UPDATE investigation_events SET payload = '{}'",
                     "DELETE FROM memory_items",
                     "TRUNCATE artifacts",
                     "CREATE TABLE planted (id int)",
                 })
        {
            await using var command = new NpgsqlCommand(write, api);
            var refused = await FluentActions.Awaiting(() => command.ExecuteNonQueryAsync(Ct)).Should().ThrowAsync<PostgresException>();
            refused.Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege, write);
        }
    }

    [Fact]
    public async Task A_wrong_password_is_refused()
    {
        await using var owner = NpgsqlDataSource.Create(db.ConnectionString);
        await ApiDatabaseRole.EnsureAsync(owner, Password, Ct);

        var open = () => OpenAsApiAsync("not-the-password");

        (await open.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.InvalidPassword);
    }

    private async Task<NpgsqlConnection> OpenAsApiAsync(string password = Password)
    {
        var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(db.ConnectionString)
        {
            Username = ApiDatabaseRole.Name,
            Password = password,
            Pooling = false,
        }.ConnectionString);
        await connection.OpenAsync(Ct);
        return connection;
    }
}
