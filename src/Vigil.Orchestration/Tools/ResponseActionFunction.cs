using System.Text.Json;
using Microsoft.Extensions.AI;
using Vigil.Contracts.Agents;

namespace Vigil.Orchestration.Tools;

/// <summary>
/// A response action tool (<c>isolate_host</c>, <c>disable_account</c>, <c>block_ip</c>). The workflow always wraps it in
/// <see cref="ApprovalRequiredAIFunction"/>, so the model's call only <i>proposes</i> the action: the plugin hands the
/// request to the workflow, a human decides, and only an approved call reaches <see cref="InvokeCoreAsync"/>. Even then
/// it runs only what the investigation recorded as approved (a second, independent check), through
/// <paramref name="execute"/>. Subclasses <see cref="AIFunction"/> and awaits with <c>ConfigureAwait(true)</c>.
/// </summary>
public sealed class ResponseActionFunction(string kind, Func<ActionCall, Task<object>> execute) : AIFunction
{
    public override string Name => kind;

    public override string Description => kind switch
    {
        ResponseActions.IsolateHost => "Proposes isolating a host from the network (simulated). A human analyst must approve it; the result says whether it ran.",
        ResponseActions.DisableAccount => "Proposes disabling a user account (simulated). A human analyst must approve it; the result says whether it ran.",
        ResponseActions.BlockIp => "Proposes blocking an IP address at the perimeter (simulated). A human analyst must approve it; the result says whether it ran.",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Not a response action."),
    };

    public override JsonElement JsonSchema { get; } = Schema(TargetParameter(kind));

    /// <summary>The argument naming the action's target.</summary>
    public static string TargetParameter(string kind) => kind switch
    {
        ResponseActions.IsolateHost => "host",
        ResponseActions.DisableAccount => "account",
        ResponseActions.BlockIp => "ip",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Not a response action."),
    };

    /// <summary>Reads a call to a response action tool (also the call inside an approval request).</summary>
    public static ActionCall Read(string kind, IDictionary<string, object?>? arguments) => new(
        kind,
        ToolArguments.String(arguments, TargetParameter(kind))?.Trim() ?? string.Empty,
        ToolArguments.String(arguments, "reason") ?? string.Empty,
        ToolArguments.Strings(arguments, "evidence"));

    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken) =>
        await execute(Read(kind, arguments)).ConfigureAwait(true);

    private static JsonElement Schema(string target) => JsonElement.Parse(
        $$"""
        {
          "type": "object",
          "properties": {
            "{{target}}": { "type": "string", "description": "The target exactly as the evidence names it." },
            "reason": { "type": "string", "description": "Why the evidence justifies this action now." },
            "evidence": {
              "type": "array",
              "items": { "type": "string" },
              "description": "Evidence ids (ev-...) the findings cite that show the target and the threat."
            }
          },
          "required": ["{{target}}", "reason", "evidence"]
        }
        """);
}

/// <summary>A response action as the model called it.</summary>
public sealed record ActionCall(string Kind, string Target, string Reason, IReadOnlyList<string> Evidence);
