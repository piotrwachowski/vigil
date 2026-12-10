# Vigil documentation

Vigil is a reference implementation of a **durable, observable, multi-agent system in .NET**. Its domain is a security
operations centre (SOC): AI agents investigate a security alert together, propose containment that a person must
approve, and write a report a person reviews. The orchestration core is domain-agnostic; the same patterns fit any
"investigate, then let a human decide" process.

The documentation is organised by what you want to do ([Diátaxis](https://diataxis.fr/)):

| You want to… | Read |
|---|---|
| See it run and find your way around | [Getting started](getting-started.md) |
| Understand a pattern and where it lives in the code | [Concepts](#concepts) |
| Do a specific task (real models, tests, a new agent) | [How-to guides](#how-to-guides) |
| Look up a fact (an agent, a setting, an event, an endpoint) | [Reference](#reference) |
| Know why a decision was made, and what was rejected | [Architecture](architecture.md) and the [decision records](adr/) |

## What is real and what is simulated

| Real | Simulated |
|---|---|
| Durable execution on Temporal: agents survive a crash and resume where they stopped | The security telemetry the agents query (`src/Vigil.Simulation`): fixed data sets built around one alert each |
| The agents, on real models when you run with `-Live` (any OpenAI-compatible API); scripted models otherwise | Carrying out containment: an approved `isolate_host` is recorded with a receipt, nothing is isolated |
| PostgreSQL: event log, artifacts, context packets, persistent memory with pgvector | |
| Human approvals, questions, report review, SLAs and the audit trail | |
| The API, the live event stream and the UI | |

The simulated parts sit at the edges on purpose: they keep the system runnable on a laptop, repeatable in tests and
free of real security data. Replacing them means writing read-only tool backends and action executors; nothing in the
core changes.

## Concepts

Each page explains one pattern: the problem, how Vigil solves it, the files to read and the tests that prove it.

1. [Durable agents on Temporal](concepts/durable-agents.md): agents as workflows, model calls as activities, crash
   and resume, replay, versioning.
2. [Replicas and recovery](concepts/replicas-and-recovery.md): identical workers and API instances, losing any of them
   mid-run, and where disaster recovery becomes the platform's job.
3. [Agent hierarchy and delegation](concepts/agent-hierarchy.md): a manager that decides whom to ask, specialists in
   child workflows, sub-agents inside them, caps and budgets.
4. [Investigation state and grounding](concepts/investigation-state.md): the domain aggregate, evidence, grounded
   findings, conflicts and the report's preconditions.
5. [Human in the loop](concepts/human-in-the-loop.md): approval-gated actions, questions, review, durable waits and
   the audit trail.
6. [Context and memory](concepts/context-and-memory.md): what each agent is shown, and what it remembers across
   investigations.
7. [Event log and observability](concepts/event-log-and-observability.md): one append-only log for the live view,
   replay, the Context Inspector and cost.
8. [Testing and evaluation](concepts/testing-and-evaluation.md): scripted models, golden histories, evals with real
   models, mutation testing.
9. [Security model](concepts/security.md): untrusted data, least privilege, spending caps, side doors.

## How-to guides

- [Run with real models](how-to/run-with-real-models.md)
- [Run the tests and the quality gates](how-to/run-tests-and-gates.md)
- [Change a workflow safely](how-to/change-a-workflow-safely.md)
- [Add an agent or a tool](how-to/add-an-agent-or-tool.md)
- [Add a data set (scenario)](how-to/add-a-scenario.md)

## Reference

- [Solution layout](reference/solution-layout.md): projects, folders and the dependency rules
- [Agents and tools](reference/agents.md): the catalog
- [Configuration](reference/configuration.md): every setting and its default
- [Events](reference/events.md): every event type and its payload
- [HTTP API](reference/api.md): endpoints, policies and problem responses ([OpenAPI](api/openapi.json))

## Background

- [Architecture](architecture.md): drivers, key decisions with the alternatives rejected, and the design in detail.
- [Decision records](adr/): one page per decision, with its evidence.
- [How Vigil was built](project-history.md): the stages and their test gates. Test names such as "Stage 4 gate"
  refer to them.
