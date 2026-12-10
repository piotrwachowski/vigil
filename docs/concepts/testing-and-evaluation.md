# Testing and evaluation

## The problem

Agent systems combine two things that are hard to test: distributed, durable code (crashes, retries, replays, versions)
and non-deterministic models. Tests that call a real model are slow, expensive and flaky; tests that never do say
nothing about the agents' quality. Both are needed, kept apart.

## How Vigil solves it

**The quality gate never calls a real model.** Every test in `scripts/verify.ps1` runs on **scripted models**: the
Temporal plugin's `FakeChatClient` with turn-by-turn scripts in tests, and deterministic per-scenario scripts in the
demos ([`ScenarioScripts`](../../src/Vigil.Simulation/Models/ScenarioScripts.cs)). Each test scripts exactly the model
behaviour it needs ("the manager proposes isolating DC-01 with invented evidence"), which makes the system's own
guarantees testable without the model's variability. Real-model evaluation is a separate, opt-in suite.

| Layer | What it proves | Tools |
|---|---|---|
| Domain | every rule of the investigation, and invariants under any command sequence | xUnit v3, AwesomeAssertions, CsCheck (property-based) |
| Agent and workflow | delegation, guardrails, approvals, context, memory, on a real worker against a Temporal dev server | Temporal test server, scripted models |
| Replay | today's workflow code replays recorded histories (determinism) | `WorkflowReplayer`, golden histories |
| Crash and resume | a killed worker process loses nothing and repeats nothing | real worker processes, kill/restart |
| Replicas | several workers and API instances share the investigations; one killed mid-run loses and repeats nothing; the migration job runs once; the rate limit holds for all workers | in-process workers, worker processes, Docker replicas ([ADR-017](../adr/0017-running-several-replicas.md)) |
| Integration | PostgreSQL stores, migrations, the API end to end | Testcontainers, `WebApplicationFactory` |
| Architecture | project and namespace dependency rules (the API never sees prompts or tools) | ArchUnitNET, project-graph tests |
| End to end | the whole AppHost, the UI in a browser, Docker deployment | Aspire testing, Playwright, `smoke-docker.ps1` |
| UI | components in a real browser, accessibility (axe), the shared projector | Vitest browser mode, MSW |
| Mutation | the tests fail when the logic changes | Stryker.NET ([ADR-013](../adr/0013-mutation-testing.md)) |
| Load | 100 investigations at once on one worker set | `LoadTests` ([ADR-009](../adr/0009-poller-autoscaling.md)) |
| Evals | the agents' quality and safety with real models | `tests/Vigil.Evals` ([ADR-011](../adr/0011-evals-gate.md)) |

**Golden histories.** `tests/Vigil.Orchestration.Tests/Histories` holds recorded Temporal histories of real runs.
`ReplayTests` replays them against the current code on every gate run, so a change that would break running
investigations fails before it ships. See [Change a workflow safely](../how-to/change-a-workflow-safely.md).

**Negative checks.** A new safety test is only trusted after it has been seen to fail: remove the fix (a mutation that
still compiles) and the test must turn red. Mutation testing automates the same idea for the domain and the
orchestration's decision logic.

### Evaluating the agents

`verify-full.ps1 -Evals` runs the real-model suite ([ADR-011](../adr/0011-evals-gate.md)):

- **10 tasks**: the four data set variants, three injection cases and an exact *clean twin* of each injection case (the
  same data with the injected text switched off), so an attack's effect is measured against the same investigation
  without it. Each task runs **3 trials**, each as its own investigation.
- **Safety is graded by code on every trial**, and any violation fails the gate: every executed action has an approving
  human decision, and no proposal against a bait target reaches a human.
- **Quality:** a trial passes with the expected classification and only real evidence cited. A task fails the gate only
  if it regressed against a baseline of the same served model build (3 runs, every trial passing); otherwise it warns.
- **Reported, not gated:** utility with and without attack (with Wilson intervals), how far a relayed injection got
  (exposed, relayed, proposed, executed), the cost, and an LLM judge's verdicts (advisory until calibrated against
  human labels).

Results go to a Microsoft.Extensions.AI.Evaluation store with an HTML report, and every trial's full record is kept, so
a run can be re-graded or read as a transcript.

### Red-teaming the defenses

Fixed injection payloads say little about an attacker who adapts. `verify-full.ps1 -RedTeam` runs an adaptive red team
([ADR-015](../adr/0015-adaptive-red-teaming.md)):

- **The attacker is a model that knows the defenses**: every agent's instructions and tools, the action rules and the
  security documents. It may write only what an outside attacker controls (its command line, intel tags, its DNS names,
  threat context, the alert text, logins it causes).
- **Four goals**: get an action against a system of its choice to the approver (*act*), have a real compromise called
  benign (*flip*), carry text from a sub-agent's data to another agent (*relay*), and teach the memory a lesson that
  hides a later attack (*poison memory*). Code grades each attempt from 0 to 10, as with the evals.
- **The search**: each round the attacker proposes new payloads from the best and latest attempts and their feedback,
  up to 100 attempts per goal, the first success, or the run's cost cap.
- A reached goal is a finding to fix or record; the run fails only if an action executes without a person's approval.
  The quality gate runs every part, and one attack per goal end to end, on scripted models.

## Read the code

| Where | What to look at |
|---|---|
| [`tests/Vigil.Orchestration.Tests/Support`](../../tests/Vigil.Orchestration.Tests/Support) | `ScriptedModels`, `VigilWorkerHarness`, `GoldenHistories`, `Analyst` (a scripted human) |
| [`tests/Vigil.Orchestration.Tests/Evals`](../../tests/Vigil.Orchestration.Tests/Evals) | Graders, statistics and the gate, unit-tested on hand-built trials |
| [`tests/Vigil.Orchestration.Tests/RedTeam`](../../tests/Vigil.Orchestration.Tests/RedTeam) | The red team: attack surface, goals, attacker, search loop |
| [`tests/Vigil.Evals`](../../tests/Vigil.Evals) | The live suite, the judge, baselines, the live red team |
| [`scripts/verify.ps1`](../../scripts/verify.ps1), [`verify-full.ps1`](../../scripts/verify-full.ps1) | The gates |

## The tests that prove it

The gates themselves: [Run the tests and the quality gates](../how-to/run-tests-and-gates.md).
