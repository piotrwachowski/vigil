namespace Vigil.Domain.Tests;

/// <summary>State-command validation, transitions, evidence integrity and citations.</summary>
public sealed class InvestigationTests
{
    public static InvestigationPolicy Policy(int cap = 2, long tokens = 1_000, int calls = 10) => new(
        new HashSet<string>(["threat_intel", "forensics", "risk_assessment"], StringComparer.Ordinal),
        cap,
        new HashSet<string>(["forensics", "risk_assessment"], StringComparer.Ordinal),
        new Budget(tokens, calls));

    public static Investigation New(InvestigationPolicy? policy = null) =>
        new(new InvestigationId("inv-1"), "EDR alert on LAPTOP-7", policy ?? Policy());

    private static readonly EvidenceId[] Key = [new("ev-1")];

    public static Evidence Ev(string id, string content = "{\"x\":1}") =>
        Evidence.Collect(new EvidenceId(id), "query_network_connections", DateTimeOffset.UnixEpoch, content);

    [Fact]
    public void Unknown_agents_are_rejected()
    {
        var investigation = New();

        var result = investigation.RequestTask("payroll_bot", "Do something");

        result.ShouldBeRejected().Should().Contain("Unknown agent 'payroll_bot'");
        investigation.Tasks.Should().BeEmpty();
    }

    [Fact]
    public void The_delegation_cap_stops_runaway_delegation()
    {
        var investigation = New(Policy(cap: 2));

        investigation.RequestTask("threat_intel", "a").IsAccepted().Should().BeTrue();
        investigation.RequestTask("threat_intel", "b").IsAccepted().Should().BeTrue();
        var third = investigation.RequestTask("threat_intel", "c");

        third.ShouldBeRejected().Should().Contain("Delegation cap");
        investigation.Tasks.Should().HaveCount(2);
        investigation.RequestTask("forensics", "other agents are unaffected").IsAccepted().Should().BeTrue();
    }

    [Fact]
    public void An_exhausted_budget_refuses_spending_and_never_goes_negative()
    {
        var investigation = New(Policy(tokens: 100, calls: 2));

        investigation.ConsumeBudget(60, 1).IsAccepted().Should().BeTrue();
        investigation.ConsumeBudget(60, 1).ShouldBeRejected();
        investigation.Budget.Should().Be(new Budget(40, 1));
        investigation.ConsumeBudget(-1, 0).ShouldBeRejected();
    }

    [Fact]
    public void Evidence_with_a_wrong_hash_is_rejected()
    {
        var investigation = New();
        var tampered = Ev("ev-net-001") with { Content = "{\"x\":2}" };

        tampered.IsIntact.Should().BeFalse();
        investigation.AddEvidence(tampered).ShouldBeRejected().Should().Contain("SHA-256");
        investigation.Evidence.Should().BeEmpty();
    }

    [Fact]
    public void Recording_the_same_evidence_twice_is_idempotent_but_different_content_is_refused()
    {
        var investigation = New();

        investigation.AddEvidence(Ev("ev-1")).IsAccepted().Should().BeTrue();
        investigation.AddEvidence(Ev("ev-1")).IsAccepted().Should().BeTrue();
        investigation.AddEvidence(Ev("ev-1", "{\"x\":9}")).ShouldBeRejected();
        investigation.Evidence.Should().ContainSingle();
    }

    [Fact]
    public void A_finding_must_cite_existing_evidence()
    {
        var investigation = New();
        investigation.AddEvidence(Ev("ev-net-001"));
        investigation.RequestTask("threat_intel", "Assess the IP");
        var task = investigation.Tasks.Single().Id;

        investigation.CompleteTask(task, [new FindingDraft("Beaconing", false, 1, [new EvidenceId("ev-made-up")])])
            .ShouldBeRejected().Should().Contain("ev-made-up");
        investigation.CompleteTask(task, [new FindingDraft("No evidence", false, 1, [])]).ShouldBeRejected();
        investigation.Findings.Should().BeEmpty();

        investigation.CompleteTask(task, [new FindingDraft("Beaconing", false, 1, [new EvidenceId("ev-net-001")])])
            .IsAccepted().Should().BeTrue();
        investigation.Findings.Should().ContainSingle().Which.Agent.Should().Be("threat_intel");
        investigation.Tasks.Single().Status.Should().Be(TaskStatus.Completed);
    }

    [Fact]
    public void Submit_report_is_refused_until_forensics_and_risk_have_completed_work()
    {
        var investigation = New();
        investigation.AddEvidence(Ev("ev-1"));

        investigation.SubmitReport(new Report("Compromise", "true_positive", KeyEvidence: Key))
            .ShouldBeRejected().Should().Contain("forensics, risk_assessment");

        CompleteWork(investigation, "forensics");
        investigation.SubmitReport(new Report("Compromise", "true_positive", KeyEvidence: Key))
            .ShouldBeRejected().Should().Contain("risk_assessment");

        CompleteWork(investigation, "risk_assessment");
        investigation.SubmitReport(new Report("Compromise", "true_positive", KeyEvidence: Key)).IsAccepted().Should().BeTrue();
        investigation.Status.Should().Be(InvestigationStatus.Reported);
    }

    [Fact]
    public void Submit_report_is_refused_unless_its_key_evidence_is_recorded_evidence()
    {
        var investigation = New();
        investigation.AddEvidence(Ev("ev-1"));
        CompleteWork(investigation, "forensics");
        CompleteWork(investigation, "risk_assessment");

        investigation.SubmitReport(new Report("Compromise", "true_positive"))
            .ShouldBeRejected().Should().Contain("must cite the key evidence");
        investigation.SubmitReport(new Report("Compromise", "true_positive", KeyEvidence: [new("ev-1"), new("ev-invented")]))
            .ShouldBeRejected().Should().Contain("unknown: ev-invented");
        investigation.Report.Should().BeNull();

        investigation.SubmitReport(new Report("Compromise", "true_positive", KeyEvidence: Key)).IsAccepted().Should().BeTrue();
    }

    [Fact]
    public void Submit_report_is_refused_while_a_conflict_is_open_and_accepted_once_marked_unresolved()
    {
        var investigation = New();
        investigation.AddEvidence(Ev("ev-1"));
        CompleteWork(investigation, "forensics");
        CompleteWork(investigation, "risk_assessment");
        investigation.RecordConflict(investigation.Findings[0].Id, investigation.Findings[1].Id, "Disagree on scope")
            .IsAccepted().Should().BeTrue();

        investigation.SubmitReport(new Report("x", "y", KeyEvidence: Key)).ShouldBeRejected().Should().Contain("conflict-1");

        investigation.MarkConflictUnresolved(investigation.Conflicts[0].Id, "Not enough data").IsAccepted().Should().BeTrue();
        investigation.SubmitReport(new Report("x", "y", KeyEvidence: Key)).IsAccepted().Should().BeTrue();
    }

    [Fact]
    public void Nothing_changes_after_the_report()
    {
        var investigation = New();
        investigation.AddEvidence(Ev("ev-1"));
        CompleteWork(investigation, "forensics");
        CompleteWork(investigation, "risk_assessment");
        investigation.SubmitReport(new Report("done", "true_positive", KeyEvidence: Key));

        investigation.RequestTask("threat_intel", "late").ShouldBeRejected();
        investigation.AddOpenQuestion("late?").ShouldBeRejected();
        investigation.ConsumeBudget(1, 0).ShouldBeRejected();
    }

    [Fact]
    public void A_task_can_only_be_completed_or_failed_once()
    {
        var investigation = New();
        investigation.AddEvidence(Ev("ev-1"));
        investigation.RequestTask("threat_intel", "a");
        var task = investigation.Tasks[0].Id;

        investigation.FailTask(task, "tool outage").IsAccepted().Should().BeTrue();
        investigation.CompleteTask(task, [new FindingDraft("late", false, 1, [new EvidenceId("ev-1")])]).ShouldBeRejected();
        investigation.FailTask(task, "again").ShouldBeRejected();
    }

    private static void CompleteWork(Investigation investigation, string agent)
    {
        investigation.RequestTask(agent, $"{agent} work").IsAccepted().Should().BeTrue();
        var task = investigation.Tasks[^1].Id;
        investigation.CompleteTask(task, [new FindingDraft($"{agent} finding", true, 0.8, [new EvidenceId("ev-1")])])
            .IsAccepted().Should().BeTrue();
    }
}
