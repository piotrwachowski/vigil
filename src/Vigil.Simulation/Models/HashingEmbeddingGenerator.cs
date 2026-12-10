using System.Text;
using Microsoft.Extensions.AI;

namespace Vigil.Simulation.Models;

/// <summary>
/// A deterministic embedding generator for scripted runs and tests (no model, no credentials): feature hashing of the
/// text's tokens into a fixed number of dimensions, L2-normalized, so cosine similarity measures shared words. Tokens are
/// lowercase runs of letters, digits, '.', '_' and '-' (so <c>198.51.100.201</c> and <c>laptop-51</c> stay whole); each
/// dotted or hyphenated token also adds its parts. The hash is FNV-1a, stable across processes (unlike
/// <see cref="string.GetHashCode()"/>). It captures shared vocabulary, not meaning; real runs use a real model.
/// </summary>
public sealed class HashingEmbeddingGenerator(int defaultDimensions = HashingEmbeddingGenerator.DefaultDimensions)
    : IEmbeddingGenerator<string, Embedding<float>>
{
    public const int DefaultDimensions = 1024;

    public const string ModelId = "vigil-hashing-v1";

    private readonly EmbeddingGeneratorMetadata _metadata = new("vigil-scripted", null, ModelId, defaultDimensions);

    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(values);
        var dimensions = options?.Dimensions ?? defaultDimensions;
        var result = new GeneratedEmbeddings<Embedding<float>>(
            values.Select(value => new Embedding<float>(Embed(value, dimensions)) { ModelId = ModelId, CreatedAt = null }));
        return Task.FromResult(result);
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType?.IsInstanceOfType(this) == true ? this
        : serviceKey is null && serviceType == typeof(EmbeddingGeneratorMetadata) ? _metadata
        : null;

    public void Dispose()
    {
    }

    public static float[] Embed(string text, int dimensions)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(dimensions, 1);
        var vector = new float[dimensions];
        foreach (var token in Tokens(text ?? string.Empty))
        {
            var hash = Fnv1a(token);
            vector[(int)(hash % (uint)dimensions)] += (hash & 0x8000_0000) == 0 ? 1f : -1f;
        }

        var norm = MathF.Sqrt(vector.Sum(x => x * x));
        if (norm > 0)
        {
            for (var i = 0; i < vector.Length; i++)
            {
                vector[i] /= norm;
            }
        }

        return vector;
    }

    public static IEnumerable<string> Tokens(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var token = new StringBuilder();
        foreach (var c in text.Append(' '))
        {
            if (char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')
            {
                token.Append(char.ToLowerInvariant(c));
                continue;
            }

            if (token.ToString().Trim('.', '_', '-') is { Length: > 0 } word)
            {
                yield return word;
                var parts = word.Split(['.', '_', '-'], StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length > 1)
                {
                    foreach (var part in parts)
                    {
                        yield return part;
                    }
                }
            }

            token.Clear();
        }
    }

    private static uint Fnv1a(string value)
    {
        var hash = 2_166_136_261u;
        foreach (var b in Encoding.UTF8.GetBytes(value))
        {
            hash = unchecked((hash ^ b) * 16_777_619u);
        }

        return hash;
    }
}
