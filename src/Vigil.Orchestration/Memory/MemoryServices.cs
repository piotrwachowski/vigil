using Microsoft.Extensions.AI;
using Vigil.Contracts.Memory;

namespace Vigil.Orchestration.Memory;

/// <summary>Persistent memory on the worker: the store, the embedding model and the retention settings.</summary>
public sealed record MemoryServices(IMemoryStore Store, IEmbeddingGenerator<string, Embedding<float>> Embeddings, MemoryOptions Options);

/// <summary>Memory settings (<c>Vigil:Memory</c>).</summary>
/// <param name="EmbeddingModel">Stored with every item: a model change means re-embedding.</param>
/// <param name="Dimensions">Requested from the model and stored per item (<c>vector(1024)</c>).</param>
/// <param name="CaseRetention">How long incident cases are kept (default 365 days).</param>
/// <param name="LessonReviewAfter">When a lesson should be looked at again (a person decides; lessons do not expire).</param>
/// <param name="LookupTimeout">How long the Context Broker waits for a memory lookup (default <see cref="DefaultLookupTimeout"/>).</param>
public sealed record MemoryOptions(
    string EmbeddingModel,
    int Dimensions = MemoryOptions.DefaultDimensions,
    TimeSpan? CaseRetention = null,
    TimeSpan? LessonReviewAfter = null,
    TimeSpan? LookupTimeout = null)
{
    /// <summary>
    /// The Context Broker's wait for a memory lookup: the provider client sets no network timeout, so a hung embedding call
    /// would use up every attempt of the 30-second context activity and fail the agent's run. A lookup that takes longer
    /// counts as an outage; 10 seconds leaves the rest of the activity 20.
    /// </summary>
    public static readonly TimeSpan DefaultLookupTimeout = TimeSpan.FromSeconds(10);

    public TimeSpan EffectiveLookupTimeout => LookupTimeout ?? DefaultLookupTimeout;

    public const int DefaultDimensions = 1024;

    /// <summary>
    /// The most characters of a text that are embedded: an alert may hold 8,000
    /// characters, and a heavily tokenized one (CJK, emoji) would exceed an embedding model's input limit (8,191 tokens for
    /// OpenAI's text-embedding-3 models) and fail every attempt. Identifiers are matched on the whole text separately.
    /// </summary>
    public const int MaxEmbeddingChars = 4_000;

    /// <summary>The part of <paramref name="text"/> that is embedded.</summary>
    public static string EmbeddingInput(string text) =>
        text is null ? string.Empty : text.Length <= MaxEmbeddingChars ? text : text[..MaxEmbeddingChars];

    public TimeSpan EffectiveCaseRetention => CaseRetention ?? TimeSpan.FromDays(365);

    public TimeSpan EffectiveLessonReviewAfter => LessonReviewAfter ?? TimeSpan.FromDays(90);
}

/// <summary>Memory reads, shared by the Context Broker activity and the <c>search_memory</c> tool.</summary>
public static class MemoryReads
{
    /// <summary>
    /// Searches the scope for what the text is about: embeds the text, matches the identifiers in it exactly, and lets the
    /// store fuse the rankings. The caller chose the scope from the investigation's registration, never from a model.
    /// </summary>
    public static async Task<IReadOnlyList<MemoryHit>> SearchAsync(
        this MemoryServices memory, string scope, string text, IReadOnlyList<string> kinds, bool sharedEntityOnly, int limit,
        DateTimeOffset asOf, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(memory);
        var embedding = await memory.Embeddings.GenerateVectorAsync(
            MemoryOptions.EmbeddingInput(text), new EmbeddingGenerationOptions { Dimensions = memory.Options.Dimensions }, cancellationToken);
        var query = new MemoryQuery(scope, text, MemoryRecords.Entities(text, []), kinds, sharedEntityOnly, limit, asOf);
        return await memory.Store.SearchAsync(query, embedding, cancellationToken);
    }
}

/// <summary>
/// The embedding model refused the input for good (an HTTP 4xx other than 408, 409 and 429): retrying cannot help. The worker
/// translates its provider's error into this, so the memory activities can fail without retrying.
/// </summary>
public sealed class EmbeddingRefusedException : Exception
{
    public EmbeddingRefusedException()
    {
    }

    public EmbeddingRefusedException(string message) : base(message)
    {
    }

    public EmbeddingRefusedException(string message, Exception innerException) : base(message, innerException)
    {
    }
}
