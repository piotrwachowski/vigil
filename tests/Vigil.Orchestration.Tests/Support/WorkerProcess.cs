using System.Collections.Concurrent;
using System.Diagnostics;
using Temporalio.Api.Enums.V1;
using Temporalio.Api.TaskQueue.V1;
using Temporalio.Api.WorkflowService.V1;
using Temporalio.Client;
using Temporalio.Exceptions;

namespace Vigil.Orchestration.Tests.Support;

/// <summary>
/// The real <c>Vigil.Worker</c> as a separate OS process (scripted models), so a test can kill it like a crash:
/// no graceful shutdown, in-flight activities and workflow tasks are lost mid-way.
/// </summary>
public sealed class WorkerProcess : IDisposable
{
    private readonly Process _process;
    private readonly ConcurrentQueue<string> _output = new();

    private WorkerProcess(Process process)
    {
        _process = process;
        _process.OutputDataReceived += (_, e) => Keep(e.Data);
        _process.ErrorDataReceived += (_, e) => Keep(e.Data);
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
        Live.TryAdd(this, 0);
    }

    public int Id => _process.Id;

    public bool HasExited => _process.HasExited;

    /// <summary>The last lines the worker wrote (for failure messages).</summary>
    public string RecentOutput => string.Join(System.Environment.NewLine, _output);

    /// <summary>The identity Temporal records for this worker's tasks starts with this (<c>pid@host</c>).</summary>
    public string IdentityPrefix => $"{_process.Id}@";

    /// <param name="connectionString">PostgreSQL for the worker's stores; <c>null</c> for in-memory stores (lost with the process).</param>
    /// <param name="settings">More configuration as environment variables (e.g. <c>Vigil__Models__RateLimit__CallsPerSecond</c>).</param>
    public static WorkerProcess Start(
        string temporalAddress, string taskQueue, string spyFile, int modelDelayMs, string? connectionString = null,
        IReadOnlyDictionary<string, string>? settings = null)
    {
        var startInfo = new ProcessStartInfo("dotnet", [ProjectAssembly("Vigil.Worker")])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(ProjectAssembly("Vigil.Worker"))!,
        };
        startInfo.Environment["DOTNET_ENVIRONMENT"] = "Development";
        startInfo.Environment["TEMPORAL_ADDRESS"] = temporalAddress;
        startInfo.Environment["TEMPORAL_NAMESPACE"] = "default";
        startInfo.Environment["Vigil__TaskQueue"] = taskQueue;
        startInfo.Environment["Vigil__Models__Mode"] = "Scripted";
        if (connectionString is null)
        {
            startInfo.Environment["Vigil__Persistence__Mode"] = "InMemory";
        }
        else
        {
            startInfo.Environment["ConnectionStrings__vigildb"] = connectionString;
        }

        startInfo.Environment["Vigil__Models__Scripted__DelayMs"] = modelDelayMs.ToString(System.Globalization.CultureInfo.InvariantCulture);
        startInfo.Environment["Vigil__Models__Scripted__SpyFile"] = spyFile;
        startInfo.Environment["Logging__LogLevel__Default"] = "Warning";
        startInfo.Environment.Remove("OTEL_EXPORTER_OTLP_ENDPOINT");
        foreach (var (name, value) in settings ?? new Dictionary<string, string>())
        {
            startInfo.Environment[name] = value;
        }

        return new WorkerProcess(Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start Vigil.Worker."));
    }

    /// <summary>
    /// Starts a worker and waits until it polls <paramref name="taskQueue"/>; a worker that does not get there is killed.
    /// </summary>
    public static async Task<WorkerProcess> StartPollingAsync(
        ITemporalClient client, string taskQueue, string spyFile, int modelDelayMs, string? connectionString, TimeSpan timeout,
        IReadOnlyDictionary<string, string>? settings = null)
    {
        var worker = Start(client.Connection.Options.TargetHost!, taskQueue, spyFile, modelDelayMs, connectionString, settings);
        try
        {
            await worker.WaitUntilPollingAsync(client, taskQueue, timeout);
            return worker;
        }
        catch
        {
            worker.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Waits until this worker polls the workflow side of <paramref name="taskQueue"/>. Transient RPC failures of the
    /// task-queue query are retried until the deadline.
    /// </summary>
    public async Task WaitUntilPollingAsync(ITemporalClient client, string taskQueue, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        var request = new DescribeTaskQueueRequest
        {
            Namespace = client.Options.Namespace,
            TaskQueue = new TaskQueue { Name = taskQueue },
            TaskQueueType = TaskQueueType.Workflow,
        };
        RpcException? lastFailure = null;

        while (DateTime.UtcNow < deadline)
        {
            if (HasExited)
            {
                throw new InvalidOperationException($"Vigil.Worker exited with code {_process.ExitCode}:{System.Environment.NewLine}{RecentOutput}");
            }

            try
            {
                var response = await client.WorkflowService.DescribeTaskQueueAsync(request, new RpcOptions { Timeout = TimeSpan.FromSeconds(5) });
                if (response.Pollers.Any(p => p.Identity.StartsWith($"{_process.Id}@", StringComparison.Ordinal)))
                {
                    return;
                }
            }
            catch (RpcException e) when (IsTransient(e))
            {
                lastFailure = e;
            }

            await Task.Delay(100);
        }

        throw new TimeoutException(
            $"Vigil.Worker (pid {_process.Id}) did not poll '{taskQueue}' within {timeout}.{System.Environment.NewLine}{RecentOutput}",
            lastFailure);
    }

    /// <summary>Kills the worker and its process tree immediately (simulated crash).</summary>
    public void Kill()
    {
        if (!_process.HasExited)
        {
            _process.Kill(entireProcessTree: true);
            _process.WaitForExit(10_000);
        }
    }

    public void Dispose()
    {
        Kill();
        Live.TryRemove(this, out _);
        _process.Dispose();
    }

    private static bool IsTransient(RpcException e) =>
        e.Code is RpcException.StatusCode.Cancelled or RpcException.StatusCode.Unavailable or RpcException.StatusCode.DeadlineExceeded;

    /// <summary>Workers not disposed yet; killed when the test process exits, so a failed test leaves none running.</summary>
    private static readonly ConcurrentDictionary<WorkerProcess, byte> Live = CreateRegistry();

    private static ConcurrentDictionary<WorkerProcess, byte> CreateRegistry()
    {
        var live = new ConcurrentDictionary<WorkerProcess, byte>();
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            foreach (var worker in live.Keys)
            {
                try
                {
                    worker.Kill();
                }
                catch (InvalidOperationException)
                {
                    // Already gone.
                }
            }
        };
        return live;
    }

    private void Keep(string? line)
    {
        if (line is null)
        {
            return;
        }

        _output.Enqueue(line);
        while (_output.Count > 40 && _output.TryDequeue(out _))
        {
        }
    }

    /// <summary>A <c>src</c> project built in this test assembly's configuration (the test project references it).</summary>
    internal static string ProjectAssembly(string project)
    {
        var testOutput = new DirectoryInfo(AppContext.BaseDirectory);          // tests/X/bin/<Config>/net11.0/
        var framework = testOutput.Name;
        var configuration = testOutput.Parent!.Name;
        var root = testOutput;
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Vigil.slnx")))
        {
            root = root.Parent;
        }

        var path = Path.Combine(root?.FullName ?? throw new InvalidOperationException("Vigil.slnx not found."),
            "src", project, "bin", configuration, framework, $"{project}.dll");
        return File.Exists(path) ? path : throw new FileNotFoundException($"Build {project} first.", path);
    }
}
