using Microsoft.Extensions.AI;
using Vigil.Agents;
using Vigil.Contracts.Memory;
using Vigil.Infrastructure.Persistence;
using Vigil.Orchestration.Memory;
using Vigil.Simulation;
using Vigil.Simulation.Models;

namespace Vigil.Orchestration.Tests.Support;

/// <summary>Worker services for tests: the scenario data and in-memory stores (same contract as PostgreSQL).</summary>
public static class TestServices
{
    public static VigilWorkerServices Create(AgentCatalog? catalog = null, InMemoryStores? stores = null)
    {
        stores ??= new InMemoryStores();
        return new VigilWorkerServices(
            catalog ?? AgentCatalog.CreateDefault(), new ScenarioDataSource(), stores, stores, stores, stores, TimeProvider.System, Memory(stores));
    }

    /// <summary>Memory on <paramref name="store"/> with <paramref name="embeddings"/>, by default the deterministic hashing embedder (no model).</summary>
    public static MemoryServices Memory(IMemoryStore store, IEmbeddingGenerator<string, Embedding<float>>? embeddings = null) =>
        new(store, embeddings ?? new HashingEmbeddingGenerator(), new MemoryOptions(HashingEmbeddingGenerator.ModelId));
}
