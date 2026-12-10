# ADR-001: MAF on Temporal — the plugin as designed, specialists as child workflows

- Status: **Accepted** (2026-12-03)
- Deciders: Vigil maintainers
- Evidence: `tests/Vigil.Orchestration.Tests`, measurements below
- Related: [architecture §2 decisions 3–5, §5](../architecture.md)

## Context

Vigil's core requirement (driver D1) is that an agent interrupted mid-run resumes exactly where it stopped, without
repeating model or tool calls. The agents are Microsoft Agent Framework (MAF) agents; durability comes from Temporal.
Three questions had to be settled with evidence, not assumptions:

1. How MAF agents run on Temporal.
2. Whether an agent can delegate on its own to a specialist in a **child workflow**: a tool started from inside the
   plugin's agent loop that awaits a child workflow. The plugin's docs and tests do not cover this.
3. Where agents run (**placement**): every agent in one workflow (Temporal's default), or specialists in child workflows.

## Decision

1. **Use Temporal's official plugin as designed** (`Temporalio.Extensions.MicrosoftAgentFramework` 0.0.1, exact pin).
   Workflows build `TemporalAgent`s; every model call is the `MicrosoftAgentFramework.InvokeModel` activity; I/O tools
   are activities (`ActivityAsTool`, with per-tool timeout and retry). There is no Vigil runner and no hand-written loop.
2. **Agents delegate through tools; no orchestration code starts child workflows.** Two small `AIFunction` subclasses
   (awaiting with `ConfigureAwait(true)`, never `AIFunctionFactory.Create`):
   - `DelegateToAgentFunction` runs the target agent in a `SpecialistWorkflow` child workflow;
   - `AgentAsToolFunction` runs it as a nested `TemporalAgent` in the caller's workflow (Temporal's agent-as-tool).
3. **Placement: specialists in child workflows, sub-agents in the caller's workflow.** Placement is a property of the
   agent definition and can be overridden per worker (`Vigil:Agents:Placement:<agent>`), without code changes.
4. **The model cannot see placement.** Both tool kinds are named `delegate_to_<agent>` with the same description, so a
   placement change never changes prompts, scripts or model behaviour.
5. **Definitions are pinned in history**: each workflow resolves its agent specs (instructions plus a SHA-256 version) in
   the `Vigil.Agents.Resolve` activity. Replay never consults the live catalog.

## Evidence (measured)

All tests run against a local Temporal dev server (CLI 1.6.2, server 1.30.2) on .NET 11 with the plugin's
`FakeChatClient` or Vigil's deterministic scripted model. No real model was used.

| Claim | Test | Result |
|---|---|---|
| A tool in the agent loop can start child workflows, in parallel | `DelegationTests.Two_delegations_in_one_response_start_both_children_before_either_completes` | Both `ChildWorkflowExecutionStarted` events precede both completions; the manager's next turn receives both findings |
| Delegation is the agent's decision | `DelegationTests.Manager_delegates_on_its_own…` | The child is started by the tool (id `<investigation>/threat_intel-1`); the workflow has no orchestration code |
| Nested sub-agents run in the caller's workflow | `DelegationTests.Nested_sub_agent_model_calls…`, `AgentBehaviorTests.Threat_intel_calls_its_tools…` | The sub-agent's model calls are `InvokeModel` activities of the specialist's workflow |
| **Crash/resume** | `CrashResumeTests` (worker as a separate OS process, process tree killed after the k-th completed activity, k = 1…14) | For every k: same outcome as the uncrashed run; no activity scheduled twice; the restarted worker made only the outstanding model calls (8 − completed); completed model calls = 8 = baseline |
| Determinism guard | `ReplayTests` | Golden histories replay on net11.0; a workflow with one added activity fails replay with `TMPRL1100 Nondeterminism` |
| Pinning | `DefinitionPinningTests` (worker cache disabled, so every step replays) | A prompt changed mid-run does not reach the running agent; new runs get it; the history replays |
| Limits and errors | `WorkflowLimitTests`, `AgentBehaviorTests` | Iteration cap enforced (8 tool-enabled calls plus one final call without tools); tool policy 30 s / 3 attempts in history; 400 fails without retry; 429 retried; failing tool → `Error: Function failed.` and the agent recovers; missing argument rejected before any activity |
| Configuration guard | `ConfigGuardTests` | The worker refuses a `FunctionInvokingChatClient` at startup; the plugin itself fails such a call with `MicrosoftAgentFrameworkConfigurationError` |

### Placement measurement (`PlacementMeasurementTests`, scripted transcripts)

| threat_intel placement | Workflow | Events | History bytes | Largest model-call input |
|---|---|---|---|---|
| ChildWorkflow | investigation | 32 | 18,167 | 3,954 |
| ChildWorkflow | threat_intel child | 68 | 49,768 | 7,046 |
| InWorkflow | investigation (everything) | 80 | 60,709 | 7,046 |

One specialist run with one nested sub-agent (6 model calls, 4 tool calls) adds about **48 events and 42 KB** of history.

## Extrapolation to the full catalog (estimate, not measured)

Temporal limits per workflow history: warning at **10 MB / 10,240 events**, hard limit **50 MB / 51,200 events**.

Every model call stores that agent's whole transcript as the activity input, so an agent's history grows roughly
**quadratically with its turns**: about `T × base + Δ × T²/2`, where `T` is the number of turns, `base` the fixed part
(instructions and tool schemas) and `Δ` the transcript growth per turn. Scripted transcripts are tiny. Assume realistic
values for real models: `base` about 5 KB, `Δ` about 8 KB (tool results of a few KB plus model output), `T` about 8. One
specialist run is then about **0.3 MB**.

The MVP catalog has 7 specialists and about 10 sub-agents. With re-delegation (about 2 rounds) that is about 21 specialist
runs. A manager with about 15 turns and 4 KB of findings per turn adds about 0.5 MB.

| Placement | History of the largest workflow | Events |
|---|---|---|
| Everything in one workflow | about **6.8 MB**, 2× heavier telemetry or one more round → **over the 10 MB warning** | about 1,000 (no concern) |
| Specialists as child workflows (decided) | about **0.5–1 MB** (manager); about 0.3 MB per specialist child | under 200 each |

So **bytes, not events, are the binding limit**, and child workflows keep each history one to two orders of magnitude
below it. The largest single model-call input stays far under the 2 MiB payload limit (claim-check keeps raw telemetry
out of transcripts). The real-model smoke (`verify-full.ps1 -Evals`) and the evals (`tests/Vigil.Evals`) will re-measure
`base` and `Δ` with real transcripts; if they differ by more than 2×, this ADR is revisited.

### Real-model check (2026-12-03, GPT-5 via a local LiteLLM proxy, `tests/Vigil.Evals`)

| Workflow | Events | History bytes | Model calls | Largest model-call input |
|---|---|---|---|---|
| investigation | 32 | 33,575 | 2 | 7,299 |
| threat_intel child | 59 | 58,232 | 5 | 9,707 |

The manager delegated on its own; the specialist returned schema-valid findings whose 13 evidence references all exist in
the scenario. The real specialist run is about **0.06 MB**, about 1.2× the scripted run and **about 5× below the 0.3 MB
assumed above**. The extrapolation above is therefore conservative: on this evidence even a single workflow for the
full catalog would stay around 1.5–2 MB. **The decision stands**, now resting mainly on isolation rather than on history
size: per-specialist timelines, timeouts, cancellation and history budgets. Real telemetry is richer than the synthetic
scenario, and the evals re-measure. `InWorkflow` placement remains a configuration change if they
show it is simpler at no cost.

## Consequences

- Positive: each specialist has its own timeline in the Temporal UI, its own history budget and its own timeouts and
  cancellation; the manager's history holds findings, not specialist transcripts.
- Positive: crash recovery is per activity. In practice, a model call in flight when the worker died is retried after the
  plugin's 10-second heartbeat timeout. Completed calls are never repeated.
- Cost: a child workflow per delegation adds a few events and one extra resolve activity. Negligible.
- Constraint: workflow code follows the plugin's rules (no `ChatClientAgent`/agent middleware in workflows, tools awaiting
  Temporal commands as `AIFunction` subclasses with `ConfigureAwait(true)`), enforced by review and replay tests.
- Changing a recorded workflow, tool name or script changes model inputs on replay; golden histories are re-recorded only
  before release, and versioned workflows (Worker Versioning, [ADR-008](0008-worker-versioning.md)) are required once
  investigations run for real.

## Alternatives considered

| Option | Why not |
|---|---|
| (A) Hand-rolled durable-agents port | Duplicates the official plugin |
| (B) Whole `ChatClientAgent.RunAsync` in one activity | A crash re-runs every model and tool call of the run, failing D1 |
| (D) Community `temporal-dotnet-agents` | Stale on NuGet (0.14.2, 2026-08-29); session-per-workflow design; no streaming |
| (E) MAF Durable Task extension + DTS | Azure lock-in; state only in Azure DTS with limited retention |
| All agents in one workflow | Extrapolated history approaches the 10 MB warning (above); kept as the documented fallback through placement overrides |

## Risks and follow-ups

- The plugin is **0.0.1 pre-release** and tested upstream on net8/net10 only. Mitigated by the exact pin and by Vigil's
  tests on net11.0 (package-compatibility, replay and crash tests). Upgrades go through the full gate.
- Real-model behaviour is unverified until the manual smoke runs (needs a provider decision).
- Re-measure history growth with real transcripts (evals).
