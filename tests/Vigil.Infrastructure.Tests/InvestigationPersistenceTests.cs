using Microsoft.Extensions.AI;
using Temporalio.Client;
using Temporalio.Extensions.MicrosoftAgentFramework;
using Vigil.Agents;
using Vigil.Contracts.Agents;
using Vigil.Contracts.Artifacts;
using Vigil.Contracts.Events;
using Vigil.Contracts.Memory;
using Vigil.Contracts.Persistence;
using Vigil.Domain;
using Vigil.Orchestration;
using Vigil.Orchestration.Memory;
using Vigil.Orchestration.Tests;
using Vigil.Orchestration.Tests.Support;
using Vigil.Orchestration.Workflows;
using Vigil.Simulation;
using Vigil.Simulation.Models;
using Vigil.Simulation.Scenarios;
using Vigil.Worker.Models;

namespace Vigil.Infrastructure.Tests;

/// <summary>
/// After a run of the scenario, PostgreSQL holds the full ordered event log, every context
/// packet each agent saw, the evidence (hash-verifiable) and the findings.
/// </summary>
public sealed class InvestigationPersistenceTests(PostgresFixture db, TemporalServerFixture temporal)
{
    [Fact]
    public async Task After_a_run_the_database_holds_the_ordered_event_log_and_every_context_packet()
    {
        var services = new VigilWorkerServices(
            AgentCatalog.CreateDefault(), new ScenarioDataSource(),
            db.Get<IInvestigationStore>(), db.Get<IEventLog>(), db.Get<IArtifactStore>(), db.Get<IContextPacketStore>(),
            TimeProvider.System,
            new MemoryServices(db.Get<IMemoryStore>(), new HashingEmbeddingGenerator(), new MemoryOptions(HashingEmbeddingGenerator.ModelId)));
        var client = ScenarioScripts.CreateClient();
        var plugin = new MicrosoftAgentFrameworkPlugin(new MicrosoftAgentFrameworkPluginOptions
        {
            ChatClients = new[] { AgentDefinitions.Models.Manager, AgentDefinitions.Models.Specialist, AgentDefinitions.Models.SubAgent }
                .ToDictionary(alias => alias, alias =>
                {
                    IChatClient recorded = new RecordingChatClient(client, services.Events, TimeProvider.System, alias);
                    return (Func<IChatClient>)(() => recorded);
                }),
        });
        var taskQueue = TemporalServerFixture.NewTaskQueue();
        var id = $"inv-db-{Guid.NewGuid():N}";

        using var worker = new VigilWorkers(temporal.Environment.Client, VigilWorkerOptions.Create(taskQueue, services, plugin));

        await worker.ExecuteAsync(async () =>
        {
            var handle = await temporal.Environment.Client.StartWorkflowAsync(
                (InvestigationWorkflow wf) => wf.RunAsync(new InvestigationRequest(id, SuspiciousLaptopScenario.Name, SuspiciousLaptopScenario.Alert)),
                new WorkflowOptions(id, taskQueue));
            await new Analyst().AttendAsync(handle, TestContext.Current.CancellationToken);
        }, TestContext.Current.CancellationToken);

        var cancellationToken = TestContext.Current.CancellationToken;

        // The ordered event log.
        var events = await db.Get<IEventLog>().ReadAsync(id, cancellationToken: cancellationToken);
        events.Select(e => e.Seq).Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
        events[0].Event.Type.Should().Be(EventTypes.InvestigationStarted);
        events[^1].Event.Type.Should().Be(EventTypes.InvestigationCompleted);
        var types = events.Select(e => e.Event.Type).ToList();
        types.Count(t => t == EventTypes.ModelCall).Should().Be(28, "every model call of every agent (scripted true-positive flow)");
        types.Count(t => t == EventTypes.ActionExecuted).Should().Be(3, "the analyst approved the three proposed actions");
        types.Count(t => t == EventTypes.HumanDecision).Should().Be(4, "three approvals and the review");
        types.Count(t => t == EventTypes.ToolCallEnd).Should().BePositive();
        types.Count(t => t == EventTypes.TaskRequested).Should().Be(types.Count(t => t == EventTypes.TaskResult));
        types.Count(t => t == EventTypes.RunStarted).Should().Be(7, "the manager and six specialist child workflows");

        // Every context packet each agent saw, matching the CONTEXT_TRANSFERRED events.
        var packets = await db.Get<IContextPacketStore>().ListAsync(id, cancellationToken);
        packets.Should().HaveCount(types.Count(t => t == EventTypes.ContextTransferred), "one packet per agent invocation");
        packets.Select(p => p.Agent).Should().Contain([AgentDefinitions.SocManager, AgentDefinitions.Forensics, AgentDefinitions.RiskAssessment]);
        packets.Should().OnlyContain(p => Evidence.Hash(p.Text) == p.Sha256);
        events.Where(e => e.Event.Type == EventTypes.ContextTransferred)
            .Should().OnlyContain(e => packets.Any(p => e.Event.Payload.Contains(p.Id, StringComparison.Ordinal)));

        // Evidence with verifiable hashes, and both agents' findings.
        var artifacts = await db.Get<IArtifactStore>().ListAsync(id, cancellationToken: cancellationToken);
        var evidence = artifacts.Where(a => a.Kind == ArtifactKinds.Evidence).ToList();
        evidence.Should().NotBeEmpty();
        evidence.Select(a => a.Id[(id.Length + 1)..]).Should().OnlyContain(e => SuspiciousLaptopScenario.Create().EvidenceIds.Contains(e));
        evidence.Should().OnlyContain(a => Evidence.Hash(a.Content) == a.Sha256, "content is stored verbatim");
        artifacts.Where(a => a.Kind == ArtifactKinds.Finding).Select(a => a.CreatedBy).Distinct()
            .Should().Contain([AgentDefinitions.Identity, AgentDefinitions.Endpoint, AgentDefinitions.Network, AgentDefinitions.ThreatIntel,
                AgentDefinitions.Forensics, AgentDefinitions.RiskAssessment]);
    }
}
