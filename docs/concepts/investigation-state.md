# Investigation state and grounding

## The problem

If an investigation's state lives only in the agents' conversation, nothing guarantees it: a model can claim evidence
it never saw, skip a step, report while two findings still contradict each other, or forget what it decided ten calls
ago. A reference system needs state that code owns and rules that code enforces, while the agents still decide what to
do.

## How Vigil solves it

**An explicit domain aggregate.** [`Investigation`](../../src/Vigil.Domain/Investigation.cs) in `Vigil.Domain` (pure C#,
no framework references) holds the tasks, evidence, findings, conflicts, open questions, proposed actions, human
decisions, budget and report. Every change goes through a method that returns `Accepted` or `Rejected` with a reason
([`DomainResult`](../../src/Vigil.Domain/DomainResult.cs)); nothing throws for a business rule.

**Agents change it only through tools.** The manager's state tools are deterministic functions inside the workflow
([`InvestigationRuntime.StateTools`](../../src/Vigil.Orchestration/Investigations/InvestigationRuntime.cs)):

| Tool | Domain rule |
|---|---|
| `get_investigation_state` | read only: tasks, findings, conflicts, budget left, what the report still needs |
| `record_conflict` / `resolve_conflict` | both findings must exist; a conflict is resolved or marked unresolved, with a reason |
| `add_open_question` | for the analyst |
| `submit_report` | refused until `forensics` and `risk_assessment` have completed, no conflict is open, and the key evidence is recorded in this investigation |

A refusal comes back to the model as a readable result, so it can correct itself ("forensics has not completed yet").

**Evidence has provenance.** Every read-only tool stores what it returned as an evidence artifact with a deterministic
id (`ev-net-001`), its source tool, collection time and SHA-256 hash. A query that finds nothing is evidence too ("no
reputation data for this IP"), so "nothing found" can be cited.

**Findings are grounded.** When a specialist returns, the workflow resolves the evidence ids it cites against what the
investigation actually recorded
([`InvestigationRuntime.AfterDelegationAsync`](../../src/Vigil.Orchestration/Investigations/InvestigationRuntime.cs)):
claims citing unknown evidence are dropped (and counted), and a task whose findings cite nothing recorded fails. A model
cannot make up an evidence id and have it accepted.

**Observed, inferred and recommended stay apart.** Findings separate observations (what the data shows) from inferences
(with a confidence) and recommendations, and the report states its classification, confidence and key evidence.

**The state survives everything.** The aggregate lives in workflow memory and is rebuilt on replay; continue-as-new
carries a snapshot, and `Investigation.Restore` refuses a snapshot that holds an approval no human gave.

## Read the code

| File | What to look at |
|---|---|
| [`Investigation.cs`](../../src/Vigil.Domain/Investigation.cs) | Tasks, evidence, findings, conflicts, the report's preconditions, the budget |
| [`Investigation.HumanLoop.cs`](../../src/Vigil.Domain/Investigation.HumanLoop.cs) | Proposals, decisions, questions, review, escalation |
| [`InvestigationModel.cs`](../../src/Vigil.Domain/InvestigationModel.cs) | The records: `Evidence`, `Finding`, `Conflict`, `Report`, … |
| [`InvestigationRuntime.cs`](../../src/Vigil.Orchestration/Investigations/InvestigationRuntime.cs) | The aggregate inside the workflow: state tools, delegation hooks, grounding |
| [`SecurityDataActivities.cs`](../../src/Vigil.Orchestration/Activities/SecurityDataActivities.cs) | The read-only tools and how they record evidence |

## The tests that prove it

- `InvestigationTests`, `HumanLoopTests`, `DomainEdgeTests`: every rule, accepted and refused.
- `InvestigationPropertyTests`: property-based (CsCheck); any sequence of commands keeps the invariants.
- `GroundingTests`: invented evidence is dropped; a task with only ungrounded claims fails.
- `NegativeEvidenceTests`: an empty result is citable evidence.
- `GuardrailTests`: an early `submit_report` is refused and the model reads why.
- Mutation testing scores the domain at 85% or more ([ADR-013](../adr/0013-mutation-testing.md)).
