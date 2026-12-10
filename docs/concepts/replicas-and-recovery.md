# Replicas and recovery

## The problem

An agent system in production runs as more than one process: to share the load, and so that losing a machine does not
stop the work. That is hard for agents. An agent's run is long and stateful (a conversation, tool results, decisions
waiting for people), and it is easy to tie that state to the process that started it: an in-memory session, a cache, a
background task. Then a second copy of the process cannot continue the run, and losing the first one loses it.

## How Vigil solves it

No run belongs to a process. An investigation's state is its Temporal history (every model call, tool result and
decision) plus what Vigil stores in PostgreSQL (the event log, evidence, memory). Workers and API instances keep nothing
of their own, so they run as **identical replicas**: any worker continues any investigation at its next step, and any
API instance serves any investigation.

| What fails | What happens | Cost |
|---|---|---|
| A worker process, mid-run | Its cached workflows' next tasks go back to the task queue after 5 s (sticky queue); a workflow task it was running times out after 10 s; an activity it was running is retried elsewhere after its heartbeat or start-to-close timeout. Another worker replays the history and continues. | Seconds; completed model and tool calls are never repeated |
| Every worker | Investigations wait in Temporal, durably, including those waiting for a person; they continue when any worker starts | The downtime |
| An API instance | The other instances serve every investigation; a client's event stream resumes from its `Last-Event-ID` on any instance; a decision retried on another instance with the same `Idempotency-Key` is applied once | A reconnect |
| Several workers starting at once | Nothing to coordinate: the database was migrated by a one-shot job before any replica started; each replica only publishes the agent catalog, an idempotent insert | None |

Shared limits hold across the replicas: the model-call rate limit is enforced by the Temporal server for the whole
queue (it is an average with short bursts), while the concurrency cap is per worker, so it grows with the replicas.
Each replica also has its own database connection pool, so replicas times pool size must fit PostgreSQL's connection
limit.

### Running several replicas

- `aspire deploy` with `Vigil:Deploy:Replicas:worker` and `Vigil:Deploy:Replicas:api` (for example
  `$env:Vigil__Deploy__Replicas__worker = 3`) runs that many containers of each; only these two can be scaled. See
  [configuration](../reference/configuration.md).
- Every worker gets the same configuration, including the model-call rate limit.
- `Vigil.MigrationService` runs once per deployment, before the replicas; the worker refuses a database that lacks one
  of its migrations.

## Where recovery ends: disaster recovery

Vigil shows the application side: agents built so that any process can be lost. It does not show the platform side,
which a production deployment adds:

- **Temporal itself.** Vigil runs Temporal's development server, which keeps its state in memory: "By default,
  Workflow Executions are lost when the server process dies" ([Temporal CLI](https://docs.temporal.io/cli/server);
  `--db-filename` keeps them in a file). A production deployment uses a self-hosted Temporal cluster on a replicated
  database, or Temporal Cloud, whose High Availability namespaces replicate to another region or cloud and fail over
  (objectives, not commitments, for the outages replication covers: data loss under a minute, recovery under 20
  minutes; [Temporal Cloud SLOs](https://docs.temporal.io/cloud/slo)).
- **PostgreSQL.** The event log, evidence and memory need the database's usual protection: backups and a replica.
- **Workers in the other region.** "A Namespace with High Availability fails over automatically, but bringing up or
  activating Workers in the secondary region is your responsibility"
  ([architecture patterns](https://docs.temporal.io/cloud/high-availability/architecture-patterns)). This is where the
  pattern above pays off: Vigil's workers are identical and stateless, so recovering them means starting replicas
  there, or keeping some running there already, with nothing to restore.

## Read the code

| File | What to look at |
|---|---|
| [`VigilWorkers.cs`](../../src/Vigil.Orchestration/VigilWorkers.cs) | The two workers every replica runs, and the model-call limits |
| [`StartupTasks.cs`](../../src/Vigil.Worker/StartupTasks.cs) | What a worker does at start: check the schema, publish the catalog |
| [`Program.cs`](../../src/Vigil.MigrationService/Program.cs) (MigrationService) | The one-shot migration job |
| [`AppHost.cs`](../../src/Vigil.AppHost/AppHost.cs), [`ComposeReplicas.cs`](../../src/Vigil.AppHost/ComposeReplicas.cs) | The migration job before the replicas; replica counts in the Docker deployment |
| [`WorkflowDefaults.cs`](../../src/Vigil.Orchestration/Workflows/WorkflowDefaults.cs) | The timeouts that decide how fast an activity is retried elsewhere |

## The tests that prove it

- `ReplicaTests`: three workers on one task queue run every scenario three times at once; every investigation runs on
  more than one worker and closes as on one worker, with no activity failed or repeated.
- `ReplicaApiTests`: an investigation started on one API instance is streamed and decided on another; one
  `Idempotency-Key` sent to both counts once.
- `ReplicaProcessTests` (long): one of three worker processes is killed mid-run and the others finish without repeating
  completed work; four workers start at once after the migration job; the rate limit holds across workers.
- `scripts/smoke-docker.ps1`: three worker and two API containers; a worker container is killed while six
  investigations run; all close, replay from the other API, and the histories show the killed worker's work.
- `CrashResumeTests` and the UI end-to-end worker-restart test: the single-worker case, killed at every step.

## Why this design

[ADR-017](../adr/0017-running-several-replicas.md) records what Temporal guarantees, what Vigil adds and the limits;
[ADR-016](../adr/0016-database-migrations-as-a-one-shot-job.md) why migrations run once, before the replicas.
