# Event log and observability

## The problem

Multi-agent systems are hard to trust when you cannot see what happened: who asked whom, what each agent was shown,
which tool returned what, what it cost, and why the report says what it says. A live view, a replay of a finished
investigation and an audit trail are usually three different mechanisms, and they drift apart.

## How Vigil solves it

**One append-only event log.** Every step is an event in PostgreSQL (`investigation_events`): tasks, tool calls, model
calls, context transfers, findings, conflicts, human decisions, memory writes. Each event has a deterministic id, so a
retried or replayed write never duplicates it, and a global sequence number, so readers see events in commit order.
Writers:

| Writer | Events |
|---|---|
| Workflow code, through [`WorkflowEvents`](../../src/Vigil.Orchestration/Events/WorkflowEvents.cs) (a buffer flushed by a local activity; ids `workflowId@runId#n`) | tasks, results, conflicts, approvals, decisions, the start and end of runs |
| [`ToolEventsInterceptor`](../../src/Vigil.Orchestration/Interceptors/ToolEventsInterceptor.cs), a Temporal worker interceptor | every tool activity's start, error per attempt and end |
| [`RecordingChatClient`](../../src/Vigil.Worker/Models/RecordingChatClient.cs) on the worker | every model call: model, tokens, latency, cost |
| Activities | context packets, artifacts, memory |

The [Events reference](../reference/events.md) lists every type and payload.

**One log, three uses** ([ADR-003](../adr/0003-live-ui-transport.md)):

- **Live:** PostgreSQL `LISTEN/NOTIFY` wakes the API ([`PostgresEventListener`](../../src/Vigil.Infrastructure/Persistence/PostgresEventListener.cs)),
  which streams new events as Server-Sent Events ([`EventFeed`](../../src/Vigil.Api/Investigations/EventFeed.cs)). A
  client that reconnects sends `Last-Event-ID` and continues exactly where it stopped.
- **Replay:** the UI plays a finished investigation back from the same events, step by step
  ([ADR-006](../adr/0006-context-inspector-and-replay.md)).
- **Read models:** one projector folds the events into the investigation's view. It exists twice, in C#
  ([`InvestigationProjector`](../../src/Vigil.Contracts/Projections/InvestigationProjector.cs)) for the API and in
  TypeScript ([`projector.ts`](../../web/vigil-ui/src/investigation/projector.ts)) for the UI, and tests check that both
  give the same result on recorded runs.

**The Context Inspector** shows the exact packet each agent received for each task, its sources and its hash, and the
difference from the agent's previous packet, so "why did it conclude that?" can be answered from what it was shown.

**Telemetry.** All services export OpenTelemetry (`Vigil.ServiceDefaults`); Temporal's tracing interceptor links the API's
request, the workflow and every activity in one trace; model calls carry the GenAI semantic conventions. Locally
everything goes to the Aspire dashboard.

**Cost.** Each `MODEL_CALL` event records the served model, input, cached and output tokens, and a cost frozen at the
time of the call from a versioned price table ([`ModelPricing`](../../src/Vigil.Worker/Models/ModelPricing.cs)), next to
the gateway's own figure when it sends one. The UI's Usage tab sums them per agent and investigation
([ADR-010](../adr/0010-model-usage-and-cost.md)).

## Read the code

| File | What to look at |
|---|---|
| [`PostgresStores.cs`](../../src/Vigil.Infrastructure/Persistence/PostgresStores.cs) | Append in order under an advisory lock, `NOTIFY`, reads by sequence |
| [`EventFeed.cs`](../../src/Vigil.Api/Investigations/EventFeed.cs) | SSE with resume and heartbeats |
| [`InvestigationProjector.cs`](../../src/Vigil.Contracts/Projections/InvestigationProjector.cs) | The read model |
| [`web/vigil-ui/src/features/replay`](../../web/vigil-ui/src/features/replay), [`context`](../../web/vigil-ui/src/features/context) | Replay and the Context Inspector |

## The tests that prove it

- `EventLogTests`: what workflows, the interceptor and the recording client write; no duplicates after retries.
- `EventStreamTests`: a client that disconnects resumes without losing or repeating an event.
- `ProjectionDeterminismTests`: a projection folded live, in any chunks and with duplicate deliveries, equals one
  rebuilt from the full log; the TypeScript projector is checked against the same recordings.
- `ModelUsageTests`: every model call attempt is recorded with tokens and cost.
- UI tests (`npm test`) and the Playwright end-to-end tests for replay and the Inspector.
