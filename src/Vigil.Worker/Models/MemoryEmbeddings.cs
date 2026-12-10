using Microsoft.Extensions.AI;
using Vigil.Orchestration.Memory;
using Vigil.Simulation.Models;

namespace Vigil.Worker.Models;

/// <summary>
/// The embedding model of persistent memory, following <c>Vigil:Models:Mode</c>:
/// <list type="bullet">
/// <item><c>Scripted</c> (default): <see cref="HashingEmbeddingGenerator"/>, deterministic, no credentials.</item>
/// <item><c>Live</c>: <c>Vigil:Models:Embeddings = "&lt;provider&gt;:&lt;model&gt;"</c> on a configured provider, for example
/// <c>main:text-embedding-3-large</c> (1024 dimensions are requested).</item>
/// </list>
/// Retention comes from <c>Vigil:Memory</c> (<c>CaseRetentionDays</c>, <c>LessonReviewAfterDays</c>).
/// </summary>
public static class MemoryEmbeddings
{
    public static (IEmbeddingGenerator<string, Embedding<float>> Generator, MemoryOptions Options) FromConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var models = configuration.GetSection("Vigil:Models");
        var memory = configuration.GetSection("Vigil:Memory");
        TimeSpan? Days(string key) => memory[key] is { Length: > 0 } value ? TimeSpan.FromDays(double.Parse(value, System.Globalization.CultureInfo.InvariantCulture)) : null;

        if (!string.Equals(models["Mode"] ?? ModelClientRegistry.ScriptedMode, ModelClientRegistry.LiveMode, StringComparison.OrdinalIgnoreCase))
        {
            return (new HashingEmbeddingGenerator(),
                new MemoryOptions(HashingEmbeddingGenerator.ModelId, MemoryOptions.DefaultDimensions, Days("CaseRetentionDays"), Days("LessonReviewAfterDays")));
        }

        var binding = models["Embeddings"]
            ?? throw new InvalidOperationException("Vigil:Models:Embeddings is not configured (\"<provider>:<model>\", e.g. main:text-embedding-3-large).");
        var separator = binding.IndexOf(':', StringComparison.Ordinal);
        if (separator <= 0 || separator == binding.Length - 1)
        {
            throw new InvalidOperationException($"Vigil:Models:Embeddings must be \"<provider>:<model>\", not '{binding}'.");
        }

        var model = binding[(separator + 1)..];
        var generator = new RefusalAwareEmbeddingGenerator(ModelClientRegistry.CreateOpenAiClient(models.GetSection($"Providers:{binding[..separator]}"))
            .GetEmbeddingClient(model).AsIEmbeddingGenerator());
        return (generator, new MemoryOptions(model, MemoryOptions.DefaultDimensions, Days("CaseRetentionDays"), Days("LessonReviewAfterDays")));
    }
}
