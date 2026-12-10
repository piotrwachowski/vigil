# ADR-008: Worker Versioning, Pinned, with Upgrade on Continue-as-New

- Status: **Accepted** (2026-12-05)
- Deciders: Vigil maintainers
- Evidence: `tests/Vigil.Orchestration.Tests/WorkerVersioningTests.cs`, the golden-history replays, a run of the worker
  host as a version made current with `scripts/worker-version.ps1`
- Related: [ADR-001](0001-maf-on-temporal.md), [ADR-007](0007-model-call-queue-and-rate-limit.md)

## Context

An investigation can wait days for an analyst. A new build must therefore not take over a running investigation whose
history it might not replay. Every workflow change already needs a replay test against the golden histories; that keeps
a change compatible, but does not make it safe to deploy.

Facts (checked 2026-12-05):

- **Status and versions.**
  - Worker Versioning (Worker Deployments) has been GA since 2026-03-30; the server API is GA since 1.31.0.
  - Vigil's dev server (CLI 1.10.1) runs server 1.32.2 and enables it by default.
- **Pinned versus Upgrade on Continue-as-New.**
  - A Pinned workflow runs on the version it started on.
  - "The Pinned version is inherited across the Continue-As-New chain".
  - Pinned parents pass their version to children whose task queue belongs to that version (docs.temporal.io/worker-versioning).
  - For workflows that already continue as new, Temporal recommends Pinned with **Upgrade on Continue-as-New**. Its
    page lists "AI agent Workflows with long sleeps waiting for user input" as an ideal case.
  - That option is in Public Preview, an experimental SDK option: `ContinueAsNewOptions.InitialVersioningBehavior =
    AutoUpgrade`, `Workflow.TargetWorkerDeploymentVersionChanged`. A workflow moves only when it runs a step
    ("lazy"), and the carried input must stay compatible with the new build.
- **Where the versioning behavior can be set.**
  - A behavior set on a workflow type (`[Workflow(VersioningBehavior = …)]`) makes an unversioned worker's workflow
    tasks fail. The server answers "versioning behavior cannot be specified without deployment options"
    (`respondworkflowtaskcompleted/api.go`).
  - A worker-level default does not have that problem.
- **Activities.** "When a versioned worker polls on a task queue, that task queue becomes part of that Worker's version",
  and activities start on their workflow's version when their queue is a member of it.
- **Tooling.**
  - The .NET SDK has no high-level deployment client.
  - The hosting extension keys a hosted worker by task queue and deployment version, and must be given the version
    when the worker is registered.

## Decision

1. **Versioning is opt-in per process.** With `Vigil:Worker:Deployment:BuildId` set (name `Vigil:Worker:Deployment:Name`,
   default `vigil`), both workers of the process run as that Worker Deployment Version (`VigilDeployment`). The worker
   host registers each hosted worker with the version. Without a build id the workers run unversioned, as in
   development, the Aspire runs and most tests.
2. **Pinned by default, set on the workers.** An investigation, its specialists (child workflows) and all their tool and
   model activities run on the build the investigation started on. The workflow queue and the model queue (ADR-007)
   both belong to the version, so model calls stay on that build too.
3. **Upgrade only where an investigation already continues as new** (decided 2026-12-05).
   - Vigil continues as new between manager rounds when the history grows (or the server suggests it). That
     continue-as-new uses `InitialVersioningBehavior.AutoUpgrade`, so the next run starts on the deployment's current
     build with the carried state.
   - No new trigger was added. Temporal's check of `TargetWorkerDeploymentVersionChanged` is not used, so an
     investigation otherwise finishes on its build: in-flight investigations finish on old code.
4. **Rollout with the Temporal CLI** (`scripts/worker-version.ps1`):
   - Start the new build's worker next to the old one.
   - `-BuildId <id>` makes it current. The command refuses a build that does not poll every queue of the current
     version.
   - `-Status` shows the deployment and each version's drainage. The old build keeps running until its investigations
     are drained.

## Consequences

- An old build must stay up while its investigations wait on humans, which can take days.
- The carried state of a continue-as-new (`InvestigationCarry`) is read by the next build. It must stay
  backward-compatible: add fields with defaults, never rename or remove them. The replay tests do not cover this.
- Workflow changes still need replay tests. Versioning makes them safe to deploy; it does not make them unnecessary.
- The rainbow tests run two builds of one deployment in one process on the test server. Which build ran a task is
  checked through worker identities, which the server records on every started workflow and activity task.
- Upgrade on Continue-as-New is Public Preview. If its API changes, falling back to plain Pinned means dropping the
  option from one continue-as-new call.

## Alternatives considered

| Option | Why not |
|---|---|
| Plain Pinned (no upgrade) | Temporal recommends Upgrade on Continue-as-New for this case; long investigations that continue as new would pin old builds even longer |
| Also continue as new when a new build appears (Temporal's documented check) | Moves investigations mid-stream at their next round, so "in-flight investigations finish on old code" would no longer hold; not chosen (2026-12-05) |
| AutoUpgrade with `Workflow.Patched` | Every workflow change would need patches for histories that can be days old |
| Pinned via `[Workflow(VersioningBehavior = Pinned)]` | Unversioned workers (development, tests) would fail every workflow task |
| A deployment client in the worker that makes its own build current | More code than the CLI, and an operator decision belongs to the operator |
