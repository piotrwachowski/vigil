using Temporalio.Testing;

[assembly: AssemblyFixture(typeof(Vigil.Orchestration.Tests.TemporalServerFixture))]

namespace Vigil.Orchestration.Tests;

/// <summary>
/// One local Temporal dev server for the whole test assembly. Uses the <c>temporal</c> CLI from PATH when present
/// (no download); otherwise the SDK downloads the dev server once.
/// </summary>
public sealed class TemporalServerFixture : IAsyncLifetime
{
    private WorkflowEnvironment? _environment;

    public WorkflowEnvironment Environment => _environment ?? throw new InvalidOperationException("Temporal dev server not started.");

    public async ValueTask InitializeAsync()
    {
        _environment = await WorkflowEnvironment.StartLocalAsync(new()
        {
            UI = false,
            DevServerOptions = new()
            {
                ExistingPath = FindTemporalCli(),
                LogLevel = "error",
            },
        });
    }

    public async ValueTask DisposeAsync()
    {
        if (_environment is not null)
        {
            await _environment.ShutdownAsync();
        }
    }

    /// <summary>A unique task queue per test keeps workers of different tests apart on the shared server.</summary>
    public static string NewTaskQueue() => $"test-{Guid.NewGuid():N}";

    private static string? FindTemporalCli()
    {
        var executable = OperatingSystem.IsWindows() ? "temporal.exe" : "temporal";
        return (System.Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(directory => Path.Combine(directory, executable))
            .FirstOrDefault(File.Exists);
    }
}
