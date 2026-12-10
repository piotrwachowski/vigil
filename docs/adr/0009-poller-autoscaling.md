# ADR-009: Poller Autoscaling on every Vigil worker

- Status: **Accepted** (2026-12-05)
- Deciders: Vigil maintainers
- Evidence: `tests/Vigil.Orchestration.Tests/PollerAutoscalingTests.cs`, the rate-limit test in `ModelQueueTests.cs`, the
  load test (`LoadTests.cs`)
- Related: [ADR-007](0007-model-call-queue-and-rate-limit.md), [ADR-008](0008-worker-versioning.md)

## Context

The load test of 100 investigations (`LoadTests.cs`) reported a workflow-task schedule-to-start P95 of 1.2–2.1 s, above
the 1 s that Temporal's performance guide calls high. A diagnosis on the dev server showed:

- Only **first tasks of new workflows** waited (p95 3.5–4.2 s), all during the start-up burst, when about 500
  investigations and specialists start within seconds. Later tasks, on the worker's sticky queue, waited about 100 ms at
  p95. The worker was idle (CPU 4–10%).
- A first task goes to the normal queue, which the worker polled with **1 poller**: the .NET SDK's fixed default is 5
  pollers, of which 1 polls the normal queue (`NonStickyToStickyPollRatio` 0.2).
- The tasks reached the matching service in 0.07 s, then waited 1.2–3 s in its backlog for a poller.

Facts (checked 2026-12-05):

- **Status and recommendation.**
  - Poller Autoscaling is generally available (Temporal changelog, 2026-10-30). Temporal Cloud enables it for every
    namespace by 2026-12-20.
  - "Temporal recommends using Poller Autoscaling for the majority of use cases" (docs.temporal.io/develop/worker-performance,
    updated 2026-11-12).
  - The defaults are "a minimum of 1, an initial count of 5, and a maximum of 100 pollers for each poller type", and
    "Temporal recommends using these default bounds for most workloads rather than manually tuning them"
    (…/worker-performance/configuration).
- **Versions.** It needs server 1.28 or later; Vigil's dev server is 1.32.2. .NET 1.22.0 is the newest SDK. It includes
  the sticky-poller fixes of 1.19–1.20 (sticky pollers could starve the normal poller).
- **Self-hosted.**
  - A self-hosted server does not enroll workers unless `frontend.pollerAutoscalingAutoEnroll` is set, so .NET keeps
    5 fixed pollers.
  - Temporal's docs tell self-hosted users to enable it explicitly.
- **How it scales.**
  - The server suggests adding or removing one poller from backlog age, add and dispatch rates, and poll waits.
  - "Poller Autoscaling doesn't add Worker compute capacity or increase Task execution concurrency"; a poll needs a free slot.
  - The sticky/normal ratio does not apply: each workflow-task poller scales within the bounds (sdk-core `sticky.rs`).
- **Known limitation on rate-limited queues.**
  - Server 1.32.2 does not hold scaling when a task-queue rate limit is what slows dispatch.
  - Temporal's server main branch adds that hold ("If dispatch is bottlenecked by a task queue rate limit, adding
    pollers won't help"), but it is not released yet.

## Decision

1. **Every Vigil worker polls with Poller Autoscaling, with Temporal's default bounds.** This covers workflow-task and
   activity pollers on the workflow worker and on the model worker.
   - It is set in the shared registrations (`UsePollerAutoscaling`, called by `AddVigil` and `AddModelCalls`). The
     worker host, the tests and the evals therefore run the same configuration.
   - Nexus is not used, so no Nexus poller runs.
2. **It is set explicitly in the worker.** Vigil does not rely on the server's auto-enroll flag, so the setting behaves
   the same on the dev server, in tests and on a self-hosted server.
3. **No tuned bounds.** Vigil's measurements come from a laptop and a SQLite dev server, so they support no numbers of
   our own.

## Consequences

- **Load-test measurements, laptop and dev server; indications, not proof:**

  | Measure | Fixed pollers | Autoscaling |
  |---|---|---|
  | Overall workflow-task P95 | 1.18 s | 1.01 s |
  | First tasks, p95 | 3.5 s | 2.0 s |
  | Later tasks, p95 | 103 ms | 840 ms (during the burst) |

  Correctness held in both runs.
- **Model queue.** Until a server release has the rate-limit hold, the poller count of the rate-limited model queue may
  swing up and down. This is harmless: pollers never exceed the free slots (8), and the queue rate limit alone sets the
  pace. The rate-limit test still holds with autoscaling on.
- **Poller numbers.** The SDK's poller settings (`MaxConcurrentWorkflowTaskPolls`, `NonStickyToStickyPollRatio`) no
  longer apply. A worker can open up to 100 polls per poller type when slots allow.
- **What to check.** If schedule-to-start stays high, Temporal's guidance is to check slots and rate limits before poller
  settings.

## Alternatives considered

| Option | Why not |
|---|---|
| Keep the fixed 5 pollers (SDK default) | Against Temporal's recommendation. First tasks wait for one normal poller during bursts. |
| Tune fixed poller counts | Temporal advises against manual tuning; laptop measurements cannot justify the numbers |
| Enable via the server flag `frontend.pollerAutoscalingAutoEnroll` | Every server, including the test fixture's, would need the flag; Temporal tells self-hosted users to enable it in the worker |
| Fixed small poller count on the rate-limited model worker | More of our own tuning, to be undone once the server's rate-limit hold is released. Autoscaling there is harmless. |
