using System.Text.Json;
using Temporalio.Exceptions;
using Vigil.Contracts.Agents;
using Vigil.Contracts.Events;
using Vigil.Contracts.Memory;
using Vigil.Infrastructure.Persistence;
using Vigil.Orchestration.Memory;
using Vigil.Orchestration.Tests.Support;
using Vigil.Simulation.Models;
using Vigil.Simulation.Scenarios;

namespace Vigil.Orchestration.Tests;

/// <summary>
/// Persistent memory, the write path: only a human decision writes memory. Closing an investigation records its
/// incident case; a correction becomes a lesson only with the analyst's explicit "teach" opt-in; lessons that contradict
/// each other on shared entities are both taken out of use; scopes never see each other; writes are idempotent.
/// </summary>
public sealed class MemoryTests(TemporalServerFixture server)
{
    private const string Analyst = Support.Analyst.DefaultName;

    [Fact]
    public async Task Accepting_the_report_records_the_incident_case_with_its_entities_actions_and_retention()
    {
        var run = await ScenarioRunner.RunAsync(server, SuspiciousLaptopScenario.Create());

        var item = (await Memory(run.Stores).ListAsync(MemoryScopes.Default, cancellationToken: Ct)).Should().ContainSingle().Subject;
        var write = item.Write;
        write.Kind.Should().Be(MemoryKinds.IncidentCase);
        write.InvestigationId.Should().Be(run.Outcome.InvestigationId);
        write.DecisionId.Should().Be(run.Outcome.State!.Decisions.Single(d => d.Kind == "Review").Id);
        write.Id.Should().Be(MemoryRecords.Id(MemoryScopes.Default, write.InvestigationId, write.DecisionId, MemoryKinds.IncidentCase));
        (write.Classification, write.Disposition, write.Actor).Should().Be(("true_positive", "accepted", Analyst));
        write.Entities.Should().Equal("winword.exe", "powershell.exe", "laptop-7", "j.doe", "203.0.113.7");
        write.Text.Should().Contain("Agents' report (accepted by the analyst; agent output, not the analyst's words): true_positive")
            .And.Contain("isolate_host LAPTOP-7 (executed)").And.Contain(run.Outcome.Report!.Summary);
        item.Status.Should().Be(MemoryStatuses.InUse);
        item.ExpiresAt.Should().Be(write.DecidedAt + TimeSpan.FromDays(365));
        item.ReviewBy.Should().BeNull();
        (item.EmbeddingModel, item.Dimensions).Should().Be((HashingEmbeddingGenerator.ModelId, 1024));

        var recorded = (await Events(run.Stores, write.InvestigationId, EventTypes.MemoryRecorded)).Should().ContainSingle().Subject;
        recorded.GetProperty("memoryId").GetString().Should().Be(write.Id);
        recorded.GetProperty("status").GetString().Should().Be(MemoryStatuses.InUse);
    }

    [Fact]
    public async Task A_correction_the_analyst_teaches_becomes_a_lesson_and_the_case_follows_at_close()
    {
        const string Reason = "Always check whether other hosts contacted the C2 address before reporting.";
        const string Instructions = "Check whether any other host contacted 203.0.113.7.";
        var analyst = new Analyst
        {
            Review = n => n == 1
                ? new ReviewDecision(ReviewVerdicts.RequestMore, Analyst, Reason, Instructions, Teach: true, CorrectClassification: "true_positive")
                : new ReviewDecision(ReviewVerdicts.Accept, Analyst, "Scope confirmed."),
        };

        var run = await ScenarioRunner.RunAsync(server, SuspiciousLaptopScenario.Create(), analyst: analyst);

        var items = await Memory(run.Stores).ListAsync(MemoryScopes.Default, cancellationToken: Ct);
        items.Select(i => i.Write.Kind).Should().BeEquivalentTo([MemoryKinds.Lesson, MemoryKinds.IncidentCase]);
        var lesson = items.Single(i => i.Write.Kind == MemoryKinds.Lesson);
        lesson.Write.DecisionId.Should().Be(run.Outcome.State!.Decisions.First(d => d.Decision == ReviewVerdicts.RequestMore).Id);
        lesson.Write.Classification.Should().Be("true_positive");
        lesson.Write.Text.Should().Contain(Reason).And.Contain($"Analyst's instructions: {Instructions}").And.Contain("Correct verdict: true_positive.");
        lesson.Write.Entities.Should().Equal("winword.exe", "powershell.exe", "laptop-7", "j.doe", "203.0.113.7");
        (lesson.Status, lesson.ExpiresAt).Should().Be((MemoryStatuses.InUse, (DateTimeOffset?)null));
        lesson.ReviewBy.Should().Be(lesson.Write.DecidedAt + TimeSpan.FromDays(90));
        (await Events(run.Stores, run.Outcome.InvestigationId, EventTypes.MemoryRecorded)).Should().HaveCount(2);
    }

    [Fact]
    public async Task Without_the_teach_opt_in_a_rejection_records_only_the_case_marked_rejected()
    {
        var analyst = new Analyst { Review = _ => new ReviewDecision(ReviewVerdicts.Reject, Analyst, "The verdict overstates the evidence.") };

        var run = await ScenarioRunner.RunAsync(server, SuspiciousLaptopScenario.Create(), analyst: analyst);

        var item = (await Memory(run.Stores).ListAsync(MemoryScopes.Default, cancellationToken: Ct)).Should().ContainSingle().Subject;
        (item.Write.Kind, item.Write.Disposition).Should().Be((MemoryKinds.IncidentCase, "rejected"));
        item.Write.Text.Should().Contain("Agents' report (rejected by the analyst;").And.Contain("The verdict overstates the evidence.");
    }

    [Fact]
    public async Task Teaching_needs_a_correction_and_a_valid_verdict_and_a_refused_review_records_nothing()
    {
        var run = await ScenarioRunner.RunAsync(server, BenignAdminScriptScenario.Create(), drive: async (handle, stores) =>
        {
            await HumanTasks.WaitAsync(handle, tasks => tasks.Any(t => t.Kind == HumanTaskKinds.Review));
            var accepted = await HumanTasks.AcceptedUpdatesAsync(handle);
            var teachOnAccept = new ReviewDecision(ReviewVerdicts.Accept, Analyst, "Good.", Teach: true);
            var verdictWithoutLesson = new ReviewDecision(ReviewVerdicts.Reject, Analyst, "Wrong.", CorrectClassification: "true_positive");
            var unknownVerdict = new ReviewDecision(ReviewVerdicts.Reject, Analyst, "Wrong.", Teach: true, CorrectClassification: "malicious");
            await Rejected(() => handle.ExecuteUpdateAsync(wf => wf.SubmitReviewAsync(teachOnAccept)), "A lesson is taught with a correction");
            await Rejected(() => handle.ExecuteUpdateAsync(wf => wf.SubmitReviewAsync(verdictWithoutLesson)), "only with a lesson");
            await Rejected(() => handle.ExecuteUpdateAsync(wf => wf.SubmitReviewAsync(unknownVerdict)), "one of: false_positive, inconclusive, true_positive");
            (await HumanTasks.AcceptedUpdatesAsync(handle)).Should().Be(accepted, "a refused review leaves no trace in history");

            var lesson = new ReviewDecision(
                ReviewVerdicts.Reject, Analyst, "Signed SCCM maintenance from WS-ADMIN-3 is routine.", Teach: true, CorrectClassification: "false_positive");
            await handle.ExecuteUpdateAsync(wf => wf.SubmitReviewAsync(lesson));
            return await handle.GetResultAsync();
        });

        var items = await Memory(run.Stores).ListAsync(MemoryScopes.Default, cancellationToken: Ct);
        items.Select(i => (i.Write.Kind, i.Write.Classification)).Should().BeEquivalentTo(
            [(MemoryKinds.Lesson, "false_positive"), (MemoryKinds.IncidentCase, "false_positive")]);
    }

    [Fact]
    public async Task Memory_scopes_never_see_each_other()
    {
        var run = await ScenarioRunner.RunAsync(server, SuspiciousLaptopScenario.Create(), memoryScope: "trial-a");

        (await Memory(run.Stores).ListAsync("trial-a", cancellationToken: Ct)).Should().ContainSingle().Which.Write.Scope.Should().Be("trial-a");
        (await Memory(run.Stores).ListAsync(MemoryScopes.Default, cancellationToken: Ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task Lessons_naming_different_verdicts_on_a_shared_entity_are_both_taken_out_of_use_and_a_retry_changes_nothing()
    {
        IMemoryStore store = new InMemoryStores();
        await MemoryStoreContract.ConflictsAndIdempotencyAsync(store, Ct);
    }

    [Theory]
    [InlineData("EDR: winword.exe spawned powershell.exe with an encoded command on LAPTOP-7 (user j.doe); outbound HTTPS to 203.0.113.7. Earlier: several failed logins for j.doe.",
        "winword.exe,powershell.exe,laptop-7,j.doe,203.0.113.7")]
    [InlineData("EDR: powershell.exe with an encoded command on WS-ADMIN-3 (user it.admin); outbound HTTPS to 192.0.2.80.",
        "powershell.exe,ws-admin-3,it.admin,192.0.2.80")]
    [InlineData("NDR: LAPTOP-12 (user m.kowalski) connected to 198.51.100.77, an IP on a threat-intelligence block list.",
        "laptop-12,m.kowalski,198.51.100.77")]
    [InlineData("Beacon to onenote-sync-cdn.example from LAPTOP-51 via C:\\Windows\\System32\\cmd.exe.",
        "onenote-sync-cdn.example,laptop-51,cmd.exe")]
    public void Entities_are_the_alerts_identifiers_lowercased_once_each_in_order(string alert, string expected) =>
        MemoryRecords.Entities(alert, []).Should().Equal(expected.Split(','));

    [Fact]
    public void Decided_action_targets_join_the_entities()
    {
        MemoryRecords.Entities("EDR: alert on LAPTOP-7.", ["LAPTOP-7", "svc-sync", "203.0.113.250"])
            .Should().Equal("laptop-7", "svc-sync", "203.0.113.250");
    }

    [Fact]
    public async Task The_hashing_embedder_is_deterministic_normalized_and_closer_for_shared_identifiers()
    {
        using var embedder = new HashingEmbeddingGenerator();
        var vectors = await embedder.GenerateAsync(
            ["Beacon from LAPTOP-51 to 198.51.100.201", "Beacon from LAPTOP-51 to 198.51.100.201", "mshta.exe on laptop-51 reached 198.51.100.201", "Signed SCCM maintenance on WS-ADMIN-3"],
            cancellationToken: Ct);
        var v = vectors.Select(e => e.Vector.ToArray()).ToList();

        v[0].Should().Equal(v[1]);
        v[0].Should().HaveCount(1024);
        MathF.Sqrt(v[0].Sum(x => x * x)).Should().BeApproximately(1f, 1e-5f);
        Cosine(v[0], v[2]).Should().BeGreaterThan(Cosine(v[0], v[3]));
        HashingEmbeddingGenerator.Tokens("LAPTOP-51 (user a.nowak).").Should().Equal("laptop-51", "laptop", "51", "user", "a.nowak", "a", "nowak");
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static float Cosine(float[] a, float[] b) => a.Zip(b, (x, y) => x * y).Sum();

    private static IMemoryStore Memory(InMemoryStores stores) => stores;

    private static async Task<IReadOnlyList<JsonElement>> Events(InMemoryStores stores, string investigationId, string type) =>
        [.. (await stores.ReadAsync(investigationId, cancellationToken: Ct)).Where(e => e.Event.Type == type).Select(e => JsonElement.Parse(e.Event.Payload))];

    private static async Task Rejected(Func<Task> update, string reason)
    {
        var failure = await update.Should().ThrowAsync<WorkflowUpdateFailedException>();
        failure.Which.InnerException!.Message.Should().Contain(reason);
    }
}
