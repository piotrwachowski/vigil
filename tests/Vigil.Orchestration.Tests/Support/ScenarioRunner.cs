using Microsoft.Extensions.AI;
using Temporalio.Api.History.V1;
using Temporalio.Client;
using Temporalio.Extensions.MicrosoftAgentFramework;
using Vigil.Agents;
using Vigil.Contracts.Agents;
using Vigil.Infrastructure.Persistence;
using Vigil.Orchestration.Workflows;
using Vigil.Simulation;
using Vigil.Simulation.Models;

namespace Vigil.Orchestration.Tests.Support;

/// <summary>
/// Runs a built-in scenario end to end on an in-process worker with the scenario scripts (the worker's scripted mode), with a
/// scripted analyst deciding the proposed actions and reviewing the report (default: approve everything, accept).
/// </summary>
public static class ScenarioRunner
{
    public sealed record Run(
        InvestigationOutcome Outcome,
        IReadOnlyList<HistoryEvent> History,
        IReadOnlyList<string> ChildWorkflowIds,
        InMemoryStores Stores);

    /// <summary>A worker as the worker host builds it in scripted mode: every model alias on <paramref name="client"/>.</summary>
    public static VigilWorkerOptions WorkerOptions(
        string taskQueue, IChatClient client, InMemoryStores stores, AgentCatalog? catalog = null, ModelCallLimits? limits = null)
        => VigilWorkerOptions.Create(taskQueue, TestServices.Create(catalog, stores), Plugin(client), limits);

    /// <summary>The MAF plugin with every model alias on <paramref name="client"/> (the worker host's scripted mode).</summary>
    public static MicrosoftAgentFrameworkPlugin Plugin(IChatClient client) => new(new MicrosoftAgentFrameworkPluginOptions
    {
        ChatClients = new[] { AgentDefinitions.Models.Manager, AgentDefinitions.Models.Specialist, AgentDefinitions.Models.SubAgent }
            .ToDictionary(alias => alias, _ => (Func<IChatClient>)(() => client)),
    });

    public static async Task<Run> RunAsync(
        TemporalServerFixture server, Scenario scenario, InvestigationSettings? settings = null, string? id = null, IChatClient? client = null,
        AgentCatalog? catalog = null, Analyst? analyst = null,
        Func<WorkflowHandle<InvestigationWorkflow, InvestigationOutcome>, InMemoryStores, Task<InvestigationOutcome>>? drive = null,
        ModelCallLimits? limits = null, string? memoryScope = null, InMemoryStores? stores = null)
    {
        client ??= ScenarioScripts.CreateClient();
        stores ??= new InMemoryStores();
        var taskQueue = TemporalServerFixture.NewTaskQueue();
        var investigationId = id ?? $"inv-{scenario.Name}-{Guid.NewGuid():N}";

        using var worker = new VigilWorkers(server.Environment.Client, WorkerOptions(taskQueue, client, stores, catalog, limits));

        Run? run = null;
        await worker.ExecuteAsync(async () =>
        {
            var request = new InvestigationRequest(investigationId, scenario.Name, scenario.Alert, settings, MemoryScope: memoryScope);
            var handle = await server.Environment.Client.StartWorkflowAsync(
                (InvestigationWorkflow wf) => wf.RunAsync(request),
                new WorkflowOptions(investigationId, taskQueue));
            var outcome = drive is null
                ? await (analyst ?? new Analyst()).AttendAsync(handle, TestContext.Current.CancellationToken)
                : await drive(handle, stores);
            var history = (await handle.FetchHistoryAsync()).Events.ToList();
            var children = history.Where(e => e.StartChildWorkflowExecutionInitiatedEventAttributes is not null)
                .Select(e => e.StartChildWorkflowExecutionInitiatedEventAttributes.WorkflowId).ToList();
            run = new Run(outcome, history, children, stores);
        }, TestContext.Current.CancellationToken);

        return run!;
    }
}
