# ADR-017: Running several replicas of the worker and the API

- Status: **Accepted** (2026-12-10)
- Deciders: Vigil maintainers
- Evidence: `tests/Vigil.Orchestration.Tests/ReplicaTests.cs`, `tests/Vigil.Orchestration.Tests/ReplicaProcessTests.cs`,
  `tests/Vigil.Api.Tests/ReplicaApiTests.cs`, `tests/Vigil.EndToEnd.Tests/ComposeReplicasTests.cs`,
  `scripts/smoke-docker.ps1`
- Related: [ADR-001](0001-maf-on-temporal.md), [ADR-003](0003-live-ui-transport.md), [ADR-004](0004-human-in-the-loop.md),
  [ADR-007](0007-model-call-queue-and-rate-limit.md), [ADR-016](0016-database-migrations-as-a-one-shot-job.md)

## Context

Vigil runs agents on Temporal so that an investigation does not belong to a process. Temporal's documentation states the
properties this rests on (read 2026-12-10):

- "Any Worker can pick up any Task on a given Task Queue" (Task Queues). Workers hold no state of their own; a workflow
  "can be resurrected on the same or different Worker" (Workers). At least two workers per task queue are recommended.
- Sticky execution: a workflow's next task first goes to the worker that has it cached. If that worker does not start it
  within 5 s (default), the task goes back to the task queue for any worker (Sticky Execution).
- A crashed worker's activity is retried only after its Start-To-Close (or heartbeat) timeout: "The Temporal Server
  doesn't detect failures when a Worker loses communication" (Detecting Activity failures).
- The queue-wide rate limit (`MaxTaskQueueActivitiesPerSecond`) is enforced by the server for all workers of the queue;
  every worker must set the same value. The server keeps the rate "as an average over time" and "can dispatch a short
  burst above it, up to roughly the rate divided across partitions" (four by default) (Downstream rate limiting).

Vigil's own state is shared too: the event log, evidence, memory and the agent catalog are in PostgreSQL, and the API
fans events out to its clients through PostgreSQL `LISTEN/NOTIFY` (ADR-003). Human decisions are Temporal Updates whose
id is the request's `Idempotency-Key` (ADR-004). Nothing had tested any of this with more than one replica.

## Decision

1. **The worker and the API run as several identical replicas.** No configuration differs between replicas. Every worker
   polls the same two task queues (workflows and tools; model calls, ADR-007); every API instance serves every
   investigation.
2. **The schema is migrated once, before the replicas start** (ADR-016). Replicas only publish the agent catalog, an
   idempotent insert.
3. **The Docker deployment sets the counts** with `Vigil:Deploy:Replicas:worker` and `Vigil:Deploy:Replicas:api`, written
   as `deploy.replicas` into the Compose file (`ComposeReplicas`). Aspire's `WithReplicas` is not used: its Compose
   publisher ignores it. Only the worker and the API can be scaled; the migration job, PostgreSQL and the Temporal dev
   server stay single, and any other service name is refused. Each API replica publishes its own random loopback port.
4. **Every worker gets the same model-call limits.** The rate is the queue's (shared); `MaxConcurrentCalls` is per worker,
   so the total grows with the replicas. Size it as the provider's concurrency divided by the worker count.
5. **Tests back the claim at three levels**, each with a check that shows it can fail:
   - In process, in the quality gate: three workers (each with its own client, as replicas have) run every scenario three
     times at once. All close with their expected verdicts; every investigation ran on more than one worker; no activity
     failed or ran twice; model and tool calls equal a one-worker run. Two API instances serve one investigation: started
     on one, streamed and decided on the other; one `Idempotency-Key` sent to both counts once.
   - Worker processes (Category=Long): one of three is killed mid-run; the others finish every investigation, and no
     model call the killed worker completed runs again. Four workers start at once after the migration job. The rate
     limit holds across three workers (and the same check fails without it).
   - Docker: three worker and two API containers; investigations started through both APIs close although a worker
     container is killed mid-run, and the killed container's work is in the histories.

## Consequences

- Losing a worker costs time, not work: its sticky workflow tasks move to the task queue after 5 s, an in-flight workflow
  task after its 10 s timeout, and an in-flight activity is retried after its heartbeat or Start-To-Close timeout. Completed model and tool calls are
  replayed from history.
- A workflow task that leaves a busy worker's sticky queue is recorded as a `WorkflowTaskTimedOut` (`ScheduleToStart`)
  event. It never ran, so the replica tests allow it and report it; any other timeout or failure fails them.
- The rate limit is an average with short bursts; a provider that rejects any overshoot needs a cap below its limit.
- Database connections grow with the replicas: every process has its own Npgsql pool (`Maximum Pool Size` defaults to
  100 per process), and PostgreSQL accepts 100 connections by default (`max_connections`, also in Vigil's image).
  Replicas × pool size must stay below the server's limit: lower `Maximum Pool Size` in the connection string, raise
  `max_connections`, or put a pooler in front. The API test suite met this limit with a second API instance (its idle
  connections stayed open after a test with a hundred stream subscribers); its database now allows 400 connections,
  room for its three pools.
- One process cannot run two workers for the same task queue on one Temporal client: the SDK refuses it. Replicas are
  processes (or, in tests, separate clients).
- Limits of what is shown: the replicas share one Temporal dev server and one PostgreSQL. That proves the application
  side; it is not a highly available Temporal cluster or database, which a production deployment would add.
- The Docker deployment does not restart a killed worker (no restart policy), which the smoke test relies on to show that
  the others finish. A production deployment would add a restart policy or an orchestrator.

## Alternatives considered

| Option | Why not |
|---|---|
| Aspire `WithReplicas` | Ignored by the Docker Compose publisher (the generated file has no replicas). |
| `docker compose up --scale` in the smoke script | Leaves the AppHost model and the generated Compose file single; `deploy.replicas` keeps the count in the deployment. |
| One worker process with several workers on one queue | The SDK refuses a second worker for the same task queue on one client, and it would not show independent failure. |
| Assert no workflow task timed out at all | Wrong under load: the sticky fallback is Temporal's designed hand-off, not lost or repeated work. |
