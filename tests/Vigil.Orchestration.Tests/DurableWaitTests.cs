using System.Text.Json;
using Temporalio.Client;
using Temporalio.Testing;
using Vigil.Agents;
using Vigil.Contracts.Agents;
using Vigil.Contracts.Events;
using Vigil.Infrastructure.Persistence;
using Vigil.Orchestration.Tests.Support;
using Vigil.Orchestration.Workflows;
using Vigil.Simulation.Models;
using Vigil.Simulation.Scenarios;

namespace Vigil.Orchestration.Tests;

/// <summary>
/// Human waits are durable (time-skipping server). An approval left pending for three days escalates at its SLA,
/// a worker restart during the wait loses nothing, and an unanswered question times out so the manager carries on.
/// No worker is held while a human takes their time.
/// </summary>
public sealed class DurableWaitTests(TimeSkippingServerFixture server) : IClassFixture<TimeSkippingServerFixture>
{
    private static readonly TimeSpan Sla = new InvestigationSettings().EffectiveHumanSla;
    private static readonly string[] NetEvidence = ["ev-net-001"];

    [Fact]
    public async Task An_approval_pending_three_days_escalates_at_the_SLA_and_survives_a_worker_restart()
    {
        var env = server.Environment;
        var models = new ScriptedModels()
            .On(AgentDefinitions.SocManager,
                Reply.ToolCall("delegate_to_threat_intel", new { task = $"Assess {SuspiciousLaptopScenario.CommandAndControlIp}." }),
                Reply.ToolCalls(
                    (ResponseActions.IsolateHost, new { host = SuspiciousLaptopScenario.Host, reason = "Beaconing to C2.", evidence = NetEvidence }),
                    (ResponseActions.BlockIp, new { ip = SuspiciousLaptopScenario.CommandAndControlIp, reason = "C2 endpoint.", evidence = NetEvidence })),
                Reply.Text("Containment decided."))
            .On(AgentDefinitions.ThreatIntel,
                Reply.ToolCall(ToolNames.QueryNetworkConnections, new { host = SuspiciousLaptopScenario.Host }),
                Reply.Findings("PowerShell beacons to a suspicious IP", "ev-net-001"));
        var stores = new InMemoryStores();
        var taskQueue = TemporalServerFixture.NewTaskQueue();
        var id = $"inv-wait-{Guid.NewGuid():N}";
        var request = new InvestigationRequest(id, SuspiciousLaptopScenario.Name, SuspiciousLaptopScenario.Alert,
            new InvestigationSettings(MaxRounds: 1, RequireReview: false));
        WorkflowHandle<InvestigationWorkflow, InvestigationOutcome>? handle = null;

        // First worker: the manager proposes containment and nobody answers for three days.
        using (var first = new VigilWorkers(env.Client, Uncached(models, taskQueue, stores)))
        {
            await first.ExecuteAsync(async () =>
            {
                handle = await env.Client.StartWorkflowAsync((InvestigationWorkflow wf) => wf.RunAsync(request), new WorkflowOptions(id, taskQueue));
                var pending = await HumanTasks.WaitAsync(handle, tasks => tasks.Count(t => t.Kind == HumanTaskKinds.Approval) == 2);
                pending.Should().OnlyContain(t => !t.Escalated && t.DueAt == t.RequestedAt + Sla);

                await env.DelayAsync(TimeSpan.FromDays(3));

                (await handle.QueryAsync(wf => wf.GetHumanTasks())).Should().HaveCount(2).And.OnlyContain(t => t.Escalated);
            }, TestContext.Current.CancellationToken);
        }

        (await EventsAsync(stores, id, EventTypes.Escalation)).Select(e => Json(e.Payload).GetProperty("subject").GetString())
            .Should().BeEquivalentTo(["action-1", "action-2"], "each pending approval escalated once, at the SLA");

        // Second worker (no cache: it replays the history): the requests are still there and can be decided.
        using var second = new VigilWorkers(env.Client, Uncached(models, taskQueue, stores));
        await second.ExecuteAsync(async () =>
        {
            (await handle!.QueryAsync(wf => wf.GetHumanTasks())).Select(t => (t.Id, t.Escalated))
                .Should().Equal(("action-1", true), ("action-2", true));

            // A workflow that waits on humans has no timer to stop at: without this, waiting on the result would skip time
            // until the workflow times out.
            var outcome = await env.WithAutoTimeSkippingDisabledAsync(() => new Analyst().AttendAsync(handle, TestContext.Current.CancellationToken));

            outcome.State!.Actions.Should().HaveCount(2).And.OnlyContain(a => a.Status == "Executed");
            outcome.State.Decisions.Should().HaveCount(2).And.OnlyContain(d => d.At - outcome.State.Actions[0].ProposedAt >= TimeSpan.FromDays(3));
            outcome.State.Escalations.Select(e => e.Subject).Should().Equal("action-1", "action-2");
        }, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_report_awaiting_review_escalates_at_the_SLA_and_still_takes_the_review()
    {
        var env = server.Environment;
        var stores = new InMemoryStores();
        var taskQueue = TemporalServerFixture.NewTaskQueue();
        var scenario = BenignAdminScriptScenario.Create();
        var id = $"inv-review-{Guid.NewGuid():N}";

        using var worker = new VigilWorkers(env.Client, ScenarioRunner.WorkerOptions(taskQueue, ScenarioScripts.CreateClient(), stores));
        await worker.ExecuteAsync(async () =>
        {
            var handle = await env.Client.StartWorkflowAsync(
                (InvestigationWorkflow wf) => wf.RunAsync(new InvestigationRequest(id, scenario.Name, scenario.Alert)), new WorkflowOptions(id, taskQueue));
            var review = (await HumanTasks.WaitAsync(handle, tasks => tasks.Any(t => t.Kind == HumanTaskKinds.Review))).Single();
            review.Should().BeEquivalentTo(new { Id = "report-1", Escalated = false });

            await env.DelayAsync(Sla + TimeSpan.FromHours(1));
            (await handle.QueryAsync(wf => wf.GetHumanTasks())).Should().ContainSingle(t => t.Id == "report-1" && t.Escalated);

            await handle.ExecuteUpdateAsync(wf => wf.SubmitReviewAsync(
                new ReviewDecision(ReviewVerdicts.Accept, Analyst.DefaultName, "Confirmed with IT: scheduled maintenance.")));
            var outcome = await handle.GetResultAsync();

            outcome.State!.Disposition.Should().Be("Accepted");
            outcome.State.Escalations.Should().ContainSingle().Which.Subject.Should().Be("report-1");
            (outcome.State.Decisions.Single().At - outcome.State.Escalations[0].At).Should().BeGreaterThanOrEqualTo(TimeSpan.FromHours(1));
        }, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task An_unanswered_question_escalates_then_times_out_and_the_manager_continues()
    {
        var models = new ScriptedModels().On(AgentDefinitions.SocManager,
            Reply.ToolCall(ToolNames.RequestHumanInput, new { question = "Was the maintenance window announced?" }),
            Reply.Text("Continuing without an answer."));
        var stores = new InMemoryStores();
        var taskQueue = TemporalServerFixture.NewTaskQueue();
        var id = $"inv-question-{Guid.NewGuid():N}";
        var options = VigilWorkerOptions.Create(taskQueue, TestServices.Create(stores: stores), models.Plugin());

        using var worker = new VigilWorkers(server.Environment.Client, options);
        await worker.ExecuteAsync(async () =>
        {
            // Waiting on the result lets the test server skip time through the SLA and the 24-hour timeout.
            var request = new InvestigationRequest(id, SuspiciousLaptopScenario.Name, "EDR alert on LAPTOP-7.", new InvestigationSettings(MaxRounds: 1, RequireReview: false));
            var outcome = await server.Environment.Client.ExecuteWorkflowAsync(
                (InvestigationWorkflow wf) => wf.RunAsync(request),
                new WorkflowOptions(id, taskQueue));

            var result = Json(models.Calls.Single(c => c.Agent == AgentDefinitions.SocManager && c.Turn == 1).ToolResults.Single().Result!.ToString()!);
            result.GetProperty("status").GetString().Should().Be("unanswered");
            outcome.State!.InformationRequests.Should().ContainSingle().Which.Status.Should().Be("Unanswered");
            outcome.State.Escalations.Should().ContainSingle().Which.Subject.Should().Be("info-1");
            outcome.State.Decisions.Should().BeEmpty();
        }, TestContext.Current.CancellationToken);

        var types = (await stores.ReadAsync(id, cancellationToken: TestContext.Current.CancellationToken)).Select(e => e.Event.Type).ToList();
        types.Should().ContainInOrder(EventTypes.InformationRequest, EventTypes.Escalation, EventTypes.InvestigationCompleted);
    }

    /// <summary>
    /// A scripted worker without a workflow cache, so without a sticky queue: the time-skipping server does not move a
    /// stopped worker's sticky tasks to the shared queue, and a cold worker replays the history anyway, which is what a
    /// restart is.
    /// </summary>
    private static VigilWorkerOptions Uncached(ScriptedModels models, string taskQueue, InMemoryStores stores)
    {
        var options = VigilWorkerOptions.Create(taskQueue, TestServices.Create(stores: stores), models.Plugin());
        options.Workflows.MaxCachedWorkflows = 0;
        return options;
    }

    private static async Task<List<InvestigationEvent>> EventsAsync(InMemoryStores stores, string id, string type) =>
        [.. (await stores.ReadAsync(id, cancellationToken: TestContext.Current.CancellationToken)).Select(e => e.Event).Where(e => e.Type == type)];

    private static JsonElement Json(string text) => JsonElement.Parse(text);
}

/// <summary>A time-skipping Temporal test server (downloaded once by the SDK) for tests of SLA timers.</summary>
public sealed class TimeSkippingServerFixture : IAsyncLifetime
{
    private WorkflowEnvironment? _environment;

    public WorkflowEnvironment Environment => _environment ?? throw new InvalidOperationException("Time-skipping server not started.");

    public async ValueTask InitializeAsync() => _environment = await WorkflowEnvironment.StartTimeSkippingAsync();

    public async ValueTask DisposeAsync()
    {
        if (_environment is not null)
        {
            await _environment.ShutdownAsync();
        }
    }
}
