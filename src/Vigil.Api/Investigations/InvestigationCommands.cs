using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Temporalio.Api.Enums.V1;
using Temporalio.Client;
using Temporalio.Exceptions;
using Vigil.Contracts;
using Vigil.Contracts.Agents;
using Vigil.Contracts.Events;
using Vigil.Contracts.Persistence;

namespace Vigil.Api.Investigations;

/// <summary>
/// Commands to investigation workflows, by Temporal name (<see cref="WorkflowNames"/>): the API never references the
/// workflow code. Creation is Update-with-Start on <c>Open</c> (idempotent per id); human decisions are the workflow's
/// validated Updates. A refused command becomes a <see cref="CommandRejectedException"/> with its HTTP status.
/// </summary>
/// <remarks>
/// An <c>Idempotency-Key</c> names the Update (Temporal returns the first result for a repeated id within a run). A reused
/// key with a different request is answered 422: the API compares the request with the decision the first request
/// recorded (its <c>HUMAN_DECISION</c> event, written before the receipt returns), so a different decision is never
/// silently answered with the earlier receipt.
/// </remarks>
public sealed partial class InvestigationCommands(
    ITemporalClient client, IInvestigationStore investigations, IEventLog events, IConfiguration configuration, TimeProvider time)
{
    /// <summary>Longest accepted <c>Idempotency-Key</c> (a UUID is 36 characters).</summary>
    public const int MaxIdempotencyKeyLength = 128;

    private string TaskQueue => configuration["Vigil:TaskQueue"] ?? TaskQueues.Investigations;

    public async Task<InvestigationTicket> CreateAsync(CreateInvestigationRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var id = request.Id ?? $"inv-{time.GetUtcNow():yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..8]}".ToString(CultureInfo.InvariantCulture);

        // Temporal rejects a reused id only while it remembers the closed workflow (retention; a dev server forgets all on
        // restart). The registry remembers for good: an id it holds that Temporal does not run is refused here, and the
        // workflow's registration refuses it again if the two race.
        if (request.Id is not null && await investigations.GetAsync(id, cancellationToken) is not null && !await TemporalKnowsAsync(id, cancellationToken))
        {
            throw new CommandRejectedException(StatusCodes.Status409Conflict, "Investigation exists",
                $"Investigation '{id}' already ran and is closed; its id cannot be reused.");
        }

        var start = WithStartWorkflowOperation.Create(
            WorkflowNames.Investigation,
            [new InvestigationRequest(id, request.Scenario, request.Alert, request.Settings)],
            new WorkflowOptions(id, TaskQueue)
            {
                IdConflictPolicy = WorkflowIdConflictPolicy.UseExisting,
                IdReusePolicy = WorkflowIdReusePolicy.RejectDuplicate,
                StaticSummary = $"{request.Scenario}: {(request.Alert.Length > 120 ? request.Alert[..120] + "…" : request.Alert)}",
            });
        try
        {
            return await client.ExecuteUpdateWithStartWorkflowAsync<InvestigationTicket>(
                WorkflowNames.Updates.Open, [], new WorkflowUpdateWithStartOptions(start) { Rpc = new RpcOptions { CancellationToken = cancellationToken } });
        }
        catch (WorkflowAlreadyStartedException)
        {
            throw IdTaken(id);
        }
        catch (WorkflowUpdateFailedException)
        {
            // The workflow ended before its Open update completed. If its registration found the id taken (a race the
            // pre-check above cannot see), that is the same 409; anything else stays a failure.
            if (await FailureTypeAsync(id, cancellationToken) == WorkflowNames.InvestigationExists)
            {
                throw IdTaken(id);
            }

            throw;
        }
    }

    private static CommandRejectedException IdTaken(string id) =>
        new(StatusCodes.Status409Conflict, "Investigation exists", $"Investigation '{id}' already ran and is closed; its id cannot be reused.");

    /// <summary>The error type of the failure that ended the workflow <paramref name="id"/>, or null if it did not fail.</summary>
    private async Task<string?> FailureTypeAsync(string id, CancellationToken cancellationToken)
    {
        try
        {
            await client.GetWorkflowHandle(id).GetResultAsync(rpcOptions: new RpcOptions { CancellationToken = cancellationToken });
            return null;
        }
        catch (WorkflowFailedException failed)
        {
            for (Exception? cause = failed; cause is not null; cause = cause.InnerException)
            {
                if (cause is ApplicationFailureException application)
                {
                    return application.ErrorType;
                }
            }

            return null;
        }
    }

    /// <summary>
    /// Refuses a malformed <c>Idempotency-Key</c> before anything runs: 1 to <see cref="MaxIdempotencyKeyLength"/>
    /// characters from <c>A-Z a-z 0-9 - _</c>. Shared by every command that takes one.
    /// </summary>
    public static void CheckIdempotencyKey(string? idempotencyKey)
    {
        if (!string.IsNullOrWhiteSpace(idempotencyKey) && (idempotencyKey.Length > MaxIdempotencyKeyLength || !KeyPattern().IsMatch(idempotencyKey)))
        {
            throw new CommandRejectedException(StatusCodes.Status400BadRequest, "Invalid Idempotency-Key",
                $"An Idempotency-Key has 1 to {MaxIdempotencyKeyLength} characters from A-Z, a-z, 0-9, '-' and '_' (a UUID fits).");
        }
    }

    private async Task<bool> TemporalKnowsAsync(string id, CancellationToken cancellationToken)
    {
        try
        {
            await client.GetWorkflowHandle(id).DescribeAsync(new WorkflowDescribeOptions { Rpc = new RpcOptions { CancellationToken = cancellationToken } });
            return true;
        }
        catch (RpcException e) when (e.Code == RpcException.StatusCode.NotFound)
        {
            return false;
        }
    }

    public Task<DecisionReceipt> DecideActionAsync(string id, ActionDecision decision, string? idempotencyKey, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(decision);
        return UpdateAsync(id, WorkflowNames.Updates.DecideAction, decision,
            new Recorded(decision.ActionId, decision.Decision, decision.Actor, decision.Reason, null), idempotencyKey, cancellationToken);
    }

    public Task<DecisionReceipt> AnswerAsync(string id, InformationAnswer answer, string? idempotencyKey, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(answer);
        return UpdateAsync(id, WorkflowNames.Updates.ProvideInformation, answer,
            new Recorded(answer.RequestId, "answered", answer.Actor, answer.Answer, null), idempotencyKey, cancellationToken);
    }

    public Task<DecisionReceipt> ReviewAsync(string id, ReviewDecision review, string? idempotencyKey, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(review);
        return UpdateAsync(id, WorkflowNames.Updates.SubmitReview, review,
            new Recorded(null, review.Verdict, review.Actor, review.Reason, review.Instructions), idempotencyKey, cancellationToken);
    }

    private async Task<DecisionReceipt> UpdateAsync(
        string id, string update, object argument, Recorded request, string? idempotencyKey, CancellationToken cancellationToken)
    {
        var options = new WorkflowUpdateOptions { Rpc = new RpcOptions { CancellationToken = cancellationToken } };
        CheckIdempotencyKey(idempotencyKey);
        var keyed = !string.IsNullOrWhiteSpace(idempotencyKey);
        if (keyed)
        {
            options.Id = $"{update}:{idempotencyKey}";
        }

        DecisionReceipt receipt;
        try
        {
            receipt = await client.GetWorkflowHandle(id).ExecuteUpdateAsync<DecisionReceipt>(update, [argument], options);
        }
        catch (WorkflowUpdateFailedException e) when (e.InnerException is ApplicationFailureException { ErrorType: WorkflowNames.InvalidHumanDecision } refused)
        {
            throw new CommandRejectedException(StatusCodes.Status409Conflict, "Decision refused", refused.Message);
        }
        catch (RpcException e) when (e.Code == RpcException.StatusCode.NotFound)
        {
            throw await investigations.GetAsync(id, cancellationToken) is null
                ? new CommandRejectedException(StatusCodes.Status404NotFound, "Unknown investigation", $"Investigation '{id}' does not exist.")
                : new CommandRejectedException(StatusCodes.Status409Conflict, "Investigation closed", $"Investigation '{id}' is closed; it takes no more decisions.");
        }

        if (keyed && !await MatchesAsync(id, receipt, request, cancellationToken))
        {
            throw new CommandRejectedException(StatusCodes.Status422UnprocessableEntity, "Idempotency-Key reused",
                "This Idempotency-Key was already used for a different decision, which stands; send this decision with a new key.");
        }

        return receipt;
    }

    /// <summary>Whether the decision the receipt names is the one requested (a retry), not another request under the same key.</summary>
    private async Task<bool> MatchesAsync(string id, DecisionReceipt receipt, Recorded request, CancellationToken cancellationToken)
    {
        foreach (var stored in await events.ReadAsync(id, cancellationToken: cancellationToken))
        {
            if (stored.Event.Type != EventTypes.HumanDecision)
            {
                continue;
            }

            var payload = JsonElement.Parse(stored.Event.Payload);
            if (Text(payload, "decisionId") != receipt.DecisionId)
            {
                continue;
            }

            return (request.Subject is null || Text(payload, "subject") == request.Subject)
                && Text(payload, "decision") == request.Decision
                && Text(payload, "actor") == request.Actor.Trim()
                && Text(payload, "reason") == request.Reason
                && (request.Subject is not null || Text(payload, "detail") == request.Detail);
        }

        // The workflow writes the event before it answers, so this is not expected; without a record there is nothing to
        // compare, and the receipt is the workflow's own answer.
        return true;
    }

    private static string? Text(JsonElement payload, string name) =>
        payload.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    [GeneratedRegex("^[A-Za-z0-9_-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex KeyPattern();

    /// <summary>What the domain records for a human decision (its <c>HUMAN_DECISION</c> event); <c>Subject</c> null for a review.</summary>
    private sealed record Recorded(string? Subject, string Decision, string Actor, string Reason, string? Detail);
}

/// <summary>A command the workflow or Temporal refused, with the HTTP status and ProblemDetails it maps to.</summary>
public sealed class CommandRejectedException(int status, string title, string detail) : Exception(detail)
{
    public int Status { get; } = status;

    public string Title { get; } = title;
}
