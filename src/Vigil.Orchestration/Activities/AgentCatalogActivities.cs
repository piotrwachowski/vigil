using Temporalio.Activities;
using Vigil.Agents;
using Vigil.Contracts.Agents;

namespace Vigil.Orchestration.Activities;

/// <summary>
/// Resolves agent definitions in an activity, so the exact definitions and prompt versions a workflow uses are
/// recorded in its history: replay stays deterministic and a catalog change never affects a running investigation.
/// </summary>
public sealed class AgentCatalogActivities(AgentCatalog catalog)
{
    public const string ResolveAgentsActivityName = "Vigil.Agents.Resolve";

    [Activity(ResolveAgentsActivityName)]
    public AgentSpecSet ResolveAgents(string root) => catalog.Resolve(root);
}
