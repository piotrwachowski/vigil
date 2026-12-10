using System.Text.Json;
using Microsoft.Extensions.AI;
using Vigil.Agents;
using Vigil.Contracts.Agents;
using Vigil.Contracts.Events;
using Vigil.Orchestration.Tests.Support;
using Vigil.Simulation.Scenarios;

namespace Vigil.Orchestration.Tests;

/// <summary>
/// What the manager gets back from a delegation: findings grounded in the evidence the investigation recorded, ungrounded
/// claims dropped and counted, a task with nothing grounded failed with a reason; and the conflict tools log exactly what
/// the domain accepted, naming the agents on each side.
/// </summary>
public sealed class GroundingTests(TemporalServerFixture server)
{
    private const string Alert = "EDR alert on LAPTOP-7.";
    private const string Recorded = "ev-net-001";

    [Fact]
    public async Task Only_findings_with_a_statement_and_recorded_evidence_are_kept_and_the_rest_are_counted()
    {
        var findings = new SpecialistFindings(AgentDefinitions.ThreatIntel, "Beaconing.",
            [
                new Observation("C2 beaconing from LAPTOP-7.", [Recorded, "ev-invented-1"]),
                new Observation("   ", [Recorded]),
                new Observation("An unsupported claim.", ["ev-invented-2"]),
            ],
            [
                new Inference("The host is compromised.", 0.6, [Recorded]),
                new Inference("An insider did it.", 0.4, []),
            ],
            ["Isolate the host."], ["No EDR data."]);
        var models = Delegating(findings);
        var harness = new VigilWorkerHarness(server, models);

        await harness.RunAsync(async () =>
        {
            var outcome = await (await harness.StartInvestigationAsync(Alert)).GetResultAsync();

            var result = DelegationResult(models);
            Prop(result, "status").GetString().Should().Be("completed");
            Prop(result, "droppedUngroundedClaims").GetInt32().Should().Be(3);
            Prop(result, "findings").EnumerateArray().Select(f => (
                    Prop(f, "statement").GetString(), Prop(f, "kind").GetString(), Prop(f, "confidence").GetDouble(),
                    string.Join(",", Prop(f, "evidence").EnumerateArray().Select(e => e.GetString()))))
                .Should().Equal(
                    ("C2 beaconing from LAPTOP-7.", "observation", 1.0, Recorded),
                    ("The host is compromised.", "inference", 0.6, Recorded));
            outcome.State!.Findings.Select(f => (f.Statement, f.IsInference)).Should().Equal(
                ("C2 beaconing from LAPTOP-7.", false), ("The host is compromised.", true));
        });
    }

    [Fact]
    public async Task A_task_whose_findings_cite_only_unrecorded_evidence_fails_with_the_reason()
    {
        var findings = new SpecialistFindings(AgentDefinitions.ThreatIntel, "Beaconing.",
            [new Observation("C2 beaconing.", ["ev-invented-1"])], [new Inference("Compromised.", 0.9, [])], [], ["No data."]);
        var models = Delegating(findings);
        var harness = new VigilWorkerHarness(server, models);

        await harness.RunAsync(async () =>
        {
            var handle = await harness.StartInvestigationAsync(Alert);
            var outcome = await handle.GetResultAsync();

            var result = DelegationResult(models);
            Prop(result, "status").GetString().Should().Be("failed");
            Prop(result, "summary").GetString().Should().Be("Beaconing.");
            Prop(result, "reason").GetString().Should().Be(
                "None of the findings cites recorded evidence (ev-... ids returned by tools); they were not accepted.");
            outcome.State!.Tasks.Should().ContainSingle().Which.Status.Should().Be("Failed");
            outcome.State.Findings.Should().BeEmpty();
            VigilWorkerHarness.ActivityTypes(await harness.HistoryAsync(handle.Id)).Should().Contain("Vigil.Evidence.Resolve");
        });
    }

    [Fact]
    public async Task Findings_that_cite_nothing_fail_the_task_without_looking_up_evidence()
    {
        var findings = new SpecialistFindings(AgentDefinitions.ThreatIntel, "Nothing found.",
            [new Observation("No beaconing.", [])], [], [], []);
        var models = Delegating(findings);
        var harness = new VigilWorkerHarness(server, models);

        await harness.RunAsync(async () =>
        {
            var handle = await harness.StartInvestigationAsync(Alert);
            await handle.GetResultAsync();

            Prop(DelegationResult(models), "status").GetString().Should().Be("failed");
            VigilWorkerHarness.ActivityTypes(await harness.HistoryAsync(handle.Id)).Should().NotContain("Vigil.Evidence.Resolve");
        });
    }

    [Fact]
    public async Task Conflict_events_are_logged_only_for_accepted_changes_and_name_the_agents_on_each_side()
    {
        var models = new ScriptedModels()
            .On(AgentDefinitions.SocManager,
                Reply.ToolCall("delegate_to_threat_intel", new { task = "Assess the beaconing." }),
                Reply.ToolCall("delegate_to_identity", new { task = "Assess j.doe." }),
                Reply.ToolCall(ToolNames.RecordConflict, new { firstFindingId = "finding-2", secondFindingId = "finding-1", reason = "They disagree." }),
                Reply.ToolCall(ToolNames.RecordConflict, new { firstFindingId = "finding-1", secondFindingId = "finding-9", reason = "Unknown." }),
                Reply.ToolCall(ToolNames.ResolveConflict, new { conflictId = "conflict-1", resolution = "The logs settle it.", resolved = true }),
                Reply.Text("Done."))
            .On(AgentDefinitions.ThreatIntel,
                Reply.ToolCall(ToolNames.QueryNetworkConnections, new { host = SuspiciousLaptopScenario.Host }),
                Answer(new SpecialistFindings(AgentDefinitions.ThreatIntel, "Beaconing.", [new Observation("LAPTOP-7 beacons to a C2 server.", [Recorded])], [], [], [])))
            .On(AgentDefinitions.Identity,
                Answer(new SpecialistFindings(AgentDefinitions.Identity, "Benign.", [new Observation("The traffic is a backup job.", [Recorded])], [], [], [])));
        var harness = new VigilWorkerHarness(server, models);

        await harness.RunAsync(async () =>
        {
            var handle = await harness.StartInvestigationAsync(Alert);
            var outcome = await handle.GetResultAsync();

            outcome.State!.Conflicts.Should().ContainSingle().Which.State.Should().Be("Resolved");
            var events = (await harness.Stores.ReadAsync(handle.Id, cancellationToken: TestContext.Current.CancellationToken))
                .Select(e => e.Event).ToList();
            var detected = JsonElement.Parse(events.Should().ContainSingle(e => e.Type == EventTypes.ConflictDetected).Subject.Payload);
            (Prop(detected, "conflictId").GetString(), Prop(detected, "first").GetString(), Prop(detected, "firstAgent").GetString(),
                    Prop(detected, "second").GetString(), Prop(detected, "secondAgent").GetString(), Prop(detected, "reason").GetString())
                .Should().Be(("conflict-1", "finding-2", AgentDefinitions.Identity, "finding-1", AgentDefinitions.ThreatIntel, "They disagree."));
            var resolved = JsonElement.Parse(events.Should().ContainSingle(e => e.Type == EventTypes.ConflictResolved).Subject.Payload);
            Prop(resolved, "resolved").GetBoolean().Should().BeTrue();
        });
    }

    /// <summary>The manager delegates once to threat intel, which queries the network (recording <see cref="Recorded"/>) and answers.</summary>
    private static ScriptedModels Delegating(SpecialistFindings findings) => new ScriptedModels()
        .On(AgentDefinitions.SocManager,
            Reply.ToolCall("delegate_to_threat_intel", new { task = "Assess the beaconing." }),
            Reply.Text("Done."))
        .On(AgentDefinitions.ThreatIntel,
            Reply.ToolCall(ToolNames.QueryNetworkConnections, new { host = SuspiciousLaptopScenario.Host }),
            Answer(findings));

    private static Func<ScriptCall, ChatResponse> Answer(SpecialistFindings findings) =>
        _ => new ChatResponse(new ChatMessage(ChatRole.Assistant, JsonSerializer.Serialize(findings, JsonSerializerOptions.Web)));

    /// <summary>The delegation's tool result, as the manager read it on its next turn.</summary>
    private static JsonElement DelegationResult(ScriptedModels models) => JsonElement.Parse(
        models.Calls.Single(c => c.Agent == AgentDefinitions.SocManager && c.Turn == 1).ToolResults.Single().Result!.ToString()!);

    private static JsonElement Prop(JsonElement element, string name) =>
        element.EnumerateObject().Single(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)).Value;
}
