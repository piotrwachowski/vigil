using System.Text.Json;
using Microsoft.Extensions.AI;
using Temporalio.Extensions.MicrosoftAgentFramework;
using Temporalio.Workflows;
using Vigil.Contracts.Agents;
using Vigil.Contracts.Events;
using Vigil.Orchestration.Agents;

namespace Vigil.Orchestration.Tools;

/// <summary>
/// A collaborator placed <see cref="AgentPlacement.InWorkflow"/>: a nested <see cref="TemporalAgent"/> in the caller's
/// workflow, called as a tool (<c>subAgent.RunAsync(...)</c> wrapped in an <see cref="AIFunction"/>). Each call builds a fresh agent with its own session and a context packet from the broker
/// (selective context), stores its findings as an artifact and logs <c>TASK_REQUESTED</c>/<c>TASK_RESULT</c>. Its model
/// calls are activities of the caller's workflow and count towards that workflow's usage. Without delegation hooks each
/// collaborator runs at most <see cref="AgentRunContext.MaxTasksPerAgent"/> times per workflow. Awaits with
/// <c>ConfigureAwait(true)</c> to stay on the workflow scheduler.
/// </summary>
public sealed class AgentAsToolFunction(
    string caller, AgentSpec target, Func<TemporalAgent> createAgent, AgentRunContext context, bool recordFindings) : AIFunction
{
    public override string Name => CollaboratorTool.Name(target);

    public override string Description => CollaboratorTool.Description(target);

    public override JsonElement JsonSchema => TaskArgument.Schema;

    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        var task = TaskArgument.Read(arguments);
        var hooks = recordFindings ? context.Hooks : null;
        var decision = hooks?.BeforeDelegation(target.Name, task);
        if (decision is { Allowed: false })
        {
            return CollaboratorTool.Refused(target.Name, decision.RefusalReason);
        }

        // Without hooks (a specialist's sub-agents) the workflow's own cap applies. A refusal is a
        // result, not an exception: the plugin fails the run after four rounds of failing tools.
        if (hooks is null && context.CapRefusal(target.Name) is { } refusal)
        {
            return CollaboratorTool.Refused(target.Name, refusal);
        }

        var sequence = context.StartDelegation(target.Name);
        var runId = $"{Workflow.Info.WorkflowId}/{target.Name}-{sequence}";
        await context.Events.EmitAsync(EventTypes.TaskRequested, caller, new
        {
            from = caller,
            to = target.Name,
            task,
            taskId = decision?.TaskId,
            placement = nameof(AgentPlacement.InWorkflow),
            workflowId = Workflow.Info.WorkflowId,
        }).ConfigureAwait(true);

        var packet = await context.BuildContextAsync(target, caller, task).ConfigureAwait(true);
        var agent = createAgent();
        var tokensBefore = context.Tokens;
        var callsBefore = context.ModelCalls;
        var findings = await AgentFindings.RunAsync(
            target.Name, context, () => agent.RunAsync<SpecialistFindings>(packet.Text, cancellationToken: cancellationToken)).ConfigureAwait(true);

        var artifact = await context.StoreFindingsAsync($"{runId}/findings", findings).ConfigureAwait(true);
        context.CompleteDelegation(findings, recordFindings);
        await context.Events.EmitAsync(EventTypes.TaskResult, target.Name, new
        {
            from = target.Name,
            to = caller,
            taskId = decision?.TaskId,
            summary = findings.Summary,
            findings = artifact.Id,
        }).ConfigureAwait(true);

        return hooks is null || decision?.TaskId is not { } taskId
            ? CollaboratorTool.Findings(findings)
            : await hooks.AfterDelegationAsync(target.Name, taskId,
                new SpecialistResult(findings, context.Tokens - tokensBefore, context.ModelCalls - callsBefore)).ConfigureAwait(true);
    }
}
