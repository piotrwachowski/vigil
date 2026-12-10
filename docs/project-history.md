# How Vigil was built

Vigil was built in stages. Each stage had a goal and a **test gate**: the stage was done only when every test in its
gate passed in the local quality gate, and later stages never weakened earlier gates (all earlier tests keep running).
Test classes name the gate they belong to ("Stage 4 gate: …"), and this page says what each stage was for.

| Stage | Goal | What its gate proves | Decisions |
|---|---|---|---|
| 0 Foundations | A reproducible, observable, empty system that starts with one command | the solution builds and formats clean; dependency rules hold; every Aspire resource is healthy; a request produces a trace; the whole system runs as containers | |
| 1 Durable agent proof | Agents built with Microsoft Agent Framework run on Temporal, delegate on their own, survive a crash and resume exactly where they stopped | scripted agents call tools and sub-agents; delegation starts child workflows from a tool; parallel delegation; a worker killed after every possible activity finishes with nothing repeated; replay catches a reordered workflow; pinned prompts; placement measured | [ADR-001](adr/0001-maf-on-temporal.md) |
| 2 Domain, event log, context | Explicit domain state, an append-only event log and selective context, persisted and inspectable | domain rules and invariants (property-based); idempotent, ordered event appends; one tool event per activity however often it retries; each agent's packet holds only what its policy allows | |
| 3 Multi-agent investigation | The whole agent hierarchy working durably, in parallel, adapting to the evidence | each data set reaches its verdict; parallel fan-out; re-delegation on thin intel; conflicts recorded and settled; guardrails; chaos during fan-out; continue-as-new | |
| 4 Human in the loop and safety | People stay in control; hostile data changes nothing | validators refuse bad decisions with no trace; durable waits escalate at their SLA; no action without approval; injected instructions change nothing; least privilege per agent | [ADR-004](adr/0004-human-in-the-loop.md) |
| 5 API and streaming | A typed, documented API and one event stream for live, resume and replay | create to closed through the API; SSE resumes without gaps or duplicates; the OpenAPI contract; live and rebuilt projections agree; 20 investigations in parallel | [ADR-003](adr/0003-live-ui-transport.md) |
| 6 Frontend | Analysts run and watch an investigation end to end | components from recorded streams; no serious accessibility violations; Playwright end to end; the UI rides out a worker restart | [ADR-005](adr/0005-frontend-stack-and-visual-style.md) |
| 7 Context Inspector and replay | See what every agent was shown, and play any investigation back | replay equals the live state at every step; seeking equals linear playback; packets match their stored hashes | [ADR-006](adr/0006-context-inspector-and-replay.md) |
| 8 Hardening and quality (partly done) | Production-grade operation: evals, cost, versioning, rate limits, memory, mutation testing, a security review, an adaptive red team, several worker and API replicas and a one-shot migration job are built; still open: an eval suite of at least 20 tasks, an eval baseline on the default model, and a red-team run on a real model | eval thresholds; a versioning test with old and new workers side by side; 100 investigations at once; mutation score thresholds; the security review's findings fixed or recorded; a worker process and a worker container killed while replicas run | [ADR-007](adr/0007-model-call-queue-and-rate-limit.md) to [ADR-017](adr/0017-running-several-replicas.md) |

Stage 7 completed the MVP: every capability the project set out to demonstrate (orchestration, hierarchical delegation,
parallel execution, selective context, shared memory, agent communication, dynamic workflows, conflict resolution,
human in the loop, observability) can be shown in the running system.

## Principles that held throughout

- **Tests first for behaviour**, with scripted models; real models only in the separate evaluation suite.
- **Every workflow change ships with a replay test** against recorded histories.
- **Decisions are recorded** as ADRs with the evidence behind them, including the alternatives that were rejected.
- **No CI service**: the gates are scripts run locally, and the full gate runs on a clean clone before a stage closes.
- **Measure before deciding**: placement of sub-agents, rate limits and pollers were chosen from measurements, which the
  ADRs record.

## What could come next

Not planned for this reference, but natural extensions: real read-only connectors (SIEM, EDR, threat intelligence) behind
the same tool interfaces; real action executors behind the approval gate; OIDC, role-based access and mTLS for
Temporal; exposing agents over A2A and tools over MCP; token streaming once Temporal's Workflow Streams are stable.
