using System.Diagnostics;

namespace Vigil.Orchestration.Tests.Support;

/// <summary>The real <c>Vigil.MigrationService</c> as a separate process, run to completion as a deployment runs it.</summary>
public static class MigrationJob
{
    public sealed record Result(int ExitCode, string Output);

    public static async Task<Result> RunAsync(string connectionString, string? apiPassword, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var assembly = WorkerProcess.ProjectAssembly("Vigil.MigrationService");
        var startInfo = new ProcessStartInfo("dotnet", [assembly])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(assembly)!,
        };
        startInfo.Environment["DOTNET_ENVIRONMENT"] = "Development";
        startInfo.Environment["ConnectionStrings__vigildb"] = connectionString;
        startInfo.Environment.Remove("OTEL_EXPORTER_OTLP_ENDPOINT");
        if (apiPassword is not null)
        {
            startInfo.Environment["Vigil__Database__ApiPassword"] = apiPassword;
        }

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start Vigil.MigrationService.");
        var output = Task.WhenAll(process.StandardOutput.ReadToEndAsync(cancellationToken), process.StandardError.ReadToEndAsync(cancellationToken));
        try
        {
            await process.WaitForExitAsync(cancellationToken).WaitAsync(timeout, cancellationToken);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }

        return new Result(process.ExitCode, string.Join(Environment.NewLine, await output));
    }
}
