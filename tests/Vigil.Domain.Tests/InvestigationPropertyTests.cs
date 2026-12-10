using CsCheck;

namespace Vigil.Domain.Tests;

/// <summary>
/// Property-based (CsCheck): any sequence of state commands, valid or not, keeps the invariants, and a
/// rejected command leaves the state exactly as it was.
/// </summary>
public sealed class InvestigationPropertyTests
{
    private static readonly string[] AgentNames = ["threat_intel", "forensics", "risk_assessment", "unknown_agent"];

    /// <summary>One state command with indexes resolved against the current state when applied.</summary>
    private abstract record Command;

    private sealed record AddEvidence(int Index, bool Tampered) : Command;

    private sealed record RequestTask(int Agent) : Command;

    private sealed record CompleteTask(int Task, int[] Evidence, double Confidence) : Command;

    private sealed record FailTask(int Task) : Command;

    private sealed record Spend(int Tokens, int Calls) : Command;

    private sealed record Conflict(int First, int Second) : Command;

    private sealed record CloseConflict(int Index, bool Resolve) : Command;

    private sealed record Submit(int[] KeyEvidence) : Command;

    private sealed record Propose(int Target, int[] Evidence) : Command;

    private sealed record Decide(int Action, bool Approve, bool WithActor) : Command;

    private sealed record Execute(int Action) : Command;

    private sealed record Review(ReviewVerdict Verdict, bool WithInstructions) : Command;

    private sealed record Ask(bool WithText) : Command;

    private sealed record Answer(int Request, bool Expire) : Command;

    private sealed record Escalate(int Subject) : Command;

    /// <summary>Mostly the first proposals (ids start at 1), sometimes an unknown one.</summary>
    private static readonly Gen<int> ActionIndex = Gen.Frequency((4, Gen.Int[1, 2]), (1, Gen.Int[0, 4]));

    // Weighted towards commands that make progress (ids start at 1), with invalid inputs kept in the mix.
    private static readonly Gen<Command> AnyCommand = Gen.Frequency<Command>(
        (3, Gen.Select(Gen.Int[0, 3], Gen.Int[0, 9], (i, t) => (Command)new AddEvidence(i, t == 0))),
        (3, Gen.Int[0, AgentNames.Length - 1].Select(a => (Command)new RequestTask(a))),
        (4, Gen.Select(Gen.Int[0, 6], Gen.Int[0, 4].Array[0, 2], Gen.Frequency((5, Gen.Double[0, 1]), (1, Gen.Double[-0.5, 1.5])),
            (t, e, c) => (Command)new CompleteTask(t, e, c))),
        (1, Gen.Int[0, 6].Select(t => (Command)new FailTask(t))),
        (1, Gen.Select(Gen.Int[-5, 400], Gen.Int[-1, 4], (t, c) => (Command)new Spend(t, c))),
        (1, Gen.Select(Gen.Int[0, 6], Gen.Int[0, 6], (a, b) => (Command)new Conflict(a, b))),
        (1, Gen.Select(Gen.Int[0, 3], Gen.Bool, (i, r) => (Command)new CloseConflict(i, r))),
        (2, Gen.Int[0, 4].Array[0, 2].Select(e => (Command)new Submit(e))),
        (3, Gen.Select(Gen.Int[0, 4], Gen.Int[0, 4].Array[0, 2], (t, e) => (Command)new Propose(t, e))),
        (3, Gen.Select(ActionIndex, Gen.Bool, Gen.Frequency((5, Gen.Const(true)), (1, Gen.Const(false))), (a, ok, actor) => (Command)new Decide(a, ok, actor))),
        (2, ActionIndex.Select(a => (Command)new Execute(a))),
        (2, Gen.Select(Gen.Enum<ReviewVerdict>(), Gen.Bool, (v, i) => (Command)new Review(v, i))),
        (1, Gen.Bool.Select(t => (Command)new Ask(t))),
        (1, Gen.Select(Gen.Int[0, 3], Gen.Bool, (r, x) => (Command)new Answer(r, x))),
        (1, Gen.Int[0, 3].Select(s => (Command)new Escalate(s))));

    /// <summary>Valid steps to a state where a report is accepted (forensics and risk completed on recorded evidence).</summary>
    private static readonly Command[] ReadyToReport =
        [new AddEvidence(1, false), new RequestTask(1), new RequestTask(2), new CompleteTask(1, [1], 0.8), new CompleteTask(2, [1], 0.8)];

    /// <summary>
    /// Random commands, a third of them after <see cref="ReadyToReport"/> and a third after a submitted report too, so the
    /// review, escalation and post-report rules are exercised as often as the investigation rules.
    /// </summary>
    private static readonly Gen<Command[]> AnySequence = Gen.Select(Gen.Int[0, 2], AnyCommand.Array[0, 60], (prefix, rest) => prefix switch
    {
        0 => rest,
        1 => [.. ReadyToReport, .. rest],
        _ => [.. ReadyToReport, new Submit([1]), .. rest],
    });

    /// <summary>
    /// Sequences per run: 2,000 by default; <c>VIGIL_PROPERTY_ITER</c> lowers it where the test runs once per change
    /// (mutation testing, <c>scripts/mutation.ps1</c>).
    /// </summary>
    private static int Iterations =>
        int.TryParse(Environment.GetEnvironmentVariable("VIGIL_PROPERTY_ITER"), out var iterations) && iterations > 0 ? iterations : 2_000;

    [Fact]
    public void Any_command_sequence_keeps_the_invariants_and_rejections_change_nothing()
    {
        var reported = 0;
        var executed = 0;
        var reviewed = 0;
        var rejectedCommands = 0;
        AnySequence.Sample(commands =>
        {
            var investigation = InvestigationTests.New(InvestigationTests.Policy(cap: 2, tokens: 1_000, calls: 10));
            foreach (var command in commands)
            {
                var before = Snapshot(investigation);
                var result = Apply(investigation, command);
                if (result is Rejected)
                {
                    Interlocked.Increment(ref rejectedCommands);
                    Snapshot(investigation).Should().Be(before, $"rejected {command} must not change state");
                }

                AssertInvariants(investigation);
            }

            if (investigation.Status != InvestigationStatus.Open)
            {
                Interlocked.Increment(ref reported);
            }

            if (investigation.Actions.Any(a => a.Status == ActionStatus.Executed))
            {
                Interlocked.Increment(ref executed);
            }

            if (investigation.Status == InvestigationStatus.Closed || investigation.PreviousReports.Count > 0)
            {
                Interlocked.Increment(ref reviewed);
            }
        }, iter: Iterations);

        // Guard against a vacuous pass: the generator must reach reports, executed actions, reviews and rejections.
        reported.Should().BePositive("some sequences must reach a submitted report");
        executed.Should().BePositive("some sequences must execute an approved action");
        reviewed.Should().BePositive("some sequences must reach a review");
        rejectedCommands.Should().BePositive();
    }

    private static DomainResult Apply(Investigation investigation, Command command) => command switch
    {
        AddEvidence(var index, var tampered) => investigation.AddEvidence(tampered
            ? InvestigationTests.Ev($"ev-{index}") with { Content = "tampered" }
            : InvestigationTests.Ev($"ev-{index}", $$"""{"host":"H-{{index}}"}""")),
        RequestTask(var agent) => investigation.RequestTask(AgentNames[agent], "work"),
        CompleteTask(var task, var evidence, var confidence) => investigation.CompleteTask(
            new TaskId($"task-{task}"),
            [new FindingDraft("claim", true, confidence, [.. evidence.Select(e => new EvidenceId($"ev-{e}"))])]),
        FailTask(var task) => investigation.FailTask(new TaskId($"task-{task}"), "failure"),
        Spend(var tokens, var calls) => investigation.ConsumeBudget(tokens, calls),
        Conflict(var first, var second) => investigation.RecordConflict(new FindingId($"finding-{first}"), new FindingId($"finding-{second}"), "disagree"),
        CloseConflict(var index, var resolve) => resolve
            ? investigation.ResolveConflict(new ConflictId($"conflict-{index}"), "resolved")
            : investigation.MarkConflictUnresolved(new ConflictId($"conflict-{index}"), "unresolvable"),
        Submit(var evidence) => investigation.SubmitReport(new Report("summary", "true_positive", KeyEvidence: [.. evidence.Select(e => new EvidenceId($"ev-{e}"))])),

        // Evidence ev-i names host H-i (see AddEvidence), so only some proposals have provenance.
        Propose(var target, var evidence) => investigation.ProposeAction(
            "isolate_host", $"H-{target}", "contain", [.. evidence.Select(e => new EvidenceId($"ev-{e}"))], At),
        Decide(var action, var approve, var withActor) => investigation.DecideAction(
            new ActionId($"action-{action}"), approve, withActor ? "analyst" : "", "because", At),
        Execute(var action) => investigation.MarkActionExecuted(new ActionId($"action-{action}")),
        Review(var verdict, var withInstructions) => investigation.Review(verdict, "analyst", "because", withInstructions ? "dig deeper" : null, At),
        Ask(var withText) => investigation.RequestInformation(withText ? "question?" : " ", At),
        Answer(var request, var expire) => expire
            ? investigation.ExpireInformation(new InformationRequestId($"info-{request}"))
            : investigation.AnswerInformation(new InformationRequestId($"info-{request}"), "answer", "analyst", At),
        Escalate(var subject) => investigation.Escalate(subject == 0 ? investigation.ReportSubject : $"action-{subject}", At),
        _ => throw new InvalidOperationException($"Unknown command {command}"),
    };

    private static readonly DateTimeOffset At = DateTimeOffset.UnixEpoch;

    private static void AssertInvariants(Investigation investigation)
    {
        investigation.Budget.Tokens.Should().BeGreaterThanOrEqualTo(0);
        investigation.Budget.ModelCalls.Should().BeGreaterThanOrEqualTo(0);

        investigation.Tasks.GroupBy(task => task.Agent).Should().OnlyContain(group => group.Count() <= investigation.Policy.MaxTasksPerAgent);
        investigation.Tasks.Should().OnlyContain(task => investigation.Policy.Agents.Contains(task.Agent));

        var evidence = investigation.Evidence.Select(e => e.Id).ToHashSet();
        investigation.Evidence.Should().OnlyContain(e => e.IsIntact);
        investigation.Findings.Should().OnlyContain(f => f.Evidence.Count > 0 && f.Evidence.All(evidence.Contains));
        investigation.Findings.Should().OnlyContain(f => f.Confidence >= 0 && f.Confidence <= 1);

        // The human loop: no action runs without an approving decision; every proposal has provenance; every decision
        // names its actor and reason; closed means a disposition.
        foreach (var action in investigation.Actions)
        {
            action.Evidence.Should().NotBeEmpty().And.OnlyContain(id => evidence.Contains(id));
            investigation.Evidence.Where(e => action.Evidence.Contains(e.Id))
                .Should().Contain(e => e.Content.Contains($"\"{action.Target}\"", StringComparison.OrdinalIgnoreCase), "the evidence names the target");
            if (action.Status is ActionStatus.Approved or ActionStatus.Executed)
            {
                investigation.Decisions.Should().ContainSingle(d => d.Subject == action.Id.Value && d.Decision == "approve");
            }
        }

        investigation.Decisions.Should().OnlyContain(d => !string.IsNullOrWhiteSpace(d.Actor) && !string.IsNullOrWhiteSpace(d.Reason));
        (investigation.Status == InvestigationStatus.Closed).Should().Be(investigation.Disposition is not null);

        if (investigation.Status != InvestigationStatus.Open)
        {
            investigation.Report.Should().NotBeNull();
            foreach (var agent in investigation.Policy.RequiredForReport)
            {
                investigation.Tasks.Should().Contain(task => task.Agent == agent && task.Status == TaskStatus.Completed,
                    "no report without Forensics and Risk results");
            }

            investigation.Conflicts.Should().NotContain(c => c.State == ConflictState.Open);
            investigation.Report!.KeyEvidence.Should().NotBeNullOrEmpty().And.OnlyContain(id => evidence.Contains(id), "the report is grounded");
        }
        else
        {
            investigation.Report.Should().BeNull();
        }
    }

    private static string Snapshot(Investigation investigation) => string.Join("|",
        investigation.Status,
        investigation.Budget,
        string.Join(",", investigation.Tasks),
        string.Join(",", investigation.Evidence.Select(e => e.Id.Value).Order(StringComparer.Ordinal)),
        investigation.Findings.Count,
        string.Join(",", investigation.Conflicts),
        investigation.OpenQuestions.Count,
        investigation.Report,
        string.Join(",", investigation.PreviousReports),
        investigation.Disposition,
        string.Join(",", investigation.Actions.Select(a => $"{a.Id}:{a.Target}:{a.Status}")),
        string.Join(",", investigation.InformationRequests.Select(r => $"{r.Id}:{r.Status}")),
        investigation.Decisions.Count,
        investigation.Escalations.Count);
}
