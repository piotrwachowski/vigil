using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Temporalio.Client;
using Temporalio.Exceptions;
using Vigil.Api.Auth;
using Vigil.Api.Investigations;
using Vigil.Contracts;
using Vigil.Contracts.Memory;

namespace Vigil.Api.Memory;

/// <summary>
/// Persistent memory: read the cases and lessons of a scope; a lead takes one out of use or puts it back. The
/// change runs as the <c>MemoryCuration</c> workflow on the worker (the API never writes the database).
/// </summary>
public static class MemoryEndpoints
{
    public static IEndpointRouteBuilder MapVigilMemory(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var memory = app.MapGroup("/api/memory").WithTags("Memory").RequireAuthorization(VigilPolicies.Read)
            .ProducesProblem(StatusCodes.Status401Unauthorized);
        memory.MapGet("/", ListAsync).WithName("ListMemory")
            .WithSummary("The newest incident cases and lessons of a memory scope (kind: incident_case or lesson; limit 1 to 500, default 100).");
        memory.MapPost("/status", ChangeStatusAsync).WithName("ChangeMemoryStatus")
            .WithSummary("A lead takes a memory item out of use (not_in_use) or puts it back (in_use), with a reason.")
            .RequireAuthorization(VigilPolicies.Curate).ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        return app;
    }

    /// <summary>The limit, scope and kind are bounded and checked.</summary>
    private static async Task<Ok<IReadOnlyList<MemoryItemView>>> ListAsync(
        IMemoryStore store,
        CancellationToken cancellationToken,
        [StringLength(200, MinimumLength = 1)] string scope = MemoryScopes.Default,
        [AllowedValues(null, MemoryKinds.IncidentCase, MemoryKinds.Lesson)] string? kind = null,
        [Range(1, 500)] int limit = 100) =>
        TypedResults.Ok<IReadOnlyList<MemoryItemView>>([.. (await store.ListAsync(scope, kind, limit, cancellationToken)).Select(MemoryItemView.From)]);

    private static async Task<Ok<MemoryStatusReceipt>> ChangeStatusAsync(
        MemoryStatusRequest request, ClaimsPrincipal user, [FromHeader(Name = InvestigationEndpoints.IdempotencyHeader)] string? idempotencyKey,
        MemoryCommands commands, CancellationToken cancellationToken) =>
        TypedResults.Ok(await commands.ChangeStatusAsync(
            new MemoryStatusChange(request.ItemId, request.Scope ?? MemoryScopes.Default, request.Status, user.Actor(), request.Reason),
            idempotencyKey, cancellationToken));
}

/// <summary>Take a memory item out of use or put it back.</summary>
/// <param name="Status"><c>not_in_use</c> or <c>in_use</c>.</param>
/// <param name="Scope">The item's memory scope; <c>default</c> when absent.</param>
public sealed record MemoryStatusRequest(
    [property: Required, StringLength(512, MinimumLength = 1)] string ItemId,
    [property: Required, AllowedValues(MemoryStatuses.InUse, MemoryStatuses.NotInUse)] string Status,
    [property: Required, StringLength(2_000, MinimumLength = 1), HumanText] string Reason,
    [property: StringLength(200)] string? Scope = null);

/// <summary>A memory item as people read it (no embedding).</summary>
/// <param name="Text">What the agents are shown.</param>
public sealed record MemoryItemView(
    string Id,
    string Scope,
    string Kind,
    string InvestigationId,
    string DecisionId,
    string DecidedBy,
    DateTimeOffset DecidedAt,
    string Alert,
    IReadOnlyList<string> Entities,
    string? Classification,
    string? Disposition,
    string Reason,
    string Text,
    string Status,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset? ReviewBy,
    IReadOnlyList<string> ConflictsWith,
    MemoryStatusNote? LastChange)
{
    public static MemoryItemView From(MemoryItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        var w = item.Write;
        return new(w.Id, w.Scope, w.Kind, w.InvestigationId, w.DecisionId, w.Actor, w.DecidedAt, w.Alert, w.Entities, w.Classification,
            w.Disposition, w.Reason, w.Text, item.Status, item.ExpiresAt, item.ReviewBy, item.ConflictsWith, item.LastChange);
    }
}

/// <summary>
/// Starts the <c>MemoryCuration</c> workflow by name and waits for its receipt. The workflow id is a hash of the person, the
/// request and the idempotency key: a repeated request returns the first result instead of changing the item twice, while
/// another person or another request with the same key is a different change, and no client-chosen id (an investigation's,
/// another caller's key) can collide with it.
/// </summary>
public sealed class MemoryCommands(ITemporalClient client, IConfiguration configuration)
{
    private string TaskQueue => configuration["Vigil:TaskQueue"] ?? TaskQueues.Investigations;

    public async Task<MemoryStatusReceipt> ChangeStatusAsync(MemoryStatusChange change, string? idempotencyKey, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        InvestigationCommands.CheckIdempotencyKey(idempotencyKey);
        var id = WorkflowId(change, idempotencyKey);
        var rpc = new RpcOptions { CancellationToken = cancellationToken };
        try
        {
            WorkflowHandle handle;
            try
            {
                // UseExisting covers a change still running; RejectDuplicate a finished one, whose result is then returned.
                handle = await client.StartWorkflowAsync(WorkflowNames.MemoryCuration, [change], new WorkflowOptions(id, TaskQueue)
                {
                    IdConflictPolicy = Temporalio.Api.Enums.V1.WorkflowIdConflictPolicy.UseExisting,
                    IdReusePolicy = Temporalio.Api.Enums.V1.WorkflowIdReusePolicy.RejectDuplicate,
                    StaticSummary = $"{change.Status}: {change.ItemId}",
                    Rpc = rpc,
                });
            }
            catch (WorkflowAlreadyStartedException)
            {
                handle = client.GetWorkflowHandle(id);
            }

            return await handle.GetResultAsync<MemoryStatusReceipt>(rpcOptions: rpc);
        }
        catch (WorkflowFailedException e) when (e.InnerException?.InnerException is ApplicationFailureException { ErrorType: WorkflowNames.UnknownMemoryItem } unknown)
        {
            throw new CommandRejectedException(StatusCodes.Status404NotFound, "Unknown memory item", unknown.Message);
        }
        catch (WorkflowFailedException e) when (e.InnerException?.InnerException is ApplicationFailureException { ErrorType: WorkflowNames.InvalidMemoryChange } refused)
        {
            throw new CommandRejectedException(StatusCodes.Status409Conflict, "Change refused", refused.Message);
        }
    }

    /// <summary><c>memory-status-</c> and 32 hex digits of SHA-256 over the actor, scope, item, status and key (a new id without a key).</summary>
    public static string WorkflowId(MemoryStatusChange change, string? idempotencyKey)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            return $"memory-status-{Guid.NewGuid():N}";
        }

        var request = string.Join('\n', change.Actor, change.Scope, change.ItemId, change.Status, idempotencyKey);
        return $"memory-status-{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(request)))[..32]}";
    }
}
