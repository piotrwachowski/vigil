# ADR-003: Live UI transport: Server-Sent Events over the sequenced event log

- Status: **Accepted** (2026-12-04)
- Deciders: Vigil maintainers
- Evidence: `tests/Vigil.Api.Tests`, below
- Related: [architecture §8, §9](../architecture.md), [ADR-004](0004-human-in-the-loop.md)

## Context

The UI shows investigations live (dashboard, workspace, execution graph), must survive reconnects without losing or
repeating anything, and must replay a finished investigation step by step (ADR-006). Every investigation fact is
already an event in an append-only PostgreSQL log with a global sequence number that commits in order (an advisory lock
serializes appends). The API is a thin client: it reaches workflows only through Temporal and never
references workflow code. Questions:

1. Which transport carries the live stream, and how does a client resume?
2. How does the API learn about new events, and how does it serve many clients without overloading the database?
3. Where do read models come from, and how do they stay consistent between live and rebuilt?
4. How is the API described and consumed (OpenAPI version, client generation)?

## Decision

1. **Server-Sent Events over the event log; one code path for live, resume and replay.**
   `GET /api/investigations/{id}/events` (`TypedResults.ServerSentEvents`) sends each event with `id: seq` and
   `event: <type>`. A client resumes with `Last-Event-ID` (what `EventSource` sends on reconnect) or `?fromSeq=`; replay is
   `fromSeq=0`. The stream ends after `INVESTIGATION_COMPLETED`, so a replay terminates. The first event carries
   `retry: 2000`. Commands stay plain HTTP (validated Updates, ADR-004): the stream is one-way by design.
2. **`LISTEN/NOTIFY` as a wake-up signal, not a data channel.** Each append runs `pg_notify('vigil_events',
   investigationId)` in its transaction (delivered on commit, after the events are visible). The API holds **one** `LISTEN`
   connection (`PostgresEventListener`) and fans signals out through `EventSignalHub`: one-slot channels per subscriber,
   so signals coalesce and a slow client costs one pending signal, never a queue. Signals carry no data, so a lost or
   coalesced one loses nothing: subscribers always re-read the log after their last sequence number. After every
   (re)connection the listener wakes everyone; an idle stream re-reads at every heartbeat as well.
3. **A shared tail per watched investigation.** `EventFeed` keeps one in-memory, append-only copy of an investigation's
   log while it has subscribers. A caught-up subscriber reads what was appended, under a per-investigation lock; the
   others find it in the tail. One query per append, whatever the number of clients; the tail is dropped with its last
   subscriber. **Back-pressure is pull-based**: each subscriber walks the tail at its own pace, a page at a time.
4. **Heartbeat.** An idle stream sends a `heartbeat` event (no `id`, so `Last-Event-ID` is untouched) every 15 s
   (`Vigil:Stream:HeartbeatSeconds`), which keeps proxies and the client's idle timers from closing it.
5. **Read models are pure reducers over the log.** `InvestigationProjector` (in `Vigil.Contracts/Projections`, no
   dependencies) folds events into the workspace projection: status, pending human tasks, actions, decisions, reports,
   counters, timeline and execution graph; the dashboard row is derived from it. The API keeps all projections current
   from **one global cursor** (`IEventLog.ReadAllAsync`, safe because sequence numbers commit in order), folding new
   events on each read. Unknown event types are ignored, so new events never break old read models. The UI (ADR-005)
   folds the same events the same way.
6. **Commands by name.** The API calls the investigation workflow through `WorkflowNames` (checked against the workflow's
   attributes by a test): Update-with-Start on `Open` (`UseExisting`, `RejectDuplicate`) for idempotent creation, and the
   `DecideAction`, `ProvideInformation` and `SubmitReview` Updates. A refused decision becomes `409` ProblemDetails with
   the workflow's reason; an unknown investigation `404`; validation errors `400` (built-in minimal API validation).
   An optional `Idempotency-Key` header becomes the Update id, so a retried request is not decided twice.
7. **Authentication placeholder with policy hooks.** A `VigilDev` scheme authenticates a development identity
   (`X-Vigil-User`, `X-Vigil-Roles`) only when `Vigil:Auth:Mode=Dev`; in any other mode nobody is authenticated (fails
   closed). Endpoints depend only on two policies: `vigil.read` and `vigil.decide` (role `analyst`). The actor of a human
   decision is the authenticated user, no longer a field the client fills in.
8. **OpenAPI 3.2 contract, generated TypeScript client.** ASP.NET Core 11 generates OpenAPI 3.2 by default and describes
   the SSE response with `itemSchema` (data: `EventEnvelope`). The document is a reviewed artifact,
   `docs/api/openapi.json` (snapshot test). The UI generates its client from it with `@hey-api/openapi-ts` 0.99.0, which
   reads 3.2 and types the SSE operation; `npm run api:check` in the quality gate fails when the client is stale.

## Evidence (measured)

| Claim | Test | Result |
|---|---|---|
| Create → status → decisions and review → closed, over HTTP | `InvestigationApiTests` | Passes on PostgreSQL 18 + local Temporal + in-process scripted worker; repeated create returns the same ticket; refused decisions are `409` with the workflow's reason; post-closure `409`; viewer `403`; no-auth mode `401`; validation `400` |
| Exact resume | `EventStreamTests.Reconnecting_with_Last_Event_ID…` | Disconnect after 15 events at seq *n*; reconnect with `Last-Event-ID: n` yields exactly the log's seq > *n*, no gaps, no duplicates, ends with `INVESTIGATION_COMPLETED` |
| 100 concurrent subscribers | `EventStreamTests.A_hundred_concurrent_subscribers…` | All 100 receive the whole log. The first design (each subscriber reading the log itself, plus a per-request existence query) failed this test with PostgreSQL `53300 too many clients`; the shared tail and the read-model existence check fixed it |
| Heartbeat | `EventStreamTests.Heartbeats_keep_an_idle_stream_alive…` | An idle stream (investigation waiting for approval) gets heartbeats without `id`; after the decisions, events resume on the same connection |
| Replay | `EventStreamTests.Resuming_after_the_final_event…` | Resuming at the final event ends at once; `fromSeq=0` returns the whole log and folds to the same read model |
| Projection determinism | `ProjectionDeterminismTests` (CsCheck, 4 recorded runs × 200 plans) | Folding in random chunks, with a JSON round trip of the state between chunks and duplicate deliveries, equals the fold of the full log; the live API read model equals the rebuilt one (`InvestigationApiTests`) |
| Contract | `OpenApiContractTests`, `npm run api:check`, `src/api/client.test.ts` | Document is OpenAPI 3.2.0 with `itemSchema` for the stream; snapshot matches; the generated client compiles in the strict UI build and calls the right routes |
| Load smoke | `LoadSmokeTests` (20 parallel investigations, one subscriber each, analysts acting through the API) | 2,350 events streamed in 12 s; commit-to-client latency p50 1.8 ms, **p95 4.1 ms**, p99 52 ms, max 140 ms (target p95 < 500 ms) |

**Measuring latency.** The first load measurement compared the client clock with PostgreSQL's `recorded_at` and showed
p50 338 ms, p95 576 ms. The database runs in Docker Desktop's VM, whose clock drifted against the host between runs
(measured offsets of 93 ms and 964 ms). The test now uses one clock: the worker notes, on the host, when each append's
commit returned, and latency is the client's receive time minus that. `recorded_at` still records the insert time
(`clock_timestamp()` since migration `Stage5RecordedAtClock`), for ordering and auditing, not for cross-clock latency.

## Consequences

- Positive: reconnect, replay and live view are one mechanism; nothing is lost or duplicated by construction (resume by
  sequence number, idempotent folds).
- Positive: the database cost of streaming is one `LISTEN` connection plus one query per append per watched
  investigation, independent of the number of clients.
- Cost: read models and tails live in API memory. A restarted API rebuilds them from the log (same result by
  determinism). Persisted projections and multiple API instances (each with its own listener) come later.
- Constraint: the projector couples to event payload shapes; payload changes need a projector change and new recordings
  (`VIGIL_RECORD_EVENTS=1`).
- Open: real authentication (OIDC) replaces the dev scheme behind the same policies.

## Alternatives considered

| Option | Why not |
|---|---|
| WebSockets / SignalR | Two-way channel not needed (commands are HTTP); no built-in resume by event id; more infrastructure. SSE reconnects natively with `Last-Event-ID` |
| Polling the read model | Latency equals the poll interval; load grows with clients; no event-level replay |
| Temporal queries for live state | Need a running worker, show state rather than history, and cannot replay a finished investigation |
| Temporal Workflow Streams | Built for streaming model tokens out of one workflow; the event log already spans all workflows of an investigation and is the audit source |
| `LISTEN` per subscriber, or a direct log read per subscriber | Measured: a hundred subscribers exhaust PostgreSQL connections |
| `openapi-typescript` 7.13 | Declares a TypeScript `^5` peer (the UI is on TypeScript 6); `@hey-api/openapi-ts` supports TypeScript 6 and OpenAPI 3.2 SSE |
| Kiota | Heavier runtime dependencies for a single SPA |
