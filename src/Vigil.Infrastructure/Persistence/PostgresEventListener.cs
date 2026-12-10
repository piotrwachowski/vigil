using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Vigil.Contracts.Persistence;

namespace Vigil.Infrastructure.Persistence;

/// <summary>
/// Listens on <see cref="PostgresStores.EventChannel"/> with one dedicated connection and signals subscribers through
/// an <see cref="EventSignalHub"/> (fan-out: one database connection, any number of SSE clients). After every
/// (re)connection it signals everyone, so subscribers re-read the log and nothing appended while it was disconnected is
/// missed. Subscribers also re-read on their heartbeat timeout, which bounds the damage of a lost notification.
/// </summary>
public sealed partial class PostgresEventListener(NpgsqlDataSource dataSource, ILogger<PostgresEventListener> logger)
    : BackgroundService, IEventNotifications
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);
    private readonly EventSignalHub _hub = new();

    /// <summary>True while a <c>LISTEN</c> connection is open.</summary>
    public bool Listening { get; private set; }

    public IEventSubscription Subscribe(string? investigationId) => _hub.Subscribe(investigationId);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var connection = await dataSource.OpenConnectionAsync(stoppingToken);
                connection.Notification += (_, e) => _hub.Publish(e.Payload);
                await using (var listen = new NpgsqlCommand($"LISTEN {PostgresStores.EventChannel}", connection))
                {
                    await listen.ExecuteNonQueryAsync(stoppingToken);
                }

                Listening = true;
                _hub.PublishAll();
                while (!stoppingToken.IsCancellationRequested)
                {
                    await connection.WaitAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception) when (exception is NpgsqlException or System.Net.Sockets.SocketException or IOException or InvalidOperationException)
            {
                LogListenFailed(exception);
            }
            finally
            {
                Listening = false;
            }

            _hub.PublishAll();
            await Task.Delay(RetryDelay, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Listening for event notifications failed; reconnecting.")]
    private partial void LogListenFailed(Exception exception);
}
