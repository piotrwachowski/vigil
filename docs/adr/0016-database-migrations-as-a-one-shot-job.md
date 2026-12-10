# ADR-016: Database migrations run once, as a one-shot job before the replicas

- Status: **Accepted** (2026-12-10)
- Deciders: Vigil maintainers
- Evidence: `tests/Vigil.Orchestration.Tests/ReplicaProcessTests.cs`
  (`The_migration_job_sets_up_an_empty_database_and_four_workers_then_start_on_it_at_once`),
  `tests/Vigil.EndToEnd.Tests/AppHostModelTests.cs` (`Workers_and_the_api_start_only_after_the_migration_job_completed`),
  `tests/Vigil.Architecture.Tests/ProjectDependencyTests.cs`, `scripts/smoke-docker.ps1`
- Related: [ADR-008](0008-worker-versioning.md), [ADR-014](0014-security-review-and-fixes.md)

## Context

Every worker used to apply the EF Core migrations when it started, and create the API's read-only login. The code
relied on EF Core's migration lock (since EF Core 9) to make that safe with several workers.

The first test that started several worker processes at once on an empty database failed every time. Workers died
with `23505 duplicate key value violates unique constraint "PK___EFMigrationsHistory"` or
`42701 column "memory_scope" of relation "investigations" already exists`. The cause is a known defect of the versions
Vigil pins (EF Core 11.0.0, Npgsql.EntityFrameworkCore.PostgreSQL 11.0.0):

- Npgsql's history repository takes `LOCK TABLE "__EFMigrationsHistory" IN ACCESS EXCLUSIVE MODE` with
  `LockReleaseBehavior.Transaction`, so the lock ends with the transaction.
- Since EF Core 10, each migration commits in its own transaction. The migrator reads the applied migrations once,
  under the first lock, and takes the lock again before each later migration without reading them again.
- A second instance waiting on the lock gets it between two migrations, applies the next one, and the first instance
  then applies it again from its stale plan. A database with one pending migration does not show it.
- Reported as [dotnet/efcore#39824](https://github.com/dotnet/efcore/issues/39824) and
  [npgsql/efcore.pg#4162](https://github.com/npgsql/efcore.pg/issues/4162). EF Core's fix
  ([dotnet/efcore#39868](https://github.com/dotnet/efcore/pull/39868)) is merged for 12.0 (preview). Npgsql's fix, a
  session-level advisory lock held for the whole run ([npgsql/efcore.pg#4163](https://github.com/npgsql/efcore.pg/pull/4163)),
  was open on 2026-12-10. Neither is available for 11.0.x.

Microsoft's guidance does not depend on the lock (EF Core docs, *Applying Migrations*, read 2026-12-10):

- "Generate the bundle during the build and run it as a one-shot deployment job after the database is healthy …
  don't make every application replica run migrations from its entrypoint."
- "A separate migration deployment step is still preferred when review, least-privilege credentials, coordinated
  rollout, or high availability is important."
- Aspire models this as a migration service that other resources wait for with `WaitForCompletion` (the Aspire
  *database migrations* sample; `AddEFMigrations` in `Aspire.Hosting.EntityFrameworkCore`, which has only prerelease
  builds).

## Decision

1. **`Vigil.MigrationService` is a one-shot job.** It applies the migrations, creates or updates the API's login
   `vigil_api` when `Vigil:Database:ApiPassword` is set, and exits: 0 when the database is up to date, 1 on failure. A
   second run changes nothing. It references only `Vigil.Infrastructure` and `Vigil.ServiceDefaults` (an architecture
   test holds this), so the process with the schema owner's credentials has no agents, prompts or model clients.
2. **Workers and API replicas never migrate.** The AppHost starts the job after PostgreSQL is healthy, and the worker
   and the API with `WaitForCompletion(migrations)`. The Docker Compose publisher writes this as
   `depends_on: migrations: condition: service_completed_successfully`; the job has no restart policy, so it runs once
   per `docker compose up`.
3. **A worker refuses an older schema.** At startup it checks `GetPendingMigrationsAsync` and stops with "Run
   Vigil.MigrationService first" if any migration of its build is missing. It still publishes the agent catalog, which
   is an idempotent insert that any number of replicas can run.
4. Built with stable APIs only: a plain .NET worker project (the Aspire sample's pattern), not the prerelease
   `AddEFMigrations`.

## Consequences

- Starting any number of workers or API replicas no longer touches the schema, so the defect above cannot occur, with
  or without an upstream fix.
- `MigrateVigilDatabaseAsync` is for one caller at a time: the job, and test setup (each test fixture migrates its own
  database once).
- The demo scripts that start the worker on PostgreSQL (`demo-api.ps1`, `demo-ui.ps1`, `demo-crash.ps1`) run the job
  first. `aspire run` shows the job as a resource that finishes.
- The worker still connects as the PostgreSQL superuser. A login without schema rights for the worker is now possible,
  but not done.
- In a rollout the job runs before the new workers start, while workers of the previous build still run (Worker
  Versioning keeps pinned investigations on them, [ADR-008](0008-worker-versioning.md)). So a migration must keep the
  previous build working: add first, remove only once no build uses it (expand, then contract).

## Alternatives considered

| Option | Why not |
|---|---|
| Keep migrating in every worker, under a session advisory lock (`pg_advisory_lock` for the whole run) | Works, and it is what Npgsql's pending fix does inside the provider, but every replica still runs migrations from its entrypoint, against Microsoft's guidance, and needs schema rights. |
| Replace Npgsql's history repository (`ReplaceService<IHistoryRepository, …>`) with the advisory-lock version | Subclasses an internal EF Core/Npgsql API that can change in any release; same drawbacks as above. |
| `AddEFMigrations` from `Aspire.Hosting.EntityFrameworkCore` | Only prerelease builds exist; Vigil pins stable versions. |
| EF migration bundle or SQL script applied by hand | No CI/CD by design; the job does the same as a bundle in the AppHost and in Compose. A script loses EF's lock and seeding. |
| Wait for EF Core 12 | Preview only; the replicas would stay broken until then. |
