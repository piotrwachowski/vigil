using System.Text.Json;
using Microsoft.Extensions.AI;
using Vigil.Agents;

namespace Vigil.Orchestration.Tools;

/// <summary>
/// <c>request_human_input</c>: the manager asks the analyst a question (<c>INFORMATION_REQUEST</c>) and the tool call
/// waits, durably and without holding a worker, for the <c>ProvideInformation</c> Update or a timeout
/// (<paramref name="ask"/>). The answer is the tool result. Subclasses <see cref="AIFunction"/> and awaits with
/// <c>ConfigureAwait(true)</c>, so the wait stays on the workflow scheduler.
/// </summary>
public sealed class RequestHumanInputFunction(Func<string, Task<object>> ask) : AIFunction
{
    private static readonly JsonElement SchemaElement = JsonElement.Parse(
        """
        {
          "type": "object",
          "properties": {
            "question": {
              "type": "string",
              "description": "One precise question only a human can answer (business context, whether an activity was expected)."
            }
          },
          "required": ["question"]
        }
        """);

    public override string Name => ToolNames.RequestHumanInput;

    public override string Description =>
        "Asks the human analyst a question and waits for the answer (or a timeout, after which you continue without it).";

    public override JsonElement JsonSchema => SchemaElement;

    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken) =>
        await ask(ToolArguments.String(arguments, "question") ?? string.Empty).ConfigureAwait(true);
}
