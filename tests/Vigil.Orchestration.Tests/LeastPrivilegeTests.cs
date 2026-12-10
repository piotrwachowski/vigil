using Microsoft.Extensions.AI;
using Vigil.Agents;
using Vigil.Contracts.Agents;
using Vigil.Orchestration.Agents;
using Vigil.Orchestration.Events;
using Vigil.Orchestration.Investigations;
using Vigil.Orchestration.Tests.Support;
using Vigil.Simulation.Models;
using Vigil.Simulation.Scenarios;

namespace Vigil.Orchestration.Tests;

/// <summary>
/// Least privilege, table-driven: each agent's effective tool set, as the agent factory builds it and as
/// the model sees it in a run, equals its catalog allowlist, and the table below. Changing an agent's privileges means
/// changing this table on purpose. Response actions belong to the SOC Manager only and are always approval-gated.
/// </summary>
public sealed class LeastPrivilegeTests(TemporalServerFixture server)
{
    private static readonly string[] ManagerTools =
    [
        "get_investigation_state", "record_conflict", "resolve_conflict", "add_open_question", "submit_report",
        "request_human_input", "isolate_host", "disable_account", "block_ip", "search_memory",
        "delegate_to_identity", "delegate_to_endpoint", "delegate_to_network", "delegate_to_threat_intel",
        "delegate_to_forensics", "delegate_to_risk_assessment",
    ];

    /// <summary>The expected allowlist of every agent: the reviewed source of truth for this test.</summary>
    public static TheoryData<string, string[]> Allowlists() => [.. Table.Select(row => (row.Key, row.Value))];

    private static readonly Dictionary<string, string[]> Table = new(StringComparer.Ordinal)
    {
        [AgentDefinitions.SocManager] = ManagerTools,
        [AgentDefinitions.Identity] = ["query_auth_events", "get_asset"],
        [AgentDefinitions.Endpoint] = ["query_process_events", "get_asset", "delegate_to_process_events", "delegate_to_endpoint_timeline", "delegate_to_config_assessment"],
        [AgentDefinitions.Network] = ["query_network_connections", "lookup_passive_dns"],
        [AgentDefinitions.ThreatIntel] = ["query_network_connections", "lookup_indicator", "delegate_to_ioc_enrichment", "delegate_to_reputation", "delegate_to_threat_context"],
        [AgentDefinitions.Forensics] = ["list_findings", "get_evidence", "delegate_to_evidence_correlation", "delegate_to_timeline_reconstruction", "delegate_to_incident_summary"],
        [AgentDefinitions.RiskAssessment] = ["list_findings", "get_asset"],
        [AgentDefinitions.IocEnrichment] = ["lookup_indicator", "lookup_passive_dns"],
        [AgentDefinitions.Reputation] = ["lookup_indicator"],
        [AgentDefinitions.ThreatContext] = ["lookup_threat_context", "lookup_passive_dns"],
        [AgentDefinitions.ProcessEvents] = ["query_process_events"],
        [AgentDefinitions.EndpointTimeline] = ["query_auth_events", "query_process_events", "query_network_connections"],
        [AgentDefinitions.ConfigAssessment] = ["get_asset"],
        [AgentDefinitions.EvidenceCorrelation] = ["list_findings", "get_evidence"],
        [AgentDefinitions.TimelineReconstruction] = ["list_findings", "get_evidence"],
        [AgentDefinitions.IncidentSummary] = ["list_findings"],
    };

    [Fact]
    public void The_response_actions_the_domain_checks_are_the_tools_the_manager_has()
    {
        Domain.ResponseActionTargets.Kinds.Should().Equal(ResponseActions.All);
        ToolNames.ResponseActionTools.Should().Equal(ResponseActions.All);
    }

    [Fact]
    public void The_table_covers_every_agent_in_the_catalog()
    {
        AgentCatalog.CreateDefault().Definitions.Select(d => d.Name)
            .Should().BeEquivalentTo(Table.Keys);
    }

    [Theory]
    [MemberData(nameof(Allowlists))]
    public void The_effective_tool_set_equals_the_catalog_allowlist(string agent, string[] expected)
    {
        var catalog = AgentCatalog.CreateDefault();
        var spec = catalog.Spec(agent);
        var allowlist = spec.Tools.Concat(spec.Collaborators.Select(c => $"delegate_to_{c}")).ToList();
        allowlist.Should().BeEquivalentTo(expected, "the catalog allowlist matches the reviewed table");

        var tools = EffectiveTools(catalog, agent);
        tools.Select(t => t.Name).Should().BeEquivalentTo(expected, "the factory gives the agent exactly its allowlist");

        var actions = tools.Where(t => ResponseActions.All.Contains(t.Name)).ToList();
        if (agent == AgentDefinitions.SocManager)
        {
            actions.Should().HaveCount(3).And.AllBeOfType<ApprovalRequiredAIFunction>("a response action is only ever a proposal");
        }
        else
        {
            actions.Should().BeEmpty("only the SOC Manager may propose response actions");
        }
    }

    [Fact]
    public async Task In_a_run_every_agent_sees_exactly_its_allowlist()
    {
        var spy = new SpyChatClient(ScenarioScripts.CreateClient());
        await ScenarioRunner.RunAsync(server, SuspiciousLaptopScenario.Create(), client: spy);

        var expected = Table;
        var observed = spy.Calls.Where(c => c.Options?.Tools is { Count: > 0 }).GroupBy(c => c.Agent).ToList();
        observed.Should().HaveCountGreaterThanOrEqualTo(8, "the true positive involves the manager, six specialists and sub-agents");
        foreach (var calls in observed)
        {
            foreach (var call in calls)
            {
                call.Options!.Tools!.Select(t => t.Name).Should().BeEquivalentTo(expected[calls.Key], $"{calls.Key} in turn {call.Turn}");
            }
        }
    }

    /// <summary>The tools the agent factory builds for <paramref name="agent"/>, with the workflow tools its workflow provides.</summary>
    private static List<AITool> EffectiveTools(AgentCatalog catalog, string agent)
    {
        var specs = catalog.Resolve(agent);
        var context = new AgentRunContext("inv-privilege", SuspiciousLaptopScenario.Name, new WorkflowEvents("inv-privilege"));
        IReadOnlyDictionary<string, AIFunction>? workflowTools = null;
        if (agent == AgentDefinitions.SocManager)
        {
            var settings = new InvestigationSettings();
            var runtime = InvestigationRuntime.Start(new InvestigationRequest("inv-privilege", SuspiciousLaptopScenario.Name, "alert"), settings);
            workflowTools = runtime.StateTools().Concat(new HumanLoop(runtime.Investigation, context.Events, settings).Tools())
                .ToDictionary(StringComparer.Ordinal);
        }

        return [.. AgentFactory.Tools(specs, specs.Get(agent), context, workflowTools)];
    }
}
