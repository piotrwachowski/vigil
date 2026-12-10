namespace Vigil.Contracts.Telemetry;

// Results of the read-only investigation tools. Every record has an evidence id that findings cite.

public sealed record AuthEvent(string Id, DateTimeOffset Time, string Host, string User, string Outcome, string SourceIp);

public sealed record ProcessEvent(
    string Id, DateTimeOffset Time, string Host, string User, string Image, string CommandLine, string ParentImage);

/// <summary>An outbound connection; <c>ServerName</c> is the TLS SNI / HTTP host when the sensor saw one.</summary>
public sealed record NetworkConnection(
    string Id, DateTimeOffset Time, string Host, string Process, string DestinationIp, int DestinationPort, long BytesOut,
    string? ServerName = null);

/// <summary>Threat-intel verdict on an indicator; <c>Reputation</c> is <c>malicious</c>, <c>suspicious</c>, <c>unknown</c> or <c>benign</c>.</summary>
public sealed record IndicatorReport(
    string Id, string Indicator, string Kind, string Reputation, IReadOnlyList<string> Tags, string? FirstSeen, string Source);

public sealed record PassiveDnsRecord(string Id, string Indicator, IReadOnlyList<string> Domains);

/// <summary>An asset (host or user account) from the inventory: owner, business criticality and security posture.</summary>
public sealed record Asset(string Id, string Name, string Kind, string Owner, string Criticality, string Details);

/// <summary>Campaign and technique context for an indicator (MITRE ATT&amp;CK technique ids).</summary>
public sealed record ThreatContext(string Id, string Indicator, string Campaign, IReadOnlyList<string> Techniques, string Assessment);

/// <summary>
/// Read-only security data for one synthetic scenario. Implemented by <c>Vigil.Simulation</c>; queried only from
/// tool activities, never from workflow code.
/// </summary>
public interface ISecurityDataSource
{
    IReadOnlyList<AuthEvent> AuthEvents(string scenario, string host);

    IReadOnlyList<ProcessEvent> ProcessEvents(string scenario, string host);

    IReadOnlyList<NetworkConnection> NetworkConnections(string scenario, string host);

    IndicatorReport? LookupIndicator(string scenario, string indicator);

    PassiveDnsRecord? PassiveDns(string scenario, string indicator);

    Asset? GetAsset(string scenario, string name);

    ThreatContext? GetThreatContext(string scenario, string indicator);
}
