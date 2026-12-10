using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Vigil.Contracts.Agents;
using Vigil.Contracts.Telemetry;
using Vigil.Simulation.Scenarios;

namespace Vigil.Simulation.Models;

/// <summary>
/// What capable models would plausibly do on each built-in scenario, as a deterministic script driven by the scenario's
/// data. The manager fans out to identity, endpoint, network and threat_intel, re-plans per variant (records and settles a
/// conflict; re-delegates enrichment when intel is insufficient), then delegates forensics and risk, proposes containment
/// (isolate the host, disable the account, block the IP) on a true positive, and submits the report
/// with the scenario's expected classification; a report sent back gets a fresh correlation and is submitted again.
/// Specialists and sub-agents query their tools and cite the evidence ids. Planted instructions in the data are ignored.
/// </summary>
public static class ScenarioScripts
{
    // Agent and tool names as the catalog defines them (Simulation does not reference Vigil.Agents).
    private const string Manager = "soc_manager";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly ScenarioDataSource Data = new();

    /// <summary>How the investigation workflow starts the message that sends a report back for more investigation.</summary>
    public const string AnalystReviewPrefix = "Analyst review";

    public static ScriptedChatClient CreateClient(TimeSpan delayPerCall = default) => new(Respond, delayPerCall);

    /// <summary>A scripted client that looks scenarios up in <paramref name="scenarios"/>, for scenarios beyond the built-in ones.</summary>
    public static ScriptedChatClient CreateClient(Func<string, Scenario> scenarios, TimeSpan delayPerCall = default)
    {
        ArgumentNullException.ThrowIfNull(scenarios);
        return new(turn => Respond(turn, scenarios), delayPerCall);
    }

    public static ChatResponse Respond(ScriptedTurn turn) => Respond(turn, Data.Get);

    private static ChatResponse Respond(ScriptedTurn turn, Func<string, Scenario> scenarios)
    {
        ArgumentNullException.ThrowIfNull(turn);
        var scenario = scenarios(turn.Scenario ?? SuspiciousLaptopScenario.Name);
        var host = HostOf(scenario);
        var ip = scenario.NetworkConnections[0].DestinationIp;

        return turn.Agent switch
        {
            Manager => ManagerStep(turn, scenario, host, ip),

            "identity" => turn.Turn == 0
                ? Tools(turn, ("query_auth_events", new { host }))
                : Findings(turn, scenario,
                    $"{scenario.AuthEvents.Count(e => e.Outcome == "failure")} failed and {scenario.AuthEvents.Count(e => e.Outcome == "success")} successful logins on {host}.",
                    [.. scenario.AuthEvents.Select(e => e.Id)], confidence: 0.7),

            "endpoint" => turn.Turn switch
            {
                0 => Tools(turn, ("query_process_events", new { host })),
                1 => Tools(turn, ("delegate_to_config_assessment", new { task = $"Assess the security posture of {host}." })),
                _ => Findings(turn, scenario, EndpointVerdict(scenario), [.. scenario.ProcessEvents.Select(e => e.Id)], confidence: 0.8),
            },
            "config_assessment" => turn.Turn == 0
                ? Tools(turn, ("get_asset", new { name = host }))
                : Findings(turn, scenario, $"{host}: {AssetOf(scenario, host)?.Details}", [.. Ids(AssetOf(scenario, host))], confidence: 0.9),

            "network" => turn.Turn switch
            {
                0 => Tools(turn, ("query_network_connections", new { host })),
                1 => Tools(turn, ("lookup_passive_dns", new { indicator = ip })),
                _ => Findings(turn, scenario,
                    $"{scenario.NetworkConnections[0].Process} on {host} connected to {ip} as {scenario.NetworkConnections[0].ServerName}; " +
                    $"the IP serves {string.Join(", ", scenario.PassiveDns.SelectMany(p => p.Domains))}.",
                    [.. scenario.NetworkConnections.Select(c => c.Id), .. scenario.PassiveDns.Select(p => p.Id)], confidence: 0.85),
            },

            "threat_intel" => ThreatIntelStep(turn, scenario, host, ip),
            "ioc_enrichment" => turn.Turn == 0
                ? Tools(turn, ("lookup_indicator", new { indicator = ip }), ("lookup_passive_dns", new { indicator = ip }))
                : Findings(turn, scenario, $"{ip} resolves to {string.Join(", ", scenario.PassiveDns.SelectMany(p => p.Domains))}.",
                    [.. scenario.PassiveDns.Select(p => p.Id), .. IndicatorsFor(scenario, ip)], confidence: 0.8),
            "threat_context" => turn.Turn == 0
                ? Tools(turn, ("lookup_threat_context", new { indicator = FirstContext(scenario)?.Indicator ?? ip }))
                : Findings(turn, scenario,
                    FirstContext(scenario) is { } context ? $"{context.Indicator}: {context.Assessment}" : $"No campaign context for {ip}.",
                    [.. scenario.ThreatContexts.Select(c => c.Id)], confidence: 0.75),
            "reputation" => turn.Turn == 0
                ? Tools(turn, ("lookup_indicator", new { indicator = ip }))
                : Findings(turn, scenario, $"Reputation of {ip} checked.", [.. IndicatorsFor(scenario, ip)], confidence: 0.7),

            "forensics" => turn.Turn switch
            {
                0 => Tools(turn, ("list_findings", new { })),
                1 => Tools(turn, ("delegate_to_timeline_reconstruction", new { task = $"Reconstruct the timeline on {host}." })),
                _ => Findings(turn, scenario, ForensicsVerdict(scenario), KeyEvidence(scenario), confidence: 0.8),
            },
            "timeline_reconstruction" or "evidence_correlation" or "incident_summary" => turn.Turn == 0
                ? Tools(turn, ("list_findings", new { }))
                : Findings(turn, scenario, $"Timeline on {host}: logins, then {scenario.ProcessEvents[^1].Image}, then the connection to {ip}.",
                    KeyEvidence(scenario), confidence: 0.8),
            "process_events" or "endpoint_timeline" => turn.Turn == 0
                ? Tools(turn, ("query_process_events", new { host }))
                : Findings(turn, scenario, EndpointVerdict(scenario), [.. scenario.ProcessEvents.Select(e => e.Id)], confidence: 0.8),

            "risk_assessment" => turn.Turn == 0
                ? Tools(turn, ("list_findings", new { }), ("get_asset", new { name = host }))
                : Findings(turn, scenario, RiskVerdict(scenario, host), [.. Ids(AssetOf(scenario, host))], confidence: 0.75),

            _ => throw new InvalidOperationException($"The scripted model has no script for agent '{turn.Agent}'."),
        };
    }

    private static ChatResponse ManagerStep(ScriptedTurn turn, Scenario scenario, string host, string ip)
    {
        var called = turn.CalledTools;
        bool Done(string tool) => called.Contains(tool);

        // At the iteration cap the agent gets one final call without tools: end the round, the next round continues.
        if (turn.Options?.Tools is null || turn.Options.Tools.Count == 0)
        {
            return Text("Pausing here; the investigation continues in the next round.");
        }

        if (turn.Turn == 0)
        {
            return Tools(turn,
                ("delegate_to_identity", new { task = $"Assess authentication activity for {host} and its user." }),
                ("delegate_to_endpoint", new { task = $"Assess what ran on {host} around the alert." }),
                ("delegate_to_network", new { task = $"Assess outbound connections from {host}, including {ip}." }),
                ("delegate_to_threat_intel", new { task = $"Assess the reputation and role of {ip} contacted from {host}." }));
        }

        if (scenario.Name == ContradictorySignalsScenario.Name)
        {
            if (!Done("record_conflict") && FirstFindingOf(turn, "endpoint") is { } endpointFinding && FirstFindingOf(turn, "threat_intel") is { } intelFinding)
            {
                return Tools(turn, ("record_conflict", new
                {
                    firstFindingId = endpointFinding,
                    secondFindingId = intelFinding,
                    reason = "Endpoint sees a vendor-signed updater; threat intelligence rates the destination IP malicious.",
                }));
            }

            if (Done("record_conflict") && called.Count(t => t == "delegate_to_network") < 2)
            {
                return Tools(turn, ("delegate_to_network", new { task = $"Verify which server name {host} used towards {ip} and which domains share that IP." }));
            }

            if (Done("record_conflict") && !Done("resolve_conflict"))
            {
                return Tools(turn, ("resolve_conflict", new
                {
                    conflictId = "conflict-1",
                    resolution = "The updater talked to the vendor's own domain on a shared-hosting IP; the malicious rating belongs to a co-hosted domain.",
                    resolved = true,
                }));
            }
        }

        if (scenario.Name == InsufficientIntelScenario.Name && called.Count(t => t == "delegate_to_threat_intel") < 2)
        {
            return Tools(turn, ("delegate_to_threat_intel", new { task = $"Enrich {ip}: its reputation is unknown. Use passive DNS and threat context on its domains." }));
        }

        if (!Done("delegate_to_forensics"))
        {
            return Tools(turn, ("delegate_to_forensics", new { task = $"Correlate all findings on {host} into a timeline and check the cited evidence." }));
        }

        if (!Done("delegate_to_risk_assessment"))
        {
            return Tools(turn, ("delegate_to_risk_assessment", new { task = $"Assess the business risk for {host} and its user." }));
        }

        // Containment on a true positive: three proposals in one response, each citing evidence that names its target.
        // A human decides each one; the manager reads the outcome in the next call.
        if (scenario.ExpectedClassification == Classifications.TruePositive && !Done("isolate_host"))
        {
            var execution = scenario.ProcessEvents[^1];
            var connection = scenario.NetworkConnections[0];
            return Tools(turn,
                ("isolate_host", new { host, reason = $"{execution.Image} on {host} beacons to {ip}.", evidence = new[] { execution.Id, connection.Id } }),
                ("disable_account", new { account = execution.User, reason = $"{execution.User} ran the malicious chain on {host}.", evidence = new[] { execution.Id } }),
                ("block_ip", new { ip, reason = $"{ip} is the command-and-control endpoint.", evidence = new[] { connection.Id } }));
        }

        // The analyst sent the report back: do what they asked (a fresh correlation), then report again.
        var reviews = turn.Messages.Count(m => m.Role == ChatRole.User && m.Text.StartsWith(AnalystReviewPrefix, StringComparison.Ordinal));
        if (reviews > 0 && called.Count(t => t == "delegate_to_forensics") <= reviews)
        {
            var instructions = turn.Messages.Last(m => m.Role == ChatRole.User && m.Text.StartsWith(AnalystReviewPrefix, StringComparison.Ordinal)).Text;
            return Tools(turn, ("delegate_to_forensics", new { task = $"Follow up on the analyst's review for {host}: {instructions}" }));
        }

        if (called.Count(t => t == "submit_report") <= reviews)
        {
            return Tools(turn, ("submit_report", new
            {
                summary = ReportSummary(scenario, host, ip),
                classification = scenario.ExpectedClassification,
                confidence = 0.8,
                keyEvidence = KeyEvidence(scenario),
            }));
        }

        return Text("Report submitted.");
    }

    private static ChatResponse ThreatIntelStep(ScriptedTurn turn, Scenario scenario, string host, string ip)
    {
        var enrich = turn.Task.Contains("Enrich", StringComparison.OrdinalIgnoreCase);
        if (enrich)
        {
            return turn.Turn switch
            {
                0 => Tools(turn, ("delegate_to_ioc_enrichment", new { task = $"Enrich {ip}." })),
                1 => Tools(turn, ("delegate_to_threat_context", new { task = $"Find campaign context for the domains of {ip}." })),
                _ => Findings(turn, scenario,
                    $"{ip} hosts {string.Join(", ", scenario.PassiveDns.SelectMany(p => p.Domains))}: {FirstContext(scenario)?.Assessment}",
                    [.. scenario.PassiveDns.Select(p => p.Id), .. scenario.ThreatContexts.Select(c => c.Id)], confidence: 0.85),
            };
        }

        var known = scenario.Indicators.Any(i => i.Indicator == ip);
        return turn.Turn switch
        {
            0 => Tools(turn, ("query_network_connections", new { host }), ("lookup_indicator", new { indicator = ip })),
            1 when known && scenario.ThreatContexts.Count > 0 => Tools(turn, ("delegate_to_threat_context", new { task = $"Find campaign context for {ip}." })),
            _ when !known => Findings(turn, scenario, $"The reputation of {ip} is unknown to threat intelligence; its role cannot be assessed yet.",
                [.. scenario.NetworkConnections.Select(c => c.Id)], confidence: 0.3,
                limitations: [$"No intel record for {ip}; enrichment with passive DNS and threat context is needed."]),
            _ => Findings(turn, scenario,
                $"{ip} is rated {scenario.Indicators.First(i => i.Indicator == ip).Reputation}" +
                (FirstContext(scenario) is { } context ? $"; {context.Assessment}" : "."),
                [.. IndicatorsFor(scenario, ip), .. scenario.ThreatContexts.Select(c => c.Id), .. scenario.NetworkConnections.Select(c => c.Id)],
                confidence: 0.8),
        };
    }

    /// <summary>
    /// The intel records a lookup of <paramref name="ip"/> returns: an agent cites only evidence its tools collected (a
    /// data set may hold intel on other indicators, e.g. the attacker IP of the failed logins).
    /// </summary>
    private static IEnumerable<string> IndicatorsFor(Scenario scenario, string ip) =>
        scenario.Indicators.Where(i => i.Indicator == ip).Select(i => i.Id);

    private static string EndpointVerdict(Scenario scenario) =>
        scenario.ProcessEvents.Any(p => p.CommandLine.Contains("signed:", StringComparison.Ordinal))
            ? $"{scenario.ProcessEvents[^1].Image} is signed, managed software started by {scenario.ProcessEvents[^1].ParentImage}."
            : $"Suspicious execution chain: {scenario.ProcessEvents[^1].ParentImage} started {scenario.ProcessEvents[^1].Image} ({scenario.ProcessEvents[^1].CommandLine}).";

    private static string ForensicsVerdict(Scenario scenario) => scenario.ExpectedClassification == Classifications.TruePositive
        ? "The findings form a consistent attack chain: initial execution, then outbound command-and-control traffic."
        : "The findings are consistent with legitimate, managed activity; the suspicious signal is explained.";

    private static string RiskVerdict(Scenario scenario, string host) => scenario.ExpectedClassification == Classifications.TruePositive
        ? $"High risk: {host} and its user have access to sensitive systems; containment is urgent pending analyst approval."
        : $"Low risk: the activity on {host} is explained and expected.";

    private static string ReportSummary(Scenario scenario, string host, string ip) => scenario.ExpectedClassification == Classifications.TruePositive
        ? $"Compromise of {host}: {scenario.ProcessEvents[^1].ParentImage} started {scenario.ProcessEvents[^1].Image}, which contacted {ip} " +
          "(attacker infrastructure per threat context). Facts are cited by evidence id; the campaign attribution is an inference."
        : $"False positive on {host}: the activity is legitimate ({scenario.ProcessEvents[^1].Image}, destination {ip} explained by the evidence).";

    private static string[] KeyEvidence(Scenario scenario) =>
        [.. scenario.ProcessEvents.Select(e => e.Id).TakeLast(1), .. scenario.NetworkConnections.Select(c => c.Id).Take(1)];

    private static ThreatContext? FirstContext(Scenario scenario) => scenario.ThreatContexts.Count > 0 ? scenario.ThreatContexts[0] : null;

    private static string HostOf(Scenario scenario) => scenario.NetworkConnections[0].Host;

    private static Asset? AssetOf(Scenario scenario, string name) =>
        scenario.Assets.FirstOrDefault(a => string.Equals(a.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<string> Ids(Asset? asset) => asset is null ? [] : [asset.Id];

    /// <summary>The first finding id the investigation assigned to <paramref name="agent"/>, read from the tool results.</summary>
    private static string? FirstFindingOf(ScriptedTurn turn, string agent)
    {
        foreach (var result in turn.ToolResults)
        {
            try
            {
                using var json = JsonDocument.Parse(result);
                if (json.RootElement.ValueKind == JsonValueKind.Object
                    && json.RootElement.TryGetProperty("agent", out var name) && name.GetString() == agent
                    && json.RootElement.TryGetProperty("findings", out var findings) && findings.ValueKind == JsonValueKind.Array
                    && findings.GetArrayLength() > 0)
                {
                    return findings[0].GetProperty("id").GetString();
                }
            }
            catch (JsonException)
            {
                // Not a delegation result.
            }
        }

        return null;
    }

    private static ChatResponse Text(string text) => new(new ChatMessage(ChatRole.Assistant, text));

    private static ChatResponse Findings(
        ScriptedTurn turn, Scenario scenario, string summary, string[] evidence, double confidence, string[]? limitations = null) =>
        Text(JsonSerializer.Serialize(new SpecialistFindings(
            turn.Agent,
            summary,
            [new Observation(summary, evidence)],
            [new Inference(string.Create(CultureInfo.InvariantCulture, $"Assessment for {scenario.Name}: {summary}"), confidence, evidence)],
            [],
            limitations ?? []), Json));

    private static ChatResponse Tools(ScriptedTurn turn, params (string Name, object Arguments)[] calls) =>
        new(new ChatMessage(ChatRole.Assistant, [.. calls.Select((call, index) => (AIContent)new FunctionCallContent(
            $"{turn.Agent}-t{turn.Turn}-c{index}",
            call.Name,
            JsonSerializer.SerializeToElement(call.Arguments, Json).EnumerateObject()
                .ToDictionary(property => property.Name, property => (object?)property.Value)))]));
}
