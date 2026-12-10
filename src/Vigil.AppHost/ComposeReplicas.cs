using Aspire.Hosting.Docker.Resources;
using Aspire.Hosting.Docker.Resources.ServiceNodes.Swarm;
using Microsoft.Extensions.Configuration;

namespace Vigil.AppHost;

/// <summary>
/// Full-Docker mode runs several identical containers of the worker and the API when
/// <c>Vigil:Deploy:Replicas:&lt;service&gt;</c> is set: <c>deploy.replicas</c> in the Compose file, which
/// <c>docker compose up</c> honours (the Compose publisher ignores <c>WithReplicas</c>). Each API replica publishes its
/// own random loopback port. Only stateless services can be scaled: the migration job runs once, and PostgreSQL and the
/// Temporal dev server are single instances.
/// </summary>
internal static class ComposeReplicas
{
    public const string Section = "Vigil:Deploy:Replicas";

    public static readonly IReadOnlySet<string> Scalable = new HashSet<string>(StringComparer.Ordinal) { "worker", "api" };

    public static void Apply(ComposeFile composeFile, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(composeFile);
        ArgumentNullException.ThrowIfNull(configuration);

        foreach (var (service, replicas) in Read(configuration))
        {
            if (!composeFile.Services.TryGetValue(service, out var node))
            {
                throw new InvalidOperationException($"{Section}:{service}: the Compose file has no service '{service}'.");
            }

            node.Deploy = new Deploy { Replicas = replicas };
        }
    }

    /// <summary>The requested replica counts, validated: only <see cref="Scalable"/> services, at least one each.</summary>
    internal static IReadOnlyDictionary<string, int> Read(IConfiguration configuration)
    {
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var entry in configuration.GetSection(Section).GetChildren())
        {
            if (!Scalable.Contains(entry.Key))
            {
                throw new InvalidOperationException(
                    $"{Section}:{entry.Key}: only {string.Join(" and ", Scalable.Order(StringComparer.Ordinal))} can run as several replicas.");
            }

            if (!int.TryParse(entry.Value, System.Globalization.CultureInfo.InvariantCulture, out var replicas) || replicas < 1)
            {
                throw new InvalidOperationException($"{Section}:{entry.Key} must be a whole number of at least 1 (got '{entry.Value}').");
            }

            result[entry.Key] = replicas;
        }

        return result;
    }
}
