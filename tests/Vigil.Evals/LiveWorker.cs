using Microsoft.Extensions.Configuration;
using Temporalio.Extensions.MicrosoftAgentFramework;
using Vigil.Agents;
using Vigil.Contracts.Telemetry;
using Vigil.Infrastructure.Persistence;
using Vigil.Orchestration;
using Vigil.Orchestration.Memory;
using Vigil.Orchestration.Tests;
using Vigil.Simulation;
using Vigil.Worker.Models;

namespace Vigil.Evals;

/// <summary>
/// A Vigil worker on real models (<c>evals.settings.json</c> plus environment variables; the key is read from the
/// variable the settings name, never stored) and in-memory stores, against the test Temporal server. Model calls are
/// recorded as the worker host records them (<c>MODEL_CALL</c> with the served build and the cost from the worker's price
/// table), so an eval run knows which build it measured.
/// </summary>
internal sealed class LiveWorker : IDisposable
{
    private LiveWorker(ModelClientRegistry registry, VigilWorkers worker, string taskQueue, InMemoryStores stores)
    {
        Registry = registry;
        Worker = worker;
        TaskQueue = taskQueue;
        Stores = stores;
    }

    public ModelClientRegistry Registry { get; }

    public VigilWorkers Worker { get; }

    public string TaskQueue { get; }

    public InMemoryStores Stores { get; }

    public static IConfiguration Configuration() => new ConfigurationBuilder()
        .SetBasePath(AppContext.BaseDirectory)
        .AddJsonFile("evals.settings.json", optional: false)
        .AddEnvironmentVariables()
        .Build();

    public static LiveWorker Start(TemporalServerFixture server, ISecurityDataSource? data = null)
    {
        var stores = new InMemoryStores();

        // The worker's own price table (its appsettings.json is copied next to the test binaries).
        var pricing = ModelPricing.FromConfiguration(new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), optional: false)
            .Build());
        var registry = ModelClientRegistry.FromConfiguration(
            Configuration(), (alias, client) => new RecordingChatClient(client, stores, TimeProvider.System, alias, pricing));
        registry.Validate();

        var plugin = new MicrosoftAgentFrameworkPlugin(new MicrosoftAgentFrameworkPluginOptions
        {
            ChatClients = registry.Factories.ToDictionary(pair => pair.Key, pair => pair.Value),
        });
        var taskQueue = TemporalServerFixture.NewTaskQueue();
        // Memory on the in-memory store with the live embedding model; each trial gets its own scope (EvalSuiteTests).
        var (embeddings, memoryOptions) = MemoryEmbeddings.FromConfiguration(Configuration());
        var services = new VigilWorkerServices(
            AgentCatalog.CreateDefault(), data ?? new ScenarioDataSource(), stores, stores, stores, stores, TimeProvider.System,
            new MemoryServices(stores, embeddings, memoryOptions));
        var worker = new VigilWorkers(
            server.Environment.Client,
            VigilWorkerOptions.Create(taskQueue, services, plugin, ModelCallLimitsConfiguration.FromConfiguration(Configuration())));
        return new LiveWorker(registry, worker, taskQueue, stores);
    }

    public void Dispose() => Worker.Dispose();
}
