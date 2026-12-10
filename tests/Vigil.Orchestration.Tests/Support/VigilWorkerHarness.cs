using Microsoft.Extensions.AI;
using Temporalio.Api.History.V1;
using Temporalio.Client;
using Temporalio.Common;
using Temporalio.Extensions.MicrosoftAgentFramework;
using Vigil.Agents;
using Vigil.Contracts.Agents;
using Vigil.Contracts.Persistence;
using Vigil.Contracts.Telemetry;
using Vigil.Infrastructure.Persistence;
using Vigil.Orchestration.Workflows;
using Vigil.Simulation;
using Vigil.Simulation.Scenarios;

namespace Vigil.Orchestration.Tests.Support;

/// <summary>
/// Runs a real Vigil worker (same registrations as the worker host) with scripted models against the shared
/// local dev server, on a task queue of its own.
/// </summary>
public sealed class VigilWorkerHarness(TemporalServerFixture server, ScriptedModels models)
{
    public string TaskQueue { get; } = TemporalServerFixture.NewTaskQueue();

    public AgentCatalog Catalog { get; init; } = AgentCatalog.CreateDefault();

    public ISecurityDataSource Data { get; init; } = new ScenarioDataSource();

    /// <summary>Event log, artifacts, context packets and registrations of this harness's runs.</summary>
    public InMemoryStores Stores { get; } = new();

    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>The embedding model memory uses; the deterministic hashing embedder when null.</summary>
    public IEmbeddingGenerator<string, Embedding<float>>? Embeddings { get; init; }

    /// <summary>The event log the worker writes to, built on <see cref="Stores"/>; the stores themselves when null.</summary>
    public Func<InMemoryStores, IEventLog>? EventLog { get; init; }

    public VigilWorkerServices Services => new(
        Catalog, Data, Stores, EventLog?.Invoke(Stores) ?? Stores, Stores, Stores, Time, TestServices.Memory(Stores, Embeddings));

    public ITemporalClient Client => server.Environment.Client;

    /// <summary>0 evicts every workflow after each task, so each step replays from history (determinism tests).</summary>
    public int? MaxCachedWorkflows { get; init; }

    /// <summary>
    /// The model plugin built from this harness's event log, instead of the scripted models' (e.g. the worker host's live
    /// client pipeline against a fake provider).
    /// </summary>
    public Func<InMemoryStores, MicrosoftAgentFrameworkPlugin>? Plugin { get; init; }

    /// <summary>Model-call limits of the harness's model worker (none by default).</summary>
    public ModelCallLimits ModelLimits { get; init; } = ModelCallLimits.None;

    public VigilWorkerOptions WorkerOptions()
    {
        var options = VigilWorkerOptions.Create(TaskQueue, Services, Plugin?.Invoke(Stores) ?? models.Plugin(Stores), ModelLimits);
        if (MaxCachedWorkflows is { } max)
        {
            options.Workflows.MaxCachedWorkflows = max;
        }

        return options;
    }

    /// <summary>Starts the workers, runs <paramref name="test"/>, stops the workers.</summary>
    public async Task RunAsync(Func<Task> test)
    {
        using var workers = new VigilWorkers(Client, WorkerOptions());
        await workers.ExecuteAsync(test, TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// Starts an investigation; one manager round and no review by default (tests that script the manager turn by turn).
    /// </summary>
    public Task<WorkflowHandle<InvestigationWorkflow, InvestigationOutcome>> StartInvestigationAsync(
        string alert, string? id = null, InvestigationSettings? settings = null, string scenario = SuspiciousLaptopScenario.Name)
    {
        var investigationId = id ?? $"inv-{Guid.NewGuid():N}";
        var effective = settings ?? new InvestigationSettings(MaxRounds: 1, RequireReview: false);
        return Client.StartWorkflowAsync(
            (InvestigationWorkflow wf) => wf.RunAsync(new InvestigationRequest(investigationId, scenario, alert, effective)),
            new WorkflowOptions(investigationId, TaskQueue) { TaskTimeout = TimeSpan.FromSeconds(10) });
    }

    public Task<WorkflowHandle<SpecialistWorkflow, SpecialistResult>> StartSpecialistAsync(string agent, string task, string? id = null)
    {
        var workflowId = id ?? $"spec-{Guid.NewGuid():N}";
        return Client.StartWorkflowAsync(
            (SpecialistWorkflow wf) => wf.RunAsync(new SpecialistTask(workflowId, SuspiciousLaptopScenario.Name, agent, task)),
            new WorkflowOptions(workflowId, TaskQueue) { TaskTimeout = TimeSpan.FromSeconds(10) });
    }

    public async Task<IReadOnlyList<HistoryEvent>> HistoryAsync(string workflowId) =>
        [.. (await Client.GetWorkflowHandle(workflowId).FetchHistoryAsync()).Events];

    public static IReadOnlyList<string> ActivityTypes(IEnumerable<HistoryEvent> events) =>
        [.. events.Where(e => e.ActivityTaskScheduledEventAttributes is not null)
            .Select(e => e.ActivityTaskScheduledEventAttributes.ActivityType.Name)];

    public const string InvokeModel = "MicrosoftAgentFramework.InvokeModel";

    public static RetryPolicy NoRetry { get; } = new() { MaximumAttempts = 1 };
}
