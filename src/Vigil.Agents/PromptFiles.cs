using System.Reflection;

namespace Vigil.Agents;

/// <summary>Versioned prompt files, embedded as <c>Prompts/&lt;agent&gt;.md</c> (reviewed like code).</summary>
public static class PromptFiles
{
    private static readonly Assembly Assembly = typeof(PromptFiles).Assembly;

    public static string Load(string agentName)
    {
        var resource = $"Vigil.Agents.Prompts.{agentName}.md";
        using var stream = Assembly.GetManifestResourceStream(resource)
            ?? throw new FileNotFoundException($"Prompt file for agent '{agentName}' is missing (embedded resource {resource}).");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
    }
}
