namespace Vigil.Domain.Tests;

/// <summary>
/// Domain edges: policy and snapshot validation, exact budget limits, confidence bounds, identifiers, conflict pairs, open questions, expiry and escalation of questions, and which evidence fields
/// name a response action's target.
/// </summary>
public sealed class DomainEdgeTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 5, 9, 0, 0, TimeSpan.Zero);
    private static readonly EvidenceId[] Cited = [new("ev-1")];

    private static Investigation WithTwoFindings()
    {
        var investigation = InvestigationTests.New();
        investigation.AddEvidence(InvestigationTests.Ev("ev-1"));
        foreach (var agent in new[] { "forensics", "risk_assessment" })
        {
            investigation.RequestTask(agent, "work");
            investigation.CompleteTask(investigation.Tasks[^1].Id, [new FindingDraft($"{agent} claim", true, 0.5, Cited)]).IsAccepted().Should().BeTrue();
        }

        return investigation;
    }

    [Fact]
    public void A_policy_needs_a_non_negative_budget_and_a_delegation_cap_of_at_least_one()
    {
        FluentActions.Invoking(() => InvestigationTests.New(InvestigationTests.Policy(tokens: -1))).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => InvestigationTests.New(InvestigationTests.Policy(calls: -1))).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => InvestigationTests.New(InvestigationTests.Policy(cap: 0))).Should().Throw<ArgumentException>()
            .WithMessage("The policy needs a non-negative budget and a delegation cap of at least 1.*");
        InvestigationTests.New(InvestigationTests.Policy(cap: 1, tokens: 0, calls: 0)).Budget.Should().Be(new Budget(0, 0));
        FluentActions.Invoking(() => new Investigation(new InvestigationId("inv-1"), " ", InvestigationTests.Policy())).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => new Investigation(new InvestigationId("inv-1"), "alert", null!)).Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void A_snapshot_restores_conflicts_and_open_questions_and_refuses_a_negative_budget_or_a_status_without_its_report()
    {
        var investigation = WithTwoFindings();
        investigation.RecordConflict(investigation.Findings[0].Id, investigation.Findings[1].Id, "Disagree").IsAccepted().Should().BeTrue();
        investigation.AddOpenQuestion("Was the host patched?").IsAccepted().Should().BeTrue();
        var memento = investigation.ToMemento();

        var restored = Investigation.Restore(investigation.Id, investigation.Alert, investigation.Policy, memento);
        restored.Conflicts.Should().Equal(investigation.Conflicts);
        restored.OpenQuestions.Should().Equal("Was the host patched?");
        Investigation.Restore(investigation.Id, investigation.Alert, investigation.Policy, memento with { Budget = new Budget(0, 0) }).Budget
            .Should().Be(new Budget(0, 0));

        Restoring(memento with { Budget = new Budget(-1, 0) }).Should().Throw<ArgumentException>().WithMessage("A restored budget cannot be negative.*");
        Restoring(memento with { Budget = new Budget(0, -1) }).Should().Throw<ArgumentException>().WithMessage("A restored budget cannot be negative.*");
        Restoring(memento with { Status = InvestigationStatus.Reported }).Should().Throw<ArgumentException>().WithMessage("Status Reported does not match*");
        Restoring(memento with { Disposition = Disposition.Accepted }).Should().Throw<ArgumentException>().WithMessage("Status Open does not match*");
        FluentActions.Invoking(() => Investigation.Restore(investigation.Id, investigation.Alert, investigation.Policy, null!)).Should().Throw<ArgumentNullException>();

        Func<Investigation> Restoring(InvestigationMemento broken) =>
            () => Investigation.Restore(investigation.Id, investigation.Alert, investigation.Policy, broken);
    }

    [Fact]
    public void Spending_exactly_the_remaining_budget_is_allowed_and_negative_spending_is_refused()
    {
        var investigation = InvestigationTests.New(InvestigationTests.Policy(tokens: 100, calls: 2));

        investigation.ConsumeBudget(-1, 0).ShouldBeRejected().Should().Be("Budget consumption cannot be negative.");
        investigation.ConsumeBudget(0, -1).ShouldBeRejected().Should().Be("Budget consumption cannot be negative.");
        investigation.ConsumeBudget(0, 0).IsAccepted().Should().BeTrue();
        investigation.ConsumeBudget(100, 2).IsAccepted().Should().BeTrue();
        investigation.Budget.Should().Be(new Budget(0, 0));
        investigation.ConsumeBudget(1, 0).ShouldBeRejected().Should().Be("Budget exhausted: 0 tokens and 0 model calls left.");
        new Budget(5, 1).CanAfford(5, 1).Should().BeTrue();
        new Budget(5, 1).CanAfford(6, 1).Should().BeFalse();
        new Budget(5, 1).CanAfford(5, 2).Should().BeFalse();
    }

    [Fact]
    public void Confidence_is_bounded_by_zero_and_one_inclusive()
    {
        foreach (var (confidence, accepted) in new[] { (0.0, true), (1.0, true), (-0.01, false), (1.01, false), (double.NaN, false) })
        {
            var investigation = InvestigationTests.New();
            investigation.AddEvidence(InvestigationTests.Ev("ev-1"));
            investigation.RequestTask("forensics", "work");
            var result = investigation.CompleteTask(investigation.Tasks[0].Id, [new FindingDraft("claim", true, confidence, Cited)]);
            result.IsAccepted().Should().Be(accepted, $"confidence {confidence}");
        }
    }

    [Fact]
    public void Tasks_findings_and_conflicts_are_numbered_in_order()
    {
        var investigation = WithTwoFindings();
        investigation.Tasks.Select(t => t.Id.Value).Should().Equal("task-1", "task-2");
        investigation.Findings.Select(f => f.Id.Value).Should().Equal("finding-1", "finding-2");

        investigation.RecordConflict(investigation.Findings[0].Id, investigation.Findings[1].Id, "Disagree");
        investigation.ResolveConflict(investigation.Conflicts[0].Id, "Checked").IsAccepted().Should().BeTrue();
        investigation.RecordConflict(investigation.Findings[1].Id, investigation.Findings[0].Id, "Again").IsAccepted().Should().BeTrue();
        investigation.Conflicts.Select(c => c.Id.Value).Should().Equal("conflict-1", "conflict-2");
    }

    [Fact]
    public void A_conflict_needs_two_known_findings_a_reason_and_no_open_conflict_on_the_same_pair_in_either_order()
    {
        var investigation = WithTwoFindings();
        var (first, second) = (investigation.Findings[0].Id, investigation.Findings[1].Id);
        var unknown = new FindingId("finding-9");

        investigation.RecordConflict(first, first, "x").ShouldBeRejected().Should().Be("A finding cannot conflict with itself.");
        investigation.RecordConflict(first, unknown, "x").ShouldBeRejected().Should().Contain("Unknown finding");
        investigation.RecordConflict(unknown, second, "x").ShouldBeRejected().Should().Contain("Unknown finding");
        investigation.RecordConflict(first, second, " ").ShouldBeRejected().Should().Be("A conflict needs a reason.");
        investigation.RecordConflict(first, second, "Disagree").IsAccepted().Should().BeTrue();
        investigation.RecordConflict(first, second, "Again").ShouldBeRejected().Should().Be("finding-1 and finding-2 already have an open conflict.");
        investigation.RecordConflict(second, first, "Reversed").ShouldBeRejected().Should().Contain("already have an open conflict");
        investigation.ResolveConflict(investigation.Conflicts[0].Id, " ").ShouldBeRejected().Should().Be("Explain the resolution.");
        investigation.ResolveConflict(new ConflictId("conflict-9"), "x").ShouldBeRejected().Should().Be("Conflict conflict-9 is not open.");
        investigation.Conflicts.Should().ContainSingle();
    }

    [Fact]
    public void Open_questions_need_text_and_are_kept_in_order()
    {
        var investigation = InvestigationTests.New();
        investigation.AddOpenQuestion(" ").ShouldBeRejected().Should().Be("An open question needs text.");
        investigation.AddOpenQuestion("First?").Describe().Should().Be("Open question 1 added.");
        investigation.AddOpenQuestion("Second?").IsAccepted().Should().BeTrue();
        investigation.OpenQuestions.Should().Equal("First?", "Second?");
    }

    [Fact]
    public void Only_a_pending_question_expires_or_escalates_once_answered_it_does_neither()
    {
        var investigation = InvestigationTests.New();
        investigation.RequestInformation("First?", At).IsAccepted().Should().BeTrue();
        investigation.RequestInformation("Second?", At).IsAccepted().Should().BeTrue();
        var (first, second) = (investigation.InformationRequests[0].Id, investigation.InformationRequests[1].Id);

        investigation.ExpireInformation(new InformationRequestId("info-9")).ShouldBeRejected().Should().Be("Information request info-9 is not pending.");
        investigation.ExpireInformation(first).IsAccepted().Should().BeTrue("the first request (index 0) can expire");
        investigation.ExpireInformation(first).ShouldBeRejected().Should().Be("Information request info-1 is not pending.");
        investigation.InformationRequests[0].Status.Should().Be(InformationStatus.Unanswered);

        investigation.Escalate(first.Value, At).ShouldBeRejected().Should().Be("'info-1' is not awaiting a human.");
        investigation.Escalate(second.Value, At).IsAccepted().Should().BeTrue();
        investigation.Escalate("report-1", At).ShouldBeRejected().Should().Be("'report-1' is not awaiting a human.", "no report is under review");
        investigation.AnswerInformation(second, "Yes.", "analyst@vigil.test", At).IsAccepted().Should().BeTrue();
        investigation.Escalate(second.Value, At).ShouldBeRejected();
    }

    [Theory]
    [InlineData("isolate_host", """{"host":"LAPTOP-7"}""", "LAPTOP-7", true)]
    [InlineData("isolate_host", """{"user":"LAPTOP-7"}""", "LAPTOP-7", false)]
    [InlineData("isolate_host", """{"kind":"host","name":"laptop-7"}""", "LAPTOP-7", true)]
    [InlineData("isolate_host", """{"kind":"user","name":"LAPTOP-7"}""", "LAPTOP-7", false)]
    [InlineData("disable_account", """{"user":"j.doe"}""", "j.doe", true)]
    [InlineData("disable_account", """{"host":"j.doe"}""", "j.doe", false)]
    [InlineData("disable_account", """{"kind":"user","name":"j.doe"}""", "j.doe", true)]
    [InlineData("block_ip", """{"destinationIp":"203.0.113.7"}""", "203.0.113.7", true)]
    [InlineData("block_ip", """{"sourceIp":"203.0.113.7"}""", "203.0.113.7", true)]
    [InlineData("block_ip", """{"indicator":"203.0.113.7"}""", "203.0.113.7", true)]
    [InlineData("block_ip", """{"kind":"ip","name":"203.0.113.7"}""", "203.0.113.7", false)]
    [InlineData("block_ip", """["203.0.113.7"]""", "203.0.113.7", false)]
    [InlineData("block_ip", "not json", "203.0.113.7", false)]
    [InlineData("block_ip", " ", "203.0.113.7", false)]
    [InlineData("wipe_disk", """{"host":"LAPTOP-7"}""", "LAPTOP-7", false)]
    public void Evidence_names_a_target_only_in_the_entity_fields_of_the_action(string kind, string content, string target, bool names) =>
        ResponseActionTargets.Names(kind, content, target).Should().Be(names);

    [Fact]
    public void Each_action_names_its_entity_and_explains_a_target_that_does_not_fit()
    {
        ResponseActionTargets.Entity("isolate_host").Should().Be("host");
        ResponseActionTargets.Entity("disable_account").Should().Be("account");
        ResponseActionTargets.Entity("block_ip").Should().Be("IP address");
        ResponseActionTargets.Entity("wipe_disk").Should().Be("target");
        ResponseActionTargets.Check("disable_account", "not an account!").Should().Be("'not an account!' is not an account name.");
        ResponseActionTargets.Check("wipe_disk", "x").Should().Be("'wipe_disk' is not a response action; allowed: isolate_host, disable_account, block_ip.");
        ResponseActionTargets.Check("block_ip", "203.0.113.7").Should().BeNull();
    }

    [Fact]
    public void Evidence_needs_an_id_a_source_and_content()
    {
        FluentActions.Invoking(() => Evidence.Collect(new EvidenceId(" "), "src", At, "{}")).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => Evidence.Collect(new EvidenceId("ev-1"), " ", At, "{}")).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => Evidence.Collect(new EvidenceId("ev-1"), "src", At, null!)).Should().Throw<ArgumentNullException>();
        FluentActions.Invoking(() => InvestigationTests.New().AddEvidence(null!)).Should().Throw<ArgumentNullException>();
        FluentActions.Invoking(() => InvestigationTests.New().SubmitReport(null!)).Should().Throw<ArgumentNullException>();
    }
}
