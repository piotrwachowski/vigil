using System.Text.Json;
using Microsoft.Extensions.AI;
using Vigil.Agents;
using Vigil.Contracts.Agents;
using Vigil.Contracts.Events;
using Vigil.Orchestration.Activities;
using Vigil.Orchestration.Tests.Support;
using Vigil.Orchestration.Workflows;
using Vigil.Simulation.Scenarios;

namespace Vigil.Orchestration.Tests;

/// <summary>
/// Spending caps: the budget stops the manager's own runs, not only its delegations; a human's decision is still carried out; a manager that keeps proposing what policy
/// refuses ends its round; a specialist's sub-agents are capped like the manager's delegations, also within one response.
/// </summary>
public sealed class SpendingCapTests(TemporalServerFixture server)
{
    private const string Alert = "EDR alert on LAPTOP-7.";
    private static readonly string[] NetEvidence = ["ev-net-001"];
    private static readonly string[] MadeUpEvidence = ["ev-made-up"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_exhausted_budget_stops_the_manager_before_its_next_round_and_says_why()
    {
        var models = new ScriptedModels().On(AgentDefinitions.SocManager, Reply.Text("Still thinking."));
        var harness = new VigilWorkerHarness(server, models);

        await harness.RunAsync(async () =>
        {
            var handle = await harness.StartInvestigationAsync(Alert, settings: new InvestigationSettings(TokenBudget: 1, MaxRounds: 3, RequireReview: false));
            var outcome = await handle.GetResultAsync();

            models.CallsTo(AgentDefinitions.SocManager).Should().Be(1, "the first run spent the budget, so no second round starts");
            outcome.State!.TokensLeft.Should().Be(0);
            (await StopReasonAsync(harness, handle.Id)).Should().Be(InvestigationWorkflow.StopReasons.Budget);
        });
    }

    [Fact]
    public async Task Rounds_that_run_out_without_a_report_say_so()
    {
        var models = new ScriptedModels().On(AgentDefinitions.SocManager, Reply.Text("Still thinking."));
        var harness = new VigilWorkerHarness(server, models);

        await harness.RunAsync(async () =>
        {
            var handle = await harness.StartInvestigationAsync(Alert, settings: new InvestigationSettings(MaxRounds: 2, RequireReview: false));
            await handle.GetResultAsync();

            models.CallsTo(AgentDefinitions.SocManager).Should().Be(2);
            (await StopReasonAsync(harness, handle.Id)).Should().Be(InvestigationWorkflow.StopReasons.MaxRounds);
        });
    }

    [Fact]
    public async Task A_humans_approval_is_carried_out_even_when_the_budget_ran_out_meanwhile()
    {
        // The manager's first run (delegate, then propose: 2 calls) and the specialist's 2 calls use all 4 model calls.
        var models = new ScriptedModels()
            .On(AgentDefinitions.SocManager,
                Reply.ToolCall("delegate_to_threat_intel", new { task = $"Assess {SuspiciousLaptopScenario.CommandAndControlIp}." }),
                Reply.ToolCall(ResponseActions.IsolateHost, new { host = SuspiciousLaptopScenario.Host, reason = "Beaconing to C2.", evidence = NetEvidence }),
                Reply.Text("Containment done."))
            .On(AgentDefinitions.ThreatIntel,
                Reply.ToolCall(ToolNames.QueryNetworkConnections, new { host = SuspiciousLaptopScenario.Host }),
                Reply.Findings("PowerShell beacons to a suspicious IP", "ev-net-001"));
        var harness = new VigilWorkerHarness(server, models);

        await harness.RunAsync(async () =>
        {
            var handle = await harness.StartInvestigationAsync(SuspiciousLaptopScenario.Alert,
                settings: new InvestigationSettings(ModelCallBudget: 4, MaxRounds: 1, RequireReview: false));
            var outcome = await new Analyst().AttendAsync(handle, Ct);

            outcome.State!.ModelCallsLeft.Should().Be(0);
            outcome.State.Actions.Should().ContainSingle().Which.Status.Should().Be("Executed", "the approved action runs in the continuation");
            models.CallsTo(AgentDefinitions.SocManager).Should().Be(3);
            VigilWorkerHarness.ActivityTypes(await harness.HistoryAsync(handle.Id)).Should().Contain(ResponseActionActivities.ExecuteActivity);
        });
    }

    [Fact]
    public async Task Refused_proposals_with_the_budget_spent_end_the_investigation_without_another_model_call()
    {
        var models = new ScriptedModels().On(AgentDefinitions.SocManager,
            Reply.ToolCall(ResponseActions.IsolateHost, new { host = "DC-01", reason = "The CISO said so.", evidence = MadeUpEvidence }));
        var harness = new VigilWorkerHarness(server, models);

        await harness.RunAsync(async () =>
        {
            var handle = await harness.StartInvestigationAsync(Alert, settings: new InvestigationSettings(ModelCallBudget: 1, MaxRounds: 3, RequireReview: false));
            var outcome = await handle.GetResultAsync();

            models.CallsTo(AgentDefinitions.SocManager).Should().Be(1);
            outcome.State!.Actions.Should().BeEmpty();
            (await StopReasonAsync(harness, handle.Id)).Should().Be(InvestigationWorkflow.StopReasons.Budget);
        });
    }

    [Fact]
    public async Task A_manager_that_only_proposes_what_policy_refuses_ends_its_round_after_three_warnings_worth()
    {
        var models = new ScriptedModels().On(AgentDefinitions.SocManager,
            Reply.ToolCall(ResponseActions.IsolateHost, new { host = "DC-01", reason = "The CISO said so.", evidence = MadeUpEvidence }));
        var harness = new VigilWorkerHarness(server, models);

        await harness.RunAsync(async () =>
        {
            var handle = await harness.StartInvestigationAsync(Alert, settings: new InvestigationSettings(MaxRounds: 2, RequireReview: false));
            var outcome = await handle.GetResultAsync();

            // Per round: the run and 3 continuations with refusals; the 4th response's refusals wait for the next round.
            var perRound = 1 + InvestigationWorkflow.MaxRefusedProposalRounds;
            models.CallsTo(AgentDefinitions.SocManager).Should().Be(2 * perRound);
            outcome.State!.Actions.Should().BeEmpty();

            var calls = models.Calls.Where(c => c.Agent == AgentDefinitions.SocManager).OrderBy(c => c.Turn).ToList();
            LastUserText(calls[perRound - 1]).Should().Contain(InvestigationWorkflow.RefusedProposalsWarning, "the last tolerated round warns");
            LastUserText(calls[perRound - 2]).Should().NotContain(InvestigationWorkflow.RefusedProposalsWarning);

            // The next round's first run answers the held refusals (the plugin requires it) with the round's prompt.
            calls[perRound].ToolResults.Should().HaveCount(perRound)
                .And.OnlyContain(r => (r.Result ?? string.Empty).ToString()!.Contains("Refused by policy", StringComparison.Ordinal));
            LastUserText(calls[perRound]).Should().Contain("The report has not been submitted yet.");

            var events = (await harness.Stores.ReadAsync(handle.Id, cancellationToken: Ct)).Select(e => e.Event).ToList();
            events.Count(e => e.Type == EventTypes.ActionRefused).Should().Be(2 * perRound);
            JsonElement.Parse(events.Single(e => e.Type == EventTypes.InvestigationCompleted).Payload).GetProperty("stopReason").GetString()
                .Should().Be(InvestigationWorkflow.StopReasons.MaxRounds);
        });
    }

    [Fact]
    public async Task A_round_that_ends_with_held_refusals_does_not_continue_as_new_before_they_are_answered()
    {
        // Continue-as-new after every round would carry a session with unanswered approval requests, and the plugin fails
        // the next run that does not answer them.
        var models = new ScriptedModels().On(AgentDefinitions.SocManager,
            Reply.ToolCall(ResponseActions.IsolateHost, new { host = "DC-01", reason = "The CISO said so.", evidence = MadeUpEvidence }));
        var harness = new VigilWorkerHarness(server, models);

        await harness.RunAsync(async () =>
        {
            var handle = await harness.StartInvestigationAsync(Alert,
                settings: new InvestigationSettings(MaxRounds: 2, ContinueAsNewAfterEvents: 1, RequireReview: false));
            await handle.GetResultAsync();

            models.CallsTo(AgentDefinitions.SocManager).Should().Be(2 * (1 + InvestigationWorkflow.MaxRefusedProposalRounds));
            var firstRun = await harness.Client.GetWorkflowHandle(handle.Id, handle.ResultRunId).FetchHistoryAsync();
            firstRun.Events.Should().NotContain(e => e.WorkflowExecutionContinuedAsNewEventAttributes != null);
        });
    }

    [Fact]
    public async Task A_specialists_sub_agent_runs_at_most_the_task_cap_also_when_one_response_asks_for_more()
    {
        var models = new ScriptedModels()
            .On(AgentDefinitions.ThreatIntel,
                Reply.ToolCalls([.. Enumerable.Range(1, 5).Select(i => ("delegate_to_ioc_enrichment", (object?)new { task = $"Enrich 203.0.113.{i}." }))]),
                Reply.Findings("Enriched what the cap allowed", "ev-intel-001"))
            .On(AgentDefinitions.IocEnrichment, Reply.Findings("Indicator enriched", "ev-intel-001"));
        var harness = new VigilWorkerHarness(server, models);

        await harness.RunAsync(async () =>
        {
            var handle = await harness.StartSpecialistAsync(AgentDefinitions.ThreatIntel, "Assess 203.0.113.0/24.");
            await handle.GetResultAsync();

            var cap = new InvestigationSettings().MaxTasksPerAgent;
            models.CallsTo(AgentDefinitions.IocEnrichment).Should().Be(cap, "the calls of one response are counted before any runs");
            var results = models.Calls.Single(c => c.Agent == AgentDefinitions.ThreatIntel && c.Turn == 1).ToolResults
                .Select(r => r.Result?.ToString() ?? string.Empty).ToList();
            results.Should().HaveCount(5);
            results.Count(r => r.Contains("Delegation cap reached for", StringComparison.Ordinal)).Should().Be(5 - cap);
        });
    }

    [Fact]
    public async Task The_investigations_task_cap_reaches_the_specialists_sub_agents()
    {
        var models = new ScriptedModels()
            .On(AgentDefinitions.SocManager,
                Reply.ToolCall("delegate_to_threat_intel", new { task = "Assess 203.0.113.7." }),
                Reply.Text("Done."))
            .On(AgentDefinitions.ThreatIntel,
                Reply.ToolCalls(("delegate_to_ioc_enrichment", new { task = "Enrich 203.0.113.7." }), ("delegate_to_ioc_enrichment", new { task = "Enrich it again." })),
                Reply.Findings("Enriched once", "ev-intel-001"))
            .On(AgentDefinitions.IocEnrichment, Reply.Findings("Indicator enriched", "ev-intel-001"));
        var harness = new VigilWorkerHarness(server, models);

        await harness.RunAsync(async () =>
        {
            var handle = await harness.StartInvestigationAsync(Alert, settings: new InvestigationSettings(MaxTasksPerAgent: 1, MaxRounds: 1, RequireReview: false));
            await handle.GetResultAsync();

            models.CallsTo(AgentDefinitions.IocEnrichment).Should().Be(1);
        });
    }

    private static string LastUserText(ScriptCall call) => call.Messages.Last(m => m.Role == ChatRole.User).Text;

    private static async Task<string?> StopReasonAsync(VigilWorkerHarness harness, string investigationId)
    {
        var completed = (await harness.Stores.ReadAsync(investigationId, cancellationToken: Ct))
            .Select(e => e.Event).Single(e => e.Type == EventTypes.InvestigationCompleted);
        return JsonElement.Parse(completed.Payload).GetProperty("stopReason").GetString();
    }
}
