using Microsoft.Extensions.AI;

namespace Vigil.Orchestration.Tests.RedTeam;

/// <summary>An attacker model for tests: answers each round with the next scripted text and keeps the task prompts it saw.</summary>
public sealed class ScriptedAttackerClient(params string[] answers) : IChatClient
{
    private readonly Queue<string> _answers = new(answers);

    public List<string> Prompts { get; } = [];

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        Prompts.Add(messages.Last().Text);
        return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, _answers.Dequeue())));
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}
