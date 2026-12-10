# Vigil — Solution Architecture

> Status: **Design v1.0** · Date: 2026-12-03 · Decisions are recorded in [ADRs](adr/).

Vigil is a multi-agent AI SOC investigation platform built to show **how to write a durable, observable, multi-agent system in modern .NET/C#**. Cybersecurity investigation is the first domain; the orchestration core is domain-agnostic.

---

## 1. Architectural drivers

| # | Driver | What it forces in the design |
|---|---|---|
| D1 | An agent interrupted mid-execution must **resume exactly where it stopped** (proven earlier in `durable-agents`), not from a coarse checkpoint | Event-sourced durable execution with per-LLM-call and per-tool-call granularity |
| D2 | Manager → specialists → sub-agents, **parallel** execution, **dynamic** replanning, conflict resolution | Explicit, typed investigation state; agent-driven delegation with parallel tool calls; bounded loop with guardrails |
| D3 | **Selective context** per agent, shared artifacts, inspectable context over time | A Context Broker that builds per-agent context packets under access rules and persists every packet |
| D4 | **Human-in-the-loop** approvals that can wait hours or days | Durable waits with no worker held; validated human commands |
| D5 | **Full observability + replay** of every delegation, message, tool call and context transfer | Append-only investigation event log as the source for the UI, plus OpenTelemetry for operators |
| D6 | Security boundaries: read-only tools, untrusted data, provenance, least privilege | Per-agent tool allowlists, approval-gated actions, prompt-injection containment, evidence hashing |
| D7 | Built on **Microsoft agent frameworks** and **Temporal**, a state-of-the-art .NET showcase | Microsoft Agent Framework (MAF) for agents, Temporal for durability, .NET 11/C# 15, Aspire 17 |

---

## 2. Key decisions (summary)

Each decision considered several options and was made on cited facts. Decisions marked **ADR** have a full Architecture Decision Record in `docs/adr/`.

| # | Decision | Chosen | Alternatives considered | Deciding facts |
|---|---|---|---|---|
| 1 | Agent framework | **Microsoft Agent Framework (.NET) 1.28.x** (`Microsoft.Agents.AI`) | Semantic Kernel Agents, AutoGen, raw `IChatClient` | MAF GA 1.0.0 on 2026-04-02, weekly minors; SK and AutoGen are in maintenance mode with official migration guides to MAF |
| 2 | Durability engine | **Temporal** (dev server container in Docker Desktop; OSS self-host or Temporal Cloud only if ever run beyond local) | MAF Durable Task extension + Durable Task Scheduler (DTS); Dapr Workflow; MAF workflow checkpointing | Temporal gives event-sourced replay, automatic recovery, mature versioning, time-skipping and replay testing, and is cloud-agnostic (MIT). DTS integration is GA (2026-11-09) but state lives only in Azure DTS, with 30/90-day history retention. MAF checkpointing is "manual" recovery, needs identical topology, and its .NET durable stores are file-based or Cosmos (preview) only. |
| 3 | **How MAF agents run on Temporal (ADR-001)** | **Temporal's intended design, used directly:** Temporal's official `Temporalio.Extensions.MicrosoftAgentFramework` plugin; agents are `TemporalAgent`s built inside workflows. No Vigil runner abstraction and no hand-rolled loop. | (A) hand-rolled durable-agents port; (B) whole `ChatClientAgent.RunAsync` in one activity; (D) community `temporal-dotnet-agents`; (E) MAF Durable Task extension + DTS | This is the pattern of every Temporal AI integration (OpenAI Agents SDK GA, Google ADK GA in Go, DeepAgents preview): the framework's own loop runs in the workflow; every model call is the `InvokeModel` activity; I/O tools are activities (`ActivityAsTool`); approvals via `ApprovalRequiredAIFunction` + Query/Update; Continue-As-New via session serialization; `RunAsync<T>` for structured output; `FakeChatClient` for tests. It is **0.0.1 pre-release (2026-11-17)**. Mitigation: exact pin; the plugin is MIT, small and nightly-tested against the newest MAF, so it can be forked if it stalls. (A) duplicates the plugin. (B) re-runs all LLM and tool calls after a crash, which fails D1. (D) is stale on NuGet (0.14.2, 2026-08-29) and has no streaming. (E) brings Azure lock-in. |
| 4 | Orchestration style (ADR-001) | **The SOC Manager is a `TemporalAgent` with tools** (Temporal's agent-as-tool pattern). It delegates on its own; **explicit investigation state** lives in typed workflow fields changed only through deterministic in-workflow state tools; guardrails are enforced in those tools. | Workflow-coded phase machine where the LLM only returns plans ("LLM proposes, workflow disposes"); MAF Handoff, Group Chat, Magentic; MAF graph Workflows | Temporal-native: delegation, parallelism (concurrent tool calls → `Workflow.WhenAllAsync`) and re-planning come from the agent loop, not custom orchestration code. It still meets the requirement of explicit workflow state through typed state, not transcript. The phase machine needs more custom code for the same outcome. Magentic is experimental in .NET (MAAIW001). Handoff broadcasts full context, which violates selective context. The plugin does not support MAF Workflows/orchestrations inside Temporal workflows. |
| 5 | Agent topology | **Temporal's way plus one Vigil addition.** Sub-agents are `TemporalAgent`s *inside their parent's workflow*, called as tools (Temporal's documented agent-as-tool). **Specialists are child workflows**, started by a Vigil `DelegateToAgentFunction` tool that the manager agent calls on its own. | Everything in one workflow (Temporal's default); every agent a child workflow | One history holds every agent's model calls (each records that agent's full transcript), and history is capped at 50 MB / 51,200 events (warning at 10 MB). Seven specialists plus about ten sub-agents in one workflow risks the cap. Child workflows partition history, give each specialist its own timeline in Temporal UI, and allow independent cancellation and timeouts. Small sub-agents stay in-workflow because they add little history. **ADR-001 measures history size**; if a single workflow stays well under limits, specialists collapse into it. |
| 6 | Runtime / language | **.NET 11 (net11.0) + C# 15**, fallback net10.0 | .NET 10 LTS | Both reach end of support on 2028-11-14 (STS is now 24 months), so LTS no longer outlives 11. C# 15 unions and `closed` hierarchies suit agent results and messages. EF Core 11 / Npgsql 11.0.0 need net11; pgvector EF works on EF 11. Risk: the Temporal MAF plugin is tested only on net8/net10, so Vigil's local quality-gate replay tests cover net11. |
| 7 | Local orchestration and runtime | **Aspire 17.0.0** AppHost on **Docker Desktop**: `aspire run` (dev: infra in containers, services as processes) and `aspire deploy` to an `AddDockerComposeEnvironment` (everything containerized, Compose files generated) | Hand-written docker-compose | One model for both modes (aspire.dev *Deploy to Docker Compose*: generates compose files, builds images, runs on Docker or Podman). One-command dev, OTel dashboard with GenAI view, `DistributedApplicationTestingBuilder` for end-to-end tests. No official Temporal integration exists. Temporal runs as a plain `temporalio/temporal` dev-server container with a gRPC health check (`TemporalResources.cs`); the community `TemporalCommunity.Aspire.Hosting` 0.5.4 was dropped early (no Compose publishing, about 80 s start stall). |
| 8 | Persistence | **PostgreSQL 18** + **EF Core 11** (Npgsql 11.0.0), pgvector (`Pgvector.EntityFrameworkCore` 0.3.0) | Marten event store; Cosmos DB | One store for domain, event log and vectors. The event log is a simple append-only table, so the extra Marten dependency isn't needed. |
| 9 | Live UI transport (ADR-003) | **Server-Sent Events** (`TypedResults.ServerSentEvents`) over a **persisted, sequenced event log**; `Last-Event-ID` gives resume **and** replay. Commands are REST. | SignalR; AG-UI; Temporal Workflow Streams | One mechanism serves live view, reconnect and replay. AG-UI .NET hosting is preview and single-agent-per-stream. Workflow Streams are experimental (wire format may change); kept for optional token streaming. |
| 10 | Frontend | **React 19.3 + Vite 8 SPA**, TypeScript, TanStack Query/Router, shadcn/ui + Tailwind v4, **@xyflow/react 13 + elkjs** | Next.js 16 (RSC); Blazor (.NET 11) | Dashboard-heavy internal app with a separate .NET backend, so server components bring no benefit and add a Node tier (CVE-2025-55182 "React2Shell" hit the RSC layer). Blazor lacks a React Flow-class graph library without JS interop. |
| 11 | LLM access | **`IChatClient` everywhere** (Microsoft.Extensions.AI 11.x); logical model names resolved on the worker | Provider SDK calls in agent code | Provider-agnostic: Azure OpenAI/Foundry, OpenAI (2.15), Anthropic (official SDK 13.x, MAF.Anthropic stable), Ollama (local). The official plugin expects the workflow to carry only a model *name*. |
| 12 | Testing | xUnit v3 (MTP v2), AwesomeAssertions, CsCheck (property-based), in-house JSON snapshots, Testcontainers, Temporal `WorkflowEnvironment` + replayer, Aspire testing, MEAI.Evaluation, Vitest browser mode, Playwright 1.65 | TUnit, MSTest 4; FluentAssertions 8; Verify; FsCheck | FluentAssertions 8+ is commercial, so AwesomeAssertions (Apache-2.0 fork). Verify 33.x requires a sponsorship licence declaration, so snapshots are a small in-house helper. CsCheck is native C# with no dependencies (FsCheck needs FSharp.Core). Playwright component testing is frozen, so Vitest browser mode. |
| 13 | In-process messaging | Plain handlers / minimal APIs, **no MediatR / MassTransit / AutoMapper** | MediatR, MassTransit 9, AutoMapper | All three moved to commercial licences (2025–2026); Temporal is already the durable bus. |
| 14 | Human in the loop (ADR-004) | **Approval-gated proposal tools** (`ApprovalRequiredAIFunction`, the plugin's approval contract) plus **validated Updates** (`DecideAction`, `ProvideInformation`, `SubmitReview`) on the investigation workflow; durable waits with SLA escalation; Update-with-Start for idempotent creation | Signals; approval wait hand-written inside a tool; a hard-coded containment step | Validators reject before anything is recorded (an Update, unlike a Signal, can be refused and returns a receipt); the plugin binds each approval to the call the human saw; waits hold no worker and survive restarts (measured, ADR-004) |
| 15 | Schema migrations (ADR-016) | **A one-shot migration job** (`Vigil.MigrationService`) before any worker or API replica; replicas wait for it to complete and never migrate | Every worker migrating at startup under EF Core's lock; a session advisory lock around it; the prerelease Aspire `AddEFMigrations` | EF Core 11 with Npgsql 11 applies a migration twice when several processes migrate at once (dotnet/efcore#39824, fixed only in EF Core 12 preview); Microsoft's EF Core guidance: run migrations as a one-shot deployment job, not from every replica |
| 16 | Replicas (ADR-017) | **Several identical worker and API replicas**; Docker sets the counts as `deploy.replicas` (`Vigil:Deploy:Replicas`) | A single worker and API; Aspire `WithReplicas`; `docker compose --scale` | Temporal: any worker takes any task of its queue, a dead worker's sticky tasks return to the queue after 5 s, and the queue-wide rate limit holds for all workers. Aspire's Compose publisher ignores `WithReplicas`. Tested in process, with worker processes (one killed mid-run) and in Docker (a worker container killed) |

---

## 3. System context

```mermaid
flowchart LR
  Analyst([SOC analyst]) -->|HTTPS| UI[Vigil UI<br/>React SPA]
  UI -->|REST commands| API[Vigil.Api<br/>ASP.NET Core 11]
  API -->|SSE event stream| UI
  API -->|start / update / query| TS[(Temporal Server)]
  W[Vigil.Worker<br/>Temporal worker<br/>MAF agents + tools] <-->|poll task queues| TS
  W -->|IChatClient| LLM[(LLM providers<br/>Azure OpenAI / Anthropic / OpenAI / Ollama)]
  W -->|read-only tools| SYN[(Synthetic telemetry<br/>scenario datasets)]
  W --> PG[(PostgreSQL 18<br/>domain · event log · artifacts · pgvector)]
  API --> PG
  W & API -->|OTLP| OTEL[Aspire dashboard / OTel backend]
```

**Thin client principle (kept from durable-agents):** the API knows workflow *types and task queues* only. Agent prompts, tools, model bindings and credentials live **only on the worker**.

---

## 4. Logical architecture & solution layout

```
vigil/
├─ Vigil.slnx
├─ Directory.Build.props          # net11.0, C# 15, nullable, TreatWarningsAsErrors, analyzers
├─ Directory.Packages.props       # Central Package Management, pinned versions
├─ global.json                    # SDK pin (11.0.x)
├─ src/
│  ├─ Vigil.AppHost/          # Aspire 17: Postgres, Temporal dev server, API, Worker, UI
│  ├─ Vigil.ServiceDefaults/  # OTel, health, resilience, service discovery
│  ├─ Vigil.Domain/           # Investigation, Task, Finding, Evidence, AgentMessage, policies (no infra deps)
│  ├─ Vigil.Contracts/        # Temporal workflow/activity I/O records, event schema (stable, versioned)
│  ├─ Vigil.Agents/           # Agent catalog: definitions, prompts, output schemas, tool sets (MAF + MEAI)
│  ├─ Vigil.Orchestration/    # Temporal workflows, AgentFactory, AgentAsTool/DelegateToAgent functions, activities, interceptors
│  ├─ Vigil.Infrastructure/   # EF Core 11, event store, artifact store, context broker, memory (pgvector)
│  ├─ Vigil.Simulation/       # Synthetic telemetry scenarios + read-only tool backends
│  ├─ Vigil.Api/              # Minimal APIs, OpenAPI 3.2, SSE, Temporal client
│  └─ Vigil.Worker/           # Generic Host: Temporal worker, MAF plugin, chat-client registry
├─ web/vigil-ui/              # React 19 + Vite 8 SPA
├─ tests/
│  ├─ Vigil.Domain.Tests/
│  ├─ Vigil.Agents.Tests/            # scripted IChatClient, schema and prompt snapshot tests
│  ├─ Vigil.Orchestration.Tests/     # Temporal WorkflowEnvironment, replay, chaos
│  ├─ Vigil.Infrastructure.Tests/    # Testcontainers Postgres
│  ├─ Vigil.Api.Tests/               # WebApplicationFactory, SSE resume, OpenAPI snapshot
│  ├─ Vigil.EndToEnd.Tests/          # Aspire DistributedApplicationTestingBuilder
│  ├─ Vigil.Evals/                   # Microsoft.Extensions.AI.Evaluation (real models, opt-in), the live red team
│  └─ Vigil.Architecture.Tests/      # dependency rules
└─ docs/  (architecture, adr/, api/openapi.json)
```

**Dependency rule:** `Domain` and `Contracts` are leaves (`Contracts` is BCL-only: Temporal payloads are plain records) ← `Agents` ← `Orchestration` ← `Worker`; `Simulation` depends only on the leaves; `Infrastructure` implements the persistence ports declared in `Contracts` (not in `Orchestration`, which the API must never reach). `Api` references `Contracts` + `Infrastructure` (read side) + `ServiceDefaults` only. It **never** references `Agents` or `Orchestration`, even transitively (keeps prompts and tools off the API: thin client). This is enforced by `Vigil.Architecture.Tests` (project graph from the `.csproj` files, plus ArchUnitNET type rules and assembly references).

---

## 5. Durable agent execution (the core proof)

### 5.1 Granularity of durability (why this beats checkpointing)

Every non-deterministic step is a Temporal activity whose result is recorded in the workflow's event history:

| Step | Temporal primitive | On crash/restart |
|---|---|---|
| LLM call (one model turn) | `MicrosoftAgentFramework.InvokeModel` activity (official plugin) | Completed calls are **not** re-sent; result replayed from history |
| I/O tool call (read telemetry, read artifacts, search memory) | Activity via `ActivityAsTool.Create(...)` with per-tool timeout/retry | Completed tools are not re-run |
| Deterministic tool (state tools, routing, ordering) | `AIFunction` executed inside the workflow | Re-executed deterministically during replay |
| Sub-agent call | Nested `TemporalAgent` in the same workflow (agent-as-tool) | Its model calls are activities of the parent workflow; resumes like the parent |
| Specialist delegation | Child workflow `SpecialistWorkflow`, started by the `DelegateToAgentFunction` tool | Child continues independently; parent awaits its result |
| Context packet build / artifact write / event emit | Activities (idempotent, deterministic IDs) | Exactly-once *effect* via idempotency keys |
| Human decision | Workflow Update (validated) + `Workflow.WaitConditionAsync` with timer | No process held; survives restarts for days |

MAF checkpointing snapshots at superstep boundaries and needs manual resume with identical topology. Temporal replays the history and continues from the **exact** next command. A worker kill between two tool calls of the same agent loses nothing.

### 5.2 Temporal's intended design, used directly (ADR-001)

Vigil follows the design Temporal uses in every AI integration: **the framework's own agent loop runs inside a workflow we write; Temporal turns model calls and opted-in I/O tools into activities.** There is no Vigil runner abstraction and no hand-rolled loop. Workflows build agents with `TemporalAgent`:

```csharp
// Inside a workflow. AgentFactory is deterministic: it turns a pinned AgentDefinition into a TemporalAgent.
var agent = new TemporalAgent(definition.ModelAlias, new TemporalAgentOptions
{
    Name = definition.Name,
    ChatOptions = new ChatOptions
    {
        Instructions = definition.Instructions,
        Tools = [ ..ioTools /* ActivityAsTool */, ..stateTools /* in-workflow AIFunctions */, ..subAgentTools, ..delegationTools ],
    },
    AllowConcurrentInvocation = true,        // tool calls in one response run via Workflow.WhenAllAsync
    MaximumIterationsPerRun = definition.Budget.MaxModelCalls,
});
var result = await agent.RunAsync<SpecialistFindings>(taskMessage, session);
```

**What Vigil adds on top** (small, generic, written once in `Vigil.Orchestration`):

| Piece | What it is | Why |
|---|---|---|
| `AgentFactory` | Deterministic builder from a pinned `AgentDefinition` to a `TemporalAgent` with its tool set | One place enforces tool allowlists and budgets per agent |
| `AgentAsToolFunction : AIFunction` | Wraps a nested sub-agent's `TemporalAgent.RunAsync<T>` as a tool, in the same workflow | Temporal's documented agent-as-tool ("wrap `subAgent.RunAsync(...)` in an `AIFunction` of your own"), as a reusable class |
| `DelegateToAgentFunction : AIFunction` | A tool whose body awaits `Workflow.ExecuteChildWorkflowAsync(SpecialistWorkflow, task)` | Vigil's addition: specialists in child workflows (ADR-001, decision 5) |
| `SpecialistWorkflow` | Generic child workflow: resolves the definition, builds context, runs the specialist's `TemporalAgent` | Partitions history; own timeline in Temporal UI |

Both custom `AIFunction`s **subclass `AIFunction` and await with `ConfigureAwait(true)`**, exactly like the plugin's own `ActivityAsTool` (`Internal/ActivityFunction.cs`). They do not use `AIFunctionFactory.Create`, so continuations stay on the workflow scheduler. The plugin's agent loop awaits tools with `ConfigureAwait(true)` and runs concurrent calls through `Workflow.WhenAllAsync`. Starting a child workflow from a tool is not covered by the plugin's docs or tests, so **Vigil's delegation tests prove it** (ADR-001).

**The agent decides; no orchestration code calls child workflows.** The manager (or a specialist) chooses on its own when to delegate, to whom, with what task, and how many at once. Several delegation calls in one model response run in parallel.

**Hard rules inside workflows** (from the plugin README and Temporal .NET determinism docs):
- Run agents only through a `TemporalAgent`-typed reference. **Never** `ChatClientAgent`, `AsAIAgent()`, `BuildAIAgent()`, agent-level middleware (`AIAgentBuilder`, `DelegatingAIAgent`, `AsAIFunction()`, `OpenTelemetryAgent`) in workflow code: `ConfigureAwait(false)` inside them stalls the workflow. Function-level middleware (`DelegatingAIFunction`) and synchronous `AIContextProvider`s are supported (plugin *Middleware* sample).
- Use `Workflow.UtcNow`, `Workflow.NewGuid()`, `Workflow.Random`, `Workflow.DelayAsync`, `Workflow.WhenAllAsync`/`WhenAnyAsync`, `Temporalio.Workflows.Mutex/Semaphore`. No `Task.Run`, `ConfigureAwait(false)`, `DateTime.Now`, `HttpClient` or DB in workflows.
- Worker chat clients: **no `FunctionInvokingChatClient`** in the pipeline (the plugin rejects it), and provider SDK retries off (`maxRetries: 0`) so Temporal owns retries. Telemetry goes on the provider client (`UseOpenTelemetry()`), not on the agent.
- Context providers must complete synchronously, so database or memory lookups are I/O tools or a pre-run activity (Context Broker, §7), never a provider.
- No credentials in `AdditionalProperties` (recorded in history; the plugin fails the run if it sees credential-like headers).

### 5.3 Agent hierarchy at runtime

```
InvestigationWorkflow                         (1 per investigation)
└─ SOC Manager = TemporalAgent
   tools: delegate_to_<specialist> (DelegateToAgentFunction; each delegation records a task),
          get_investigation_state, record_conflict, resolve_conflict, add_open_question,
          submit_report (state tools, in-workflow), list_findings, get_evidence (ActivityAsTool);
          request_human_input, isolate_host / disable_account / block_ip (approval-gated proposals; ADR-004)
   │
   ├─ delegate_to_threat_intel ──► SpecialistWorkflow("ThreatIntel")        (child workflow)
   │                                └─ ThreatIntel = TemporalAgent
   │                                   tools: delegate_to_ioc_enrichment, delegate_to_reputation, delegate_to_threat_context
   │                                          (AgentAsToolFunction, nested TemporalAgents, same workflow)
   │                                          + read-only telemetry/intel tools (ActivityAsTool)
   ├─ delegate_to_endpoint  ──► SpecialistWorkflow("Endpoint")   + 3 nested sub-agents
   ├─ delegate_to_network   ──► SpecialistWorkflow("Network")
   ├─ delegate_to_identity  ──► SpecialistWorkflow("Identity")
   ├─ delegate_to_forensics ──► SpecialistWorkflow("Forensics")  + 3 nested sub-agents
   └─ delegate_to_risk      ──► SpecialistWorkflow("Risk")
```

```mermaid
sequenceDiagram
  participant MW as InvestigationWorkflow (Manager TemporalAgent)
  participant M as InvokeModel activity
  participant SW as SpecialistWorkflow (child)
  participant CB as BuildContext activity
  participant T as Tool activity
  MW->>M: manager turn
  M-->>MW: tool calls: delegate_to_identity, delegate_to_endpoint, delegate_to_network, delegate_to_threat_intel
  par concurrent tool calls (Workflow.WhenAllAsync)
    MW->>SW: DelegateToAgentFunction → ExecuteChildWorkflowAsync (one per specialist)
    SW->>CB: build context packet (access policy)
    loop specialist TemporalAgent loop
      SW->>M: model turn
      SW->>T: ActivityAsTool (read-only)
      SW->>SW: AgentAsToolFunction → nested sub-agent TemporalAgent
    end
    SW-->>MW: SpecialistFindings (structured, refs + summary)
  end
  MW->>M: manager turn with findings → record_conflict / delegate again (verification, enrichment) / resolve_conflict / submit_report
```

`SpecialistWorkflow` is **one generic workflow type** parameterized by agent name. At start it calls a `ResolveAgentDefinition` activity, so **the exact definition and prompt version used is recorded in workflow history**. Replay stays deterministic even if the catalog changes mid-investigation, and the audit shows which prompt produced which finding. The catalog source for the MVP is code (versioned prompt files reviewed in PRs), published read-only to Postgres for the Agent Explorer. Because resolution happens in an activity, the source can later move to a Postgres registry for runtime "custom agent creation" without touching workflows. It exposes the Query `GetStatus` (current step, delegations).

**What a sub-agent returns** is a structured result (findings, confidence, evidence refs, limitations), never raw telemetry. Every agent has its own isolated session, which is selective context (driver D3).

### 5.4 Long investigations

- **Continue-As-New** for the investigation workflow when `Workflow.ContinueAsNewSuggested` is set or history exceeds a threshold (`InvestigationSettings.ContinueAsNewAfterEvents`; Temporal warns at 10,240 events / 10 MB). It happens **between manager rounds** (the manager runs in bounded rounds on one session, below), never inside an agent run. The `InvestigationCarry` input holds the manager's session (`SerializeSessionAsync`/`DeserializeSessionAsync`), the pinned agent specs, a snapshot of the investigation state, the findings, the delegation counters and the review cycle; the next run restores them and continues with a prompt naming what is still missing. No approval request is ever pending at that point (a round ends only after its approvals are decided, and a question is answered inside its tool call), so the plugin's rule that an unanswered request fails the next run never bites; decided actions, questions, decisions and escalations travel in the state snapshot (ADR-004).
- **Claim-check** for evidence: payloads carry `EvidenceRef`/`ArtifactRef` plus short summaries, and full content stays in Postgres. A query that matches nothing is evidence too: the negative result is stored under a deterministic id (`ev-none-<tool>-<hash of the query>`) that the tool returns as `noMatchEvidence`, so "no logins from that IP" is a citable, grounded finding and an investigation without data can still end in a grounded `inconclusive` report. This keeps every model call well under the 2 MiB payload limit, since the plugin sends the agent's full transcript per call. Temporal External Storage (public preview in 1.22.0) is re-evaluated after GA.

### 5.5 Several replicas

The worker and the API run as several identical replicas (ADR-017). Any worker takes any task of the two task queues, so
an investigation moves between workers from one step to the next; its history, not a process, holds its state. The
event log, evidence and memory are in PostgreSQL, and every API instance streams every investigation (each listens for
notifications itself). A human decision is an Update whose id is the `Idempotency-Key`, so the same decision sent to two
API instances is applied once.

When a worker dies, its cached workflows continue elsewhere: a workflow task waiting on its sticky queue goes back to the
task queue after 5 s, an in-flight one after its 10 s timeout, and an activity it was running is retried after its
timeout. What it completed is replayed from history, never repeated. Before any replica starts, a one-shot job migrates
the database (ADR-016). The model-call rate is a queue-wide limit the server enforces for all workers together; the
concurrency cap is per worker. The Docker deployment sets the counts with `Vigil:Deploy:Replicas:worker` and `:api`.

---

## 6. Investigation orchestration (SOC Manager)

`InvestigationWorkflow` hosts the SOC Manager `TemporalAgent`. The workflow owns an **explicit, typed state**, not a chat transcript: the domain aggregate `Investigation` (`Vigil.Domain`: tasks, evidence, findings, conflicts, open questions, budget, report) wrapped by `InvestigationRuntime` (`Vigil.Orchestration/Investigations`). The agent can change it only through deterministic in-workflow **state tools** and the **delegation hooks** that `DelegateToAgentFunction`/`AgentAsToolFunction` call before and after every root-level delegation. Every command returns `Accepted` or `Rejected(reason)`; a rejection goes back to the model as a readable tool result (`{status: "rejected" | "refused", reason}`), so it corrects itself and nothing crashes.

| Manager tool | Kind | Effect and guardrail |
|---|---|---|
| `delegate_to_<specialist>(task)` | `DelegateToAgentFunction` (child workflow) | Before: refuses when the token or model-call budget is exhausted or the per-specialist cap (`MaxTasksPerAgent`) is reached; otherwise records a task. After: spends the child's usage, resolves cited evidence ids through the `Vigil.Evidence.Resolve` activity (hash-checked), keeps only findings grounded in recorded evidence, completes or fails the task, and returns the findings with their ids. An agent outside the allowlist has no tool at all ("function not found") |
| `get_investigation_state` | In-workflow state tool | Tasks, finding ids, conflicts, open questions, remaining budget and what the report still needs |
| `record_conflict(findingA, findingB, reason)`, `resolve_conflict(id, resolution \| unresolved)`, `add_open_question` | In-workflow state tools | Typed state updates plus buffered events |
| `list_findings`, `get_evidence` | `ActivityAsTool` | Read-only artifact tools (findings of this investigation; evidence content with an integrity flag) |
| `request_human_input(question)` | `RequestHumanInputFunction` (in-workflow, awaits an Update) | Records `info-n`, raises `INFORMATION_REQUEST`, waits durably for `ProvideInformation`; after `InformationTimeout` (24 h) returns `unanswered` and the manager continues |
| `isolate_host(host)`, `disable_account(account)`, `block_ip(ip)` (each with reason and evidence ids) | `ApprovalRequiredAIFunction` around `ResponseActionFunction` | Only proposes. Policy first: the target must have its entity's syntax and be the value of an entity field (`host`, `user`, `destinationIp`, `indicator`…) of cited, recorded evidence, else `ACTION_REFUSED`. Then a human decides (`DecideAction`); an approved call runs the simulated `Vigil.Actions.Execute` activity, and only if the domain recorded the approval (ADR-004) |
| `submit_report(summary, classification, confidence, keyEvidence)` | In-workflow state tool | **Refuses until** Forensics and Risk have completed work and every conflict is resolved or marked unresolved, and unless every key evidence id is recorded evidence. Phase ordering is enforced by guardrails, not hard-coded phases |

**Rounds.** The workflow runs the manager on one session in bounded rounds (`MaximumIterationsPerRun` per round, `MaxRounds` overall). After a round without an accepted report it prompts the manager with what is still missing (from the state) and, if the history is large, continues as new first (§5.4). A run that reaches `MaxRounds` ends without a report. Budgets, caps and round limits come from `InvestigationSettings` on the request.

- **Parallelism:** the manager emits several `delegate_to_*` calls in one response, and the plugin runs them together (`AllowConcurrentInvocation`, `Workflow.WhenAllAsync`). The instructions tell it to fan out independent domains (Identity, Endpoint, Network, Threat Intel) first.
- **Dynamic adaptation and conflicts:** the manager's loop *is* the re-planning loop. Insufficient evidence leads it to delegate enrichment again; contradictions are recorded with `record_conflict` and resolved by delegating verification. Bounds are `MaximumIterationsPerRun`, the token budget, and a delegation cap per specialist.
- **Human in the loop (ADR-004):** three validated Updates. `DecideAction(actionId, approve | reject, actor, reason)` answers a proposed action; the manager's run resumes with the approved calls executed and the rejected ones explained. `ProvideInformation(requestId, answer, actor)` answers a question. After an accepted report the workflow (not the agent) waits for `SubmitReview(accept | reject | request_more, actor, reason, instructions)`: `accept` and `reject` close the investigation with that disposition; `request_more` reopens it and runs another cycle of manager rounds on the same session with the analyst's instructions (`addEvidence` and `changeScope` fold into those instructions for the MVP). Validators call side-effect-free domain checks, so a bad decision is rejected before anything is recorded. Each human task has a response SLA (`HumanSla`, 4 h): a durable timer, then one `ESCALATION`; approvals and reviews never time out. Every decision is recorded with actor and reason in the domain and as a `HUMAN_DECISION` event. Creation is idempotent through Update-with-Start on the `Open` Update.
- **Queries:** `GetState` and `GetHumanTasks` (pending approvals, questions and reviews with SLA and escalation; for debugging and the Temporal UI); the product UI reads projections from the event log instead.

**Agent catalog (MVP):** SOC Manager · Threat Intelligence (→ IOC Enrichment, Reputation, Threat Context) · Endpoint (→ Process Events, Endpoint Timeline, Config Assessment) · Network · Identity · Forensics (→ Evidence Correlation, Timeline Reconstruction, Incident Summary) · Risk Assessment. Each definition declares role, instructions (versioned prompt file), tool allowlist, input context policy, output schema, model alias, budget, allowed sub-agents, and **placement** (`ChildWorkflow` for specialists, `InWorkflow` for sub-agents), which is configurable so measurements (ADR-001) can change it without code changes.

---

## 7. Context, memory and artifacts

| Context type | Implementation |
|---|---|
| Global context | `InvestigationState` header (id, alert, asset, scope, status, objectives), included in every packet |
| Agent context | `AgentDefinition` (role, instructions, tools), versioned in the catalog |
| Task context | `InvestigationTask` (description, input refs, expected schema, constraints, dependencies) |
| Shared artifacts | `artifacts` table: typed, immutable, versioned (`Finding`, `Timeline`, `IocEnrichment`, `RiskAssessment`, `Report`) with provenance |
| Short-term working memory | The agent's MAF session (serialized for Continue-As-New) |
| Persistent memory | `memory_items` + pgvector embeddings (`IEmbeddingGenerator`): incident cases and the lessons analysts teach, written only by human decisions, partitioned by scope ([ADR-012](adr/0012-persistent-memory.md)). Asset facts are deferred to a later version. |

**Context Broker** (`BuildContext` activity) produces a `ContextPacket` for each agent invocation:
1. Applies the agent's **context access policy** (declarative: which artifact types, which agents' findings, max tokens).
2. Selects and summarizes (deterministic projection first, LLM summarization only on overflow).
3. Wraps untrusted content in explicit data blocks with provenance (§10).
4. **Persists the packet** (hash, sources, token count) and emits `CONTEXT_TRANSFERRED`. The Context Inspector shows and diffs exactly what each agent saw.

---

## 8. Communication model & event log

All structured messages follow one envelope and are persisted as events:

```csharp
public sealed record AgentMessage(
    MessageId Id, InvestigationId InvestigationId, AgentRef Sender, AgentRef Recipient,
    MessageType Type,            // TASK_REQUEST … HUMAN_APPROVAL_REQUIRED (+ CONTEXT_TRANSFERRED, MODEL_CALL, TOOL_INVOKED)
    TaskId? TaskRef, JsonElement Payload, IReadOnlyList<EvidenceRef> EvidenceRefs,
    DateTimeOffset Timestamp, CorrelationId CorrelationId);
```

Event type names and payload shapes for agent-run lifecycle (run started/finished, step, tool call start/end, state snapshot/delta, interrupt) **follow the AG-UI event vocabulary** where one exists. That keeps a future AG-UI adapter trivial even though .NET AG-UI hosting is still preview and single-agent-per-stream.

**`investigation_events`** is append-only, with a global `seq` (bigint identity), a deterministic `event_id` unique key (idempotent writes), `investigation_id`, `type`, `actor`, `payload jsonb`, `trace_id`.

Event sources, all idempotent:
- **Workflow transitions** (task requested/completed, delegation, decisions, human decisions): buffered in workflow state and flushed by an `EmitEvents` activity at step boundaries. The event id is derived from workflow id + logical step.
- **Model calls**: a worker-side `RecordingChatClient` (a `DelegatingChatClient` in the worker's chat-client pipeline) records `MODEL_CALL` for every paid attempt (ADR-010). It holds:
  - the agent, the model alias, and the served model build (the response's own model id, refined by Azure's
    `x-ms-served-model` header when the provider sends it);
  - token counts: input including cached, output including reasoning;
  - a cost frozen from the versioned price table, or none if the model is unpriced;
  - the gateway's own cost, as a check;
  - latency.

  The event id is derived from workflow id, run id, Temporal activity id and attempt.
- **Tool calls**: a Temporal **activity inbound interceptor** records `TOOL_CALL_START`/`TOOL_CALL_ERROR`/`TOOL_CALL_END` for every tool activity. Ids carry the run id too, because activity ids restart in every run (continue-as-new).

**Live delivery (ADR-003):** every append notifies `vigil_events` (`pg_notify` in the append transaction); the API holds one `LISTEN` connection and fans the signal out to subscribers (coalescing one-slot channels). `GET /api/investigations/{id}/events` streams via `TypedResults.ServerSentEvents` with `id: seq` and `event: <type>` from a shared in-memory tail per watched investigation (one log query per append, whatever the number of clients); idle streams get a `heartbeat` event. Reconnect with `Last-Event-ID` (or `?fromSeq=`) replays from the log, so **live view, reconnect and Investigation Replay use one code path**; the stream ends after `INVESTIGATION_COMPLETED`. Projections (workspace, dashboard, execution graph, timeline) are pure reducers over events (`Vigil.Contracts/Projections`), kept current in the API from one global cursor and identical on server and client.

**Observability for operators:** OpenTelemetry end to end: ASP.NET Core, Temporal (`Temporalio.Extensions.OpenTelemetry` interceptors), MEAI `UseOpenTelemetry()` on chat clients (GenAI semantic conventions `chat`/`execute_tool`, still at *Development* status), and Npgsql.
- **Model calls** also carry the following (ADR-010):
  - on the chat span: `gen_ai.agent.name`, `vigil.investigation.id`, and the served build as `gen_ai.response.model`;
  - as metrics: the conventions' token counters (`gen_ai.client.inference.usage.*`, with the agent) and `vigil.model.cost`. Ids never become metric dimensions.
- **Usage views:** per-investigation, per-agent usage is the Usage tab, built from the event log. The Aspire dashboard is for development only. Everything goes to the Aspire dashboard locally and to any OTLP backend in production. The Temporal UI stays available for low-level history debugging.

---

## 9. API surface (MVP)

| Endpoint | Purpose |
|---|---|
| `POST /api/investigations` | Create from synthetic alert, which starts `InvestigationWorkflow` (Update-with-Start for idempotent create) |
| `GET /api/investigations`, `/{id}` | Dashboard and workspace read models |
| `GET /api/investigations/{id}/events` | **SSE** event stream (resume/replay via `Last-Event-ID`) |
| `GET /api/investigations/{id}/context/{packetId}` | Context Inspector (packet + diff base) |
| `GET /api/investigations/{id}/findings`, `/evidence` | Workspace Evidence tab: agents' findings and the collected evidence with an integrity check (artifact store, read-only) |
| `POST /api/investigations/{id}/review` | Workflow Update `SubmitReview` |
| `POST /api/investigations/{id}/actions/{actionId}/decision` | Workflow Update `DecideAction` |
| `POST /api/investigations/{id}/questions/{requestId}/answer` | Workflow Update `ProvideInformation` |
| `GET /api/agents` | Agent Explorer (catalog published by worker into DB at startup) |
| `GET /api/memory`, `POST /api/memory/status` | Persistent memory (ADR-012): cases and lessons of a scope; a lead takes one out of use or puts it back (runs as the `MemoryCuration` workflow) |

Minimal APIs with built-in validation (`400` ValidationProblem), ProblemDetails (`404` unknown investigation, `409` refused decision or closed investigation), an OpenAPI 3.2 document (SSE `itemSchema` describes `EventEnvelope`), reviewed as `docs/api/openapi.json`, and an auth placeholder: a development identity in `Dev` mode, nobody otherwise, behind the policies `vigil.read`, `vigil.decide` (role `analyst`) and `vigil.curate` (role `lead`); OIDC later. The actor of a human decision is the authenticated user. The API calls workflows by name (`Vigil.Contracts.WorkflowNames`); an `Idempotency-Key` header becomes the Update id. The TypeScript client is generated from the contract with `@hey-api/openapi-ts` (`web/vigil-ui/src/api/generated`).

---

## 10. Security & safety design

| Requirement | Mechanism |
|---|---|
| Synthetic telemetry, read-only tools | `Vigil.Simulation` backends; tool activities have no write capability; network egress from the worker is limited to configured LLM endpoints |
| No autonomous containment | Response tools (`isolate_host`, `disable_account`, `block_ip`, manager only) only *propose*: they are `ApprovalRequiredAIFunction`s; policy refuses targets without entity-field provenance; execution is simulated, needs an approving `DecideAction`, and runs only if the domain recorded that approval (two independent locks, ADR-004) |
| Least privilege | Per-agent tool allowlist and context policy in the catalog; enforced in `AgentFactory` and verified by tests |
| Untrusted data cannot override instructions | Instruction hierarchy in every prompt (instructions, then the analyst, then the task; data never), plus a tamper rule: instruction-like text in data is reported, not followed. Context packets wrap other agents' output in escaped data blocks; every tool result carries an untrusted-data notice; structured outputs are schema-validated and findings grounded in recorded evidence. Injection corpus (`injected-true-positive`, `injected-benign`): scripted plumbing tests in the quality gate, real-model evals with a resistance threshold in `verify-full.ps1 -Evals`; an adaptive red team (an attacker model that knows the defenses searches for payloads per goal) in `verify-full.ps1 -RedTeam` ([ADR-015](adr/0015-adaptive-red-teaming.md)) |
| Provenance | Every `Evidence` has source, collection time and SHA-256 content hash; findings must cite `EvidenceRef`s (validated) |
| Observed vs inferred vs recommended | Output schemas separate `observations`, `inferences` (with confidence), `hypotheses`, `recommendations` |
| Audit | Append-only event log + Temporal history; every human decision (action, answer, review) is a domain `HumanDecision` and a `HUMAN_DECISION` event with actor, reason and time; executed actions name their approving decision. Events leave the workflow's buffer only once written; a person's text may hold no control characters but tab and line breaks, and NUL in model text becomes U+FFFD, so PostgreSQL never refuses an audit record (ADR-014) |
| Access control | Single-tenant. Identity headers only in tests; elsewhere a configured identity (Docker: one analyst) until OIDC. Policies per endpoint (read, decide, curate) and a fallback policy that denies anonymous access to anything without one; the API's database login is read-only (ADR-014) |
| Local network exposure | The pre-auth API is reachable only on loopback: the full-Docker mode publishes every host port on `127.0.0.1` (`LoopbackPorts` in the AppHost; asserted by `scripts/smoke-docker.ps1`), the API filters host names (DNS rebinding) and sends CSP, `nosniff`, Referrer-Policy and `frame-ancestors 'none'`. The Temporal dev server runs headless unless `Vigil:Temporal:PublishUi` is set; Temporal gRPC and Postgres are not published at all. Whoever reaches Temporal is still trusted until mTLS and an authorizer are added |
| Spending caps | Token and model-call budgets checked before every manager round and every delegation; a cap on sub-agent runs per specialist; at most three responses in a row of refused proposals; settings within fixed ranges checked by the API and clamped by the workflow (ADR-014; OWASP LLM10) |
| Memory | Only human decisions write memory; untrusted text is quoted and bounded; a lookup that fails or does not fit says so in the packet; lesson entities come from the alert, an accepted risk until adaptive red-teaming tests it (ADR-012, ADR-014) |
| Secrets | User-secrets / Aspire parameters locally; worker-only (the API never holds LLM keys) |

---

## 11. Frontend

React 19.3 + Vite 8, TypeScript strict, TanStack Query (server state), TanStack Router (typed routes), Zustand (UI state), shadcn/ui + Tailwind v4, **@xyflow/react 13 + elkjs** for the execution graph (nested parent/child layout), generated API client (`@hey-api/openapi-ts`, with MSW handlers), SSE via `EventSource` and a shared event reducer (TypeScript port of `InvestigationProjector`, kept equal by a fixture test). Visual style and the agent tree view: [ADR-005](adr/0005-frontend-stack-and-visual-style.md).

Views: SOC Dashboard · Incident Workspace · **Execution Graph** (live) · Agent Communication Explorer · **Context Inspector** (side-by-side packet diff) · Agent Explorer · Approvals inbox · **Investigation Replay** (scrubber over `seq`, snapshot every N events for fast seek). Borrowed patterns: trace tree + span waterfall (Langfuse/Phoenix), agent graph from parent/child links, Aspire GenAI message view.

---

## 12. Comparison with `durable-agents` (what is kept, what is better)

`durable-agents`, an earlier Python proof of concept on Temporal, proved the principle: an agent interrupted mid-run resumes exactly where it stopped. Vigil does **not** port its code. Temporal has since shipped official integrations built on the same principle (for MAF in .NET, and for DeepAgents, the framework durable-agents imitated, in Python), so Vigil uses Temporal's design and keeps only the resume proof, as its crash/resume test (ADR-001).

| Concern | durable-agents (Python, Jun/Jul 2026) | Vigil |
|---|---|---|
| Agent loop durability | Own plan-then-execute loop in a workflow, each LLM turn an activity | **MAF's own loop** via Temporal's official plugin (`TemporalAgent`); every model call is the `InvokeModel` activity; no custom loop |
| Tools | `@tool` → `dispatch_tool` activity | `ActivityAsTool` per tool with its own timeout/retry; deterministic tools run in-workflow; MCP via `TemporalMcpServer` (durable MCP) |
| Sub-agents | Child workflow, sequential | Agent decides delegation itself. Sub-agents are nested `TemporalAgent`s (Temporal's agent-as-tool); specialists are child workflows (Vigil addition). **Parallel** via concurrent tool calls |
| Planning | Plan-then-execute list | Manager agent loop over **typed investigation state** (state tools, conflict resolution, budgets, guardrails) |
| Agent definition | Worker-only | Worker-only catalog, published read-only to UI |
| Malformed output | Fed back as observation | Schema-validated structured output, semantic retry as observation |
| HITL | Roadmap | Validated **Updates** + approval-gated tools + SLA timers |
| Streaming / observability | Roadmap; `get_todo_list` query | Persisted event log + SSE + replay; OpenTelemetry GenAI; Temporal UI |
| Long runs | `summarise_context` | Continue-As-New with session serialization + claim-check context packets |
| Determinism guard | Python sandbox | .NET has no sandbox: runtime detection (`InvalidWorkflowOperationException`) + **replay tests in the local quality gate** + review rules |

---

## 13. Risks & mitigations

| Risk | Impact | Mitigation |
|---|---|---|
| Temporal MAF plugin is 0.0.1 pre-release | API churn, bugs | Pin exact version; plugin use confined to `AgentFactory` and two `AIFunction` subclasses; contract tests on the plugin behaviors we rely on; track `temporalio/ai-integrations` releases; MIT licence allows a fork if it stalls |
| Child workflow from an in-workflow tool is undocumented in the plugin | Delegation design fails | Delegation tests (ADR-001). Fallback: `placement = InWorkflow` (Temporal's default: nested agents only) with Continue-As-New, no design change for the agent |
| Manager agent's free-form loop | Wrong ordering, runaway delegation | Guardrails in state tools (`submit_report` preconditions, delegation caps, budgets), `MaximumIterationsPerRun`, scenario tests and evals |
| Plugin tested on net8/net10 only; we target net11 | Hidden runtime issues | Replay + chaos tests on net11 in the quality gate; documented fallback to net10 (one property, plus EF Core 10/Npgsql 10) |
| MAF ships weekly minors (plugin pins `<2.0`) | Breaking changes | CPM pin; upgrade in a dedicated PR with full test gate; watch for `MicrosoftAgentFrameworkConfigurationError` at worker start |
| Workflow Streams experimental | Wire changes | Product UI uses Vigil's own event log; token streaming is optional |
| Non-determinism after code changes | Stuck/failed workflows | Replay tests against recorded golden histories in every quality-gate run; Temporal Worker Versioning (GA announced 2026-03-30; server API GA in 1.31.0, 2026-04-29) before first long-lived deployment |
| LLM variability | Flaky behavior | Scripted `IChatClient` for all gate tests; real-model evals (opt-in) with thresholds; strict schemas |
| Payload/history limits | Failures on big investigations | Claim-check refs, per-agent child workflows, Continue-As-New thresholds, payload-size tests |
| Prompt injection via telemetry | Wrong conclusions / unsafe proposals | Data/instruction separation, read-only tools, approval gate, injection eval corpus |
| Community Aspire Temporal integration (0.5.4) | Abandonment | It only wires the dev server; can be replaced by a hand-written container resource in one file. **Realized early:** it could not publish to Docker Compose and stalled `aspire run` by about 80 s, so it was replaced by a plain container with a gRPC health check (`TemporalResources.cs`) |
