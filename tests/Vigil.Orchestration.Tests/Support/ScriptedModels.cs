using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Temporalio.Extensions.MicrosoftAgentFramework;
using Temporalio.Extensions.MicrosoftAgentFramework.Testing;
using Vigil.Agents;
using Vigil.Contracts.Agents;
using Vigil.Contracts.Persistence;
using Vigil.Worker.Models;

namespace Vigil.Orchestration.Tests.Support;

/// <summary>
/// Deterministic model scripts per agent, on the plugin's <see cref="FakeChatClient"/>. A call is routed to the agent
/// named in its instructions (prompt files start with <c># Title (agent_name)</c>) and answered by the step whose index
/// is the number of assistant messages already in that conversation, so concurrent agents never steal each other's
/// steps. The last step repeats. Every call is recorded (spy).
/// </summary>
public sealed partial class ScriptedModels
{
    private readonly Dictionary<string, IReadOnlyList<Func<ScriptCall, ChatResponse>>> _scripts = new(StringComparer.Ordinal);

    public ScriptedModels()
    {
        Client = new FakeChatClient(Respond);
    }

    public FakeChatClient Client { get; }

    /// <summary>Every model call, in the order the worker made them.</summary>
    public ConcurrentQueue<ScriptCall> Calls { get; } = new();

    public ScriptedModels On(string agent, params Func<ScriptCall, ChatResponse>[] steps)
    {
        _scripts[agent] = steps;
        return this;
    }

    public int CallsTo(string agent) => Calls.Count(call => call.Agent == agent);

    /// <summary>
    /// The plugin with every model alias mapped to the scripted client; with an event log, calls go through the worker's
    /// <see cref="RecordingChatClient"/> (MODEL_CALL events), exactly as on the worker.
    /// </summary>
    public MicrosoftAgentFrameworkPlugin Plugin(IEventLog? events = null) => new(new MicrosoftAgentFrameworkPluginOptions
    {
        ChatClients = new[] { AgentDefinitions.Models.Manager, AgentDefinitions.Models.Specialist, AgentDefinitions.Models.SubAgent }
            .ToDictionary(alias => alias, alias =>
            {
                IChatClient client = events is null ? Client : new RecordingChatClient(Client, events, TimeProvider.System, alias);
                return (Func<IChatClient>)(() => client);
            }),
    });

    private ChatResponse Respond(FakeChatClientCall call)
    {
        var instructions = call.Options?.Instructions ?? string.Empty;
        var match = AgentMarker().Match(instructions);
        var agent = match.Success ? match.Groups[1].Value : "<unknown>";
        var turn = call.Messages.Count(message => message.Role == ChatRole.Assistant);
        var scriptCall = new ScriptCall(agent, turn, call.Messages, call.Options);
        Calls.Enqueue(scriptCall);

        if (!_scripts.TryGetValue(agent, out var steps) || steps.Count == 0)
        {
            throw new InvalidOperationException($"No model script for agent '{agent}'.");
        }

        var response = steps[Math.Min(turn, steps.Count - 1)](scriptCall);
        response.ModelId ??= "scripted-model";
        response.Usage ??= new UsageDetails
        {
            InputTokenCount = call.Messages.Sum(m => m.Text.Length) / 4,
            OutputTokenCount = Math.Max(1, (response.Text.Length / 4) + (10 * response.Messages.Sum(m => m.Contents.OfType<FunctionCallContent>().Count()))),
        };
        response.Usage.TotalTokenCount ??= response.Usage.InputTokenCount + response.Usage.OutputTokenCount;
        return response;
    }

    [GeneratedRegex(@"^#[^\n]*\((\w+)\)", RegexOptions.CultureInvariant)]
    private static partial Regex AgentMarker();
}

/// <summary>One model call as the script sees it.</summary>
public sealed record ScriptCall(string Agent, int Turn, IReadOnlyList<ChatMessage> Messages, ChatOptions? Options)
{
    public IEnumerable<FunctionResultContent> ToolResults => Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>();

    public IReadOnlyList<string> ToolNames => Options?.Tools?.Select(tool => tool.Name).ToList() ?? [];
}

/// <summary>Scripted model replies.</summary>
public static class Reply
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static Func<ScriptCall, ChatResponse> Text(string text) =>
        _ => new ChatResponse(new ChatMessage(ChatRole.Assistant, text));

    /// <summary>One response with one or more tool calls (several run in parallel).</summary>
    public static Func<ScriptCall, ChatResponse> ToolCalls(params (string Name, object? Arguments)[] calls) =>
        call => new ChatResponse(new ChatMessage(ChatRole.Assistant, [.. calls.Select((tool, index) => (AIContent)new FunctionCallContent(
            $"{call.Agent}-t{call.Turn}-c{index}",
            tool.Name,
            tool.Arguments is null ? new Dictionary<string, object?>() : JsonSerializer.SerializeToElement(tool.Arguments, Json)
                .EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value)))]));

    public static Func<ScriptCall, ChatResponse> ToolCall(string name, object? arguments = null) => ToolCalls((name, arguments));

    /// <summary>The structured output of a specialist or sub-agent (JSON matching <see cref="SpecialistFindings"/>).</summary>
    public static Func<ScriptCall, ChatResponse> Findings(string summary, params string[] evidenceRefs) =>
        call => new ChatResponse(new ChatMessage(ChatRole.Assistant, JsonSerializer.Serialize(new SpecialistFindings(
            call.Agent,
            summary,
            [new Observation(summary, evidenceRefs)],
            [new Inference($"{summary} (inferred)", 0.7, evidenceRefs)],
            ["Review the host."],
            []), Json)));

    /// <summary>A provider error with an HTTP status, classified by the plugin (4xx except 408/409/429 is non-retryable).</summary>
    public static Func<ScriptCall, ChatResponse> Fail(HttpStatusCode status) =>
        _ => throw new HttpRequestException($"Scripted provider error {(int)status}.", null, status);
}
