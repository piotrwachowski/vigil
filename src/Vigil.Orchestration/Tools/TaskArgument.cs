using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Vigil.Orchestration.Tools;

/// <summary>The single <c>task</c> argument of agent tools (sub-agents and delegations).</summary>
internal static class TaskArgument
{
    public static JsonElement Schema { get; } = JsonElement.Parse(
        """
        {
          "type": "object",
          "properties": {
            "task": {
              "type": "string",
              "description": "A precise, self-contained task: the host, user and indicators involved and the question to answer."
            }
          },
          "required": ["task"]
        }
        """);

    /// <summary>Reads <c>task</c>; a missing or empty value throws, which the model sees as a failed tool call.</summary>
    public static string Read(AIFunctionArguments arguments)
    {
        var value = arguments.TryGetValue("task", out var raw) ? raw switch
        {
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
            string text => text,
            _ => null,
        } : null;

        return string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("The 'task' argument is required and must be a non-empty string.", nameof(arguments))
            : value;
    }
}
