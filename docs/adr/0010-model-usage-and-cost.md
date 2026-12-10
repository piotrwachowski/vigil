# ADR-010: Model usage and cost: one record per paid call, standard telemetry

- Status: **Accepted** (2026-12-05)
- Deciders: Vigil maintainers
- Evidence:
  - `tests/Vigil.Orchestration.Tests/ModelUsageTests.cs`: the worker host's live client pipeline against a fake
    provider that answers like LiteLLM in front of Azure, like OpenAI itself, or like a gateway without headers;
  - `ContinueAsNewTests.Every_run_records_its_own_model_calls_under_its_run_id`;
  - `web/vigil-ui/src/investigation/usage.test.ts` and the Usage component tests.
- Related: [ADR-001](0001-maf-on-temporal.md), [ADR-007](0007-model-call-queue-and-rate-limit.md),
  [architecture §8](../architecture.md)

## Context

Vigil needs per-agent and per-investigation token and cost telemetry. Facts (checked 2026-12-05):

- **Where usage is visible.**
  - The Temporal MAF plugin returns `ChatResponse.Usage` to the workflow for successful attempts only. A failed attempt
    throws; an attempt that times out keeps running on the worker, and "a result reported after the timeout is
    discarded" (docs.temporal.io).
  - So only the model activity sees every paid attempt.
  - Temporal documents "the Workflow Run ID and the Activity ID" as the idempotency key. In .NET, activity ids restart
    at 1 in every run, so they repeat after continue-as-new.
- **Token semantics.**
  - MEAI 11.0.1: "Cached input tokens should be counted as part of InputTokenCount" and "Reasoning tokens should be
    counted as part of OutputTokenCount".
  - The OTel GenAI conventions (semantic-conventions-genai v0.1.0, 2026-11-21, Development) define the same.
  - Reasoning tokens are billed as output (Azure, OpenAI).
- **Telemetry.**
  - MEAI 11.0.1 still emits semconv v1.41: a `gen_ai.client.token.usage` histogram, with no agent and no
    cache/reasoning split.
  - v0.1.0 replaces it with `gen_ai.client.inference.usage.*` counters, "the primary instruments for measuring token
    consumption".
  - Agent attribution on them is an open proposal (#775).
  - No cost convention is merged; #443 drafts `gen_ai.usage.cost.{amount,currency,source}`.
  - The worker registered its model tracing source but never its meter, so MEAI's metrics were not exported.
- **Served model.**
  - Through LiteLLM, the response body's `model` is the alias. Azure names the build in `x-ms-served-model`, which
    LiteLLM forwards as `llm_provider-x-ms-served-model`.
  - OpenAI itself sends no such header; its body's `model` is the dated build (measured 2026-12-10:
    `gpt-5.4-2026-03-05`).
  - MEAI drops HTTP headers. Microsoft Agent Framework (PR #5979) reads the header with a client pipeline policy and an
    `AsyncLocal` box, and sets `ChatResponse.ModelId` to it.
- **Cost.**
  - Langfuse and Phoenix compute cost when a call is recorded and never recalculate it.
  - LiteLLM's price map is community-maintained and refreshed at proxy start-up.
  - Azure billing arrives 8–72 hours later and only per deployment.
  - Azure's Retail Prices API lists `gpt-chat-latest` (Global) at $5 / $0.50 cached / $30 per million tokens, one meter
    per dated build.

## Decision

1. **The `MODEL_CALL` event is the record of usage and cost, one per paid attempt, written in the model activity.**
   - Its id is `{workflowId}@{runId}/{activityId}#model-{attempt}`. Tool events use the same prefix
     (`ActivityEventIds`), so a later run's events never collide with an earlier run's and get dropped by the idempotent
     append.
   - Per-agent and per-investigation totals are computed from these events.
2. **Token counts as the standards define them:** `inputTokens` (including cached), `cachedInputTokens`,
   `outputTokens` (including reasoning), `reasoningTokens`, `totalTokens`. No conversion.
3. **The served model on every call.**
   - `ProviderResponsePolicy` is added to the OpenAI client's pipeline before the client is built. It reads the served
     model and the gateway's cost and call id into a `ProviderResponseScope`.
   - `ProviderResponseChatClient` (inside `UseOpenTelemetry`) sets `ChatResponse.ModelId` to the served model, so
     `gen_ai.response.model` names the build. It also tags the chat span with `gen_ai.agent.name` and
     `vigil.investigation.id`.
   - Without the header, `servedModel` is the response's own model id (`ChatResponse.ModelId`, the body's `model`).
     Straight from OpenAI that is the dated build (`gpt-5.4-2026-03-05`); behind a gateway that sends no header it is
     the gateway's alias, and an alias the price table does not know stays unpriced. Header values are untrusted, so a
     value that is too long or has unexpected characters is dropped.
   - Revised 2026-12-10: the first version recorded `servedModel: null` whenever the header was missing, which left
     every call to OpenAI itself unpriced and the evals without a baseline. The framework's own field is now the
     default and the header only refines it.
4. **Cost computed once, at call time, from a versioned price table, and frozen in the event.**
   - The table is `Vigil:Models:Pricing`, matched by regular expression against the served model.
   - The event stores `cost: {amount, currency, source: "local", priceVersion}`, following the field names of the open
     cost proposal (#443).
   - An unknown model or incomplete usage gives `cost: null` (unpriced), never zero.
   - The gateway's own cost (`gatewayCost`) and call id are stored next to it as a check.
5. **Metrics recorded in the activity, never in workflow code.**
   - The conventions' usage counters, tagged with `gen_ai.agent.name` as #775 proposes; the token modality is
     `unknown`, because MEAI's per-modality counts are experimental.
   - `vigil.model.cost` with `gen_ai.usage.cost.currency` and `.source`.
   - The worker now registers both meters (MEAI's and `Vigil.Models.Usage`).
   - Investigation ids appear only on spans, never on metrics. Microsoft advises keeping an instrument under about
     1,000 tag combinations, and OTel's default limit is 2,000.
6. **Where usage is shown.**
   - The investigation's **Usage tab** gives per-agent tokens and cost, with the served builds, the price version and
     unpriced calls, built from the event log.
   - The Aspire dashboard shows the metrics in development; it "isn't a durable production telemetry backend".
7. **Unchanged:**
   - The workflow's token budget counts the accepted usage the plugin returns.
   - No LiteLLM request tags.
   - The scripted models report no tokens.

## Consequences

- Billed usage can exceed what the budget counts: retries are paid, and the budget sees only accepted responses.
  `ModelCalls.MaximumAttempts` (5) bounds the difference.
- A failed attempt has no usage in its response. Its span records the error, but no `MODEL_CALL` is written, so costs
  are a lower bound when the provider bills a failed call.
- **The price table is maintained by hand.**
  - Change `Version` with every price change.
  - Recorded costs keep the version they used, and are not recomputed.
  - Prices are list prices: Azure retail Global for `gpt-chat-latest`, OpenAI Standard for `gpt-5.4` (added
    2026-12-10, version `2026-12-10`; OpenAI's higher price above 272K prompt tokens is not modelled). A Data Zone,
    Batch or negotiated price needs its own table.
  - The table lives in the worker's `appsettings.json`, which .NET reads from the content root (the working
    directory). A live worker that finds no prices logs a warning naming that directory, because the demo scripts once
    started the worker elsewhere.
  - In the first live check, LiteLLM priced the same calls several times lower than the table, as `gpt-5-chat`. Its
    `base_model` setting broke the chat deployment (Azure 404) and was removed. Which price Azure bills is still to be
    confirmed in Azure Cost Management.
- **The metric names follow conventions still in Development, and an open proposal for the agent attribute.** Follow
  semantic-conventions-genai releases and MEAI's alignment (dotnet/extensions draft #7642).
- **Dependence on an undocumented header.**
  - `x-ms-served-model` is not in Azure's REST reference; Microsoft's own Agent Framework relies on it.
  - If it disappears, Azure calls fall back to the deployment name, which the price table does not know, so they are
    recorded unpriced and the Usage tab says so.
- **Event ids changed format.** Nothing parses them. Events recorded earlier keep their old ids and stay valid.

## Alternatives considered

| Option | Why not |
|---|---|
| An external platform (Langfuse, Phoenix) as the record of cost | A system outside the event log; Langfuse prices are not effective-dated ("a sort key only") |
| LiteLLM's reported cost as the record | Community price map refreshed at proxy start-up; known Azure model-name pitfalls; zero-cost rows. Kept as a check instead |
| Compute cost when it is read | A price change would rewrite past investigations |
| Provider billing APIs | 8–72 h late, per deployment only; reconciliation, not attribution |
| Exclusive token buckets (Langfuse storage) | Both MEAI and the OTel conventions define inclusive counts; converting adds error |
| Metrics from workflow code (`Workflow.MetricMeter`) | Sees only accepted usage, and can double-count when a workflow task fails |
| MEAI's experimental `OpenAIRequestPolicies` hook | Experimental, and silently skipped if its reflection on the OpenAI SDK breaks |
| Usage from Temporal's workflow history | Only successful attempts; cut at continue-as-new; deleted after retention |
