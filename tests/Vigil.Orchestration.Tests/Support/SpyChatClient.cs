using System.Collections.Concurrent;
using Microsoft.Extensions.AI;
using Vigil.Simulation.Models;

namespace Vigil.Orchestration.Tests.Support;

/// <summary>Records every model call (agent, turn, messages, tools) of the client it wraps, e.g. the scenario scripts.</summary>
public sealed class SpyChatClient(IChatClient inner) : DelegatingChatClient(inner)
{
    public ConcurrentQueue<ScriptedTurn> Calls { get; } = new();

    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var list = messages as IReadOnlyList<ChatMessage> ?? [.. messages];
        Calls.Enqueue(ScriptedChatClient.Describe(list, options));
        return base.GetResponseAsync(list, options, cancellationToken);
    }

    public IEnumerable<ScriptedTurn> CallsOf(string agent) => Calls.Where(call => call.Agent == agent);
}
