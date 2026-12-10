using System.Text.Json;
using Microsoft.Extensions.AI;
using Temporalio.Workflows;
using Vigil.Contracts.Agents;
using Vigil.Contracts.Events;
using Vigil.Orchestration.Agents;
using Vigil.Orchestration.Workflows;

namespace Vigil.Orchestration.Tools;

/// <summary>
/// A collaborator placed <see cref="AgentPlacement.ChildWorkflow"/>: the agent decides to delegate, and the tool runs
/// the target agent in its own <see cref="SpecialistWorkflow"/> child workflow. For the root agent the investigation's
/// hooks decide first (allowlist, cap, budget) and record and ground the result. Logs <c>TASK_REQUESTED</c> before and
/// <c>TASK_RESULT</c> after. Subclasses <see cref="AIFunction"/> (not <c>AIFunctionFactory.Create</c>) and awaits with
/// <c>ConfigureAwait(true)</c>, so it stays on the workflow scheduler; several calls in one model response run in parallel.
/// </summary>
public sealed class DelegateToAgentFunction(string caller, AgentSpec target, AgentRunContext context, bool recordFindings) : AIFunction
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

        if (hooks is null && context.CapRefusal(target.Name) is { } refusal)
        {
            return CollaboratorTool.Refused(target.Name, refusal);
        }

        var sequence = context.StartDelegation(target.Name);
        var childId = $"{Workflow.Info.WorkflowId}/{target.Name}-{sequence}";
        await context.Events.EmitAsync(EventTypes.TaskRequested, caller, new
        {
            from = caller,
            to = target.Name,
            task,
            taskId = decision?.TaskId,
            placement = nameof(AgentPlacement.ChildWorkflow),
            workflowId = childId,
        }).ConfigureAwait(true);

        var request = new SpecialistTask(context.InvestigationId, context.Scenario, target.Name, task, caller, context.MaxTasksPerAgent);
        var result = await Workflow.ExecuteChildWorkflowAsync(
            (SpecialistWorkflow wf) => wf.RunAsync(request),
            new ChildWorkflowOptions { Id = childId, StaticSummary = $"{target.Name}: {CollaboratorTool.Truncate(task, 120)}" }).ConfigureAwait(true);

        context.AddUsage(result.Tokens, result.ModelCalls);
        context.CompleteDelegation(result.Findings, recordFindings);
        await context.Events.EmitAsync(EventTypes.TaskResult, target.Name, new
        {
            from = target.Name,
            to = caller,
            taskId = decision?.TaskId,
            summary = result.Findings.Summary,
            findings = SpecialistWorkflow.FindingsArtifactId(childId),
        }).ConfigureAwait(true);

        return hooks is null || decision?.TaskId is not { } taskId
            ? CollaboratorTool.Findings(result.Findings)
            : await hooks.AfterDelegationAsync(target.Name, taskId, result).ConfigureAwait(true);
    }
}
