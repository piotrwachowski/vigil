using System.Security.Cryptography;
using System.Text;
using Vigil.Contracts.Agents;
using Vigil.Contracts.Context;

namespace Vigil.Agents;

/// <summary>
/// A catalog entry. Instructions come from a versioned prompt file (embedded resource <c>Prompts/&lt;name&gt;.md</c>).
/// Placement is a default; the worker can override it from configuration.
/// <see cref="Context"/> is the agent's context access policy (what the context broker may give it).
/// </summary>
public sealed record AgentDefinition(
    string Name,
    string Description,
    string ModelAlias,
    IReadOnlyList<string> Tools,
    IReadOnlyList<string> Collaborators,
    AgentPlacement Placement,
    int MaxModelCalls,
    ContextPolicy Context)
{
    public AgentSpec ToSpec(string instructions, AgentPlacement placement) => new(
        Name,
        Description,
        ModelAlias,
        instructions,
        Version(instructions),
        Tools,
        Collaborators,
        placement,
        MaxModelCalls,
        Context);

    private static string Version(string instructions) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(instructions)))[..12];
}
