using System.Text.Json;
using Temporalio.Activities;
using Vigil.Contracts.Artifacts;
using Vigil.Contracts.Events;
using Vigil.Domain;
using Vigil.Orchestration.Events;

namespace Vigil.Orchestration.Activities;

/// <summary>An approved response action to carry out, with the decision that approved it.</summary>
public sealed record ActionExecution(
    string InvestigationId, string WorkflowId, string ActionId, string Kind, string Target, string DecisionId, string ApprovedBy, string Reason);

/// <summary>What carrying out an action produced.</summary>
public sealed record ActionReceipt(string ActionId, string Kind, string Target, bool Simulated, DateTimeOffset ExecutedAt, ArtifactRef Record);

/// <summary>
/// Response actions (isolate a host, disable an account, block an IP). <b>Simulated</b>: no system is touched; the action
/// is recorded as an <c>action</c> artifact and an <c>ACTION_EXECUTED</c> event naming the approving decision. Only the
/// investigation workflow calls this, and only for an action a human approved. Idempotent by action id.
/// </summary>
public sealed class ResponseActionActivities(VigilWorkerServices services)
{
    public const string ExecuteActivity = "Vigil.Actions.Execute";

    [Activity(ExecuteActivity)]
    public async Task<ActionReceipt> ExecuteAsync(ActionExecution request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var cancellationToken = ActivityExecutionContext.Current.CancellationToken;
        var now = services.Time.GetUtcNow();
        var content = JsonSerializer.Serialize(new
        {
            request.ActionId,
            request.Kind,
            request.Target,
            simulated = true,
            approval = new { request.DecisionId, request.ApprovedBy, request.Reason },
        }, WorkflowEvents.Json);
        var artifact = new Artifact(
            $"{request.InvestigationId}/{request.ActionId}", request.InvestigationId, ArtifactKinds.Action, "vigil", now,
            content, Evidence.Hash(content), ExecuteActivity, $"{request.Kind} {request.Target} (simulated), approved by {request.ApprovedBy}");

        await services.Artifacts.PutAsync(artifact, cancellationToken);
        await services.Events.AppendAsync([new InvestigationEvent(
            $"{artifact.Id}#executed", request.InvestigationId, EventTypes.ActionExecuted, "vigil", now,
            JsonSerializer.Serialize(new
            {
                request.ActionId,
                request.Kind,
                request.Target,
                simulated = true,
                request.DecisionId,
                request.ApprovedBy,
                record = artifact.Ref,
            }, WorkflowEvents.Json),
            request.WorkflowId)], cancellationToken);
        return new ActionReceipt(request.ActionId, request.Kind, request.Target, Simulated: true, now, artifact.Ref);
    }
}
