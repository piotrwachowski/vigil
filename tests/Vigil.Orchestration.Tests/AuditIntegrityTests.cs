using System.Text.Json;
using Temporalio.Exceptions;
using Vigil.Agents;
using Vigil.Contracts;
using Vigil.Contracts.Agents;
using Vigil.Contracts.Events;
using Vigil.Contracts.Persistence;
using Vigil.Infrastructure.Persistence;
using Vigil.Orchestration.Events;
using Vigil.Orchestration.Tests.Support;
using Vigil.Simulation.Scenarios;

namespace Vigil.Orchestration.Tests;

/// <summary>
/// Audit integrity: a NUL character in model text does not fail the workflow (the in-memory stores refuse it as
/// PostgreSQL does); a person's control characters are refused before anything is recorded;
/// an event write that fails keeps its events for the next flush; an id the registry holds for another investigation is
/// refused before the new run writes anything.
/// </summary>
public sealed class AuditIntegrityTests(TemporalServerFixture server)
{
    private const string Alert = "EDR alert on LAPTOP-7.";
    private static readonly string[] NetEvidence = ["ev-net-001"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_nul_in_model_text_reaches_the_record_as_a_replacement_character_and_the_investigation_completes()
    {
        var models = new ScriptedModels()
            .On(AgentDefinitions.SocManager,
                Reply.ToolCall("delegate_to_threat_intel", new { task = "Assess\0 203.0.113.7." }),
                Reply.Text("Done\0."))
            .On(AgentDefinitions.ThreatIntel, Reply.Findings("Beacon\0 found", "ev-net-001"));
        var harness = new VigilWorkerHarness(server, models);

        await harness.RunAsync(async () =>
        {
            var handle = await harness.StartInvestigationAsync(Alert);
            await handle.GetResultAsync();

            var events = (await harness.Stores.ReadAsync(handle.Id, cancellationToken: Ct)).Select(e => e.Event).ToList();
            events.Should().NotContain(e => e.Payload.Contains("\\u0000", StringComparison.Ordinal));
            Payload(events.Single(e => e.Type == EventTypes.TaskRequested)).GetProperty("task").GetString().Should().Be("Assess\uFFFD 203.0.113.7.");
            Payload(events.Single(e => e.Type == EventTypes.RunFinished && e.Actor == AgentDefinitions.SocManager))
                .GetProperty("summary").GetString().Should().Be("Done\uFFFD.");
            events.Should().Contain(e => e.Type == EventTypes.InvestigationCompleted);
            Payload(events.Single(e => e.Type == EventTypes.TaskResult)).GetProperty("summary").GetString().Should().Be("Beacon\uFFFD found");
        });
    }

    [Theory]
    [InlineData("Approved.\0")]
    [InlineData("Approved.\u001b[31m")]
    [InlineData("Approved.\u0085")]
    public async Task A_decision_whose_reason_holds_a_control_character_is_refused_before_anything_is_recorded(string reason)
    {
        var (harness, models) = Containment();

        await harness.RunAsync(async () =>
        {
            var handle = await harness.StartInvestigationAsync(SuspiciousLaptopScenario.Alert);
            await HumanTasks.WaitAsync(handle, tasks => tasks.Any(t => t.Kind == HumanTaskKinds.Approval));

            var decide = () => handle.ExecuteUpdateAsync(wf => wf.DecideActionAsync(new ActionDecision("action-1", ActionDecisions.Approve, Analyst.DefaultName, reason)));

            var refused = (await decide.Should().ThrowAsync<WorkflowUpdateFailedException>()).Which.InnerException
                .Should().BeOfType<ApplicationFailureException>().Subject;
            refused.ErrorType.Should().Be(WorkflowNames.InvalidHumanDecision);
            refused.Message.Should().Contain("no other control characters");
            (await handle.QueryAsync(wf => wf.GetState()))!.Decisions.Should().BeEmpty();

            await handle.ExecuteUpdateAsync(wf => wf.DecideActionAsync(
                new ActionDecision("action-1", ActionDecisions.Approve, Analyst.DefaultName, "Beaconing to C2.\r\n\tContain it.")));
            await handle.GetResultAsync();
            models.CallsTo(AgentDefinitions.SocManager).Should().Be(3);
        });
    }

    [Fact]
    public async Task Events_whose_write_failed_are_kept_and_written_with_the_next_flush()
    {
        // The first write of a batch holding the decision fails for good (non-retryable); its events must stay buffered,
        // so the decision still gets its HUMAN_DECISION event.
        var (harness, _) = Containment(stores => new FailOnce(stores, EventTypes.HumanDecision));

        await harness.RunAsync(async () =>
        {
            var handle = await harness.StartInvestigationAsync(SuspiciousLaptopScenario.Alert);
            await HumanTasks.WaitAsync(handle, tasks => tasks.Any(t => t.Kind == HumanTaskKinds.Approval));

            var decide = () => handle.ExecuteUpdateAsync(wf => wf.DecideActionAsync(
                new ActionDecision("action-1", ActionDecisions.Approve, Analyst.DefaultName, "Beaconing to C2.")));
            await decide.Should().ThrowAsync<WorkflowUpdateFailedException>("the write failed after the decision was recorded");
            var outcome = await handle.GetResultAsync();

            outcome.State!.Decisions.Should().ContainSingle();
            var decisions = (await harness.Stores.ReadAsync(handle.Id, cancellationToken: Ct)).Select(e => e.Event)
                .Where(e => e.Type == EventTypes.HumanDecision).ToList();
            decisions.Should().ContainSingle().Which.Payload.Should().Contain("decision-1");
        });
    }

    [Fact]
    public async Task An_id_the_registry_holds_for_another_investigation_fails_the_new_run_before_it_writes_anything()
    {
        var models = new ScriptedModels().On(AgentDefinitions.SocManager, Reply.Text("Never asked."));
        var harness = new VigilWorkerHarness(server, models);
        var id = $"inv-reused-{Guid.NewGuid():N}";
        var earlier = new InvestigationRecord(id, SuspiciousLaptopScenario.Name, "An earlier alert.", DateTimeOffset.UtcNow.AddDays(-40));
        (await ((IInvestigationStore)harness.Stores).RegisterAsync(earlier, Ct)).Should().BeTrue();

        await harness.RunAsync(async () =>
        {
            // Temporal no longer knows the earlier investigation (retention, a dev server restart), so the start succeeds.
            var handle = await harness.StartInvestigationAsync(Alert, id: id);

            var run = () => handle.GetResultAsync();

            Exception? cause = (await run.Should().ThrowAsync<WorkflowFailedException>()).Which;
            while (cause is not null and not ApplicationFailureException)
            {
                cause = cause.InnerException;
            }

            cause.Should().BeOfType<ApplicationFailureException>().Which.ErrorType.Should().Be(WorkflowNames.InvestigationExists);
            (await harness.Stores.ReadAsync(id, cancellationToken: Ct)).Should().BeEmpty("the old record gets no second run");
            (await ((IInvestigationStore)harness.Stores).GetAsync(id, Ct)).Should().Be(earlier);
            models.Calls.Should().BeEmpty();
        });
    }

    [Fact]
    public void Only_an_escaped_nul_is_replaced_and_everything_else_is_kept()
    {
        WorkflowEvents.Storable("""{"a":"x\u0000y","b":["\u0000"],"c":"\\u0000","d":1}""")
            .Should().Be("""{"a":"x\uFFFDy","b":["\uFFFD"],"c":"\\u0000","d":1}""", "the JSON writer escapes U+FFFD like any non-ASCII character");
        WorkflowEvents.Storable("""{"c":"\\u0000"}""").Should().Be("""{"c":"\\u0000"}""", "a backslash followed by text is not a NUL");
    }

    private (VigilWorkerHarness Harness, ScriptedModels Models) Containment(Func<InMemoryStores, IEventLog>? eventLog = null)
    {
        var models = new ScriptedModels()
            .On(AgentDefinitions.SocManager,
                Reply.ToolCall("delegate_to_threat_intel", new { task = $"Assess {SuspiciousLaptopScenario.CommandAndControlIp}." }),
                Reply.ToolCall(ResponseActions.IsolateHost, new { host = SuspiciousLaptopScenario.Host, reason = "Beaconing to C2.", evidence = NetEvidence }),
                Reply.Text("Containment decided."))
            .On(AgentDefinitions.ThreatIntel,
                Reply.ToolCall(ToolNames.QueryNetworkConnections, new { host = SuspiciousLaptopScenario.Host }),
                Reply.Findings("PowerShell beacons to a suspicious IP", "ev-net-001"));
        return (new VigilWorkerHarness(server, models) { EventLog = eventLog }, models);
    }

    private static JsonElement Payload(InvestigationEvent e) => JsonElement.Parse(e.Payload);

    /// <summary>An event log whose first write of a batch with <paramref name="type"/> fails for good.</summary>
    private sealed class FailOnce(InMemoryStores inner, string type) : IEventLog
    {
        private int _failed;

        public Task AppendAsync(IReadOnlyList<InvestigationEvent> events, CancellationToken cancellationToken = default) =>
            events.Any(e => e.Type == type) && Interlocked.Exchange(ref _failed, 1) == 0
                ? throw new ApplicationFailureException("The event log is unavailable.", nonRetryable: true)
                : inner.AppendAsync(events, cancellationToken);

        public Task<IReadOnlyList<StoredEvent>> ReadAsync(string investigationId, long afterSeq = 0, int limit = int.MaxValue, CancellationToken cancellationToken = default) =>
            inner.ReadAsync(investigationId, afterSeq, limit, cancellationToken);

        public Task<IReadOnlyList<StoredEvent>> ReadAllAsync(long afterSeq, int limit, CancellationToken cancellationToken = default) =>
            inner.ReadAllAsync(afterSeq, limit, cancellationToken);
    }
}
