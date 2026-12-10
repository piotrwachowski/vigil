namespace Vigil.Domain;

/// <summary>Identity of an investigation; also the workflow id of its investigation workflow.</summary>
public readonly record struct InvestigationId(string Value)
{
    public override string ToString() => Value;
}

public readonly record struct TaskId(string Value)
{
    public override string ToString() => Value;
}

/// <summary>Evidence id as the read-only tools return it, e.g. <c>ev-net-001</c>.</summary>
public readonly record struct EvidenceId(string Value)
{
    public override string ToString() => Value;
}

public readonly record struct FindingId(string Value)
{
    public override string ToString() => Value;
}

public readonly record struct ConflictId(string Value)
{
    public override string ToString() => Value;
}

/// <summary>A response action the manager proposed, e.g. <c>action-1</c>.</summary>
public readonly record struct ActionId(string Value)
{
    public override string ToString() => Value;
}

/// <summary>A question the manager asked a human analyst, e.g. <c>info-1</c>.</summary>
public readonly record struct InformationRequestId(string Value)
{
    public override string ToString() => Value;
}

/// <summary>A recorded human decision (audit), e.g. <c>decision-1</c>.</summary>
public readonly record struct DecisionId(string Value)
{
    public override string ToString() => Value;
}
