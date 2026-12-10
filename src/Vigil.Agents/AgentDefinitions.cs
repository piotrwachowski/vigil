using Vigil.Contracts.Agents;
using Vigil.Contracts.Artifacts;
using Vigil.Contracts.Context;
using Vigil.Contracts.Memory;

namespace Vigil.Agents;

/// <summary>
/// The agent catalog: the SOC Manager, six specialists (each in its own child workflow) and nine sub-agents (in
/// their specialist's workflow). Tools are allowlisted per agent; context policies decide what the context broker may
/// add to each agent's packet.
/// </summary>
public static class AgentDefinitions
{
    public const string SocManager = "soc_manager";

    // Specialists.
    public const string ThreatIntel = "threat_intel";
    public const string Endpoint = "endpoint";
    public const string Network = "network";
    public const string Identity = "identity";
    public const string Forensics = "forensics";
    public const string RiskAssessment = "risk_assessment";

    // Sub-agents.
    public const string IocEnrichment = "ioc_enrichment";
    public const string Reputation = "reputation";
    public const string ThreatContext = "threat_context";
    public const string ProcessEvents = "process_events";
    public const string EndpointTimeline = "endpoint_timeline";
    public const string ConfigAssessment = "config_assessment";
    public const string EvidenceCorrelation = "evidence_correlation";
    public const string TimelineReconstruction = "timeline_reconstruction";
    public const string IncidentSummary = "incident_summary";

    /// <summary>The domain specialists the manager fans out to first, in parallel.</summary>
    public static IReadOnlyList<string> DomainSpecialists { get; } = [Identity, Endpoint, Network, ThreatIntel];

    /// <summary>Agents whose completed work a report requires.</summary>
    public static IReadOnlyList<string> RequiredForReport { get; } = [Forensics, RiskAssessment];

    /// <summary>Logical model aliases; the worker maps each to a provider and model.</summary>
    public static class Models
    {
        public const string Manager = "manager";
        public const string Specialist = "specialist";
        public const string SubAgent = "subagent";
    }

    private static readonly string[] AllSpecialists = [Identity, Endpoint, Network, ThreatIntel, Forensics, RiskAssessment];

    // Memory read rules: the manager reads cases and lessons; a specialist reads
    // only the lessons that share an entity with its alert and task; sub-agents read nothing.
    private static readonly MemoryPolicy ManagerMemory = new([MemoryKinds.IncidentCase, MemoryKinds.Lesson], SharedEntityOnly: false, MaxItems: 5);
    private static readonly MemoryPolicy SpecialistMemory = new([MemoryKinds.Lesson], SharedEntityOnly: true, MaxItems: 3);

    public static IReadOnlyList<AgentDefinition> All { get; } =
    [
        new(SocManager,
            "Coordinates the investigation: delegates to specialists, records conflicts and open questions, asks the analyst, proposes containment for approval, and submits the report.",
            Models.Manager,
            Tools: [.. ToolNames.ManagerStateTools, ToolNames.RequestHumanInput, .. ToolNames.ResponseActionTools, ToolNames.SearchMemory],
            Collaborators: AllSpecialists,
            AgentPlacement.ChildWorkflow,
            MaxModelCalls: 10,
            Context: new ContextPolicy([ArtifactKinds.Finding], AllSpecialists, MaxTokens: 6_000, ManagerMemory)),

        Specialist(Identity, "Identity specialist: authentication activity and account risk for a user or host.",
            [ToolNames.QueryAuthEvents, ToolNames.GetAsset], []),
        Specialist(Endpoint, "Endpoint specialist: processes, execution chains and host configuration on an endpoint.",
            [ToolNames.QueryProcessEvents, ToolNames.GetAsset], [ProcessEvents, EndpointTimeline, ConfigAssessment]),
        Specialist(Network, "Network specialist: outbound connections, destinations, server names and data volumes.",
            [ToolNames.QueryNetworkConnections, ToolNames.LookupPassiveDns], []),
        Specialist(ThreatIntel, "Threat intelligence specialist: reputation and campaign context of external indicators (IPs, domains).",
            [ToolNames.QueryNetworkConnections, ToolNames.LookupIndicator], [IocEnrichment, Reputation, ThreatContext]),
        Specialist(Forensics, "Forensics specialist: correlates all findings and evidence into a timeline and an incident summary.",
            [ToolNames.ListFindings, ToolNames.GetEvidence], [EvidenceCorrelation, TimelineReconstruction, IncidentSummary],
            new ContextPolicy([ArtifactKinds.Finding], AllSpecialists, MaxTokens: 5_000, SpecialistMemory)),
        Specialist(RiskAssessment, "Risk assessment specialist: impact and urgency from asset criticality and the findings so far.",
            [ToolNames.ListFindings, ToolNames.GetAsset], [],
            new ContextPolicy([ArtifactKinds.Finding], AllSpecialists, MaxTokens: 5_000, SpecialistMemory)),

        SubAgent(IocEnrichment, "Enriches one indicator with reputation and passive DNS data.", [ToolNames.LookupIndicator, ToolNames.LookupPassiveDns]),
        SubAgent(Reputation, "Checks the reputation of one indicator.", [ToolNames.LookupIndicator]),
        SubAgent(ThreatContext, "Finds campaign and technique context for one indicator (IP or domain).", [ToolNames.LookupThreatContext, ToolNames.LookupPassiveDns]),
        SubAgent(ProcessEvents, "Analyses the process events of one host: parent-child chains and command lines.", [ToolNames.QueryProcessEvents]),
        SubAgent(EndpointTimeline, "Builds an ordered timeline of logins, processes and connections on one host.",
            [ToolNames.QueryAuthEvents, ToolNames.QueryProcessEvents, ToolNames.QueryNetworkConnections]),
        SubAgent(ConfigAssessment, "Assesses the configuration and security posture of one host from the asset inventory.", [ToolNames.GetAsset]),
        SubAgent(EvidenceCorrelation, "Correlates the findings of several agents and checks the evidence they cite.", [ToolNames.ListFindings, ToolNames.GetEvidence]),
        SubAgent(TimelineReconstruction, "Reconstructs the incident timeline from findings and evidence.", [ToolNames.ListFindings, ToolNames.GetEvidence]),
        SubAgent(IncidentSummary, "Writes a short incident summary from the findings.", [ToolNames.ListFindings]),
    ];

    private static AgentDefinition Specialist(
        string name, string description, IReadOnlyList<string> tools, IReadOnlyList<string> subAgents, ContextPolicy? context = null) =>
        new(name, description, Models.Specialist, tools, subAgents, AgentPlacement.ChildWorkflow, MaxModelCalls: 8,
            context ?? new ContextPolicy([], [], 3_000, SpecialistMemory));

    private static AgentDefinition SubAgent(string name, string description, IReadOnlyList<string> tools) =>
        new(name, description, Models.SubAgent, tools, [], AgentPlacement.InWorkflow, MaxModelCalls: 4, ContextPolicy.TaskOnly(1_500));
}

/// <summary>Tool names the model sees.</summary>
public static class ToolNames
{
    // Read-only I/O tools (activities in Vigil.Orchestration).
    public const string QueryAuthEvents = "query_auth_events";
    public const string QueryProcessEvents = "query_process_events";
    public const string QueryNetworkConnections = "query_network_connections";
    public const string LookupIndicator = "lookup_indicator";
    public const string LookupPassiveDns = "lookup_passive_dns";
    public const string GetAsset = "get_asset";
    public const string LookupThreatContext = "lookup_threat_context";
    public const string ListFindings = "list_findings";
    public const string GetEvidence = "get_evidence";

    /// <summary>Persistent memory, read-only: past incident cases and analysts' lessons.</summary>
    public const string SearchMemory = "search_memory";

    // The manager's state tools (deterministic, in the investigation workflow).
    public const string GetInvestigationState = "get_investigation_state";
    public const string RecordConflict = "record_conflict";
    public const string ResolveConflict = "resolve_conflict";
    public const string AddOpenQuestion = "add_open_question";
    public const string SubmitReport = "submit_report";

    public static IReadOnlyList<string> ManagerStateTools { get; } =
        [GetInvestigationState, RecordConflict, ResolveConflict, AddOpenQuestion, SubmitReport];

    /// <summary>The manager asks the analyst a question and waits for the answer (in the investigation workflow).</summary>
    public const string RequestHumanInput = "request_human_input";

    // Proposed response actions (simulated): approval-gated, so the model's call only proposes; a human decides.
    public const string IsolateHost = ResponseActions.IsolateHost;
    public const string DisableAccount = ResponseActions.DisableAccount;
    public const string BlockIp = ResponseActions.BlockIp;

    public static IReadOnlyList<string> ResponseActionTools { get; } = [IsolateHost, DisableAccount, BlockIp];
}
