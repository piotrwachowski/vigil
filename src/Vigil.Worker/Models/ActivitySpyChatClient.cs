using System.Text.Json;
using Microsoft.Extensions.AI;
using Temporalio.Activities;
using Vigil.Simulation.Models;

namespace Vigil.Worker.Models;

/// <summary>
/// Test instrumentation (enabled by <c>Vigil:Models:Scripted:SpyFile</c>): appends one JSON line per model call with
/// the process, the agent and the calling activity (workflow id, activity id, attempt). The crash/resume harness
/// uses it to prove that no completed model call runs again after a worker is killed.
/// </summary>
public sealed class ActivitySpyChatClient(IChatClient inner, string spyFile) : DelegatingChatClient(inner)
{
    private static readonly Lock FileLock = new();

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var list = messages as IReadOnlyList<ChatMessage> ?? [.. messages];
        var response = await base.GetResponseAsync(list, options, cancellationToken);
        Record(list, options);
        return response;
    }

    private void Record(IReadOnlyList<ChatMessage> messages, ChatOptions? options)
    {
        var turn = ScriptedChatClient.Describe(messages, options);
        var info = ActivityExecutionContext.HasCurrent ? ActivityExecutionContext.Current.Info : null;
        var line = JsonSerializer.Serialize(new ModelCallRecord(
            Environment.ProcessId,
            turn.Agent,
            turn.Turn,
            info?.WorkflowId,
            info?.ActivityId,
            info?.Attempt ?? 0));

        lock (FileLock)
        {
            File.AppendAllLines(spyFile, [line]);
        }
    }
}

/// <summary>One spied model call (JSON line).</summary>
public sealed record ModelCallRecord(int ProcessId, string Agent, int Turn, string? WorkflowId, string? ActivityId, int Attempt);
