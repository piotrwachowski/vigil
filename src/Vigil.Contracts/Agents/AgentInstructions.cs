using System.Text.RegularExpressions;

namespace Vigil.Contracts.Agents;

/// <summary>
/// Every prompt file starts with <c># Title (agent_name)</c>. The worker reads the agent name from a model call's
/// instructions to attribute the call (events, test spies); the catalog tests enforce the convention.
/// </summary>
public static partial class AgentInstructions
{
    /// <summary>The agent named in the first line of <paramref name="instructions"/>, or null.</summary>
    public static string? AgentName(string? instructions)
    {
        var match = Marker().Match(instructions ?? string.Empty);
        return match.Success ? match.Groups[1].Value : null;
    }

    [GeneratedRegex(@"^#[^\n]*\((\w+)\)", RegexOptions.CultureInvariant)]
    private static partial Regex Marker();
}
