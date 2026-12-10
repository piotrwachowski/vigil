using Vigil.Agents;
using Vigil.Contracts.Persistence;
using Vigil.Contracts.Telemetry;
using Vigil.Orchestration.Memory;

namespace Vigil.Orchestration;

/// <summary>What Vigil's activities and interceptors need on a worker (persistence through the Contracts ports).</summary>
public sealed record VigilWorkerServices(
    AgentCatalog Catalog,
    ISecurityDataSource Data,
    IInvestigationStore Investigations,
    IEventLog Events,
    IArtifactStore Artifacts,
    IContextPacketStore Packets,
    TimeProvider Time,
    MemoryServices Memory);
