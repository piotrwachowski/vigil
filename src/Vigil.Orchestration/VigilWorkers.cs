using Temporalio.Common;
using Temporalio.Worker;
using Vigil.Contracts;

namespace Vigil.Orchestration;

/// <summary>
/// Limits on model calls for all workers of a model queue together, sized from the provider's quota; unset
/// means no limit (scripted models).
/// </summary>
/// <param name="CallsPerSecond">Queue-wide model calls per second, enforced by the Temporal server.</param>
/// <param name="MaxConcurrentCalls">Model calls running at once in one worker.</param>
public sealed record ModelCallLimits(double? CallsPerSecond = null, int? MaxConcurrentCalls = null)
{
    public static ModelCallLimits None { get; } = new();
}

/// <summary>
/// A Worker Deployment Version: the deployment's name and this build's id. Both workers of a process run under
/// it, Pinned by default, so an investigation, its specialists, their tools and model calls finish on the build they
/// started on. Without one, workers run unversioned.
/// </summary>
public sealed record VigilDeployment(string Name, string BuildId)
{
    public const string DefaultName = "vigil";

    /// <summary>
    /// Pinned is the workers' default behavior, not an attribute on the workflow types: the server rejects a behavior
    /// sent by an unversioned worker, and Vigil also runs unversioned (development, most tests).
    /// </summary>
    public WorkerDeploymentOptions Options()
    {
        if (string.IsNullOrWhiteSpace(Name) || Name.Contains('.', StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Deployment name '{Name}' must be non-empty and contain no '.'.");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(BuildId);
        return new WorkerDeploymentOptions(new WorkerDeploymentVersion(Name, BuildId), useWorkerVersioning: true)
        {
            DefaultVersioningBehavior = VersioningBehavior.Pinned,
        };
    }
}

/// <summary>
/// The two workers of a Vigil deployment, built in one place so the worker host and every test register the same:
/// workflows and tool activities on the workflow queue, the MAF plugin's model activity on the model queue
/// (<see cref="TaskQueues.ModelsFor"/>) with the model-call limits.
/// </summary>
public sealed record VigilWorkerOptions(TemporalWorkerOptions Workflows, TemporalWorkerOptions Models)
{
    public static VigilWorkerOptions Create(
        string taskQueue, VigilWorkerServices services, ITemporalWorkerPlugin models, ModelCallLimits? limits = null,
        VigilDeployment? deployment = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskQueue);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(models);

        var options = new VigilWorkerOptions(
            new TemporalWorkerOptions(taskQueue).AddVigil(services), ModelWorker(taskQueue, services, models, limits));
        if (deployment is not null)
        {
            options.Workflows.DeploymentOptions = deployment.Options();
            options.Models.DeploymentOptions = deployment.Options();
        }

        return options;
    }

    /// <summary>The model worker alone (a process that scales model calls separately would run only this one).</summary>
    public static TemporalWorkerOptions ModelWorker(
        string taskQueue, VigilWorkerServices services, ITemporalWorkerPlugin models, ModelCallLimits? limits = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskQueue);
        return new TemporalWorkerOptions(TaskQueues.ModelsFor(taskQueue)).AddModelCalls(services, models, limits);
    }
}

/// <summary>Registrations of the model worker, for plain worker options and the hosted worker alike.</summary>
public static class ModelWorkerComponents
{
    /// <summary>
    /// The MAF plugin (model activity), the interceptors (investigation scope for model-call events), the limits and
    /// Poller Autoscaling.
    /// The options' task queue must be the model queue.
    /// </summary>
    public static TemporalWorkerOptions AddModelCalls(
        this TemporalWorkerOptions options, VigilWorkerServices services, ITemporalWorkerPlugin models, ModelCallLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(models);

        options.Plugins = [.. options.Plugins ?? [], models];
        options.Interceptors = [.. options.Interceptors ?? [], .. WorkerComponents.Interceptors(services)];
        if (limits?.CallsPerSecond is { } perSecond)
        {
            // Enforced by the server for the whole queue, so it holds across every model worker. Eager execution cannot
            // bypass it: it only applies to activities on the workflow's own queue.
            options.MaxTaskQueueActivitiesPerSecond = perSecond;
        }

        if (limits?.MaxConcurrentCalls is { } concurrent)
        {
            options.MaxConcurrentActivities = concurrent;
        }

        // Pollers never exceed the free slots; with a queue rate limit the rate alone sets the pace.
        return options.UsePollerAutoscaling();
    }
}

/// <summary>Runs the workers of <see cref="VigilWorkerOptions"/> together: started and stopped as one.</summary>
public sealed class VigilWorkers : IDisposable
{
    public VigilWorkers(IWorkerClient client, VigilWorkerOptions options)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(options);
        Workflows = new TemporalWorker(client, options.Workflows);
        try
        {
            Models = new TemporalWorker(client, options.Models);
        }
        catch
        {
            Workflows.Dispose();
            throw;
        }
    }

    public TemporalWorker Workflows { get; }

    public TemporalWorker Models { get; }

    /// <summary>Runs both workers until <paramref name="run"/> completes (or a worker fails), then stops them.</summary>
    public Task ExecuteAsync(Func<Task> run, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(run);
        return Workflows.ExecuteAsync(() => Models.ExecuteAsync(run, cancellationToken), cancellationToken);
    }

    /// <summary>Runs both workers until <paramref name="cancellationToken"/> is cancelled (or a worker fails).</summary>
    public Task ExecuteAsync(CancellationToken cancellationToken) =>
        Task.WhenAll(Workflows.ExecuteAsync(cancellationToken), Models.ExecuteAsync(cancellationToken));

    public void Dispose()
    {
        Models.Dispose();
        Workflows.Dispose();
    }
}
