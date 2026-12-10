namespace Vigil.Contracts.Artifacts;

/// <summary>Artifact kinds (shared, immutable investigation artifacts).</summary>
public static class ArtifactKinds
{
    /// <summary>Raw tool output with provenance and a content hash.</summary>
    public const string Evidence = "evidence";

    /// <summary>An agent's structured findings for one task.</summary>
    public const string Finding = "finding";

    /// <summary>A response action carried out after a human approved it (simulated), with the approving decision.</summary>
    public const string Action = "action";

    public static IReadOnlyList<string> All { get; } = [Evidence, Finding, Action];
}

/// <summary>Claim-check reference: workflow payloads carry this instead of the content.</summary>
public sealed record ArtifactRef(string Id, string Kind, string Sha256);

/// <summary>An immutable investigation artifact. <see cref="Content"/> is JSON; <see cref="Sha256"/> is its hash.</summary>
/// <param name="Id">Stable id, unique across investigations (e.g. <c>&lt;investigation&gt;/ev-net-001</c>).</param>
/// <param name="InvestigationId">Owning investigation.</param>
/// <param name="Kind">One of <see cref="ArtifactKinds"/>.</param>
/// <param name="CreatedBy">Agent or tool that produced it.</param>
/// <param name="CreatedAt">When it was collected or produced.</param>
/// <param name="Content">The full content (JSON).</param>
/// <param name="Sha256">SHA-256 of <paramref name="Content"/> (lowercase hex).</param>
/// <param name="Source">Provenance: tool or workflow that produced it.</param>
/// <param name="Summary">Short human-readable summary used in context packets.</param>
public sealed record Artifact(
    string Id,
    string InvestigationId,
    string Kind,
    string CreatedBy,
    DateTimeOffset CreatedAt,
    string Content,
    string Sha256,
    string Source,
    string Summary)
{
    public ArtifactRef Ref => new(Id, Kind, Sha256);
}
