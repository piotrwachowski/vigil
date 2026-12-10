# Agent hierarchy and delegation

## The problem

One agent with every tool and the whole investigation in its prompt gets slow, expensive and confused. Splitting the
work across specialists helps, but raises new questions: who decides what to ask whom, how do the pieces run in parallel
without losing durability, and what stops a model from delegating forever?

## How Vigil solves it

Three levels, all of them `TemporalAgent`s:

```
SOC Manager                      InvestigationWorkflow (one per investigation)
├── identity, endpoint, network, threat_intel, forensics, risk_assessment
│                                SpecialistWorkflow each (child workflows)
│   └── sub-agents               e.g. ioc_enrichment, reputation, process_events
│                                inside their specialist's workflow
```

- **The manager decides.** It has one tool per specialist (`delegate_to_identity`, …) and decides by itself whom to
  ask, with which task, and in which order. There is no hand-coded plan: the workflow only runs the manager in rounds
  and holds what it proposes until a person decides. Several delegations in one model response run in parallel.
- **Specialists run as child workflows** ([`DelegateToAgentFunction`](../../src/Vigil.Orchestration/Tools/DelegateToAgentFunction.cs)).
  Each gets its own history (Temporal caps one history at 51,200 events), its own timeline in the Temporal UI, and
  keeps running if the manager's worker restarts.
- **Sub-agents run inside their specialist's workflow** as a tool
  ([`AgentAsToolFunction`](../../src/Vigil.Orchestration/Tools/AgentAsToolFunction.cs)), Temporal's documented
  agent-as-tool pattern. They are small and add little history.
- **Placement is invisible to the model.** Both tool kinds are named `delegate_to_<agent>` with the same description,
  so moving an agent between child workflow and in-workflow is a configuration change, not a prompt change.
- **Structured results.** Every specialist and sub-agent returns `SpecialistFindings`: observations, inferences with a
  confidence, recommendations and limitations, each citing evidence ids. The findings are stored as an artifact and
  referenced by id (claim-check), so large data never travels in workflow payloads.

### What keeps delegation in bounds

The manager's delegations pass through the investigation's state first
([`InvestigationRuntime.BeforeDelegation`](../../src/Vigil.Orchestration/Investigations/InvestigationRuntime.cs)), and
a refusal goes back to the model as a readable tool result it can act on:

| Limit | Where |
|---|---|
| Only the agent's catalog collaborators can be called | the tool list itself (`AgentFactory`) |
| At most `MaxTasksPerAgent` tasks per specialist (default 3); the same cap on a specialist's sub-agents | `InvestigationRuntime`, `AgentRunContext.CapRefusal` |
| Token and model-call budgets, checked before every delegation and every manager round | `InvestigationRuntime.BudgetExhausted` |
| Model calls per agent run (`MaxModelCalls`; the plugin adds one final call without tools) | the agent's spec |
| Manager rounds per review cycle (`MaxRounds`), review cycles (`MaxReviewCycles`) | `InvestigationWorkflow` |
| At most three responses in a row whose proposals policy all refused | `InvestigationWorkflow.MaxRefusedProposalRounds` |

All limits are `InvestigationSettings` with fixed allowed ranges (`InvestigationLimits`): the API refuses a request
outside them, and the workflow clamps again, because Temporal is a second way in.

## Read the code

| File | What to look at |
|---|---|
| [`AgentDefinitions.cs`](../../src/Vigil.Agents/AgentDefinitions.cs) | The catalog: every agent, its tools, collaborators and caps |
| [`AgentFactory.cs`](../../src/Vigil.Orchestration/Agents/AgentFactory.cs) | One collaborator tool per allowed agent, by placement |
| [`DelegateToAgentFunction.cs`](../../src/Vigil.Orchestration/Tools/DelegateToAgentFunction.cs) | A tool that starts a child workflow (an `AIFunction` subclass awaiting on the workflow scheduler) |
| [`AgentAsToolFunction.cs`](../../src/Vigil.Orchestration/Tools/AgentAsToolFunction.cs) | A nested agent called as a tool |
| [`InvestigationRuntime.cs`](../../src/Vigil.Orchestration/Investigations/InvestigationRuntime.cs) | The delegation hooks: allow, refuse, record, ground |
| [`Prompts/`](../../src/Vigil.Agents/Prompts) | The agents' instructions |

The full catalog is in [Agents and tools](../reference/agents.md).

## The tests that prove it

- `DelegationTests`: the manager delegates on its own; delegations are child workflows started by the tool.
- `GuardrailTests`, `SpendingCapTests`: the cap, the budget, refused proposals and sub-agent caps stop a runaway model,
  and every refusal reaches the model as a readable reason.
- `PlacementMeasurementTests`: the same investigation with a specialist placed both ways gives the same report.
- `LeastPrivilegeTests`: each agent's effective tool set equals its allowlist.
- `ScenarioRunTests`, `ScenarioVariantTests`: every data set end to end.

## Why this design

[ADR-001](../adr/0001-maf-on-temporal.md) (agents delegate through tools; placement measured on history size) and the
key decisions in [architecture §2](../architecture.md).
