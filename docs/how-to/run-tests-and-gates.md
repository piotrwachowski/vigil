# Run the tests and the quality gates

Vigil has no CI service: the gates are PowerShell scripts you run locally. They need Docker Desktop running (PostgreSQL
test containers, the Docker smoke) and the Temporal CLI on the `PATH` for some tests.

## The quality gate

```powershell
pwsh scripts/verify.ps1
```

About 4 minutes on a current desktop, longer on slower machines. In order: repository rules, free disk space, Docker
running, restore, build with warnings as errors, `dotnet format --verify-no-changes`, every .NET test project (except
tests marked `Category=Long`), then the UI: `npm ci`, the generated API client is up to date, lint, build, and the
component tests in Chromium. It never calls a real model.
Run it before every commit; `scripts/install-hooks.ps1` installs it as a pre-push hook.

## The full gate

```powershell
pwsh scripts/verify-full.ps1          # quality gate + long tests + UI end to end + Docker smoke (about 20 minutes)
pwsh scripts/verify-full.ps1 -Evals   # + the real-model evaluation suite (needs a model endpoint; costs money)
pwsh scripts/verify-full.ps1 -RedTeam # + the adaptive red team (needs a model endpoint; costs money up to its cap)
```

It adds the long tests (the crash-and-resume proof at every kill point, the replica tests on worker processes, the load
test of 100 investigations), the Playwright end-to-end tests against the whole stack under Aspire (including a worker
restart), and `scripts/smoke-docker.ps1`. The smoke deploys everything as containers, with three worker and two API
replicas, and kills a worker container mid-run (`-WorkerReplicas`, `-ApiReplicas`, `-Investigations` change the
counts). See
[Run with real models](run-with-real-models.md) for `-Evals` and `-RedTeam`.

## One project, one class, one test

The test projects run on Microsoft.Testing.Platform (`global.json`), so filters go after `--`:

```powershell
dotnet test --project tests/Vigil.Domain.Tests/Vigil.Domain.Tests.csproj
dotnet test --project tests/Vigil.Orchestration.Tests/Vigil.Orchestration.Tests.csproj -- --filter-class "Vigil.Orchestration.Tests.SpendingCapTests"
dotnet test --project tests/Vigil.Orchestration.Tests/Vigil.Orchestration.Tests.csproj -- --filter-method "Vigil.Orchestration.Tests.GuardrailTests.The_delegation_cap_stops_a_runaway_loop"
cd web/vigil-ui; npm test
```

The orchestration tests start a Temporal dev server once per run (`TemporalServerFixture`); integration tests start
PostgreSQL 18 with pgvector in a container.

## Mutation testing

```powershell
pwsh scripts/mutation.ps1 -Project Vigil.Domain          # about 15 minutes
pwsh scripts/mutation.ps1 -Project Vigil.Orchestration   # about 6 hours
pwsh scripts/mutation.ps1 -Since main                    # only what changed
```

Reports go to `artifacts/stryker`; the thresholds are 85% (Domain) and 90% (Orchestration's decision logic)
([ADR-013](../adr/0013-mutation-testing.md)).

## Recorded test data

Some tests compare against recorded data. After an *intended* change, re-record and review the diff:

| Data | Re-record with | In |
|---|---|---|
| Golden workflow histories | `VIGIL_RECORD_HISTORIES=1` | `tests/Vigil.Orchestration.Tests` |
| Snapshots | `VIGIL_UPDATE_SNAPSHOTS=1` | `tests/Vigil.Orchestration.Tests` |
| The API contract `docs/api/openapi.json` | `VIGIL_UPDATE_SNAPSHOTS=1`, then `npm run api:generate` in `web/vigil-ui` | `tests/Vigil.Api.Tests` |
| Recorded event logs (projection tests) | `VIGIL_RECORD_EVENTS=1` | `tests/Vigil.Api.Tests` |
| The eval baseline of the served model build | `VIGIL_RECORD_EVAL_BASELINE=1` with `verify-full.ps1 -Evals` (3 runs make a baseline) | `tests/Vigil.Evals` |

Re-recording golden histories is a deliberate step: they exist to catch changes that would break investigations already
running. Read [Change a workflow safely](change-a-workflow-safely.md) first.
