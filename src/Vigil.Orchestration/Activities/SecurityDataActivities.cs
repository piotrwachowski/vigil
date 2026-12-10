using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Temporalio.Activities;
using Vigil.Contracts.Artifacts;
using Vigil.Contracts.Telemetry;
using Vigil.Domain;
using Vigil.Orchestration.Events;
using Vigil.Orchestration.Interceptors;

namespace Vigil.Orchestration.Activities;

/// <summary>
/// The read-only I/O tools. Each is an activity (completed calls are never re-run after a crash) exposed to agents
/// through <c>ActivityAsTool</c> under the names in <c>Vigil.Agents.ToolNames</c>. The scenario comes from the
/// investigation scope header, never from the model. Every returned record is stored as evidence (provenance and
/// SHA-256) first; large results are claim-checked (<see cref="EvidenceList{T}"/>).
/// </summary>
public sealed class SecurityDataActivities(VigilWorkerServices services)
{
    [Activity("Vigil.Tools.QueryAuthEvents")]
    [Description("Lists authentication events (logins, failures) on a host. Each event has an evidence id; an empty result names the evidence id of that negative result.")]
    public Task<EvidenceList<AuthEvent>> QueryAuthEvents([Description("Host name, e.g. LAPTOP-7")] string host) =>
        Collect("query_auth_events", host, services.Data.AuthEvents(InvestigationContext.Required.Scenario, host), e => e.Id,
            e => $"{e.Outcome} login of {e.User} on {e.Host} from {e.SourceIp}");

    [Activity("Vigil.Tools.QueryProcessEvents")]
    [Description("Lists process creation events on a host, with command lines and parent processes. Each event has an evidence id; an empty result names the evidence id of that negative result.")]
    public Task<EvidenceList<ProcessEvent>> QueryProcessEvents([Description("Host name, e.g. LAPTOP-7")] string host) =>
        Collect("query_process_events", host, services.Data.ProcessEvents(InvestigationContext.Required.Scenario, host), e => e.Id,
            e => $"{e.ParentImage} started {e.Image} on {e.Host}");

    [Activity("Vigil.Tools.QueryNetworkConnections")]
    [Description("Lists outbound network connections from a host with process, destination and bytes sent. Each connection has an evidence id; an empty result names the evidence id of that negative result.")]
    public Task<EvidenceList<NetworkConnection>> QueryNetworkConnections([Description("Host name, e.g. LAPTOP-7")] string host) =>
        Collect("query_network_connections", host, services.Data.NetworkConnections(InvestigationContext.Required.Scenario, host), e => e.Id,
            e => $"{e.Process} on {e.Host} -> {e.DestinationIp}:{e.DestinationPort}, {e.BytesOut} bytes");

    [Activity("Vigil.Tools.LookupIndicator")]
    [Description("Looks up the reputation of an indicator (IP address or domain): one record with an evidence id, or none (unknown indicator) with the evidence id of that negative result.")]
    public Task<EvidenceList<IndicatorReport>> LookupIndicator([Description("IP address or domain")] string indicator)
    {
        var report = services.Data.LookupIndicator(InvestigationContext.Required.Scenario, indicator);
        return Collect<IndicatorReport>("lookup_indicator", indicator, report is null ? [] : [report], r => r.Id, r => $"{r.Indicator} reputation {r.Reputation}");
    }

    [Activity("Vigil.Tools.GetAsset")]
    [Description("Returns an asset (host or user account) from the inventory: owner, business criticality and security posture. One record with an evidence id, or none with the evidence id of that negative result.")]
    public Task<EvidenceList<Asset>> GetAsset([Description("Host or user name, e.g. LAPTOP-7 or j.doe")] string name)
    {
        var asset = services.Data.GetAsset(InvestigationContext.Required.Scenario, name);
        return Collect<Asset>("get_asset", name, asset is null ? [] : [asset], a => a.Id, a => $"{a.Kind} {a.Name}: {a.Criticality} criticality");
    }

    [Activity("Vigil.Tools.LookupThreatContext")]
    [Description("Returns campaign and ATT&CK technique context for an indicator (IP or domain). One record with an evidence id, or none with the evidence id of that negative result.")]
    public Task<EvidenceList<ThreatContext>> LookupThreatContext([Description("IP address or domain")] string indicator)
    {
        var context = services.Data.GetThreatContext(InvestigationContext.Required.Scenario, indicator);
        return Collect<ThreatContext>("lookup_threat_context", indicator, context is null ? [] : [context], c => c.Id, c => $"{c.Indicator}: {c.Campaign}");
    }

    [Activity("Vigil.Tools.LookupPassiveDns")]
    [Description("Lists domains that resolved to an IP address (passive DNS). One record with an evidence id, or none with the evidence id of that negative result.")]
    public Task<EvidenceList<PassiveDnsRecord>> LookupPassiveDns([Description("IP address")] string indicator)
    {
        var record = services.Data.PassiveDns(InvestigationContext.Required.Scenario, indicator);
        return Collect<PassiveDnsRecord>("lookup_passive_dns", indicator, record is null ? [] : [record], r => r.Id, r => $"{r.Indicator} <- {string.Join(", ", r.Domains)}");
    }

    private async Task<EvidenceList<T>> Collect<T>(
        string tool, string query, IReadOnlyList<T> records, Func<T, string> id, Func<T, string> summary)
    {
        if (records.Count == 0)
        {
            // Absence of data is a result an analyst cites ("no logins from that IP"): store it as evidence too. The id is
            // deterministic per tool and query, so a retried or repeated query stores (and cites) the same evidence.
            var noMatch = NoMatchEvidenceId(tool, query);
            await Store(tool, noMatch, JsonSerializer.Serialize(new { tool, query, matches = 0 }, WorkflowEvents.Json), $"{tool}({query}): no records");
            return EvidenceList.NoMatch<T>(noMatch);
        }

        foreach (var record in records)
        {
            await Store(tool, id(record), JsonSerializer.Serialize(record, WorkflowEvents.Json), summary(record));
        }

        return EvidenceList.From(records);
    }

    /// <summary><c>ev-none-&lt;tool&gt;-&lt;12 hex of SHA-256(query)&gt;</c>: stable, short and safe for any query text.</summary>
    public static string NoMatchEvidenceId(string tool, string query)
    {
        ArgumentNullException.ThrowIfNull(tool);
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(query ?? string.Empty)));
        return $"{EvidenceList.NoMatchPrefix}{tool.Replace('_', '-')}-{hash[..12]}";
    }

    private Task Store(string tool, string evidenceId, string content, string summary)
    {
        var scope = InvestigationContext.Required;
        var info = ActivityExecutionContext.Current.Info;
        return services.Artifacts.PutAsync(
            new Artifact($"{scope.InvestigationId}/{evidenceId}", scope.InvestigationId, ArtifactKinds.Evidence, tool, services.Time.GetUtcNow(),
                content, Evidence.Hash(content), $"{info.ActivityType} ({info.WorkflowId})", summary),
            ActivityExecutionContext.Current.CancellationToken);
    }
}
