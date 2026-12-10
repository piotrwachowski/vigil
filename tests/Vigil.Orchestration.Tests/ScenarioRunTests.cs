using Temporalio.Common;
using Vigil.Orchestration.Tests.Support;
using Vigil.Simulation;
using Vigil.Simulation.Scenarios;

namespace Vigil.Orchestration.Tests;

/// <summary>
/// Every built-in scenario end to end with the worker's scripted models. With <c>VIGIL_RECORD_HISTORIES=1</c> it records
/// the golden histories (investigation and every specialist child) that the replay tests use.
/// </summary>
public sealed class ScenarioRunTests(TemporalServerFixture server)
{
    public static TheoryData<string> Scenarios() => [.. AllScenarios.Create().Select(scenario => scenario.Name)];

    public static string GoldenId(string scenario) => $"golden-{scenario}";

    [Theory]
    [MemberData(nameof(Scenarios))]
    public async Task Scenario_completes_with_its_expected_classification(string name)
    {
        var scenario = new ScenarioDataSource().Get(name);
        var run = await ScenarioRunner.RunAsync(server, scenario, id: GoldenHistories.Recording ? GoldenId(name) : null);

        run.Outcome.Report.Should().NotBeNull();
        run.Outcome.Report!.Classification.Should().Be(scenario.ExpectedClassification);
        run.Outcome.Findings.Should().NotBeEmpty();

        if (GoldenHistories.Recording)
        {
            await GoldenHistories.SaveAsync(new WorkflowHistory(run.Outcome.InvestigationId, run.History));
            // Children run the same SpecialistWorkflow code in every variant: record them for the true positive only.
            foreach (var child in name == SuspiciousLaptopScenario.Name ? run.ChildWorkflowIds : [])
            {
                await GoldenHistories.SaveAsync(await server.Environment.Client.GetWorkflowHandle(child).FetchHistoryAsync());
            }
        }
    }
}
