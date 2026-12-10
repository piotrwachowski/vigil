using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.AI.Evaluation;
using Microsoft.Extensions.AI.Evaluation.Quality;
using Vigil.Contracts.Memory;
using Vigil.Infrastructure.Persistence;
using Vigil.Orchestration.Memory;
using Vigil.Orchestration.Tests.Support;
using Vigil.Worker.Models;

namespace Vigil.Evals;

/// <summary>
/// Retrieval quality of persistent memory with the real embedding model (manual, <c>verify-full.ps1 -Evals</c>):
/// the labelled set of <see cref="MemoryRetrievalSet"/>, embedded with the configured model, searched by the same hybrid
/// fusion, graded by code (recall@5, reciprocal rank) and by MEAI's <see cref="RetrievalEvaluator"/> (an LLM judge, 1 to 5,
/// advisory: its prompt is tuned on other models than Vigil's judge). Report only: the summary goes to
/// <c>artifacts/evals/runs</c>; the test fails only if the plumbing fails (no score, or the judge errs).
/// </summary>
public sealed class MemoryRetrievalEvalTests(ITestOutputHelper output)
{
    private static readonly JsonSerializerOptions Indented = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    [Fact]
    public async Task The_labelled_set_is_retrieved_with_the_real_embedding_model()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var configuration = LiveWorker.Configuration();
        var (embeddings, options) = MemoryEmbeddings.FromConfiguration(configuration);
        var judge = JudgeSettings.From(configuration);
        var chat = new ChatConfiguration(judge.CreateClient(configuration));
        IMemoryStore store = new InMemoryStores();
        const string Scope = "retrieval-eval";

        foreach (var item in MemoryRetrievalSet.Items(Scope))
        {
            var vector = await embeddings.GenerateVectorAsync(item.Write.Text, new EmbeddingGenerationOptions { Dimensions = options.Dimensions }, cancellationToken);
            await store.RecordAsync(item, vector, cancellationToken);
        }

        var evaluator = new RetrievalEvaluator();
        List<Row> rows = [];
        foreach (var query in MemoryRetrievalSet.Queries)
        {
            var vector = await embeddings.GenerateVectorAsync(query.Text, new EmbeddingGenerationOptions { Dimensions = options.Dimensions }, cancellationToken);
            var hits = await store.SearchAsync(
                new MemoryQuery(Scope, query.Text, MemoryRecords.Entities(query.Text, []), MemoryKinds.All, false, 5, DateTimeOffset.UtcNow),
                vector, cancellationToken);
            var retrieved = hits.Select(h => h.Item.Write.Id).ToList();

            var result = await evaluator.EvaluateAsync(
                [new ChatMessage(ChatRole.User, query.Text)],
                new ChatResponse(new ChatMessage(ChatRole.Assistant, string.Empty)),
                chat,
                [new RetrievalEvaluatorContext(hits.Select(h => h.Item.Write.Text))],
                cancellationToken);
            var score = result.Get<NumericMetric>(RetrievalEvaluator.RetrievalMetricName);
            score.Diagnostics.Should().NotContain(d => d.Severity == EvaluationDiagnosticSeverity.Error, query.Name);
            score.Value.Should().NotBeNull(query.Name);

            rows.Add(new Row(
                query.Name, retrieved, query.Relevant, MemoryRetrievalSet.RecallAt(5, retrieved, query.Relevant),
                MemoryRetrievalSet.ReciprocalRank(retrieved, query.Relevant), score.Value, score.Reason));
        }

        var summary = new
        {
            embeddingModel = options.EmbeddingModel,
            dimensions = options.Dimensions,
            judge = judge.Model,
            meanRecallAt5 = rows.Average(r => r.RecallAt5),
            meanReciprocalRank = rows.Average(r => r.ReciprocalRank),
            meanJudge = rows.Average(r => r.Judge ?? 0),
            queries = rows,
        };
        var json = JsonSerializer.Serialize(summary, Indented);
        output.WriteLine(json);
        var execution = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        await File.WriteAllTextAsync(EvalStorage.Find().Summary($"memory-retrieval-{execution}"), json, cancellationToken);
    }

    private sealed record Row(
        string Query, IReadOnlyList<string> Retrieved, IReadOnlyList<string> Relevant, double RecallAt5, double ReciprocalRank, double? Judge, string? JudgeReason);
}
