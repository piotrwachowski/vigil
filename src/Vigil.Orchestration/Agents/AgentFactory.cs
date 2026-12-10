using Microsoft.Extensions.AI;
using Temporalio.Extensions.MicrosoftAgentFramework;
using Vigil.Contracts.Agents;
using Vigil.Orchestration.Tools;

namespace Vigil.Orchestration.Agents;

/// <summary>
/// Builds a <see cref="TemporalAgent"/> from a pinned <see cref="AgentSpec"/>, inside a workflow. The one place that
/// enforces each agent's tool allowlist and budget: an agent gets exactly the tools named in its spec (read-only
/// activities from <see cref="ToolCatalog"/>, or deterministic tools its workflow provides, such as the manager's state
/// tools) and one tool per collaborator (a nested sub-agent or a delegation, by the collaborator's placement).
/// A name that is neither is a configuration error. Deterministic.
/// </summary>
public static class AgentFactory
{
    public static TemporalAgent Create(
        AgentSpecSet specs, string agentName, AgentRunContext context, IReadOnlyDictionary<string, AIFunction>? workflowTools = null,
        int? maximumIterations = null)
    {
        ArgumentNullException.ThrowIfNull(specs);
        ArgumentNullException.ThrowIfNull(context);

        var spec = specs.Get(agentName);
        return new TemporalAgent(spec.ModelAlias, new TemporalAgentOptions
        {
            Id = spec.Name,
            Name = spec.Name,
            Description = spec.Description,
            ChatOptions = new ChatOptions
            {
                Instructions = spec.Instructions,
                Tools = [.. Tools(specs, spec, context, workflowTools)],
            },
            AllowConcurrentInvocation = true,
            MaximumIterationsPerRun = maximumIterations ?? spec.MaxModelCalls,
            ModelActivityOptions = ModelCalls.Options(),
        });
    }

    /// <summary>The tools <paramref name="spec"/> is allowed, in a stable order.</summary>
    public static IEnumerable<AITool> Tools(
        AgentSpecSet specs, AgentSpec spec, AgentRunContext context, IReadOnlyDictionary<string, AIFunction>? workflowTools = null)
    {
        ArgumentNullException.ThrowIfNull(specs);
        ArgumentNullException.ThrowIfNull(spec);

        foreach (var tool in spec.Tools)
        {
            if (ToolCatalog.Names.Contains(tool))
            {
                yield return ToolCatalog.Create(tool);
            }
            else if (workflowTools is not null && workflowTools.TryGetValue(tool, out var workflowTool))
            {
                yield return workflowTool;
            }
            else
            {
                throw new InvalidOperationException($"Agent '{spec.Name}' is allowed tool '{tool}', which neither the tool catalog nor its workflow provides.");
            }
        }

        // Collaborator tools look the same to the model in both placements (CollaboratorTool). Only the root agent's
        // collaborators contribute findings to the workflow's outcome.
        var isRoot = spec.Name == specs.Root;
        foreach (var name in spec.Collaborators)
        {
            var collaborator = specs.Get(name);
            yield return collaborator.Placement == AgentPlacement.InWorkflow
                ? new AgentAsToolFunction(spec.Name, collaborator, () => Create(specs, name, context), context, isRoot)
                : new DelegateToAgentFunction(spec.Name, collaborator, context, isRoot);
        }
    }
}
