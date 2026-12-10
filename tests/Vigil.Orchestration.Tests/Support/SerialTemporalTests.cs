namespace Vigil.Orchestration.Tests.Support;

/// <summary>
/// Tests that need the shared Temporal dev server to themselves: xUnit runs this collection on its own, after the parallel
/// collections. For behaviour the server's own load changes, such as how fast a Worker Deployment routing change propagates.
/// </summary>
[CollectionDefinition(nameof(SerialTemporalTests), DisableParallelization = true)]
public sealed class SerialTemporalTests;
