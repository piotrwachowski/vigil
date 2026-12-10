using Aspire.Hosting.Docker.Resources;
using Aspire.Hosting.Docker.Resources.ServiceNodes;

namespace Vigil.AppHost;

/// <summary>
/// Full-Docker mode turns <c>WaitFor</c> into <c>depends_on</c> with <c>service_started</c>, which waits only for a container
/// to start, not for PostgreSQL or Temporal to accept connections. The migration job migrates the database and creates the
/// API's login when it starts, so it would race the database and fail. PostgreSQL and Temporal get a healthcheck, and every
/// service that depends on them waits until they are healthy.
/// </summary>
internal static class ComposeStartupOrder
{
    public const string Healthy = "service_healthy";

    public static void Apply(ComposeFile composeFile)
    {
        ArgumentNullException.ThrowIfNull(composeFile);

        var checks = new Dictionary<string, List<string>>(StringComparer.Ordinal)
        {
            ["postgres"] = ["CMD", "pg_isready", "-U", "postgres", "-h", "127.0.0.1"],
            [TemporalResources.ResourceName] = ["CMD", "temporal", "operator", "cluster", "health", "--address", "127.0.0.1:7233"],
        };

        foreach (var (name, test) in checks)
        {
            if (composeFile.Services.TryGetValue(name, out var service))
            {
                service.Healthcheck = new Healthcheck { Test = test, Interval = "2s", Timeout = "5s", Retries = 60, StartPeriod = "5s" };
            }
        }

        foreach (var service in composeFile.Services.Values)
        {
            foreach (var (name, dependency) in service.DependsOn)
            {
                if (checks.ContainsKey(name))
                {
                    dependency.Condition = Healthy;
                }
            }
        }
    }
}
