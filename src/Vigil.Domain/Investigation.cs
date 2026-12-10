namespace Vigil.Domain;

/// <summary>
/// The explicit state of one investigation. Agents change it only through these commands (the manager's state tools);
/// a command that breaks a rule is <see cref="Rejected"/> and leaves the state unchanged. Deterministic (ids come from
/// counters), so it can live in workflow memory.
/// </summary>
/// <remarks>
/// Invariants: budgets never go below zero; tasks per agent never exceed the cap; every finding cites recorded evidence;
/// a report exists only when every required agent has completed a task and no conflict is open; after the report only
/// human decisions (and the execution of approved actions) change anything, and nothing changes once closed; a response
/// action rests on recorded evidence that names its target, and runs only after an approving human decision.
/// </remarks>
public sealed partial class Investigation
{
    private readonly List<InvestigationTask> _tasks = [];
    private readonly Dictionary<EvidenceId, Evidence> _evidence = [];
    private readonly List<Finding> _findings = [];
    private readonly List<Conflict> _conflicts = [];
    private readonly List<string> _openQuestions = [];

    public Investigation(InvestigationId id, string alert, InvestigationPolicy policy)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id.Value);
        ArgumentException.ThrowIfNullOrWhiteSpace(alert);
        ArgumentNullException.ThrowIfNull(policy);
        if (policy.InitialBudget.Tokens < 0 || policy.InitialBudget.ModelCalls < 0 || policy.MaxTasksPerAgent < 1)
        {
            throw new ArgumentException("The policy needs a non-negative budget and a delegation cap of at least 1.", nameof(policy));
        }

        Id = id;
        Alert = alert;
        Policy = policy;
        Budget = policy.InitialBudget;
    }

    /// <summary>
    /// Rebuilds an investigation from a memento (continue-as-new). Evidence integrity is re-checked: a tampered snapshot
    /// is refused rather than restored, and so is a status without the report or disposition it implies, an approved or
    /// executed action without the human decision that approved it, and a decision without a valid actor.
    /// </summary>
    public static Investigation Restore(InvestigationId id, string alert, InvestigationPolicy policy, InvestigationMemento memento)
    {
        ArgumentNullException.ThrowIfNull(memento);
        if (memento.Budget.Tokens < 0 || memento.Budget.ModelCalls < 0)
        {
            throw new ArgumentException("A restored budget cannot be negative.", nameof(memento));
        }

        if ((memento.Status != InvestigationStatus.Open) != (memento.Report is not null)
            || (memento.Status == InvestigationStatus.Closed) != (memento.Disposition is not null))
        {
            throw new ArgumentException($"Status {memento.Status} does not match the restored report and disposition.", nameof(memento));
        }

        // An approval is a human's, never the snapshot's word: every approved or executed
        // action needs the approving decision that recorded it, and every recorded actor passes the actor rule.
        foreach (var action in memento.Actions.Where(a => a.Status is ActionStatus.Approved or ActionStatus.Executed))
        {
            if (!memento.Decisions.Any(d => d.Kind == HumanDecisionKind.Action && d.Subject == action.Id.Value && d.Decision == "approve"))
            {
                throw new ArgumentException($"Action {action.Id} is {action.Status} without an approving human decision.", nameof(memento));
            }
        }

        if (memento.Decisions.FirstOrDefault(d => MissingActorOrReason(d.Actor, "restored") is not null) is { } invalid)
        {
            throw new ArgumentException($"Decision {invalid.Id} has no valid actor.", nameof(memento));
        }

        var investigation = new Investigation(id, alert, policy)
        {
            Budget = memento.Budget,
            Report = memento.Report,
            Status = memento.Status,
            Disposition = memento.Disposition,
        };
        investigation._tasks.AddRange(memento.Tasks);
        foreach (var item in memento.Evidence)
        {
            if (!item.IsIntact)
            {
                throw new InvalidOperationException($"Evidence {item.Id} in the snapshot does not match its hash.");
            }

            investigation._evidence[item.Id] = item;
        }

        investigation._findings.AddRange(memento.Findings);
        investigation._conflicts.AddRange(memento.Conflicts);
        investigation._openQuestions.AddRange(memento.OpenQuestions);
        investigation._previousReports.AddRange(memento.PreviousReports);
        investigation._actions.AddRange(memento.Actions);
        investigation._informationRequests.AddRange(memento.InformationRequests);
        investigation._decisions.AddRange(memento.Decisions);
        investigation._escalations.AddRange(memento.Escalations);
        return investigation;
    }

    /// <summary>The state as a memento (continue-as-new); <see cref="Restore"/> rebuilds an equal investigation.</summary>
    public InvestigationMemento ToMemento() => new(
        Status, Budget, Report, [.. _previousReports], Disposition, [.. _tasks], [.. _evidence.Values], [.. _findings], [.. _conflicts],
        [.. _openQuestions], [.. _actions], [.. _informationRequests], [.. _decisions], [.. _escalations]);

    public InvestigationId Id { get; }

    public string Alert { get; }

    public InvestigationPolicy Policy { get; }

    public InvestigationStatus Status { get; private set; } = InvestigationStatus.Open;

    public Budget Budget { get; private set; }

    public Report? Report { get; private set; }

    public IReadOnlyList<InvestigationTask> Tasks => _tasks;

    public IReadOnlyCollection<Evidence> Evidence => _evidence.Values;

    public IReadOnlyList<Finding> Findings => _findings;

    public IReadOnlyList<Conflict> Conflicts => _conflicts;

    public IReadOnlyList<string> OpenQuestions => _openQuestions;

    public DomainResult AddEvidence(Evidence evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        if (NotOpen(out var rejected))
        {
            return rejected;
        }

        if (!evidence.IsIntact)
        {
            return new Rejected($"Evidence {evidence.Id} does not match its SHA-256 hash.");
        }

        if (_evidence.TryGetValue(evidence.Id, out var existing))
        {
            return existing.Sha256 == evidence.Sha256
                ? new Accepted($"Evidence {evidence.Id} is already recorded.")
                : new Rejected($"Evidence {evidence.Id} is already recorded with different content.");
        }

        _evidence[evidence.Id] = evidence;
        return new Accepted($"Evidence {evidence.Id} recorded.");
    }

    public DomainResult RequestTask(string agent, string description)
    {
        if (NotOpen(out var rejected))
        {
            return rejected;
        }

        if (string.IsNullOrWhiteSpace(agent) || !Policy.Agents.Contains(agent))
        {
            return new Rejected($"Unknown agent '{agent}'. Allowed: {string.Join(", ", Policy.Agents.Order(StringComparer.Ordinal))}.");
        }

        if (string.IsNullOrWhiteSpace(description))
        {
            return new Rejected("A task needs a description.");
        }

        var count = _tasks.Count(task => task.Agent == agent);
        if (count >= Policy.MaxTasksPerAgent)
        {
            return new Rejected($"Delegation cap reached for '{agent}' ({Policy.MaxTasksPerAgent} tasks).");
        }

        var id = new TaskId($"task-{_tasks.Count + 1}");
        _tasks.Add(new InvestigationTask(id, agent, description, TaskStatus.Requested));
        return new Accepted($"Task {id} requested from {agent}.");
    }

    public DomainResult CompleteTask(TaskId taskId, IReadOnlyList<FindingDraft> drafts)
    {
        ArgumentNullException.ThrowIfNull(drafts);
        if (NotOpen(out var rejected))
        {
            return rejected;
        }

        var index = _tasks.FindIndex(task => task.Id == taskId);
        if (index < 0 || _tasks[index].Status != TaskStatus.Requested)
        {
            return new Rejected($"Task {taskId} is not awaiting a result.");
        }

        if (drafts.Count == 0)
        {
            return new Rejected("A completed task needs at least one finding.");
        }

        foreach (var draft in drafts)
        {
            if (string.IsNullOrWhiteSpace(draft.Statement))
            {
                return new Rejected("Every finding needs a statement.");
            }

            if (draft.Confidence is < 0 or > 1 || double.IsNaN(draft.Confidence))
            {
                return new Rejected($"Confidence {draft.Confidence} is outside 0..1.");
            }

            if (draft.Evidence.Count == 0)
            {
                return new Rejected($"The finding '{draft.Statement}' cites no evidence.");
            }

            var missing = draft.Evidence.Where(id => !_evidence.ContainsKey(id)).ToList();
            if (missing.Count > 0)
            {
                return new Rejected($"The finding '{draft.Statement}' cites unknown evidence: {string.Join(", ", missing)}.");
            }
        }

        var task = _tasks[index];
        foreach (var draft in drafts)
        {
            _findings.Add(new Finding(
                new FindingId($"finding-{_findings.Count + 1}"), task.Id, task.Agent, draft.Statement,
                draft.IsInference, draft.Confidence, [.. draft.Evidence]));
        }

        _tasks[index] = task with { Status = TaskStatus.Completed };
        return new Accepted($"Task {taskId} completed with {drafts.Count} finding(s).");
    }

    public DomainResult FailTask(TaskId taskId, string reason)
    {
        if (NotOpen(out var rejected))
        {
            return rejected;
        }

        var index = _tasks.FindIndex(task => task.Id == taskId);
        if (index < 0 || _tasks[index].Status != TaskStatus.Requested)
        {
            return new Rejected($"Task {taskId} is not awaiting a result.");
        }

        _tasks[index] = _tasks[index] with { Status = TaskStatus.Failed };
        return new Accepted($"Task {taskId} failed: {reason}");
    }

    /// <summary>Spends budget; refused (nothing spent) when it would go below zero.</summary>
    public DomainResult ConsumeBudget(long tokens, int modelCalls)
    {
        if (NotOpen(out var rejected))
        {
            return rejected;
        }

        if (tokens < 0 || modelCalls < 0)
        {
            return new Rejected("Budget consumption cannot be negative.");
        }

        if (!Budget.CanAfford(tokens, modelCalls))
        {
            return new Rejected($"Budget exhausted: {Budget.Tokens} tokens and {Budget.ModelCalls} model calls left.");
        }

        Budget = new Budget(Budget.Tokens - tokens, Budget.ModelCalls - modelCalls);
        return new Accepted($"Budget left: {Budget.Tokens} tokens, {Budget.ModelCalls} model calls.");
    }

    public DomainResult RecordConflict(FindingId first, FindingId second, string reason)
    {
        if (NotOpen(out var rejected))
        {
            return rejected;
        }

        if (first == second)
        {
            return new Rejected("A finding cannot conflict with itself.");
        }

        if (!_findings.Exists(f => f.Id == first) || !_findings.Exists(f => f.Id == second))
        {
            return new Rejected($"Unknown finding in conflict ({first}, {second}).");
        }

        if (string.IsNullOrWhiteSpace(reason))
        {
            return new Rejected("A conflict needs a reason.");
        }

        if (_conflicts.Exists(c => c.State == ConflictState.Open && SamePair(c, first, second)))
        {
            return new Rejected($"{first} and {second} already have an open conflict.");
        }

        var id = new ConflictId($"conflict-{_conflicts.Count + 1}");
        _conflicts.Add(new Conflict(id, first, second, reason, ConflictState.Open, null));
        return new Accepted($"Conflict {id} recorded.");
    }

    public DomainResult ResolveConflict(ConflictId conflictId, string resolution) =>
        CloseConflict(conflictId, resolution, ConflictState.Resolved);

    /// <summary>Accepts that a conflict cannot be resolved with the available evidence (the report must say so).</summary>
    public DomainResult MarkConflictUnresolved(ConflictId conflictId, string note) =>
        CloseConflict(conflictId, note, ConflictState.MarkedUnresolved);

    public DomainResult AddOpenQuestion(string question)
    {
        if (NotOpen(out var rejected))
        {
            return rejected;
        }

        if (string.IsNullOrWhiteSpace(question))
        {
            return new Rejected("An open question needs text.");
        }

        _openQuestions.Add(question);
        return new Accepted($"Open question {_openQuestions.Count} added.");
    }

    /// <summary>Refused until every required agent has completed a task and no conflict is open.</summary>
    public DomainResult SubmitReport(Report report)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (NotOpen(out var rejected))
        {
            return rejected;
        }

        var missing = Policy.RequiredForReport
            .Where(agent => !_tasks.Exists(task => task.Agent == agent && task.Status == TaskStatus.Completed))
            .Order(StringComparer.Ordinal)
            .ToList();
        if (missing.Count > 0)
        {
            return new Rejected($"A report needs completed work from: {string.Join(", ", missing)}.");
        }

        var open = _conflicts.Where(c => c.State == ConflictState.Open).Select(c => c.Id.Value).ToList();
        if (open.Count > 0)
        {
            return new Rejected($"Resolve or mark unresolved every conflict first: {string.Join(", ", open)}.");
        }

        if (string.IsNullOrWhiteSpace(report.Summary))
        {
            return new Rejected("A report needs a summary.");
        }

        // Grounding, as for findings: the report rests on evidence the tools actually returned.
        var keyEvidence = report.KeyEvidence ?? [];
        if (keyEvidence.Count == 0)
        {
            return new Rejected("A report must cite the key evidence it rests on (evidence ids returned by the tools).");
        }

        var unknown = keyEvidence.Where(id => !_evidence.ContainsKey(id)).Select(id => id.Value).Distinct(StringComparer.Ordinal).ToList();
        if (unknown.Count > 0)
        {
            return new Rejected($"Key evidence must be evidence recorded in this investigation; unknown: {string.Join(", ", unknown)}.");
        }

        Report = report;
        Status = InvestigationStatus.Reported;
        return new Accepted("Report submitted.");
    }

    private DomainResult CloseConflict(ConflictId conflictId, string text, ConflictState state)
    {
        if (NotOpen(out var rejected))
        {
            return rejected;
        }

        var index = _conflicts.FindIndex(c => c.Id == conflictId);
        if (index < 0 || _conflicts[index].State != ConflictState.Open)
        {
            return new Rejected($"Conflict {conflictId} is not open.");
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return new Rejected("Explain the resolution.");
        }

        _conflicts[index] = _conflicts[index] with { State = state, Resolution = text };
        return new Accepted($"Conflict {conflictId} is {state}.");
    }

    /// <summary>Investigation content (tasks, evidence, findings, conflicts, questions, report) changes only while open.</summary>
    private bool NotOpen(out Rejected rejected)
    {
        rejected = new Rejected(Status == InvestigationStatus.Closed
            ? "The investigation is closed; it no longer changes."
            : "The investigation is already reported; it no longer changes.");
        return Status != InvestigationStatus.Open;
    }

    private static bool SamePair(Conflict conflict, FindingId a, FindingId b) =>
        (conflict.First == a && conflict.Second == b) || (conflict.First == b && conflict.Second == a);
}
