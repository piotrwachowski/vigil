using Temporalio.Workflows;
using Vigil.Contracts.Agents;
using Vigil.Contracts.Events;
using Vigil.Orchestration.Activities;
using Vigil.Orchestration.Agents;
using Vigil.Orchestration.Events;

namespace Vigil.Orchestration.Workflows;

/// <summary>
/// Generic child workflow: one specialist agent (by name) works on one delegated task and returns structured
/// findings and its usage (all agents in this workflow). Started only by <c>DelegateToAgentFunction</c>, never by
/// orchestration code. Its definition is resolved in an activity (pinned in history), its input comes from the context broker, and its findings are stored as an artifact.
/// </summary>
[Workflow]
public class SpecialistWorkflow
{
    private string _agent = string.Empty;
    private string _step = "starting";
    private AgentRunContext? _context;

    /// <summary>The findings artifact id of a specialist workflow (claim-check reference).</summary>
    public static string FindingsArtifactId(string workflowId) => $"{workflowId}/findings";

    [WorkflowQuery]
    public AgentRunStatus GetStatus() =>
        new(_agent, _step, _context?.Delegations ?? 0, _context?.CompletedDelegations ?? 0);

    [WorkflowRun]
    public async Task<SpecialistResult> RunAsync(SpecialistTask task)
    {
        ArgumentNullException.ThrowIfNull(task);
        _agent = task.Agent;

        _step = "resolving agent definition";
        var specs = await Workflow.ExecuteActivityAsync(
            (AgentCatalogActivities a) => a.ResolveAgents(task.Agent),
            WorkflowDefaults.ResolveAgents);
        var spec = specs.Get(task.Agent);

        // The investigation's per-agent cap also bounds this specialist's sub-agents; clamped, as a
        // Temporal client can start this workflow directly.
        _context = new AgentRunContext(task.InvestigationId, task.Scenario, new WorkflowEvents(task.InvestigationId))
        {
            MaxTasksPerAgent = InvestigationLimits.Clamp(new InvestigationSettings() with
            {
                MaxTasksPerAgent = task.MaxTasksPerAgent ?? new InvestigationSettings().MaxTasksPerAgent,
            }).MaxTasksPerAgent,
        };
        var agent = AgentFactory.Create(specs, task.Agent, _context);

        _step = "building context";
        var packet = await _context.BuildContextAsync(spec, task.RequestedBy, task.Task);
        await _context.Events.EmitAsync(EventTypes.RunStarted, task.Agent, new
        {
            agent = task.Agent,
            parentWorkflowId = Workflow.Info.Parent?.WorkflowId,
            instructionsVersion = spec.InstructionsVersion,
            contextPacket = packet.Id,
        });

        _step = "running";
        var findings = await AgentFindings.RunAsync(task.Agent, _context, () => agent.RunAsync<SpecialistFindings>(packet.Text));

        _step = "storing findings";
        var artifact = await _context.StoreFindingsAsync(FindingsArtifactId(Workflow.Info.WorkflowId), findings);
        await _context.Events.EmitAsync(EventTypes.RunFinished, task.Agent, new
        {
            agent = task.Agent,
            summary = findings.Summary,
            findings = artifact,
        });

        _step = "completed";
        return new SpecialistResult(findings, _context.Tokens, _context.ModelCalls);
    }
}
