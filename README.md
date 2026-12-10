<div align="center">

# Vigil

**Durable, observable multi-agent AI in .NET: Microsoft Agent Framework agents running on Temporal.**

A reference implementation of AI agents built the way production services run: they investigate a security alert
together, run as many identical replicas, survive crashes and new deployments mid-run, and never act without a
person's approval.

[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
[![.NET 11](https://img.shields.io/badge/.NET-11-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![C# 15](https://img.shields.io/badge/C%23-15-239120)](https://learn.microsoft.com/dotnet/csharp/)
[![Microsoft Agent Framework 1.28](https://img.shields.io/badge/Microsoft%20Agent%20Framework-1.28-0078D4)](https://learn.microsoft.com/agent-framework/)
[![Temporal .NET SDK 1.22](https://img.shields.io/badge/Temporal%20.NET%20SDK-1.22-141414?logo=temporal&logoColor=white)](https://github.com/temporalio/sdk-dotnet)
[![Aspire 17](https://img.shields.io/badge/Aspire-17-512BD4)](https://aspire.dev/)
[![PostgreSQL 18 + pgvector](https://img.shields.io/badge/PostgreSQL-18%20%2B%20pgvector-4169E1?logo=postgresql&logoColor=white)](https://github.com/pgvector/pgvector)
[![React 19](https://img.shields.io/badge/React-19-61DAFB?logo=react&logoColor=black)](https://react.dev/)
[![Runs locally on Docker](https://img.shields.io/badge/runs%20locally-Docker%20Desktop-2496ED?logo=docker&logoColor=white)](docs/getting-started.md)

[Getting started](docs/getting-started.md) · [Documentation](docs/README.md) · [Architecture](docs/architecture.md) · [Decision records](docs/adr/)

</div>

> [!NOTE]
> **A code reference and a working demonstrator.** The orchestration, persistence, human decisions, API and UI are real,
> and so are the agents when you run them on real models. The security telemetry the agents query is **simulated**
> (fixed data sets, one per alert), and approved containment is recorded but not carried out. See
> [what is real and what is simulated](docs/README.md#what-is-real-and-what-is-simulated).

## Contents

- [Why Vigil](#why-vigil)
- [Agents in production](#agents-in-production)
- [What you can learn from it](#what-you-can-learn-from-it)
- [Architecture](#architecture)
- [Quick start](#quick-start)
- [Run with real models](#run-with-real-models)
- [Tests and quality gates](#tests-and-quality-gates)
- [Repository layout](#repository-layout)
- [Status and scope](#status-and-scope)
- [Contributing, security and license](#contributing-security-and-license)

## Why Vigil

Agent frameworks make it easy to build an agent; keeping a team of agents correct when processes crash, models
misbehave and data is hostile is the hard part. Vigil shows one complete answer in .NET:

- **Durable by construction.** Every model call and tool call is a Temporal activity. Kill the worker at any point and
  the investigation resumes exactly where it stopped, with no model call repeated.
- **Built for how production runs.** Many identical replicas, processes that die, new versions deployed while
  investigations are in flight, people who answer days later: see [Agents in production](#agents-in-production).
- **Agents decide, code enforces.** A manager agent chooses whom to delegate to through tools; specialists run as child
  workflows. The investigation's state, budgets, caps and policies live in code, not in prompts.
- **People stay in control.** Containment is only ever *proposed*; it waits durably for a person's approval, and the
  report waits for a person's review. Every decision is in an append-only audit trail.
- **Everything is observable.** One event log drives the live view, replay, the context inspector and cost tracking.
- **Tested like a system, not a demo.** Replay tests against recorded histories, crash-and-resume at every step,
  replica tests with a worker killed mid-run, real-model evals with a baseline, mutation testing, a security review and
  an adaptive red team.

## Agents in production

Most agent demos run as one process that must not stop. Production does not work that way: services run as several
replicas, machines fail, new versions ship while work is in flight, and an agent's run can last days while it waits for
a person. Vigil's agents are built for that:

| Production needs | How Vigil's agents meet it | Read more |
|---|---|---|
| **Many replicas** | Workers and API instances are identical and stateless. Any worker continues any investigation at its next step, and any API instance serves it. Add replicas for load; shared limits hold across all of them. | [Replicas and recovery](docs/concepts/replicas-and-recovery.md) |
| **Surviving a crash** | A worker killed mid-run costs seconds: another one replays the investigation's history and continues where it stopped. No completed model or tool call runs again, and nothing needs restoring. | [Durable agents on Temporal](docs/concepts/durable-agents.md) |
| **Deploying a new version** | With Worker Versioning, each investigation stays on the build it started on: a new build takes new investigations, while running ones finish on the old build (kept running until they drain) or move at their next continue-as-new. Replay tests against recorded histories stop an incompatible workflow change before it ships. | [Long investigations](docs/concepts/durable-agents.md#long-investigations), [Change a workflow safely](docs/how-to/change-a-workflow-safely.md) |
| **Long waits for people** | An approval or a review can wait for days without holding a worker, and the wait survives every worker restart in between. | [Human in the loop](docs/concepts/human-in-the-loop.md) |
| **Provider limits and cost** | Model calls run on their own queue, under a rate limit the server enforces for all replicas together. Every call's tokens and cost are recorded, and budgets and caps stop a runaway investigation. | [Event log and observability](docs/concepts/event-log-and-observability.md), [Security model](docs/concepts/security.md) |
| **Knowing what happened** | One append-only event log drives the live view, replay and the audit trail; one OpenTelemetry trace links the API request, the workflow and every activity. | [Event log and observability](docs/concepts/event-log-and-observability.md) |

Each of these is tested: a worker killed at every step of an investigation, worker processes and Docker containers
killed while investigations run on several replicas, and a running investigation finishing on its build while a new
build takes new ones. What a production deployment still adds (authentication, and a replicated Temporal and database)
is under [Status and scope](#status-and-scope).

## What you can learn from it

| Pattern | Where to start |
|---|---|
| Agents that survive a crash mid-run, with no model call repeated | [Durable agents on Temporal](docs/concepts/durable-agents.md) |
| Agents that run as many identical replicas, lose any process mid-run and recover by starting another | [Replicas and recovery](docs/concepts/replicas-and-recovery.md) |
| A manager agent that decides whom to delegate to; specialists in child workflows | [Agent hierarchy](docs/concepts/agent-hierarchy.md) |
| Code-owned state, grounded findings, conflict resolution | [Investigation state](docs/concepts/investigation-state.md) |
| Approval-gated actions, durable human waits, an audit trail | [Human in the loop](docs/concepts/human-in-the-loop.md) |
| Selective context per agent; memory that only people write | [Context and memory](docs/concepts/context-and-memory.md) |
| One event log for live view, replay, inspection and cost | [Event log and observability](docs/concepts/event-log-and-observability.md) |
| Deterministic tests, replay tests, real-model evals, an adaptive red team | [Testing and evaluation](docs/concepts/testing-and-evaluation.md) |
| Untrusted data, least privilege, spending caps | [Security model](docs/concepts/security.md) |

## Architecture

```mermaid
flowchart LR
    UI["React UI"] -- "REST + SSE" --> API["Vigil.Api<br/>(1..n replicas)"]
    API -- "start · decide · query" --> T[("Temporal")]
    API -- "read-only login" --> DB[("PostgreSQL<br/>+ pgvector")]
    T <-- "workflow and activity tasks" --> W["Vigil.Worker (1..n replicas)<br/>agents · tools · prompts"]
    W -- "event log · artifacts · memory" --> DB
    W -- "OpenAI-compatible API" --> LLM["LLM provider<br/>(or scripted models)"]
    M["Vigil.MigrationService<br/>(runs once, first)"] -- "schema · API login" --> DB
```

The API holds no prompts, tools or model keys: they live only on the worker. Agents are built with Temporal's official
Microsoft Agent Framework plugin, so each agent run is durable. A one-shot job migrates the database before any replica
starts. [Architecture](docs/architecture.md) covers the details, and every significant choice has a
[decision record](docs/adr/).

## Quick start

You need the .NET 11 SDK, Docker Desktop, PowerShell 7.4+, Node.js 22.13+ and the Temporal CLI
([details](docs/getting-started.md#1-install-the-prerequisites)).

```powershell
dotnet tool restore; dotnet build
cd web/vigil-ui; npm ci; cd ../..
pwsh scripts/demo-ui.ps1           # open http://127.0.0.1:5250 when it says so
```

Start an investigation, watch the agents delegate, approve or reject containment, review the report, then replay it
and inspect what each agent was shown. No API key is needed: the agents run on scripted models. The
[getting-started tutorial](docs/getting-started.md) walks through it.

Other ways to run it:

```powershell
pwsh scripts/demo-crash.ps1        # kill the worker mid-investigation and watch it resume
aspire run                         # the whole stack under the Aspire dashboard (logs, traces, metrics)
aspire deploy                      # everything as containers in Docker Desktop; aspire destroy --yes to remove
$env:Vigil__Deploy__Replicas__worker = 3; aspire deploy   # the same with three worker containers
```

## Run with real models

Any endpoint that speaks the OpenAI API works: OpenAI, Azure OpenAI, a gateway such as LiteLLM, or a local model
server such as Ollama. With an OpenAI key in `OPENAI_API_KEY`:

```powershell
pwsh scripts/demo-ui.ps1 -Live
```

[Run with real models](docs/how-to/run-with-real-models.md) covers other providers, per-agent models, cost tracking and
running locally on Ollama.

## Tests and quality gates

```powershell
pwsh scripts/verify.ps1                  # quality gate: build, format, every test, the UI (about 4 minutes; no real model)
pwsh scripts/verify-full.ps1             # + long tests, UI end to end, Docker smoke with replicas (about 20 minutes)
pwsh scripts/verify-full.ps1 -Evals      # + the real-model evaluation suite (costs money)
pwsh scripts/verify-full.ps1 -RedTeam    # + the adaptive red team (costs money, up to its cap)
```

There is no CI service by design: the gates are scripts that run locally. See
[Run the tests and the quality gates](docs/how-to/run-tests-and-gates.md).

## Repository layout

```
src/        Domain, Contracts, Agents, Orchestration, Infrastructure, Simulation, Api, Worker, MigrationService,
            AppHost, ServiceDefaults
tests/      Domain, Orchestration, Infrastructure, Api, Architecture, EndToEnd, Evals (real models)
web/        vigil-ui: React 19 + Vite 8
scripts/    gates, demos, mutation testing, worker versioning
docs/       concepts, how-to guides, reference, architecture, decision records
```

[Solution layout](docs/reference/solution-layout.md) describes every project and the dependency rules.

## Status and scope

Vigil runs locally and is **not hardened for network exposure**: until OIDC, mTLS and a Temporal authorizer are added,
whoever can reach Temporal is trusted, and the Docker deployment runs as one fixed local identity. See the security
model's [known limits](docs/concepts/security.md#known-limits).

It runs on **one Temporal development server and one PostgreSQL**. The development server keeps its state in memory,
so stopping it ends the running investigations. A production deployment runs a replicated Temporal (self-hosted or
Temporal Cloud) and a protected database; [Replicas and recovery](docs/concepts/replicas-and-recovery.md) shows where
that starts.

Open work, so the evidence is clear:

- **The eval baseline** in the repository was recorded on an earlier model build; the evals have not yet been
  re-baselined on the default model (`gpt-5.4`), so on that model their quality checks only warn
  ([evaluating the agents](docs/concepts/testing-and-evaluation.md#evaluating-the-agents)).
- **The adaptive red team** is built and tested on scripted models, and has run only a smoke run on a local model, not
  on the default model ([red-teaming the defenses](docs/concepts/testing-and-evaluation.md#red-teaming-the-defenses)).
- **The eval suite** has 10 tasks; the plan is at least 20, drawn from real failures.

The project was built in staged increments, each closed by a test gate: [how it was built](docs/project-history.md).

## Contributing, security and license

- **Contributing:** issues and questions are welcome; [CONTRIBUTING.md](CONTRIBUTING.md) lists the gates to run before a
  pull request and points to the engineering rules.
- **Security:** please report vulnerabilities as described in [SECURITY.md](SECURITY.md), not in public issues.
- **License:** [MIT](LICENSE).
