# ADR-007: A task queue for model calls, with a queue-wide rate limit

- Status: **Accepted** (2026-12-05)
- Deciders: Vigil maintainers
- Evidence: `tests/Vigil.Orchestration.Tests/ModelQueueTests.cs`, the golden-history replays
- Related: [ADR-001](0001-maf-on-temporal.md)

## Context

Before this decision, one worker served one task queue: workflows, tool activities and the plugin's model activity.
Model calls are the part a provider limits. Nothing bounded their rate across workers, and nothing bounded their retries:

- The Temporal MAF plugin sets no retry policy on the model activity. Temporal's default retries without limit
  (plugin README, temporalio/ai-integrations @1cc0a2d).
- The plugin retries 408, 409, 429 and 5xx, and waits the provider's `Retry-After` before the next attempt (capped at
  60 s). Other 4xx errors fail at once (`ModelErrorClassifier`).

Temporal's guidance:

- "Use separate Task Queues for distinct workloads. This isolation allows you to control rate limiting" (docs.temporal.io
  best-practices/worker).
- A dedicated queue fits "when only a subset of Activity types require throttling" (design pattern: downstream rate
  limiting).
- The LLM example in the rate-limiting guide (2026-11-30) puts model calls on their own queue with a queue-wide limit, a
  concurrency cap and `maximum_attempts=5`. "The queue-wide rate limit counts Activity dispatches, not tokens", and
  retries count as dispatches.

A provider's quota is a number of requests and of tokens per minute, which the `x-ratelimit-*` response headers report.
Real investigations measured on a live deployment gave the other two inputs: the average tokens per call (a few
thousand, with a long tail) and the 95th-percentile latency of a call (seconds).

## Decision

1. **Model calls run on their own queue, `<workflow queue>-models`** (`TaskQueues.ModelsFor`).
   - Workflow code routes them through `TemporalAgentOptions.ModelActivityOptions` (`ModelCalls.Options`).
   - The queue name derives from `Workflow.Info.TaskQueue`, which history records, so routing is deterministic and test
     queues stay isolated.
   - The plugin keeps its own defaults for every field left unset (5-minute start-to-close, 10 s heartbeat; verified
     in its `WithDefaults`).
   - Workflows and tool activities stay on the workflow queue. No source asks for a tools queue.
2. **At most 5 attempts per model call** (`ModelCalls.MaximumAttempts`), as in Temporal's LLM example. Backoff is
   Temporal's default; the plugin honours `Retry-After`. Provider SDK retries stay off (`ClientRetryPolicy(0)`).
3. **Two workers per process, built in one place.**
   - `VigilWorkerOptions.Create` builds the workflow worker (workflows, tools, interceptors) and the model worker (the
     MAF plugin, the same interceptors, the limits). `VigilWorkers` runs them together.
   - The worker host registers the same two as hosted workers. The plugin registers only activities, so the workflow
     worker no longer carries it.
4. **The model worker enforces the limits from configuration** (`Vigil:Models:RateLimit`):
   - `CallsPerSecond` becomes `MaxTaskQueueActivitiesPerSecond`, which the server enforces for the whole queue.
   - `MaxConcurrentCalls` becomes `MaxConcurrentActivities` per worker.
   - Unset means no limit; scripted runs and tests leave them unset.
   - The rate is derived from the provider's quota: tokens per minute ÷ (60 × average tokens per call), with 20 %
     headroom, and no higher than the requests-per-minute quota allows (average tokens per call rather than the tail:
     the maintainers' decision). The concurrency cap starts from the rate × the 95th-percentile latency.
   - Live configuration (`evals.settings.json`, the demo scripts' Live mode) uses **3.9 calls/s and 8 concurrent
     calls**, from an OpenAI account's gpt-5.4 limits ([Run with real models](../how-to/run-with-real-models.md)).
   - The limit lives in worker configuration. `temporal task-queue config set` remains the operational override, and
     the server gives it precedence.

## Consequences

- Golden histories recorded before the change still replay: the task queue and retry policy of a scheduled activity
  are not part of the replay check.
- The limit counts calls, not tokens. A burst of large prompts can still meet a provider 429, which Temporal retries
  after `Retry-After`. Measure again when prompts change.
- The limit is per model queue. Two deployments on different workflow queues, such as eval test classes running in
  parallel, each get their own limit against the same provider quota.
- All model aliases share one queue, because all of them point at one deployment today. Aliases on different
  deployments with separate quotas would need one queue each (Temporal: one queue per downstream limit).
- LiteLLM's router also retries by default (`num_retries` 2). Setting `num_retries: 0` in the LiteLLM config, outside
  this repo, leaves Temporal as the only retry layer.

## Alternatives considered

| Option | Why not |
|---|---|
| Three queues (workflows, tools, models) | No source supports a tools queue; each queue needs its own workers |
| One queue, client-side `MaxActivitiesPerSecond` | Per worker, so the total grows with the worker count; tools and model calls compete for slots |
| One queue, limits only in LiteLLM (rpm/tpm) | Reactive 429s, plus the proxy's own retries; Temporal's guide calls 429-only handling reactive |
| Limit from p95 tokens per call (0.18 calls/s) | Rarely meets a 429, but an investigation of about 40 calls would take about 4 minutes; the per-minute quota is a sum, so the average fits it (the maintainers' decision) |
