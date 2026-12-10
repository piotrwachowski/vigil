# Change a workflow safely

Temporal replays a workflow's history to rebuild its state, so workflow code must make the same decisions every time
it runs. An investigation can run for days; a change that alters what an old run does on replay breaks it. This guide
covers what to watch for in `src/Vigil.Orchestration/Workflows` and the code it calls (`Investigations/`, `Agents/`,
`Tools/`, `Events/`, `Context/` builders used in workflows).

## 1. Keep workflow code deterministic

| Never in workflow code | Use instead |
|---|---|
| `DateTime.Now`, `DateTimeOffset.UtcNow`, `TimeProvider` | `Workflow.UtcNow` |
| `Guid.NewGuid()`, `Random` | `Workflow.NewGuid()`, `Workflow.Random` |
| `Task.Run`, `Task.Delay`, `ConfigureAwait(false)` | `Workflow.RunTaskAsync`, `Workflow.DelayAsync`, `ConfigureAwait(true)` |
| `Task.WhenAll` / `WhenAny` | `Workflow.WhenAllAsync` / `WhenAnyAsync` |
| `lock`, `SemaphoreSlim` | `Temporalio.Workflows.Mutex` / `Semaphore` |
| HTTP, database, file I/O, `Environment` | an activity |
| `Environment.NewLine` (differs by OS) | `\n` |

Agents in workflow code follow Temporal's plugin: build them with `AgentFactory` as `TemporalAgent`s; tools that await
Temporal commands subclass `AIFunction` and await with `ConfigureAwait(true)` (`DelegateToAgentFunction`,
`AgentAsToolFunction`). Never `ChatClientAgent`, `AsAIAgent()` or a `FunctionInvokingChatClient` in workflow code.

Every side effect goes in an activity, and every activity must be **idempotent**: give what it writes a deterministic
id (Vigil's event ids derive from the workflow id, run id and a sequence), so a retry or a replay never writes twice.

## 2. Know what replay compares

Replay compares the **commands** a workflow issues (start an activity, a child workflow, a timer) with the history, in
order. Adding, removing or reordering a command on a path an old run takes breaks it. Changing an activity's *input*
or a tool's *result payload* does not: those come from history. Reading in-memory state is fine.

## 3. Run the replay tests

```powershell
dotnet test --project tests/Vigil.Orchestration.Tests/Vigil.Orchestration.Tests.csproj -- --filter-class "Vigil.Orchestration.Tests.ReplayTests"
```

`ReplayTests` replays every history in `tests/Vigil.Orchestration.Tests/Histories` (each built-in data set, every
specialist's child workflow, memory curation) against your code. They run in every quality gate.

## 4. If replay fails

- **The change is not needed on old paths:** guard it with Temporal's patching (`Workflow.Patched("my-change")`), so
  old runs replay the old branch and new runs take the new one. Remove the patch once no old run can exist.
- **The change is a new version of the workflow:** Vigil runs with Worker Versioning
  ([ADR-008](../adr/0008-worker-versioning.md)). Each run stays pinned to the build it started on; an investigation
  moves to the new build only at its continue-as-new, where its state is carried. Deploy the new build next to the old
  one and make it current (`scripts/worker-version.ps1`).
- **The old histories are no longer meaningful** (for example a deliberate redesign before any real deployment):
  re-record them with `VIGIL_RECORD_HISTORIES=1`, review the diff, and say why in the commit.

## 5. Check the rest

- New behaviour gets a test with scripted models (`VigilWorkerHarness`, `ScriptedModels`) before it is wired to real
  models.
- A change to what the workflow carries across continue-as-new needs `ContinueAsNewTests`; one that touches
  versioning, `WorkerVersioningTests`.
- Run `pwsh scripts/verify.ps1`.
