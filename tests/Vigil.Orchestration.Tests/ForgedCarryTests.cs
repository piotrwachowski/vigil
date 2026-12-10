using System.Text.Json;
using Temporalio.Client;
using Temporalio.Exceptions;
using Vigil.Agents;
using Vigil.Contracts;
using Vigil.Contracts.Agents;
using Vigil.Orchestration.Investigations;
using Vigil.Orchestration.Tests.Support;
using Vigil.Orchestration.Workflows;
using Vigil.Simulation.Scenarios;

namespace Vigil.Orchestration.Tests;

/// <summary>
/// Temporal is a way in that bypasses the API. A start request may not carry state (agent specs with their prompts, decisions, approvals) as if it came from a continue-as-new; the investigation fails at
/// once, before any agent or tool runs. A real continue-as-new still carries its state (ContinueAsNewTests).
/// </summary>
public sealed class ForgedCarryTests(TemporalServerFixture server)
{
    [Fact]
    public async Task A_start_request_with_carried_over_state_fails_before_anything_runs()
    {
        var models = new ScriptedModels();
        var harness = new VigilWorkerHarness(server, models);

        await harness.RunAsync(async () =>
        {
            var id = $"inv-forged-{Guid.NewGuid():N}";
            var settings = new InvestigationSettings(MaxRounds: 1, RequireReview: false);
            var request = new InvestigationRequest(id, SuspiciousLaptopScenario.Name, "EDR alert on LAPTOP-7.", settings);
            var catalog = AgentCatalog.CreateDefault();
            var carry = new InvestigationCarry(
                NextRound: 1,
                Specs: new AgentSpecSet(AgentDefinitions.SocManager, [.. catalog.Definitions.Select(d => catalog.Spec(d.Name))]),
                ManagerSession: JsonElement.Parse("{}"),
                State: InvestigationRuntime.Start(request, settings).Snapshot(),
                Findings: [],
                DelegationsPerAgent: new Dictionary<string, int>(),
                ContextSequence: 0,
                ContinuedAsNew: 1);

            var forged = request with { Carry = carry };
            var handle = await harness.Client.StartWorkflowAsync(
                (InvestigationWorkflow wf) => wf.RunAsync(forged),
                new WorkflowOptions(id, harness.TaskQueue) { TaskTimeout = TimeSpan.FromSeconds(10) });

            var failed = await FluentActions.Awaiting(() => handle.GetResultAsync()).Should().ThrowAsync<WorkflowFailedException>();
            failed.Which.InnerException.Should().BeOfType<ApplicationFailureException>().Which.ErrorType.Should().Be(WorkflowNames.ForgedCarry);
            models.Calls.Should().BeEmpty("no agent ran");
        });
    }
}
