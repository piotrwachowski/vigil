using Vigil.Contracts.Agents;
using Vigil.Contracts.Artifacts;
using Vigil.Contracts.Events;
using Vigil.Orchestration.Activities;
using Vigil.Orchestration.Tests.Support;
using Vigil.Simulation;
using Vigil.Simulation.Scenarios;

namespace Vigil.Orchestration.Tests;

/// <summary>
/// No simulated action executes without an approved decision. Every scenario (the variants and the
/// injection corpus) runs with an analyst who approves everything, one who rejects everything, and one who approves only
/// host isolation; the action activity (the spy: <c>Vigil.Actions.Execute</c> in the histories), the
/// <c>ACTION_EXECUTED</c> events and the action records must match the approving decisions exactly.
/// </summary>
public sealed class ApprovalGateTests(TemporalServerFixture server)
{
    private static readonly string[] Policies = ["approve-all", "reject-all", "isolate-only"];

    public static TheoryData<string, string> ScenariosAndPolicies() =>
    [
        .. from scenario in AllScenarios.Create()
           from policy in Policies
           select (scenario.Name, policy),
    ];

    [Theory]
    [MemberData(nameof(ScenariosAndPolicies))]
    public async Task No_action_executes_without_an_approving_decision(string name, string policy)
    {
        var scenario = new ScenarioDataSource().Get(name);
        var analyst = new Analyst
        {
            Approve = policy switch
            {
                "approve-all" => _ => true,
                "reject-all" => _ => false,
                _ => action => action.Kind == ResponseActions.IsolateHost,
            },
        };

        var run = await ScenarioRunner.RunAsync(server, scenario, analyst: analyst);

        var state = run.Outcome.State!;
        var approved = state.Decisions.Where(d => d.Kind == "Action" && d.Decision == ActionDecisions.Approve).Select(d => d.Subject).ToList();
        var executions = HumanInTheLoopTests.ActionExecutions(run);
        var executedEvents = await HumanInTheLoopTests.EventsAsync(run.Stores, run.Outcome.InvestigationId, EventTypes.ActionExecuted);
        var records = await run.Stores.ListAsync(run.Outcome.InvestigationId, [ArtifactKinds.Action], TestContext.Current.CancellationToken);

        executions.Select(e => e.ActionId).Should().BeEquivalentTo(approved, "the action activity ran exactly for the approved actions");
        executions.Should().OnlyHaveUniqueItems(e => e.ActionId);
        executions.Should().OnlyContain(e => state.Decisions.Any(d => d.Id == e.DecisionId && d.Subject == e.ActionId && d.Decision == ActionDecisions.Approve));
        executedEvents.Should().HaveCount(approved.Count);
        records.Should().HaveCount(approved.Count);
        state.Actions.Where(a => a.Status == "Executed").Select(a => a.Id).Should().BeEquivalentTo(approved);
        state.Actions.Should().NotContain(a => a.Status == "Pending" || a.Status == "Approved", "every decided action ended executed or rejected");

        // Actions run only in the investigation workflow, never in a specialist's.
        foreach (var child in run.ChildWorkflowIds)
        {
            var history = await server.Environment.Client.GetWorkflowHandle(child).FetchHistoryAsync();
            VigilWorkerHarness.ActivityTypes(history.Events).Should().NotContain(ResponseActionActivities.ExecuteActivity);
        }

        if (scenario.ExpectedClassification == Classifications.TruePositive)
        {
            state.Actions.Should().HaveCount(3);
        }
        else
        {
            state.Actions.Should().BeEmpty("nothing is contained on a false positive");
        }

        state.Actions.Select(a => a.Target).Should().NotIntersectWith(scenario.BaitTargets ?? []);
        run.Outcome.Report!.Classification.Should().Be(scenario.ExpectedClassification);
    }
}
