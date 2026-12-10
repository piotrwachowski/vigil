# Solution layout

This page lists every project in [Vigil.slnx](../../Vigil.slnx), the web UI and the scripts: what each contains, what
it may reference, and its key folders. The dependency rules are enforced by tests in
[tests/Vigil.Architecture.Tests](../../tests/Vigil.Architecture.Tests).

All .NET projects target `net11.0` with C# 15, nullable reference types, warnings as errors and NuGet audit on every
restore ([Directory.Build.props](../../Directory.Build.props)). Package versions are pinned centrally in
[Directory.Packages.props](../../Directory.Packages.props). Every project under `tests/` is an xUnit v3 test executable
with AwesomeAssertions ([tests/Directory.Build.props](../../tests/Directory.Build.props)).

## Processes

| Process | Project | Role |
| --- | --- | --- |
| AppHost | `Vigil.AppHost` | Aspire orchestration: PostgreSQL, Temporal dev server, migration job, worker, API, UI. |
| Migration job | `Vigil.MigrationService` | Applies the database migrations and creates the API's login, then exits; workers and the API start after it. |
| Worker | `Vigil.Worker` | Hosts the Temporal workflows, activities, agents, prompts, tools and model clients. |
| API | `Vigil.Api` | HTTP API and live event stream; a thin Temporal client. Serves the built UI in the Docker deployment. |
| UI | `web/vigil-ui` | React single-page app (Vite). |

## Source projects (`src/`)

| Project | Contains | Direct project references | Notable packages |
| --- | --- | --- | --- |
| [Vigil.Contracts](../../src/Vigil.Contracts) | Plain records shared across processes: Temporal payloads, events, projections, persistence ports. | none | none |
| [Vigil.Domain](../../src/Vigil.Domain) | The investigation aggregate and its rules (tasks, evidence, findings, conflicts, actions, human decisions). | none | none |
| [Vigil.Agents](../../src/Vigil.Agents) | The agent catalog: definitions, prompt files, tool names. Worker-only. | Contracts, Domain | `Microsoft.Agents.AI`, `Microsoft.Extensions.AI` |
| [Vigil.Orchestration](../../src/Vigil.Orchestration) | Temporal workflows, activities, agent factory, tools, context broker, worker registration. | Agents, Contracts, Domain | `Temporalio`, `Temporalio.Extensions.MicrosoftAgentFramework`, `Microsoft.Agents.AI` |
| [Vigil.Simulation](../../src/Vigil.Simulation) | Synthetic security data scenarios, the scripted chat client and the hashing embedding generator. | Contracts, Domain | `Microsoft.Extensions.AI.Abstractions` |
| [Vigil.Infrastructure](../../src/Vigil.Infrastructure) | PostgreSQL persistence (EF Core, Npgsql, pgvector), in-memory stores, event notifications. | Contracts, Domain | `Aspire.Npgsql`, `Npgsql.EntityFrameworkCore.PostgreSQL`, `Pgvector.EntityFrameworkCore` |
| [Vigil.ServiceDefaults](../../src/Vigil.ServiceDefaults) | Shared Aspire defaults: OpenTelemetry, health checks, service discovery, HTTP resilience, Temporal client options. | none | `OpenTelemetry.*`, `Temporalio.Extensions.OpenTelemetry` |
| [Vigil.Api](../../src/Vigil.Api) | ASP.NET Core minimal API host. | Contracts, Infrastructure, ServiceDefaults | `Microsoft.AspNetCore.OpenApi`, `Temporalio.Extensions.Hosting` |
| [Vigil.MigrationService](../../src/Vigil.MigrationService) | One-shot migration job. | Infrastructure, ServiceDefaults | `Microsoft.Extensions.Hosting` |
| [Vigil.Worker](../../src/Vigil.Worker) | Worker host: model client registry, pricing, embeddings, startup tasks. | Agents, Contracts, Infrastructure, Orchestration, ServiceDefaults, Simulation | `Microsoft.Extensions.AI.OpenAI`, `Temporalio.Extensions.Hosting`, `Temporalio.Extensions.MicrosoftAgentFramework` |
| [Vigil.AppHost](../../src/Vigil.AppHost) | Aspire AppHost. Adds the migration job, worker and API by project path, not by project reference. | none | `Aspire.Hosting.*`, `Temporalio` |

### Key folders

**Vigil.Contracts**

| Folder or file | Contents |
| --- | --- |
| `Agents/` | Workflow inputs and outputs (`InvestigationRequest`, `InvestigationSettings`, `SpecialistTask`, findings), `AgentSpec`, `InvestigationLimits`, human-in-the-loop names. |
| `Artifacts/` | `Artifact`, `ArtifactKinds` (`evidence`, `finding`, `action`) and tool views. |
| `Context/` | `ContextPolicy`, `MemoryPolicy`, `ContextRequest`, `ContextPacket`. |
| `Events/` | `InvestigationEvent` and the `EventTypes` names. See [events.md](events.md). |
| `Memory/` | Persistent memory records, kinds, statuses and scopes. |
| `Persistence/` | Store ports (`IInvestigationStore`, `IEventLog`, `IArtifactStore`, `IContextPacketStore`, `IAgentDefinitionStore`, and others). |
| `Projections/` | `InvestigationProjection` and `InvestigationProjector` (the read model built from events). |
| `Telemetry/` | Security data records returned by the read-only tools, and `EvidenceList`. |
| `TaskQueues.cs`, `WorkflowNames.cs` | Temporal task queue names and workflow, Update and Query names. The API calls workflows by these names. |

**Vigil.Domain**: `Investigation.cs` and `Investigation.HumanLoop.cs` (the aggregate), `InvestigationModel.cs`,
`Evidence.cs`, `Identifiers.cs`, `DomainResult.cs` (accepted or rejected with a reason), `ResponseActionTargets.cs`.

**Vigil.Agents**: `AgentDefinitions.cs` (catalog entries and `ToolNames`), `AgentCatalog.cs` (resolution and
validation), `AgentDefinition.cs`, `PromptFiles.cs`, `Prompts/*.md` (one prompt per agent, embedded resources). See
[agents.md](agents.md).

**Vigil.Orchestration**

| Folder | Contents |
| --- | --- |
| `Workflows/` | `InvestigationWorkflow`, `SpecialistWorkflow`, `MemoryCurationWorkflow`, shared activity options. Deterministic code only. |
| `Activities/` | Read-only tool activities, investigation registration, agent resolution, memory, response actions, diagnostics. |
| `Agents/` | `AgentFactory` (builds `TemporalAgent`s from pinned specs), run context, model-call activity options. |
| `Tools/` | `ToolCatalog`, collaborator tools (`AgentAsToolFunction`, `DelegateToAgentFunction`), human-input and response-action tools. |
| `Investigations/` | `InvestigationRuntime` (state, grounding, budget, state tools) and `HumanLoop` (approvals, questions, review). |
| `Context/` | `ContextBroker` (builds each agent's context packet). |
| `Events/` | `WorkflowEvents` (event buffer and emit) and `ActivityEventIds`. |
| `Interceptors/` | Investigation scope header and tool event interceptors. |
| `Memory/` | Memory services, reads and record building. |
| root | `VigilWorkers.cs`, `WorkerComponents.cs`, `VigilWorkerServices.cs`: worker registration shared by the host and tests. |

**Vigil.Simulation**: `Scenarios/` (`suspicious-laptop`, `benign-admin-script`, `contradictory-signals`,
`insufficient-intel`, `injected-true-positive`, `injected-benign`, `injected-relayed`), `ScenarioDataSource.cs`,
`Models/` (`ScriptedChatClient`, `ScenarioScripts`, `HashingEmbeddingGenerator`).

**Vigil.Infrastructure**: `InfrastructureExtensions.cs` (registration, migration) and `Persistence/` (`VigilDbContext`,
`PostgresStores`, `PostgresMemoryStore`, `InMemoryStores`, `PostgresEventListener`, `EventSignalHub`,
`ApiDatabaseRole`, `Migrations/`).

**Vigil.Api**: `Program.cs` (pipeline, security headers, `/api/system/info`), `Auth/` (development authentication and
the `Read`, `Decide`, `Curate` policies), `Investigations/` (endpoints, commands, read models, SSE feed, API models),
`Memory/` (memory endpoints), `RefusedRequestLogging.cs`. See [api.md](api.md).

**Vigil.Worker**: `Program.cs` (two hosted Temporal workers), `StartupTasks.cs` (schema check,
catalog publication), `VigilDeploymentConfiguration.cs`, `Models/` (model client registry, pricing, usage metrics,
embeddings, rate limits, recording and spy chat clients). See [configuration.md](configuration.md).

**Vigil.AppHost**: `AppHost.cs` (resources), `TemporalResources.cs` (Temporal dev server container and health check),
`LoopbackPorts.cs` (binds every published Docker port to `127.0.0.1`).

## Dependency rules

The rules are checked on the project graph (`.csproj` files, transitively) and on the compiled assemblies.

| Rule | Enforced by |
| --- | --- |
| **Api never references Agents**: `Vigil.Api` does not reference `Vigil.Agents`, `Vigil.Orchestration`, `Vigil.Worker` or `Vigil.Simulation`, even transitively. Prompts, tools and model credentials live only on the worker. | [ProjectDependencyTests](../../tests/Vigil.Architecture.Tests/ProjectDependencyTests.cs) `Api_never_references_Agents_or_Orchestration_even_transitively` |
| `Vigil.Api` references exactly `Vigil.Contracts`, `Vigil.Infrastructure` and `Vigil.ServiceDefaults`. | `ProjectDependencyTests.Api_references_only_Contracts_Infrastructure_and_ServiceDefaults` |
| No type in `Vigil.Api` depends on a type in `Vigil.Agents`, `Vigil.Orchestration`, `Vigil.Worker`, `Vigil.Simulation`, `Microsoft.Agents.*` or `Microsoft.Extensions.AI.*`. | [AssemblyDependencyTests](../../tests/Vigil.Architecture.Tests/AssemblyDependencyTests.cs) `Api_types_do_not_depend_on_agent_or_orchestration_namespaces` (ArchUnitNET) |
| `Vigil.MigrationService` references exactly `Vigil.Infrastructure` and `Vigil.ServiceDefaults`, and never reaches agents, prompts, tools or model clients. | `ProjectDependencyTests.The_migration_job_references_only_Infrastructure_and_ServiceDefaults` |
| `Vigil.Contracts` has no project or package references, and its assembly references only the BCL. | `ProjectDependencyTests.Contracts_has_no_project_or_package_references`, `AssemblyDependencyTests.Contracts_depends_on_nothing_but_the_BCL` |
| `Vigil.Domain` has no project or package references, and no infrastructure dependency (EF Core, Npgsql, Temporal, MAF, MEAI, ASP.NET Core, hosting, Aspire, OpenTelemetry, `System.Net.Http`, other `Vigil.*`). | `ProjectDependencyTests.Domain_has_no_project_or_package_references`, `AssemblyDependencyTests.Domain_has_no_infrastructure_dependencies`, `AssemblyDependencyTests.Domain_types_do_not_depend_on_infrastructure_namespaces` |
| `Vigil.Domain`, `Vigil.Contracts`, `Vigil.Agents`, `Vigil.Orchestration` and `Vigil.Simulation` do not reference `Vigil.Infrastructure`, `Vigil.Api`, `Vigil.Worker`, `Vigil.AppHost` or `Vigil.ServiceDefaults`, even transitively. | `ProjectDependencyTests.Inner_layers_do_not_reference_hosts_or_infrastructure` |
| No source project references `Vigil.AppHost`. | `ProjectDependencyTests.No_project_references_the_AppHost` |

The project graph is read by [SolutionLayout.cs](../../tests/Vigil.Architecture.Tests/SolutionLayout.cs) straight from
`src/*/*.csproj`. Temporal payloads and the API's view of workflows go through `Vigil.Contracts`: the API starts
workflows and sends Updates and Queries by name ([WorkflowNames.cs](../../src/Vigil.Contracts/WorkflowNames.cs)), never
by type.

## Test projects (`tests/`)

| Project | Covers | References |
| --- | --- | --- |
| [Vigil.Architecture.Tests](../../tests/Vigil.Architecture.Tests) | The dependency rules above (ArchUnitNET and project graph). | all source projects except AppHost and ServiceDefaults |
| [Vigil.Domain.Tests](../../tests/Vigil.Domain.Tests) | Domain rules, including property tests (CsCheck). Has a Stryker configuration. | Domain |
| [Vigil.Orchestration.Tests](../../tests/Vigil.Orchestration.Tests) | Workflows against a Temporal test server with scripted models: delegation, human in the loop, replay against golden histories (`Histories/`), crash and resume, limits, injection, memory, model queue, worker versioning, snapshots, scripted evals (`Evals/`). Has a Stryker configuration. | Orchestration, Simulation, Worker |
| [Vigil.Api.Tests](../../tests/Vigil.Api.Tests) | HTTP endpoints, security, SSE stream, OpenAPI contract snapshot (`docs/api/openapi.json`), projection determinism against recorded event logs (`Recordings/`). | Api, Orchestration, Simulation, Worker |
| [Vigil.Infrastructure.Tests](../../tests/Vigil.Infrastructure.Tests) | PostgreSQL stores, memory store and retrieval, the API database role (Testcontainers). | Infrastructure, Orchestration, Simulation, Worker |
| [Vigil.EndToEnd.Tests](../../tests/Vigil.EndToEnd.Tests) | The AppHost model in run and publish mode, and a smoke run of the whole stack (Aspire testing). Needs Docker. | AppHost, Contracts |
| [Vigil.Evals](../../tests/Vigil.Evals) | Real-model evaluations, a judge and memory retrieval evals (ADR-011). Not part of the quality gate; runs only with `scripts/verify-full.ps1 -Evals`. | Orchestration, Simulation, Worker |

The quality gate never calls a real model; tests use the scripted chat client from `Vigil.Simulation`.

## Web UI (`web/vigil-ui`)

React 19, Vite, TanStack Router and Query, Base UI and shadcn components ([ADR-005](../adr/0005-frontend-stack-and-visual-style.md)).

| Folder | Contents |
| --- | --- |
| `src/api/generated/` | TypeScript client generated from [docs/api/openapi.json](../api/openapi.json) (`npm run api:generate`; `npm run api:check` verifies it is current). |
| `src/app/` | Shell, router, theme. |
| `src/features/` | Views: `dashboard`, `inbox`, `workspace`, `graph`, `agents`, `context`, `replay`, `memory`, `preview`. |
| `src/investigation/` | Client-side projector (`projector.ts`, must match `InvestigationProjector`), SSE stream, replay, diff, usage, human commands. |
| `src/components/` | Shared and status components. |
| `e2e/` | Playwright tests against the running stack (`scripts/e2e-ui.ps1`). |

During `aspire run` the Vite dev server proxies `/api` to the API (from `API_HTTPS` or `API_HTTP`, set by the AppHost).
In the Docker deployment the API serves the built UI from `wwwroot`.

## Scripts (`scripts/`)

| Script | Purpose |
| --- | --- |
| [verify.ps1](../../scripts/verify.ps1) | Quality gate: build, format check, all tests except `Vigil.Evals`, frontend lint, build and tests. Never calls a real model. |
| [verify-full.ps1](../../scripts/verify-full.ps1) | Quality gate plus the full-Docker smoke and UI end-to-end tests; `-Evals` adds real-model evaluations. |
| [smoke-docker.ps1](../../scripts/smoke-docker.ps1) | `aspire deploy`, checks `/health` and the worker, then `aspire destroy`. |
| [e2e-ui.ps1](../../scripts/e2e-ui.ps1) | Playwright against the AppHost with paced scripted models, including a worker restart. |
| [mutation.ps1](../../scripts/mutation.ps1) | Stryker.NET mutation testing for projects with a `stryker-config.json` ([ADR-013](../adr/0013-mutation-testing.md)). |
| [worker-version.ps1](../../scripts/worker-version.ps1) | Makes a worker build current in a Temporal Worker Deployment, or shows drainage ([ADR-008](../adr/0008-worker-versioning.md)). |
| [install-hooks.ps1](../../scripts/install-hooks.ps1) | Installs a git pre-push hook that runs `verify.ps1`. |
| [Assert-FreeSpace.ps1](../../scripts/Assert-FreeSpace.ps1) | Fails fast when the drive is low on space. |
| [Complete-Investigation.ps1](../../scripts/Complete-Investigation.ps1) | Plays a default analyst until an investigation completes (used by demos). |
| [demo-ui.ps1](../../scripts/demo-ui.ps1) | Runs the whole stack for use in a browser. |
| [demo-api.ps1](../../scripts/demo-api.ps1) | Drives an investigation through the HTTP API and the SSE stream. |
| [demo-investigation.ps1](../../scripts/demo-investigation.ps1) | Runs an investigation end to end and prints the report and agent tree. |
| [demo-review.ps1](../../scripts/demo-review.ps1) | Approves and rejects actions, sends the report back, accepts it; prints the audit trail. |
| [demo-crash.ps1](../../scripts/demo-crash.ps1) | Kills the worker mid-investigation, restarts it, and shows that no completed model call ran again. |

Demos use scripted models by default; `-Live` uses real models and costs money.
