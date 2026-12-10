using System.Collections.Frozen;
using Vigil.Contracts.Agents;

namespace Vigil.Agents;

/// <summary>
/// The agent catalog (worker-only). Resolves the pinned <see cref="AgentSpecSet"/> a workflow needs; the
/// <c>ResolveAgents</c> activity records it in history.
/// </summary>
public sealed class AgentCatalog
{
    private readonly FrozenDictionary<string, AgentDefinition> _definitions;
    private readonly FrozenDictionary<string, AgentPlacement> _placementOverrides;
    private readonly Func<string, string> _loadInstructions;

    public AgentCatalog(
        IEnumerable<AgentDefinition> definitions,
        Func<string, string> loadInstructions,
        IReadOnlyDictionary<string, AgentPlacement>? placementOverrides = null)
    {
        ArgumentNullException.ThrowIfNull(definitions);
        ArgumentNullException.ThrowIfNull(loadInstructions);

        _definitions = definitions.ToFrozenDictionary(definition => definition.Name, StringComparer.Ordinal);
        _placementOverrides = (placementOverrides ?? new Dictionary<string, AgentPlacement>())
            .ToFrozenDictionary(StringComparer.Ordinal);
        _loadInstructions = loadInstructions;
        Validate();
    }

    /// <summary>The built-in catalog with prompts from embedded resources.</summary>
    public static AgentCatalog CreateDefault(IReadOnlyDictionary<string, AgentPlacement>? placementOverrides = null) =>
        new(AgentDefinitions.All, PromptFiles.Load, placementOverrides);

    public IReadOnlyCollection<AgentDefinition> Definitions => _definitions.Values;

    public AgentSpec Spec(string name)
    {
        var definition = Definition(name);
        return definition.ToSpec(_loadInstructions(name), Placement(definition));
    }

    /// <summary>
    /// <paramref name="root"/>, every agent reachable from it through <see cref="AgentPlacement.InWorkflow"/>
    /// collaborators (they run in the same workflow), and each direct <see cref="AgentPlacement.ChildWorkflow"/>
    /// collaborator of those (the workflow builds their delegation tools; they resolve their own set when started).
    /// </summary>
    public AgentSpecSet Resolve(string root)
    {
        var ordered = new List<AgentSpec>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var inWorkflow = new Queue<string>([root]);

        while (inWorkflow.TryDequeue(out var name))
        {
            if (!seen.Add(name))
            {
                continue;
            }

            var spec = Spec(name);
            ordered.Add(spec);
            foreach (var collaborator in spec.Collaborators)
            {
                if (Placement(Definition(collaborator)) == AgentPlacement.InWorkflow)
                {
                    inWorkflow.Enqueue(collaborator);
                }
                else if (seen.Add(collaborator))
                {
                    ordered.Add(Spec(collaborator));
                }
            }
        }

        return new AgentSpecSet(root, ordered);
    }

    private AgentDefinition Definition(string name) =>
        _definitions.TryGetValue(name, out var definition)
            ? definition
            : throw new KeyNotFoundException($"Agent '{name}' is not in the catalog.");

    private AgentPlacement Placement(AgentDefinition definition) =>
        _placementOverrides.TryGetValue(definition.Name, out var placement) ? placement : definition.Placement;

    private void Validate()
    {
        foreach (var name in _placementOverrides.Keys)
        {
            _ = Definition(name);
        }

        foreach (var definition in _definitions.Values)
        {
            if (definition.MaxModelCalls < 1)
            {
                throw new InvalidOperationException($"Agent '{definition.Name}' needs MaxModelCalls >= 1.");
            }

            foreach (var collaborator in definition.Collaborators)
            {
                if (collaborator == definition.Name)
                {
                    throw new InvalidOperationException($"Agent '{definition.Name}' cannot call itself.");
                }

                _ = Definition(collaborator);
            }
        }

        // Agents placed in the caller's workflow must not form a cycle (that would recurse in one workflow).
        foreach (var definition in _definitions.Values)
        {
            DetectInWorkflowCycle(definition.Name, []);
        }
    }

    private void DetectInWorkflowCycle(string name, HashSet<string> path)
    {
        if (!path.Add(name))
        {
            throw new InvalidOperationException($"In-workflow agent cycle through '{name}'.");
        }

        foreach (var collaborator in Definition(name).Collaborators)
        {
            if (Placement(Definition(collaborator)) == AgentPlacement.InWorkflow)
            {
                DetectInWorkflowCycle(collaborator, [.. path]);
            }
        }
    }
}
