using System.Globalization;
using Temporalio.Api.History.V1;
using Vigil.Agents;
using Vigil.Contracts.Agents;
using Vigil.Orchestration.Tests.Support;
using Vigil.Simulation.Scenarios;

namespace Vigil.Orchestration.Tests;

/// <summary>
/// Agent placement: the true-positive scenario with threat_intel as a child workflow and as an in-workflow agent. Both must
/// give the same report; the measured history sizes are printed and written to <c>artifacts/placement-measurement.md</c>.
/// </summary>
public sealed class PlacementMeasurementTests(TemporalServerFixture server, ITestOutputHelper output)
{
    [Fact]
    public async Task Both_placements_give_the_same_report_and_their_history_cost_is_measured()
    {
        var child = await MeasureAsync(AgentPlacement.ChildWorkflow);
        var inWorkflow = await MeasureAsync(AgentPlacement.InWorkflow);

        inWorkflow.Report.Should().BeEquivalentTo(child.Report);
        child.Workflows.Should().Contain(w => w.Kind.StartsWith("threat_intel", StringComparison.Ordinal));
        inWorkflow.Workflows.Should().NotContain(w => w.Kind.StartsWith("threat_intel", StringComparison.Ordinal));

        var report = string.Join(Environment.NewLine,
        [
            "| Placement of threat_intel | Workflow | Events | History bytes | Largest model-call input (bytes) |",
            "|---|---|---|---|---|",
            .. new[] { child, inWorkflow }.SelectMany(m => m.Workflows.Select(w => string.Create(CultureInfo.InvariantCulture,
                $"| {m.Placement} | {w.Kind} | {w.Events} | {w.Bytes} | {w.LargestModelInput} |"))),
        ]);
        output.WriteLine(report);
        WriteArtifact(report);
    }

    private async Task<Measurement> MeasureAsync(AgentPlacement placement)
    {
        var catalog = AgentCatalog.CreateDefault(new Dictionary<string, AgentPlacement> { [AgentDefinitions.ThreatIntel] = placement });
        var run = await ScenarioRunner.RunAsync(server, SuspiciousLaptopScenario.Create(), catalog: catalog);

        List<WorkflowCost> workflows = [Cost("investigation", run.History)];
        foreach (var childId in run.ChildWorkflowIds)
        {
            var history = (await server.Environment.Client.GetWorkflowHandle(childId).FetchHistoryAsync()).Events;
            workflows.Add(Cost(childId[(childId.LastIndexOf('/') + 1)..], history));
        }

        return new Measurement(placement, run.Outcome.Report!, workflows);
    }

    private static WorkflowCost Cost(string kind, IReadOnlyCollection<HistoryEvent> events) => new(
        kind,
        events.Count,
        events.Sum(e => (long)e.CalculateSize()),
        events.Where(e => e.ActivityTaskScheduledEventAttributes?.ActivityType.Name == VigilWorkerHarness.InvokeModel)
            .Select(e => (long)e.ActivityTaskScheduledEventAttributes.Input.CalculateSize())
            .DefaultIfEmpty(0)
            .Max());

    private static void WriteArtifact(string report)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Vigil.slnx")))
        {
            directory = directory.Parent;
        }

        if (directory is not null)
        {
            var artifacts = Directory.CreateDirectory(Path.Combine(directory.FullName, "artifacts"));
            File.WriteAllText(Path.Combine(artifacts.FullName, "placement-measurement.md"), report + Environment.NewLine);
        }
    }

    private sealed record WorkflowCost(string Kind, int Events, long Bytes, long LargestModelInput);

    private sealed record Measurement(AgentPlacement Placement, InvestigationReport Report, IReadOnlyList<WorkflowCost> Workflows);
}
