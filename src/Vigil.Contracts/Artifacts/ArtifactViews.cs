using Vigil.Contracts.Agents;

namespace Vigil.Contracts.Artifacts;

/// <summary>An agent's stored findings as the <c>list_findings</c> tool returns them.</summary>
public sealed record FindingsRecord(
    string ArtifactId,
    string Agent,
    string Summary,
    IReadOnlyList<Observation> Observations,
    IReadOnlyList<Inference> Inferences,
    IReadOnlyList<string> Limitations);

/// <summary>One piece of stored evidence as the <c>get_evidence</c> tool returns it (with an integrity check).</summary>
/// <param name="Intact">True when the content still matches its SHA-256.</param>
public sealed record EvidenceRecord(
    string EvidenceId,
    string CollectedBy,
    string Source,
    DateTimeOffset CollectedAt,
    string Sha256,
    bool Intact,
    string Content);
