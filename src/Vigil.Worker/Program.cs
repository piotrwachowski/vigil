using Microsoft.Extensions.AI;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Temporalio.Extensions.Hosting;
using Temporalio.Extensions.MicrosoftAgentFramework;
using Vigil.Agents;
using Vigil.Contracts;
using Vigil.Contracts.Agents;
using Vigil.Contracts.Memory;
using Vigil.Contracts.Persistence;
using Vigil.Contracts.Telemetry;
using Vigil.Infrastructure;
using Vigil.Infrastructure.Persistence;
using Vigil.Orchestration;
using Vigil.Orchestration.Activities;
using Vigil.Orchestration.Memory;
using Vigil.Simulation;
using Vigil.Worker;
using Vigil.Worker.Models;

var builder = Host.CreateApplicationBuilder(args);

builder.AddServiceDefaults();
builder.AddTemporalTracing();
builder.Services.ConfigureOpenTelemetryTracerProvider(tracing => tracing.AddSource(ModelClientRegistry.TelemetrySourceName));
// MEAI's GenAI metrics (same name as the source) and Vigil's token and cost counters.
builder.Services.ConfigureOpenTelemetryMeterProvider(metrics => metrics.AddMeter(ModelClientRegistry.TelemetrySourceName, ModelUsageMetrics.MeterName));
builder.Services.AddSingleton<ModelUsageMetrics>();

// Persistence: PostgreSQL (default) or, explicitly, in-memory for the credential-free demo and the crash harness.
var inMemory = string.Equals(builder.Configuration["Vigil:Persistence:Mode"], "InMemory", StringComparison.OrdinalIgnoreCase);
if (inMemory)
{
    var stores = new InMemoryStores();
    builder.Services.AddSingleton<IInvestigationStore>(stores);
    builder.Services.AddSingleton<IEventLog>(stores);
    builder.Services.AddSingleton<IArtifactStore>(stores);
    builder.Services.AddSingleton<IContextPacketStore>(stores);
    builder.Services.AddSingleton<IAgentDefinitionStore>(stores);
    builder.Services.AddSingleton<IMemoryStore>(stores);
}
else
{
    builder.AddVigilPersistence();
}

// Agent catalog with optional placement overrides, e.g. Vigil:Agents:Placement:threat_intel = InWorkflow.
var placement = builder.Configuration.GetSection("Vigil:Agents:Placement").GetChildren()
    .ToDictionary(entry => entry.Key, entry => Enum.Parse<AgentPlacement>(entry.Value!, ignoreCase: true), StringComparer.Ordinal);
builder.Services.AddSingleton(AgentCatalog.CreateDefault(placement));
// An explicit instance: the DI container would pick the IEnumerable<Scenario> constructor and inject an empty list.
builder.Services.AddSingleton<ISecurityDataSource>(new ScenarioDataSource());
builder.Services.AddSingleton(TimeProvider.System);
// Persistent memory: the embedding model follows Vigil:Models:Mode (deterministic hashing when scripted).
var (embeddings, memoryOptions) = MemoryEmbeddings.FromConfiguration(builder.Configuration);
builder.Services.AddSingleton(provider => new VigilWorkerServices(
    provider.GetRequiredService<AgentCatalog>(),
    provider.GetRequiredService<ISecurityDataSource>(),
    provider.GetRequiredService<IInvestigationStore>(),
    provider.GetRequiredService<IEventLog>(),
    provider.GetRequiredService<IArtifactStore>(),
    provider.GetRequiredService<IContextPacketStore>(),
    provider.GetRequiredService<TimeProvider>(),
    new MemoryServices(provider.GetRequiredService<IMemoryStore>(), embeddings, memoryOptions)));

// Model clients per alias (Scripted by default; Live needs provider configuration). Fails fast on a bad pipeline.
ModelClientRegistry.FromConfiguration(builder.Configuration).Validate();

// Runs before the Temporal worker starts polling: check the database schema, publish the agent catalog.
builder.Services.AddHostedService(provider => new StartupTasks(provider, !inMemory));

var temporalOptions = builder.Configuration.CreateTemporalConnectOptions();
var taskQueue = builder.Configuration["Vigil:TaskQueue"] ?? TaskQueues.Investigations;
var spyFile = builder.Configuration["Vigil:Models:Scripted:SpyFile"];
var modelLimits = ModelCallLimitsConfiguration.FromConfiguration(builder.Configuration);
var pricing = ModelPricing.FromConfiguration(builder.Configuration);
var deployment = VigilDeploymentConfiguration.FromConfiguration(builder.Configuration);

// Two workers: workflows and tools on the workflow queue; model calls on their own queue, rate-limited.
AddWorker(taskQueue)
    .AddStaticActivities(typeof(DiagnosticsActivities))
    .ConfigureOptions()
    .Configure<IServiceProvider>((options, provider) =>
    {
        options.ClientOptions = temporalOptions;
        options.AddVigil(provider.GetRequiredService<VigilWorkerServices>());
    });

AddWorker(TaskQueues.ModelsFor(taskQueue))
    .ConfigureOptions()
    .Configure<IServiceProvider>((options, provider) =>
    {
        var services = provider.GetRequiredService<VigilWorkerServices>();
        var usage = provider.GetRequiredService<ModelUsageMetrics>();
        var models = ModelClientRegistry.FromConfiguration(builder.Configuration, (alias, client) =>
        {
            IChatClient recorded = new RecordingChatClient(client, services.Events, services.Time, alias, pricing, usage);
            return string.IsNullOrWhiteSpace(spyFile) ? recorded : new ActivitySpyChatClient(recorded, spyFile);
        });
        var plugin = new MicrosoftAgentFrameworkPlugin(new MicrosoftAgentFrameworkPluginOptions
        {
            ChatClients = models.Factories.ToDictionary(pair => pair.Key, pair => pair.Value),
        });

        options.ClientOptions = temporalOptions;
        options.AddModelCalls(services, plugin, modelLimits);
    });

var host = builder.Build();
if (ReferenceEquals(pricing, ModelPricing.None)
    && string.Equals(builder.Configuration["Vigil:Models:Mode"], ModelClientRegistry.LiveMode, StringComparison.OrdinalIgnoreCase))
{
    // appsettings.json is read from the content root (the working directory): a worker started elsewhere has no prices.
    ModelPricingLog.NoPrices(host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Vigil.Worker.Models"),
        ModelPricing.Section, builder.Environment.ContentRootPath);
}

await host.RunAsync();

// A versioned worker is registered with its deployment version (the hosting extension keys hosted workers by task queue
// and version, and refuses options whose version differs from the registration's).
ITemporalWorkerServiceOptionsBuilder AddWorker(string queue) => deployment is null
    ? builder.Services.AddHostedTemporalWorker(queue)
    : builder.Services.AddHostedTemporalWorker(queue, deployment.Options());
