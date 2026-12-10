using System.Security.Cryptography;
using System.Text;

namespace Vigil.Domain;

/// <summary>
/// A piece of evidence with provenance: where it came from, when it was collected, and the SHA-256 of its content,
/// so tampering is detectable. Content is the raw tool result (JSON) as collected.
/// </summary>
public sealed record Evidence(EvidenceId Id, string Source, DateTimeOffset CollectedAt, string Content, string Sha256)
{
    /// <summary>Creates evidence with the hash of <paramref name="content"/>.</summary>
    public static Evidence Collect(EvidenceId id, string source, DateTimeOffset collectedAt, string content)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id.Value);
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentNullException.ThrowIfNull(content);
        return new Evidence(id, source, collectedAt, content, Hash(content));
    }

    /// <summary>True when the content still matches the recorded hash.</summary>
    public bool IsIntact => string.Equals(Hash(Content), Sha256, StringComparison.Ordinal);

    public static string Hash(string content) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
}
