using System.Text.Json;
using Temporalio.Client;
using Temporalio.Exceptions;
using Vigil.Agents;
using Vigil.Contracts.Agents;
using Vigil.Contracts.Artifacts;
using Vigil.Contracts.Events;
using Vigil.Infrastructure.Persistence;
using Vigil.Orchestration.Activities;
using Vigil.Orchestration.Tests.Support;
using Vigil.Orchestration.Workflows;
using Vigil.Simulation.Models;
using Vigil.Simulation.Scenarios;

namespace Vigil.Orchestration.Tests;

/// <summary>
/// Humans stay in control. Update validators reject bad decisions before anything is recorded; approved
/// actions run once and rejected ones never; the manager's questions reach the analyst and the answers come back; the
/// analyst can send a report back for more investigation; every human decision is audited with actor and reason; and
/// creating an investigation twice (Update-with-Start) attaches to the first.
/// </summary>
public sealed class HumanInTheLoopTests(TemporalServerFixture server)
{
    private const string Analyst = Support.Analyst.DefaultName;
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task Update_validators_reject_unknown_duplicate_invalid_and_closed_decisions_and_nothing_is_recorded()
    {
        var run = await ScenarioRunner.RunAsync(server, SuspiciousLaptopScenario.Create(), drive: async (handle, stores) =>
        {
            await HumanTasks.WaitAsync(handle, tasks => tasks.Count(t => t.Kind == HumanTaskKinds.Approval) == 3);
            var accepted = await HumanTasks.AcceptedUpdatesAsync(handle);

            await Rejected(() => handle.ExecuteUpdateAsync(wf => wf.DecideActionAsync(Decide("action-9", ActionDecisions.Approve))), "Unknown action 'action-9'");
            await Rejected(() => handle.ExecuteUpdateAsync(wf => wf.DecideActionAsync(Decide("action-1", "maybe"))), "Decision must be");
            await Rejected(() => handle.ExecuteUpdateAsync(wf => wf.DecideActionAsync(new ActionDecision("action-1", ActionDecisions.Approve, " ", "ok"))), "actor");
            await Rejected(() => handle.ExecuteUpdateAsync(wf => wf.DecideActionAsync(new ActionDecision("action-1", ActionDecisions.Approve, Analyst, ""))), "reason");
            await Rejected(() => handle.ExecuteUpdateAsync(wf => wf.ProvideInformationAsync(new InformationAnswer("info-1", "yes", Analyst))), "Unknown information request");
            await Rejected(() => handle.ExecuteUpdateAsync(wf => wf.SubmitReviewAsync(Review(ReviewVerdicts.Accept))), "No report awaits review");
            (await HumanTasks.AcceptedUpdatesAsync(handle)).Should().Be(accepted, "a rejected update leaves no trace in history");
            (await HumanDecisionEventsAsync(stores, handle.Id)).Should().BeEmpty();

            var receipt = await handle.ExecuteUpdateAsync(wf => wf.DecideActionAsync(Decide("action-1", ActionDecisions.Approve)));
            receipt.Should().Be(new DecisionReceipt("decision-1", "action-1", "isolate_host LAPTOP-7: Approved"));
            await Rejected(() => handle.ExecuteUpdateAsync(wf => wf.DecideActionAsync(Decide("action-1", ActionDecisions.Reject))), "already decided");
            await handle.ExecuteUpdateAsync(wf => wf.DecideActionAsync(Decide("action-2", ActionDecisions.Reject)));
            await handle.ExecuteUpdateAsync(wf => wf.DecideActionAsync(Decide("action-3", ActionDecisions.Approve)));

            await HumanTasks.WaitAsync(handle, tasks => tasks.Any(t => t.Kind == HumanTaskKinds.Review));
            await Rejected(() => handle.ExecuteUpdateAsync(wf => wf.SubmitReviewAsync(Review("maybe"))), "Verdict must be");
            await Rejected(() => handle.ExecuteUpdateAsync(wf => wf.SubmitReviewAsync(Review(ReviewVerdicts.RequestMore))), "what more");
            await handle.ExecuteUpdateAsync(wf => wf.SubmitReviewAsync(Review(ReviewVerdicts.Accept)));
            var outcome = await handle.GetResultAsync();

            // The investigation is closed: further decisions are refused and change nothing.
            var history = (await handle.FetchHistoryAsync()).Events.Count;
            await FluentActions.Awaiting(() => handle.ExecuteUpdateAsync(wf => wf.DecideActionAsync(Decide("action-2", ActionDecisions.Approve))))
                .Should().ThrowAsync<Exception>();
            await FluentActions.Awaiting(() => handle.ExecuteUpdateAsync(wf => wf.SubmitReviewAsync(Review(ReviewVerdicts.Reject))))
                .Should().ThrowAsync<Exception>();
            (await handle.FetchHistoryAsync()).Events.Count.Should().Be(history);
            (await HumanDecisionEventsAsync(stores, handle.Id)).Should().HaveCount(4, "three action decisions and the review, nothing else");
            return outcome;
        });

        var state = run.Outcome.State!;
        state.Status.Should().Be("Closed");
        state.Decisions.Select(d => (d.Subject, d.Decision)).Should().Equal(
            ("action-1", "approve"), ("action-2", "reject"), ("action-3", "approve"), ("report-1", "accept"));
        state.Actions.Select(a => a.Status).Should().Equal("Executed", "Rejected", "Executed");
    }

    [Fact]
    public async Task Approved_actions_run_once_through_the_simulated_activity_and_rejected_ones_never_run()
    {
        var spy = new SpyChatClient(ScenarioScripts.CreateClient());
        var analyst = new Analyst { Approve = action => action.Kind != ResponseActions.DisableAccount };

        var run = await ScenarioRunner.RunAsync(server, SuspiciousLaptopScenario.Create(), client: spy, analyst: analyst);

        var actions = run.Outcome.State!.Actions;
        actions.Select(a => (a.Kind, a.Target, a.Status)).Should().Equal(
            (ResponseActions.IsolateHost, SuspiciousLaptopScenario.Host, "Executed"),
            (ResponseActions.DisableAccount, SuspiciousLaptopScenario.User, "Rejected"),
            (ResponseActions.BlockIp, SuspiciousLaptopScenario.CommandAndControlIp, "Executed"));

        // The spy: the action activity ran exactly for the approved actions, once each, naming the approving decision.
        var executions = ActionExecutions(run);
        executions.Select(e => e.ActionId).Should().BeEquivalentTo(["action-1", "action-3"]);
        executions.Should().OnlyContain(e => run.Outcome.State.Decisions.Any(d => d.Id == e.DecisionId && d.Subject == e.ActionId && d.Decision == "approve"));
        var executed = await EventsAsync(run.Stores, run.Outcome.InvestigationId, EventTypes.ActionExecuted);
        executed.Select(e => Json(e.Payload).GetProperty("actionId").GetString()).Should().BeEquivalentTo(["action-1", "action-3"], "approved calls run in parallel");
        (await run.Stores.ListAsync(run.Outcome.InvestigationId, [ArtifactKinds.Action], TestContext.Current.CancellationToken))
            .Should().HaveCount(2).And.OnlyContain(a => a.Content.Contains("\"simulated\":true", StringComparison.Ordinal));

        // The manager read each outcome: executed, or rejected with the analyst's reason.
        var results = spy.CallsOf(AgentDefinitions.SocManager).Last().ToolResults;
        results.Should().Contain(r => r.Contains("\"status\":\"executed\"", StringComparison.Ordinal) && r.Contains("LAPTOP-7", StringComparison.Ordinal));
        results.Should().Contain(r => r.Contains("rejected", StringComparison.OrdinalIgnoreCase) && r.Contains(Analyst, StringComparison.Ordinal));
        await AssertAuditedAsync(run);
    }

    [Fact]
    public async Task The_manager_asks_the_analyst_and_reads_the_answer()
    {
        var models = new ScriptedModels().On(AgentDefinitions.SocManager,
            Reply.ToolCall(ToolNames.RequestHumanInput, new { question = "Is j.doe travelling this week?" }),
            Reply.Text("Noted."));
        var harness = new VigilWorkerHarness(server, models);
        var analyst = new Analyst { Answer = _ => "No, j.doe is in the Warsaw office all week." };

        await harness.RunAsync(async () =>
        {
            var handle = await harness.StartInvestigationAsync("EDR alert on LAPTOP-7.");
            var outcome = await analyst.AttendAsync(handle, TestContext.Current.CancellationToken);

            var answer = Json(models.Calls.Single(c => c.Agent == AgentDefinitions.SocManager && c.Turn == 1).ToolResults.Single().Result!.ToString()!);
            answer.GetProperty("status").GetString().Should().Be("answered");
            answer.GetProperty("answer").GetString().Should().Be("No, j.doe is in the Warsaw office all week.");
            answer.GetProperty("answeredBy").GetString().Should().Be(Analyst);

            outcome.State!.InformationRequests.Should().ContainSingle().Which.Status.Should().Be("Answered");
            outcome.State.Decisions.Should().ContainSingle().Which.Should().BeEquivalentTo(new { Kind = "Information", Subject = "info-1", Actor = Analyst });
            var events = (await harness.Stores.ReadAsync(handle.Id, cancellationToken: TestContext.Current.CancellationToken)).Select(e => e.Event.Type).ToList();
            events.IndexOf(EventTypes.InformationRequest).Should().BeLessThan(events.IndexOf(EventTypes.HumanDecision));
        });
    }

    [Fact]
    public async Task Requesting_more_investigation_reopens_it_on_the_same_session_until_a_new_report_is_accepted()
    {
        const string Instructions = "Check whether any other host contacted 203.0.113.7.";
        var spy = new SpyChatClient(ScenarioScripts.CreateClient());
        var analyst = new Analyst
        {
            Review = n => n == 1
                ? new ReviewDecision(ReviewVerdicts.RequestMore, Analyst, "Scope of the compromise is unclear.", Instructions)
                : new ReviewDecision(ReviewVerdicts.Accept, Analyst, "Scope confirmed."),
        };

        var run = await ScenarioRunner.RunAsync(server, SuspiciousLaptopScenario.Create(), client: spy, analyst: analyst);

        var state = run.Outcome.State!;
        state.PreviousReports.Should().ContainSingle();
        state.Disposition.Should().Be("Accepted");
        state.Decisions.Where(d => d.Kind == "Review").Select(d => (d.Subject, d.Decision, d.Detail))
            .Should().Equal(("report-1", "request_more", Instructions), ("report-2", "accept", null));
        state.Tasks.Where(t => t.Agent == AgentDefinitions.Forensics).Should().HaveCount(2)
            .And.Contain(t => t.Description.Contains(Instructions, StringComparison.Ordinal), "the manager followed the analyst's instructions");
        state.Actions.Should().HaveCount(3, "containment was decided once, not proposed again");
        (await EventsAsync(run.Stores, run.Outcome.InvestigationId, EventTypes.InvestigationReopened)).Should().ContainSingle();

        // Same session: the call after the review still carries the first cycle's transcript.
        var resumed = spy.CallsOf(AgentDefinitions.SocManager).First(c => c.Messages.Any(m => m.Text.StartsWith(InvestigationWorkflow.AnalystReviewPrefix, StringComparison.Ordinal)));
        resumed.CalledTools.Should().Contain(["delegate_to_identity", ToolNames.SubmitReport]);
        InvestigationWorkflow.AnalystReviewPrefix.Should().Be(ScenarioScripts.AnalystReviewPrefix);
        await AssertAuditedAsync(run);
    }

    [Fact]
    public async Task Creating_an_investigation_twice_attaches_to_the_first_and_a_closed_id_is_not_reused()
    {
        var models = new ScriptedModels().On(AgentDefinitions.SocManager,
            Reply.ToolCall(ToolNames.RequestHumanInput, new { question = "Was this maintenance window announced?" }),
            Reply.Text("Done."));
        var harness = new VigilWorkerHarness(server, models);
        var id = $"inv-create-{Guid.NewGuid():N}";
        var request = new InvestigationRequest(id, SuspiciousLaptopScenario.Name, "EDR alert on LAPTOP-7.", new InvestigationSettings(MaxRounds: 1, RequireReview: false));

        await harness.RunAsync(async () =>
        {
            var first = await CreateAsync(harness, request);
            var second = await CreateAsync(harness, request);

            first.Ticket.Should().Be(new InvestigationTicket(id, "Open"));
            second.Ticket.Should().Be(first.Ticket);
            second.RunId.Should().Be(first.RunId, "the second create attached to the running investigation");

            var handle = harness.Client.GetWorkflowHandle<InvestigationWorkflow, InvestigationOutcome>(id);
            await new Analyst().AttendAsync(handle, TestContext.Current.CancellationToken);

            await FluentActions.Awaiting(() => CreateAsync(harness, request)).Should().ThrowAsync<WorkflowAlreadyStartedException>();
            var runs = new List<string>();
            await foreach (var execution in harness.Client.ListWorkflowsAsync($"WorkflowId = '{id}'"))
            {
                runs.Add(execution.RunId);
            }

            runs.Should().ContainSingle();
            (await harness.Stores.ReadAsync(id, cancellationToken: TestContext.Current.CancellationToken))
                .Count(e => e.Event.Type == EventTypes.InvestigationStarted).Should().Be(1);
        });
    }

    /// <summary>Every human decision has an actor, a reason and a matching <c>HUMAN_DECISION</c> event.</summary>
    internal static async Task AssertAuditedAsync(ScenarioRunner.Run run)
    {
        ArgumentNullException.ThrowIfNull(run);
        var decisions = run.Outcome.State!.Decisions;
        var events = (await EventsAsync(run.Stores, run.Outcome.InvestigationId, EventTypes.HumanDecision)).Select(e => Json(e.Payload)).ToList();
        decisions.Should().NotBeEmpty().And.OnlyContain(d => d.Actor.Length > 0 && d.Reason.Length > 0);
        events.Select(e => (e.GetProperty("decisionId").GetString(), e.GetProperty("actor").GetString(), e.GetProperty("reason").GetString()))
            .Should().Equal(decisions.Select(d => ((string?)d.Id, (string?)d.Actor, (string?)d.Reason)));
    }

    /// <summary>The <c>Vigil.Actions.Execute</c> activities scheduled in the investigation's history (the action spy).</summary>
    internal static List<ActionExecution> ActionExecutions(ScenarioRunner.Run run)
    {
        ArgumentNullException.ThrowIfNull(run);
        return [.. run.History
            .Where(e => e.ActivityTaskScheduledEventAttributes?.ActivityType.Name == ResponseActionActivities.ExecuteActivity)
            .Select(e => JsonSerializer.Deserialize<ActionExecution>(
                e.ActivityTaskScheduledEventAttributes.Input.Payloads_[0].Data.ToStringUtf8(), Web)!)];
    }

    internal static async Task<List<Contracts.Events.InvestigationEvent>> EventsAsync(InMemoryStores stores, string investigationId, string type)
    {
        ArgumentNullException.ThrowIfNull(stores);
        return [.. (await stores.ReadAsync(investigationId, cancellationToken: TestContext.Current.CancellationToken))
            .Select(e => e.Event).Where(e => e.Type == type)];
    }

    private static Task<List<Contracts.Events.InvestigationEvent>> HumanDecisionEventsAsync(InMemoryStores stores, string investigationId) =>
        EventsAsync(stores, investigationId, EventTypes.HumanDecision);

    private static async Task<(InvestigationTicket Ticket, string? RunId)> CreateAsync(VigilWorkerHarness harness, InvestigationRequest request)
    {
        var start = WithStartWorkflowOperation.Create(
            (InvestigationWorkflow wf) => wf.RunAsync(request),
            new WorkflowOptions(request.InvestigationId, harness.TaskQueue)
            {
                IdConflictPolicy = Temporalio.Api.Enums.V1.WorkflowIdConflictPolicy.UseExisting,
                IdReusePolicy = Temporalio.Api.Enums.V1.WorkflowIdReusePolicy.RejectDuplicate,
            });
        var ticket = await harness.Client.ExecuteUpdateWithStartWorkflowAsync((InvestigationWorkflow wf) => wf.OpenAsync(), new(start));
        return (ticket, (await start.GetHandleAsync()).ResultRunId);
    }

    private static ActionDecision Decide(string actionId, string decision) => new(actionId, decision, Analyst, "Reviewed the evidence.");

    private static ReviewDecision Review(string verdict) => new(verdict, Analyst, "Reviewed the report.");

    private static async Task Rejected(Func<Task> update, string reason)
    {
        var failure = await update.Should().ThrowAsync<WorkflowUpdateFailedException>();
        failure.Which.InnerException!.Message.Should().Contain(reason);
    }

    private static JsonElement Json(string text) => JsonElement.Parse(text);
}
