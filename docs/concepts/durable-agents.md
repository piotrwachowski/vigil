# Durable agents on Temporal

## The problem

An AI agent is a loop: call the model, run the tools it asks for, feed the results back, repeat. An investigation runs
dozens of these loops across several agents, and takes minutes to days (it waits for people). If the process dies, a
plain in-memory agent loses everything; a checkpointing agent loses everything since the last checkpoint and may repeat
model calls and tool calls it already paid for.

## How Vigil solves it

Every agent runs **inside a Temporal workflow**, through Temporal's official Microsoft Agent Framework plugin
(`Temporalio.Extensions.MicrosoftAgentFramework`). The plugin's `TemporalAgent` runs the agent loop in workflow code and
turns every side effect into an activity:

| Agent step | Becomes | So after a crash… |
|---|---|---|
| A model call | The plugin's `InvokeModel` activity | its result is replayed from history, never requested again |
| A read-only tool (`query_auth_events`, …) | A Vigil activity (`Vigil.Tools.*`) | the same |
| A state tool (`record_conflict`, `submit_report`) | Deterministic workflow code | it is recomputed identically |
| Delegating to a specialist | A child workflow | the child keeps running on its own |
| Waiting for a person | A durable wait on an Update | no worker is held while the person takes days |

When a worker dies, Temporal gives the workflow to another worker, which **replays** the history: every completed
activity returns its recorded result, so the agent's loop reaches exactly the point where it stopped and continues from
there. This is finer than checkpointing: the unit of durability is one model call or one tool call. The demo
`scripts/demo-crash.ps1` kills a worker mid-investigation and prints which process made which model call.

Workflow code must therefore be **deterministic**: no clock, random numbers, GUIDs, threads, HTTP or database access;
Temporal's `Workflow.UtcNow`, `Workflow.NewGuid`, `Workflow.DelayAsync` and friends instead. Vigil keeps that code small
and separate (`src/Vigil.Orchestration/Workflows`, plus the in-workflow state in `Investigations/` and `Agents/`), and
enforces it with replay tests.

### Building agents the plugin's way

- [`AgentFactory`](../../src/Vigil.Orchestration/Agents/AgentFactory.cs) builds each agent as a `TemporalAgent` from a
  pinned `AgentSpec`: instructions, the exact tools the agent is allowed, its collaborators, its model-call cap.
- The model is only a **name** (`manager`, `specialist`, `subagent`) in the workflow. The worker maps it to a provider
  and model ([`ModelClientRegistry`](../../src/Vigil.Worker/Models/ModelClientRegistry.cs)), so credentials never
  enter workflow history and the API never holds a key.
- The worker's chat clients have **no function invocation** and **no provider retries**: the plugin runs tools inside
  the workflow, and Temporal retries the model activity (at most 5 attempts,
  [`ModelCalls`](../../src/Vigil.Orchestration/Agents/ModelCalls.cs)). The worker refuses to start with a client that
  invokes functions itself.
- Agent definitions are resolved once per run in an activity and carried in history, so a run keeps the prompt it
  started with even if the catalog changes ([`AgentCatalogActivities`](../../src/Vigil.Orchestration/Activities/AgentCatalogActivities.cs)).

### Long investigations

- **Continue-as-new** between manager rounds when the history grows: the workflow carries its state (the manager's
  session, the investigation's state, counters) into a fresh run
  ([`InvestigationWorkflow`](../../src/Vigil.Orchestration/Workflows/InvestigationWorkflow.cs)). It accepts carried
  state only from its own continue-as-new, never from a start request.
- **Two task queues** per worker: workflows and tools on one, model calls on their own queue with a queue-wide rate
  limit derived from the provider's quota ([ADR-007](../adr/0007-model-call-queue-and-rate-limit.md)). Both poll with
  Temporal's poller autoscaling ([ADR-009](../adr/0009-poller-autoscaling.md)).
- **Worker Versioning**: each run stays on the build it started on; an investigation moves to a new build only at its
  continue-as-new, where its state is carried ([ADR-008](../adr/0008-worker-versioning.md)).

## Read the code

| File | What to look at |
|---|---|
| [`InvestigationWorkflow.cs`](../../src/Vigil.Orchestration/Workflows/InvestigationWorkflow.cs) | The manager's rounds, continue-as-new, the approval loop |
| [`SpecialistWorkflow.cs`](../../src/Vigil.Orchestration/Workflows/SpecialistWorkflow.cs) | A whole agent run as one small child workflow |
| [`AgentFactory.cs`](../../src/Vigil.Orchestration/Agents/AgentFactory.cs) | One `TemporalAgent` per spec, its tools and caps |
| [`VigilWorkers.cs`](../../src/Vigil.Orchestration/VigilWorkers.cs) | The two workers, their queues, versioning and limits |
| [`WorkflowDefaults.cs`](../../src/Vigil.Orchestration/Workflows/WorkflowDefaults.cs) | Timeouts and retry policies of every activity |
| [`ModelClientRegistry.cs`](../../src/Vigil.Worker/Models/ModelClientRegistry.cs) | Model aliases to providers, scripted or live |

## The tests that prove it

- `CrashResumeTests`: kills the real worker process after a chosen activity; a fresh worker finishes with the same
  result, no completed model or tool activity runs again, and the model calls equal an uncrashed run.
- `ReplayTests`: replays the golden histories in `tests/Vigil.Orchestration.Tests/Histories` against today's code, so
  a non-deterministic change fails the quality gate. See [Change a workflow safely](../how-to/change-a-workflow-safely.md).
- `ContinueAsNewTests`, `ForgedCarryTests`, `DefinitionPinningTests`, `WorkerVersioningTests`, `ModelQueueTests`.
- `ConfigGuardTests`: a worker with a function-invoking chat client does not start.

## Why this design

[ADR-001](../adr/0001-maf-on-temporal.md) records the choice of Temporal's plugin over the alternatives (a hand-written
port, the whole agent run in one activity, a community library, Microsoft's Durable Task extension, all agents in one
workflow) and the measurements behind it.
