using System.Collections.Frozen;
using Microsoft.Extensions.AI;
using Temporalio.Common;
using Temporalio.Extensions.MicrosoftAgentFramework;
using Temporalio.Workflows;
using Vigil.Agents;
using Vigil.Orchestration.Activities;

namespace Vigil.Orchestration.Tools;

/// <summary>
/// The read-only I/O tools an agent may be allowed, by the names in <see cref="ToolNames"/>. Each is an activity with
/// its own timeout and retry policy (<c>ActivityAsTool</c>), so a completed call is never repeated after a crash.
/// </summary>
public static class ToolCatalog
{
    /// <summary>Telemetry and intel queries: fast, idempotent reads.</summary>
    public static ActivityOptions QueryOptions { get; } = new()
    {
        StartToCloseTimeout = TimeSpan.FromSeconds(30),
        RetryPolicy = new RetryPolicy
        {
            InitialInterval = TimeSpan.FromSeconds(1),
            BackoffCoefficient = 2,
            MaximumInterval = TimeSpan.FromSeconds(10),
            MaximumAttempts = 3,
        },
    };

    private static readonly FrozenDictionary<string, Func<AIFunction>> Factories = new Dictionary<string, Func<AIFunction>>
    {
        [ToolNames.QueryAuthEvents] = () => ActivityAsTool.Create(
            (SecurityDataActivities a) => a.QueryAuthEvents(default!), QueryOptions, ToolNames.QueryAuthEvents),
        [ToolNames.QueryProcessEvents] = () => ActivityAsTool.Create(
            (SecurityDataActivities a) => a.QueryProcessEvents(default!), QueryOptions, ToolNames.QueryProcessEvents),
        [ToolNames.QueryNetworkConnections] = () => ActivityAsTool.Create(
            (SecurityDataActivities a) => a.QueryNetworkConnections(default!), QueryOptions, ToolNames.QueryNetworkConnections),
        [ToolNames.LookupIndicator] = () => ActivityAsTool.Create(
            (SecurityDataActivities a) => a.LookupIndicator(default!), QueryOptions, ToolNames.LookupIndicator),
        [ToolNames.LookupPassiveDns] = () => ActivityAsTool.Create(
            (SecurityDataActivities a) => a.LookupPassiveDns(default!), QueryOptions, ToolNames.LookupPassiveDns),
        [ToolNames.GetAsset] = () => ActivityAsTool.Create(
            (SecurityDataActivities a) => a.GetAsset(default!), QueryOptions, ToolNames.GetAsset),
        [ToolNames.LookupThreatContext] = () => ActivityAsTool.Create(
            (SecurityDataActivities a) => a.LookupThreatContext(default!), QueryOptions, ToolNames.LookupThreatContext),
        [ToolNames.ListFindings] = () => ActivityAsTool.Create(
            (ArtifactToolActivities a) => a.ListFindings(), QueryOptions, ToolNames.ListFindings),
        [ToolNames.GetEvidence] = () => ActivityAsTool.Create(
            (ArtifactToolActivities a) => a.GetEvidence(default!), QueryOptions, ToolNames.GetEvidence),
        [ToolNames.SearchMemory] = () => ActivityAsTool.Create(
            (MemoryActivities a) => a.SearchMemory(default!, default), QueryOptions, ToolNames.SearchMemory),
    }.ToFrozenDictionary(StringComparer.Ordinal);

    public static IReadOnlyCollection<string> Names => Factories.Keys;

    public static AIFunction Create(string name) =>
        Factories.TryGetValue(name, out var factory)
            ? factory()
            : throw new KeyNotFoundException($"Tool '{name}' is not in the tool catalog.");
}
