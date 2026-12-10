extern alias worker;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Temporalio.Extensions.MicrosoftAgentFramework;
using Temporalio.Testing;
using Testcontainers.PostgreSql;
using Vigil.Agents;
using Vigil.Contracts.Memory;
using Vigil.Contracts.Persistence;
using Vigil.Infrastructure;
using Vigil.Infrastructure.Persistence;
using Vigil.Orchestration;
using Vigil.Orchestration.Memory;
using Vigil.Simulation;
using Vigil.Simulation.Models;
using worker::Vigil.Worker.Models;

[assembly: AssemblyFixture(typeof(Vigil.Api.Tests.Support.ApiWorld))]

namespace Vigil.Api.Tests.Support;

/// <summary>
/// Everything the API talks to, for the integration tests: PostgreSQL 18 (Testcontainers, migrated), a local Temporal dev
/// server, a Vigil worker in process (scripted models, PostgreSQL stores, MODEL_CALL events as in production) and the API
/// itself (<see cref="WebApplicationFactory{TEntryPoint}"/>) on the same database and task queue. Started once per
/// assembly; tests use their own investigation ids.
/// </summary>
public sealed class ApiWorld : IAsyncLifetime
{
    public const string Image = "pgvector/pgvector:0.8.7-pg18";

    /// <summary>The idle-stream heartbeat in this world (short, so the heartbeat test is quick).</summary>
    public static readonly TimeSpan Heartbeat = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Room for every connection pool of the world at its Npgsql default of 100: the worker's, the API's and a second API
    /// instance's (replica tests), above PostgreSQL's default of 100.
    /// </summary>
    public const int MaxConnections = 400;

    private readonly PostgreSqlContainer _database = new PostgreSqlBuilder(Image).WithCommand("-c", $"max_connections={MaxConnections}").Build();
    private readonly CancellationTokenSource _stop = new();
    private WorkflowEnvironment? _temporal;
    private ServiceProvider? _services;
    private VigilWorkers? _worker;
    private Task? _workerRun;

    public string TaskQueue { get; } = $"api-tests-{Guid.NewGuid():N}";

    public ApiHost Api { get; private set; } = null!;

    public IEventLog Events => _services!.GetRequiredService<IEventLog>();

    public IInvestigationStore Investigations => _services!.GetRequiredService<IInvestigationStore>();

    /// <summary>The worker's event log with commit times on the host clock (latency measurements).</summary>
    public TimedEventLog WorkerEvents { get; private set; } = null!;

    public NpgsqlDataSource Database => _services!.GetRequiredService<NpgsqlDataSource>();

    /// <summary>The database connection string, with its password (a data source strips it).</summary>
    public string ConnectionString => _database.GetConnectionString();

    public WorkflowEnvironment Temporal => _temporal!;

    public async ValueTask InitializeAsync()
    {
        var databaseStart = _database.StartAsync();
        _temporal = await WorkflowEnvironment.StartLocalAsync(new()
        {
            UI = false,
            DevServerOptions = new() { ExistingPath = TemporalCli(), LogLevel = "error" },
        });
        await databaseStart;

        _services = new ServiceCollection()
            .AddSingleton(NpgsqlDataSource.Create(_database.GetConnectionString()))
            .AddVigilStores()
            .BuildServiceProvider();
        await _services.MigrateVigilDatabaseAsync();

        var stores = _services.GetRequiredService<PostgresStores>();
        WorkerEvents = new TimedEventLog(stores);
        var services = new VigilWorkerServices(
            AgentCatalog.CreateDefault(), new ScenarioDataSource(), stores, WorkerEvents, stores, stores, TimeProvider.System,
            new MemoryServices(_services.GetRequiredService<IMemoryStore>(), new HashingEmbeddingGenerator(), new MemoryOptions(HashingEmbeddingGenerator.ModelId)));
        var client = ScenarioScripts.CreateClient();
        var plugin = new MicrosoftAgentFrameworkPlugin(new MicrosoftAgentFrameworkPluginOptions
        {
            ChatClients = new[] { AgentDefinitions.Models.Manager, AgentDefinitions.Models.Specialist, AgentDefinitions.Models.SubAgent }
                .ToDictionary(alias => alias, alias =>
                {
                    IChatClient recorded = new RecordingChatClient(client, WorkerEvents, TimeProvider.System, alias);
                    return (Func<IChatClient>)(() => recorded);
                }),
        });
        _worker = new VigilWorkers(_temporal.Client, VigilWorkerOptions.Create(TaskQueue, services, plugin));
        _workerRun = _worker.ExecuteAsync(_stop.Token);

        Api = new ApiHost(_database.GetConnectionString(), _temporal.Client.Connection.Options.TargetHost!, TaskQueue);
    }

    public async ValueTask DisposeAsync()
    {
        await Api.DisposeAsync();
        await _stop.CancelAsync();
        if (_workerRun is not null)
        {
            try
            {
                await _workerRun;
            }
            catch (OperationCanceledException)
            {
                // Stopped.
            }
        }

        _worker?.Dispose();
        if (_services is not null)
        {
            await _services.DisposeAsync();
        }

        if (_temporal is not null)
        {
            await _temporal.ShutdownAsync();
        }

        await _database.DisposeAsync();
        _stop.Dispose();
    }

    private static string? TemporalCli()
    {
        var executable = OperatingSystem.IsWindows() ? "temporal.exe" : "temporal";
        return (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(directory => Path.Combine(directory, executable))
            .FirstOrDefault(File.Exists);
    }
}

/// <summary>The API in process, connected to the world's database, Temporal server and task queue.</summary>
public sealed class ApiHost(string connectionString, string temporalAddress, string taskQueue) : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:vigildb", connectionString);
        builder.UseSetting("TEMPORAL_ADDRESS", temporalAddress);
        builder.UseSetting("Vigil:TaskQueue", taskQueue);
        builder.UseSetting("Vigil:Stream:HeartbeatSeconds", ApiWorld.Heartbeat.TotalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>A client acting as <paramref name="user"/> with <paramref name="roles"/> (dev identity headers).</summary>
    public HttpClient ClientFor(string user = "alice@soc.example", string roles = "analyst")
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Add("X-Vigil-User", user);
        client.DefaultRequestHeaders.Add("X-Vigil-Roles", roles);
        client.Timeout = TimeSpan.FromMinutes(5);
        return client;
    }
}
