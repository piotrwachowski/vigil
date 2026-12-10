using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace Vigil.Simulation.Models;

/// <summary>
/// One model call as a script sees it: the agent (from the instructions), its turn (assistant messages so far), the
/// scenario and the task (from the context packet in the first user message), and the conversation.
/// </summary>
public sealed partial record ScriptedTurn(string Agent, int Turn, IReadOnlyList<ChatMessage> Messages, ChatOptions? Options)
{
    /// <summary>The scenario named in the context packet (<c>&lt;investigation scenario="..."&gt;</c>).</summary>
    public string? Scenario { get; } = Match(ScenarioAttribute(), Messages);

    /// <summary>The task text from the context packet (<c>&lt;task&gt;...&lt;/task&gt;</c>), decoded.</summary>
    public string Task { get; } = Match(TaskElement(), Messages) is { } task ? WebUtility.HtmlDecode(task) : string.Empty;

    /// <summary>Names of the tools this agent has called so far in the conversation.</summary>
    public IReadOnlyList<string> CalledTools { get; } =
        [.. Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Select(c => c.Name)];

    /// <summary>Tool results received so far, as raw text.</summary>
    public IReadOnlyList<string> ToolResults { get; } =
        [.. Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Select(r => r.Result?.ToString() ?? string.Empty)];

    private static string? Match(Regex regex, IReadOnlyList<ChatMessage> messages)
    {
        var first = messages.FirstOrDefault(m => m.Role == ChatRole.User)?.Text ?? string.Empty;
        var match = regex.Match(first);
        return match.Success ? match.Groups[1].Value : null;
    }

    [GeneratedRegex("<investigation id=\"[^\"]*\" scenario=\"([^\"]+)\"", RegexOptions.CultureInvariant)]
    private static partial Regex ScenarioAttribute();

    [GeneratedRegex("<task from=\"[^\"]*\">(.*?)</task>", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex TaskElement();
}

/// <summary>
/// A deterministic <see cref="IChatClient"/> for credential-free runs (demo, crash/resume harness, tests). The agent is
/// read from the instructions (prompt files start with <c># Title (agent_name)</c>); the script decides from the agent,
/// its turn and the conversation, so concurrent agents never interfere.
/// </summary>
public sealed partial class ScriptedChatClient(Func<ScriptedTurn, ChatResponse> script, TimeSpan delayPerCall = default) : IChatClient
{
    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var turn = Describe(messages, options);
        if (delayPerCall > TimeSpan.Zero)
        {
            await Task.Delay(delayPerCall, cancellationToken);
        }

        return script(turn);
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var response = await GetResponseAsync(messages, options, cancellationToken);
        foreach (var update in response.ToChatResponseUpdates())
        {
            yield return update;
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType?.IsInstanceOfType(this) == true ? this : null;

    public void Dispose()
    {
    }

    /// <summary>The agent and turn of a call.</summary>
    public static ScriptedTurn Describe(IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        var list = messages as IReadOnlyList<ChatMessage> ?? [.. messages];
        var match = AgentMarker().Match(options?.Instructions ?? string.Empty);
        return new ScriptedTurn(
            match.Success ? match.Groups[1].Value : "<unknown>",
            list.Count(message => message.Role == ChatRole.Assistant),
            list,
            options);
    }

    [GeneratedRegex(@"^#[^\n]*\((\w+)\)", RegexOptions.CultureInvariant)]
    private static partial Regex AgentMarker();
}
