using Temporalio.Worker;
using Temporalio.Worker.Interceptors;
using Temporalio.Worker.Tuning;
using Vigil.Orchestration.Activities;
using Vigil.Orchestration.Interceptors;
using Vigil.Orchestration.Workflows;

namespace Vigil.Orchestration;

/// <summary>
/// Everything a Vigil workflow worker registers, in one place, so the worker host, the tests and the replayer cannot
/// drift apart. The MAF plugin (model clients) runs on the model worker (<see cref="VigilWorkerOptions"/>).
/// </summary>
public static class WorkerComponents
{
    public static IReadOnlyList<Type> Workflows { get; } = [typeof(InvestigationWorkflow), typeof(SpecialistWorkflow), typeof(MemoryCurationWorkflow)];

    /// <summary>Interceptors that affect workflow code (needed by the replayer too).</summary>
    public static IReadOnlyList<IWorkerInterceptor> WorkflowInterceptors() => [new InvestigationContextInterceptor()];

    /// <summary>All interceptors, outermost first: the investigation scope must be set before tool events are recorded.</summary>
    public static IReadOnlyList<IWorkerInterceptor> Interceptors(VigilWorkerServices services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return [new InvestigationContextInterceptor(), new ToolEventsInterceptor(services.Events, services.Time)];
    }

    /// <summary>Registers Vigil's workflows, activities and interceptors on plain worker options, with Poller Autoscaling.</summary>
    public static TemporalWorkerOptions AddVigil(this TemporalWorkerOptions options, VigilWorkerServices services)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(services);

        foreach (var workflow in Workflows)
        {
            options.AddWorkflow(workflow);
        }

        options.AddAllActivities(new AgentCatalogActivities(services.Catalog));
        options.AddAllActivities(new SecurityDataActivities(services));
        options.AddAllActivities(new InvestigationActivities(services));
        options.AddAllActivities(new ArtifactToolActivities(services));
        options.AddAllActivities(new ResponseActionActivities(services));
        options.AddAllActivities(new MemoryActivities(services.Memory, services));
        options.Interceptors = [.. options.Interceptors ?? [], .. Interceptors(services)];
        return options.UsePollerAutoscaling();
    }

    /// <summary>
    /// Poller Autoscaling for workflow-task and activity pollers, with Temporal's default bounds. Set
    /// explicitly: a self-hosted server does not enroll workers by default, and .NET otherwise keeps 5 fixed pollers.
    /// </summary>
    public static TemporalWorkerOptions UsePollerAutoscaling(this TemporalWorkerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.WorkflowTaskPollerBehavior = new PollerBehavior.Autoscaling();
        options.ActivityTaskPollerBehavior = new PollerBehavior.Autoscaling();
        return options;
    }
}
