# Configuration

This page lists every configuration key that the AppHost, the API and the worker read, plus the per-investigation
settings sent with a request. Keys use the .NET configuration syntax (`Vigil:Models:Mode`). As environment variables,
replace `:` with `__` (`Vigil__Models__Mode`). Secrets are described by name only; never commit a value for them.

Sources follow the .NET host defaults: `appsettings.json`, `appsettings.<Environment>.json`, user secrets (AppHost),
environment variables and command-line arguments. In `aspire run` and `aspire deploy` the AppHost sets several keys on
the API and the worker; those are marked "set by the AppHost".

## Summary

| Key | Read by | Default |
| --- | --- | --- |
| `TEMPORAL_ADDRESS` | API, worker | `localhost:7233` |
| `TEMPORAL_NAMESPACE` | API, worker | `default` |
| `ConnectionStrings:vigildb` | API, worker | none (required unless the worker runs in memory) |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | API, worker | unset (no OTLP export) |
| `Vigil:TaskQueue` | API, worker | `vigil-investigations` |
| `Vigil:Auth:Mode` | API | `Dev` in Development and Testing, otherwise `None` |
| `Vigil:Auth:DevUser` | API | `dev-analyst@vigil.local` |
| `Vigil:Auth:DevRoles` | API | `analyst` |
| `Vigil:Stream:HeartbeatSeconds` | API | `15` |
| `AllowedHosts` | API | `localhost;127.0.0.1;[::1]` (appsettings.json) |
| `Vigil:Persistence:Mode` | worker | PostgreSQL |
| `Vigil:Database:ApiPassword` | worker | unset |
| `Vigil:Agents:Placement:<agent>` | worker | catalog placement |
| `Vigil:Models:Mode` | worker | `Scripted` |
| `Vigil:Models:Scripted:DelayMs` | worker, AppHost | `0` |
| `Vigil:Models:Scripted:SpyFile` | worker | unset |
| `Vigil:Models:Aliases:<alias>` | worker | none (required in `Live`) |
| `Vigil:Models:Providers:<provider>:*` | worker | none |
| `Vigil:Models:Embeddings` | worker | none (required in `Live`) |
| `Vigil:Models:RateLimit:*` | worker | no limit |
| `Vigil:Models:Pricing:*` | worker | price table in the worker's appsettings.json |
| `Vigil:Memory:CaseRetentionDays` | worker | `365` |
| `Vigil:Memory:LessonReviewAfterDays` | worker | `90` |
| `Vigil:Worker:Deployment:Name` | worker | `vigil` |
| `Vigil:Worker:Deployment:BuildId` | worker | unset (unversioned) |
| `Vigil:Temporal:PublishUi` | AppHost | off |
| `Parameters:api-db-password` | AppHost | generated |

## Shared by the API and the worker

| Key | Meaning |
| --- | --- |
| `TEMPORAL_ADDRESS` | Temporal frontend `host:port`. Set by the AppHost from the Temporal container's gRPC endpoint. Default `localhost:7233`. |
| `TEMPORAL_NAMESPACE` | Temporal namespace. Set by the AppHost to `default`. Default `default`. |
| `ConnectionStrings:vigildb` | PostgreSQL connection string, read by `Aspire.Npgsql` ([InfrastructureExtensions.cs](../../src/Vigil.Infrastructure/InfrastructureExtensions.cs)). The AppHost gives the worker the default connection (the PostgreSQL superuser) and the API a connection as the read-only login `vigil_api`. |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | When set, traces, metrics and logs are exported over OTLP ([ServiceDefaultsExtensions.cs](../../src/Vigil.ServiceDefaults/ServiceDefaultsExtensions.cs)). Set by Aspire. |
| `Vigil:TaskQueue` | The workflow task queue. The API starts workflows on it; the worker polls it. Model calls use `<queue>-models` ([TaskQueues.cs](../../src/Vigil.Contracts/TaskQueues.cs)). Default `vigil-investigations`. The API and the worker must agree. |

Sources: [TemporalDefaultsExtensions.cs](../../src/Vigil.ServiceDefaults/TemporalDefaultsExtensions.cs),
[InvestigationCommands.cs](../../src/Vigil.Api/Investigations/InvestigationCommands.cs),
[MemoryEndpoints.cs](../../src/Vigil.Api/Memory/MemoryEndpoints.cs), [Program.cs (worker)](../../src/Vigil.Worker/Program.cs).

The host environment (`ASPNETCORE_ENVIRONMENT` or `DOTNET_ENVIRONMENT`) also changes API behavior. Only
`Development` and `Testing` default to the development identity, serve `/openapi/v1.json` and accept
`settings.requireReview = false`. Only `Testing` lets a request choose its identity with the `X-Vigil-User` and
`X-Vigil-Roles` headers.

## API

| Key | Meaning |
| --- | --- |
| `Vigil:Auth:Mode` | `Dev`: every request is one fixed local identity. Any other value: nobody is authenticated, so every protected endpoint answers 401. Default `Dev` in the `Development` and `Testing` environments, otherwise `None`. Set to `Dev` by the AppHost. |
| `Vigil:Auth:DevUser` | The user name of the development identity, recorded as the actor of human decisions. Must be 1 to 256 characters with no control characters; an invalid value stops the API at startup. Default `dev-analyst@vigil.local`. |
| `Vigil:Auth:DevRoles` | Comma-separated roles of the development identity: `analyst` (create investigations, decide) and `lead` (curate memory). Default `analyst`. The AppHost sets `analyst,lead` in `aspire run` and `analyst` in a Docker deployment. |
| `Vigil:Stream:HeartbeatSeconds` | Seconds between heartbeats on the event stream ([EventFeed.cs](../../src/Vigil.Api/Investigations/EventFeed.cs)). Default `15`. |
| `AllowedHosts` | Host filtering. A request for another host name is answered 400. Set in [appsettings.json](../../src/Vigil.Api/appsettings.json). |

Source: [DevAuthentication.cs](../../src/Vigil.Api/Auth/DevAuthentication.cs). Policies and roles are described in
[api.md](api.md). See [ADR-014](../adr/0014-security-review-and-fixes.md).

## Worker

### Persistence and startup

| Key | Meaning |
| --- | --- |
| `Vigil:Persistence:Mode` | `InMemory` (case-insensitive) keeps every store in process memory; no database is used or migrated. Any other value or unset: PostgreSQL through `ConnectionStrings:vigildb`. |

At startup, before it polls, the worker checks that the database has every migration of its build (it refuses to start
otherwise) and publishes the agent catalog ([StartupTasks.cs](../../src/Vigil.Worker/StartupTasks.cs)). The worker never
migrates: the migration job does (see [ADR-016](../adr/0016-database-migrations-as-a-one-shot-job.md)).

### Migration job

`Vigil.MigrationService` applies the migrations and exits: 0 when the database is up to date, 1 on failure. It reads
`ConnectionStrings:vigildb` and:

| Key | Meaning |
| --- | --- |
| `Vigil:Database:ApiPassword` | **Secret.** When set, the job creates or updates the API's read-only database login `vigil_api` with this password after migrating ([Program.cs](../../src/Vigil.MigrationService/Program.cs), [ApiDatabaseRole.cs](../../src/Vigil.Infrastructure/Persistence/ApiDatabaseRole.cs)). Set by the AppHost from the `api-db-password` parameter. |

Run it once per deployment, before any worker or API replica; a second run changes nothing.

### Agents

| Key | Meaning |
| --- | --- |
| `Vigil:Agents:Placement:<agent>` | Overrides an agent's placement: `InWorkflow` or `ChildWorkflow` (case-insensitive). The agent must be in the catalog. Example: `Vigil:Agents:Placement:threat_intel = InWorkflow`. See [agents.md](agents.md). |

### Models

Source: [ModelClientRegistry.cs](../../src/Vigil.Worker/Models/ModelClientRegistry.cs).

| Key | Meaning |
| --- | --- |
| `Vigil:Models:Mode` | `Scripted` (default): deterministic scripts for the built-in scenarios, no credentials. `Live`: real models through OpenAI-compatible providers. Any other value stops the worker at startup. Case-insensitive. |
| `Vigil:Models:Scripted:DelayMs` | Milliseconds of delay per scripted model call. Default `0`. Only in `Scripted` mode. |
| `Vigil:Models:Scripted:SpyFile` | When set, the worker appends one JSON line per model call (process, agent, workflow id, activity id, attempt) to this file ([ActivitySpyChatClient.cs](../../src/Vigil.Worker/Models/ActivitySpyChatClient.cs)). Test instrumentation. |
| `Vigil:Models:Aliases:manager` | `<provider>:<model>` for the `manager` alias. Required in `Live`. |
| `Vigil:Models:Aliases:specialist` | `<provider>:<model>` for the `specialist` alias. Required in `Live`. |
| `Vigil:Models:Aliases:subagent` | `<provider>:<model>` for the `subagent` alias. Required in `Live`. |
| `Vigil:Models:Providers:<provider>:Endpoint` | Base URL of an OpenAI-compatible API (OpenAI, the Azure OpenAI v1 endpoint, Ollama's `/v1`, a LiteLLM proxy). Unset: the OpenAI client's default endpoint. |
| `Vigil:Models:Providers:<provider>:ApiKey` | **Secret.** The API key. Keep it in user secrets or the environment. |
| `Vigil:Models:Providers:<provider>:ApiKeyEnvironmentVariable` | The name of an environment variable that holds the key. Used when `ApiKey` is empty, so committed configuration never holds a key. |
| `Vigil:Models:Embeddings` | `<provider>:<model>` of the memory embedding model in `Live` mode, on a configured provider (for example `main:text-embedding-3-large`). Required in `Live`. In `Scripted` mode a deterministic hashing generator (`vigil-hashing-v1`) is used. Source: [MemoryEmbeddings.cs](../../src/Vigil.Worker/Models/MemoryEmbeddings.cs). |

The `<provider>` in an alias binding names a section under `Vigil:Models:Providers`. A binding without a provider or
model part, or a provider with no key, stops the worker at startup. Provider clients have retries turned off: Temporal
retries the model activity. At startup the worker builds every client and refuses one that contains a
`FunctionInvokingChatClient`. Memory embeddings are requested with 1,024 dimensions; a model that returns another size
fails the memory write.

Example (environment variables, as the demo scripts set them):

```text
Vigil__Models__Mode=Live
Vigil__Models__Providers__main__Endpoint=https://api.openai.com/v1
Vigil__Models__Providers__main__ApiKeyEnvironmentVariable=OPENAI_API_KEY
Vigil__Models__Aliases__manager=main:gpt-5.4-2026-03-05
Vigil__Models__Aliases__specialist=main:gpt-5.4-2026-03-05
Vigil__Models__Aliases__subagent=main:gpt-5.4-2026-03-05
Vigil__Models__Embeddings=main:text-embedding-3-large
```

### Model rate limits

Source: [ModelCallLimitsConfiguration.cs](../../src/Vigil.Worker/Models/ModelCallLimitsConfiguration.cs),
[VigilWorkers.cs](../../src/Vigil.Orchestration/VigilWorkers.cs). See
[ADR-007](../adr/0007-model-call-queue-and-rate-limit.md) and [ADR-009](../adr/0009-poller-autoscaling.md).

| Key | Meaning |
| --- | --- |
| `Vigil:Models:RateLimit:CallsPerSecond` | Model calls per second for the whole model task queue, across all workers. Enforced by the Temporal server (`MaxTaskQueueActivitiesPerSecond`). Must be positive. Unset: no limit. |
| `Vigil:Models:RateLimit:MaxConcurrentCalls` | Model calls running at once in one worker (`MaxConcurrentActivities`). Must be a positive integer. Unset: no limit. |

Size both from the provider's quota. A zero or negative value stops the worker at startup. The model worker uses
poller autoscaling.

### Model pricing

Source: [ModelPricing.cs](../../src/Vigil.Worker/Models/ModelPricing.cs). See
[ADR-010](../adr/0010-model-usage-and-cost.md).

| Key | Meaning |
| --- | --- |
| `Vigil:Models:Pricing:Version` | Version of the price table. Recorded with every cost. Required when any model is priced. |
| `Vigil:Models:Pricing:Currency` | ISO 4217 code (3 letters). Required when any model is priced. |
| `Vigil:Models:Pricing:Models:<n>:Match` | Regular expression matched against the served model id. Required. |
| `Vigil:Models:Pricing:Models:<n>:InputPerMillion` | Price per million input tokens. Number, not negative. |
| `Vigil:Models:Pricing:Models:<n>:CachedInputPerMillion` | Price per million cached input tokens. Number, not negative. |
| `Vigil:Models:Pricing:Models:<n>:OutputPerMillion` | Price per million output tokens. Number, not negative. |

The cost of a call is `(input - cached) × input price + cached × cached price + output × output price`, divided by one
million. A call to a model that no entry matches, or a call without usage, is recorded unpriced, never as free. The
worker's [appsettings.json](../../src/Vigil.Worker/appsettings.json) ships one entry. A `Live` worker with no price table
logs a warning at startup.

### Memory

Source: [MemoryEmbeddings.cs](../../src/Vigil.Worker/Models/MemoryEmbeddings.cs),
[MemoryServices.cs](../../src/Vigil.Orchestration/Memory/MemoryServices.cs). See
[ADR-012](../adr/0012-persistent-memory.md).

| Key | Meaning |
| --- | --- |
| `Vigil:Memory:CaseRetentionDays` | Days an incident case is kept after its decision; sets the case's expiry. Number of days. Default 365. |
| `Vigil:Memory:LessonReviewAfterDays` | Days after which a lesson should be reviewed by a person. Lessons do not expire. Default 90. |

These values are fixed in code and have no configuration key: embedding dimensions (1,024), the most characters of a
text that are embedded (4,000), the context broker's memory lookup timeout (10 s), and the `search_memory` result limit
(5).

### Worker versioning

Source: [VigilDeploymentConfiguration.cs](../../src/Vigil.Worker/VigilDeploymentConfiguration.cs). See
[ADR-008](../adr/0008-worker-versioning.md) and [worker-version.ps1](../../scripts/worker-version.ps1).

| Key | Meaning |
| --- | --- |
| `Vigil:Worker:Deployment:BuildId` | When set, both workers run as this version of a Temporal Worker Deployment, with Pinned as the default versioning behavior. Unset: unversioned workers. |
| `Vigil:Worker:Deployment:Name` | The deployment name. Must not be empty or contain `.`. Default `vigil`. Used only with a build id. |

## AppHost

Source: [AppHost.cs](../../src/Vigil.AppHost/AppHost.cs), [TemporalResources.cs](../../src/Vigil.AppHost/TemporalResources.cs).

| Key | Meaning |
| --- | --- |
| `Vigil:Temporal:PublishUi` | `true` (case-insensitive) starts the Temporal dev server with its Web UI and publishes the UI endpoint (container port 8233). Any other value or unset: the server runs headless. The dev server's UI has no authentication. Applies to `aspire run` and `aspire deploy`. |
| `Vigil:Models:Scripted:DelayMs` | When set, passed to the worker as `Vigil__Models__Scripted__DelayMs`. |
| `Vigil:Deploy:Replicas:worker`, `Vigil:Deploy:Replicas:api` | Docker deployment only: the number of identical containers of the worker or the API (`deploy.replicas` in the Compose file, [ComposeReplicas.cs](../../src/Vigil.AppHost/ComposeReplicas.cs)); unset means one. Each API replica publishes its own random loopback port. Any other service name, or a count below 1, stops the AppHost. Example: `$env:Vigil__Deploy__Replicas__worker = 3; aspire deploy`. See [ADR-017](../adr/0017-running-several-replicas.md). |
| `Parameters:api-db-password` | **Secret.** Password of the API's read-only database login. Generated when not set (at least 24 characters, no special characters) and persisted. Passed to the migration job as `Vigil__Database__ApiPassword` and used in the API's connection string. |

What the AppHost sets on the services:

| Service | Settings |
| --- | --- |
| Migrations | `ConnectionStrings:vigildb` (superuser), `Vigil__Database__ApiPassword`; waits until PostgreSQL is healthy |
| Worker | `TEMPORAL_ADDRESS`, `TEMPORAL_NAMESPACE`, `ConnectionStrings:vigildb` (superuser), optionally `Vigil__Models__Scripted__DelayMs`; starts after the migration job completed |
| API | `TEMPORAL_ADDRESS`, `TEMPORAL_NAMESPACE`, `ConnectionStrings__vigildb` (login `vigil_api`), `Vigil__Auth__Mode=Dev`, `Vigil__Auth__DevRoles` (`analyst,lead` in `aspire run`, `analyst` in a Docker deployment); starts after the migration job completed |
| UI | `API_HTTPS` / `API_HTTP` (the Vite dev server proxies `/api` there; see [vite.config.ts](../../web/vigil-ui/vite.config.ts)) |
| PostgreSQL | Image `pgvector/pgvector:0.8.7-pg18`; in a Docker deployment `POSTGRES_DB=vigildb` |
| Temporal | Image `temporalio/temporal:1.10.1`, namespace `default`, gRPC on container port 7233 |

In a Docker deployment every published port is bound to `127.0.0.1` ([LoopbackPorts.cs](../../src/Vigil.AppHost/LoopbackPorts.cs)).

## Investigation settings

Each investigation has its own budgets and limits: the record
[`InvestigationSettings`](../../src/Vigil.Contracts/Agents/AgentRuns.cs). A client sends them as the optional `settings`
object of `POST /api/investigations` ([api.md](api.md)); omitted fields take their defaults. Over HTTP the names are
camelCase and durations are `TimeSpan` strings such as `04:00:00` or `1.00:00:00`.

| Setting | Meaning | Default | Allowed range |
| --- | --- | --- | --- |
| `tokenBudget` | Tokens all agents together may spend. | 400,000 | 1 to 2,000,000 |
| `modelCallBudget` | Model calls all agents together may make. | 200 | 1 to 500 |
| `maxTasksPerAgent` | Delegations per specialist; also the cap on each sub-agent's runs in a specialist's workflow. | 3 | 1 to 10 |
| `maxRounds` | Manager rounds per review cycle before the run stops without a report. | 6 | 1 to 20 |
| `continueAsNewAfterEvents` | Continue-as-new once the workflow history exceeds this many events. `0`: only when Temporal suggests it. | 0 | 0 to 50,000 |
| `managerIterationsPerRound` | Overrides the manager's model-call cap per round. `null`: the catalog value (10). | null | null, or 1 to 50 |
| `requireReview` | Wait for the analyst's review of the report before closing. | true | `false` is accepted only in the `Development` and `Testing` environments |
| `humanSla` | Response SLA of a human task (approval, question, review). Past it the task is escalated. | 4 hours | 1 minute to 7 days |
| `informationTimeout` | How long the manager waits for an answer before it continues without one. | 24 hours | 1 minute to 7 days |
| `maxReviewCycles` | How often the analyst may send the report back for more investigation. | 3 | 0 to 5 |

The ranges are defined in [InvestigationLimits.cs](../../src/Vigil.Contracts/Agents/InvestigationLimits.cs). The API
refuses a request outside them with a validation problem keyed `settings.<name>`. The workflow clamps the settings into
the same ranges again, because a workflow can also be started directly through Temporal. See
[ADR-014](../adr/0014-security-review-and-fixes.md) and [ADR-004](../adr/0004-human-in-the-loop.md).

An investigation's memory scope (`MemoryScope` on
[`InvestigationRequest`](../../src/Vigil.Contracts/Agents/AgentRuns.cs)) defaults to `default`. The HTTP API does not set
it.
