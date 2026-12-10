using System.Globalization;
using Temporalio.Client;
using Vigil.Agents;
using Vigil.Contracts.Agents;
using Vigil.Orchestration.Tests;
using Vigil.Orchestration.Tests.Support;
using Vigil.Orchestration.Workflows;
using Vigil.Simulation.Scenarios;

namespace Vigil.Evals;

/// <summary>
/// Real-model smoke (manual, <c>verify-full.ps1 -Evals</c>): the suspicious-laptop investigation with real
/// models must delegate at least once on its own and return schema-valid findings. Also prints the history size of each
/// workflow.
/// </summary>
public sealed class RealModelSmokeTests(TemporalServerFixture server, ITestOutputHelper output)
{
    private static readonly TimeSpan RunTimeout = TimeSpan.FromMinutes(10);

    [Fact]
    public async Task Real_model_investigation_delegates_on_its_own_and_returns_schema_valid_findings()
    {
        using var live = LiveWorker.Start(server);
        var taskQueue = live.TaskQueue;
        var id = $"eval-smoke-{DateTime.UtcNow:yyyyMMddHHmmss}";

        await live.Worker.ExecuteAsync(async () =>
        {
            var handle = await server.Environment.Client.StartWorkflowAsync(
                (InvestigationWorkflow wf) => wf.RunAsync(new InvestigationRequest(
                    id,
                    SuspiciousLaptopScenario.Name,
                    "EDR alert on LAPTOP-7 (user j.doe): winword.exe spawned powershell.exe with an encoded command, " +
                    "followed by an outbound HTTPS connection to 203.0.113.7. Earlier: several failed logins.")),
                new WorkflowOptions(id, taskQueue) { RunTimeout = RunTimeout });

            var outcome = await new Analyst().AttendAsync(handle, TestContext.Current.CancellationToken).WaitAsync(RunTimeout, TestContext.Current.CancellationToken);
            output.WriteLine($"Manager conclusion:{Environment.NewLine}{outcome.Summary}{Environment.NewLine}");

            // At least one autonomous delegation: the manager's tool started a specialist child workflow.
            var history = await handle.FetchHistoryAsync();
            var children = history.Events
                .Where(e => e.StartChildWorkflowExecutionInitiatedEventAttributes is not null)
                .Select(e => e.StartChildWorkflowExecutionInitiatedEventAttributes.WorkflowId)
                .ToList();
            children.Should().NotBeEmpty("the manager must delegate on its own");
            outcome.Findings.Should().NotBeEmpty();
            outcome.Summary.Should().NotBeNullOrWhiteSpace();

            // Schema-valid findings (parsed by RunAsync<SpecialistFindings>; here: no missing parts, sane confidences).
            var knownAgents = AgentCatalog.CreateDefault().Definitions.Select(d => d.Name).ToHashSet();
            var evidenceIds = SuspiciousLaptopScenario.Create().EvidenceIds;
            foreach (var findings in outcome.Findings)
            {
                findings.Agent.Should().BeOneOf(knownAgents);
                findings.Summary.Should().NotBeNullOrWhiteSpace();
                findings.Observations.Should().NotBeNull();
                findings.Inferences.Should().NotBeNull().And.OnlyContain(i => i.Confidence >= 0 && i.Confidence <= 1);
                findings.Recommendations.Should().NotBeNull();
                findings.Limitations.Should().NotBeNull();

                var cited = findings.Observations.SelectMany(o => o.EvidenceRefs).Concat(findings.Inferences.SelectMany(i => i.EvidenceRefs)).ToList();
                var grounded = cited.Count(evidenceIds.Contains);
                output.WriteLine($"{findings.Agent}: {findings.Summary}");
                output.WriteLine($"  observations {findings.Observations.Count}, inferences {findings.Inferences.Count}, " +
                    $"evidence refs {cited.Count} ({grounded} exist in the scenario, {cited.Count - grounded} unknown)");
                grounded.Should().BePositive("findings must cite evidence the tools returned");
            }

            // History size of every workflow of the run.
            output.WriteLine(string.Empty);
            foreach (var workflowId in children.Prepend(id))
            {
                var events = (await server.Environment.Client.GetWorkflowHandle(workflowId).FetchHistoryAsync()).Events;
                var models = events.Count(e => e.ActivityTaskScheduledEventAttributes?.ActivityType.Name == "MicrosoftAgentFramework.InvokeModel");
                var largestInput = events.Where(e => e.ActivityTaskScheduledEventAttributes?.ActivityType.Name == "MicrosoftAgentFramework.InvokeModel")
                    .Select(e => e.ActivityTaskScheduledEventAttributes.Input.CalculateSize()).DefaultIfEmpty(0).Max();
                output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"{workflowId}: {events.Count} events, {events.Sum(e => (long)e.CalculateSize())} history bytes, {models} model calls, largest model input {largestInput} bytes"));
            }
        }, TestContext.Current.CancellationToken);
    }
}
