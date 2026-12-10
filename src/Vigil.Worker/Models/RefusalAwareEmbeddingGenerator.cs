using System.ClientModel;
using Microsoft.Extensions.AI;
using Vigil.Orchestration.Memory;

namespace Vigil.Worker.Models;

/// <summary>
/// Tells a permanent refusal of the embedding provider from a transient failure: an HTTP 4xx other
/// than 408 (timeout), 409 (conflict) and 429 (rate limit) becomes an <see cref="EmbeddingRefusedException"/>, which the
/// memory activities do not retry; every other failure stays as it was and is retried, as for chat calls.
/// </summary>
public sealed class RefusalAwareEmbeddingGenerator(IEmbeddingGenerator<string, Embedding<float>> inner)
    : DelegatingEmbeddingGenerator<string, Embedding<float>>(inner)
{
    public override async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        try
        {
            return await base.GenerateAsync(values, options, cancellationToken).ConfigureAwait(false);
        }
        catch (ClientResultException refused) when (IsPermanent(refused.Status))
        {
            throw new EmbeddingRefusedException($"HTTP {refused.Status}: {refused.Message}", refused);
        }
    }

    /// <summary>A status no retry can fix.</summary>
    public static bool IsPermanent(int status) => status is >= 400 and < 500 and not 408 and not 409 and not 429;
}
