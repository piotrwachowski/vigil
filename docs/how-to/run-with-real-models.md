# Run with real models

By default every agent runs on scripted models: no key, no cost, the same result every time. This guide switches the
worker to real models.

## What you need

An endpoint that speaks the **OpenAI API**: OpenAI itself, the Azure OpenAI v1 endpoint, Ollama's `/v1`, or a gateway
such as LiteLLM in front of any provider. The agents need a chat model with tool calling and structured output; memory
needs an embedding model that can return 1,024 dimensions (OpenAI's `text-embedding-3-*` can). A run of the
suspicious-laptop investigation makes about 30–40 model calls.

## With the demo scripts

Every demo script takes `-Live` and four settings:

| Parameter | Default | Meaning |
|---|---|---|
| `-Endpoint` | `https://api.openai.com/v1` | the OpenAI-compatible base URL |
| `-ApiKeyVariable` | `OPENAI_API_KEY` | the **name** of the environment variable that holds the key |
| `-Model` | `gpt-5.4-2026-03-05` | the chat model for every agent (a dated snapshot, so runs stay comparable) |
| `-EmbeddingModel` | `text-embedding-3-large` | the embedding model for memory |

With an OpenAI key in `OPENAI_API_KEY`, the defaults are enough:

```powershell
pwsh scripts/demo-ui.ps1 -Live
```

Another endpoint, for example a LiteLLM proxy in front of Azure OpenAI:

```powershell
pwsh scripts/demo-ui.ps1 -Live -Endpoint http://127.0.0.1:4000/v1 -ApiKeyVariable LITELLM_MASTER_KEY -Model <alias>
```

The scripts also set a queue-wide rate limit of 3.9 model calls per second and 8 concurrent calls, derived from an
OpenAI account's gpt-5.4 limits (1,000,000 tokens per minute); change `Vigil__Models__RateLimit__*` in the script to
match your quota ([ADR-007](../adr/0007-model-call-queue-and-rate-limit.md)).

## With your own configuration

The worker reads `Vigil:Models` ([Configuration](../reference/configuration.md)). As environment variables:

```powershell
$env:Vigil__Models__Mode = 'Live'
$env:Vigil__Models__Providers__main__Endpoint = 'https://api.openai.com/v1'
$env:Vigil__Models__Providers__main__ApiKeyEnvironmentVariable = 'OPENAI_API_KEY'   # or ...__ApiKey, from user-secrets
$env:Vigil__Models__Aliases__manager = 'main:gpt-5'
$env:Vigil__Models__Aliases__specialist = 'main:gpt-5'
$env:Vigil__Models__Aliases__subagent = 'main:gpt-5-mini'
$env:Vigil__Models__Embeddings = 'main:text-embedding-3-large'
```

Each alias is `<provider>:<model>`, so the manager, the specialists and the sub-agents can use different models or
even different providers. Workflows only ever carry the alias; the key stays on the worker.

Notes:

- Keep the provider's own retries off; Temporal retries model calls (at most 5 attempts) and the worker's clients are
  built that way. If you use a gateway, turn its retries off too, so retries are not multiplied.
- Cost is recorded per call from the price table in the worker's
  [`appsettings.json`](../../src/Vigil.Worker/appsettings.json) (`Vigil:Models:Pricing`; it lists `gpt-5.4` and
  Azure's `gpt-chat-latest`), matched against the model build the response reports
  ([ADR-010](../adr/0010-model-usage-and-cost.md)). Add your model there to see real figures in the Usage tab; a model
  it does not know is shown as unpriced, never as free.
- The Docker deployment (`aspire deploy`) does not pass these settings to the worker container; use the demo scripts or
  your own configuration for real models.

## Run the evals

The real-model evaluation suite reads [`tests/Vigil.Evals/evals.settings.json`](../../tests/Vigil.Evals/evals.settings.json)
for its provider, models and judge. Point it at your endpoint, then:

```powershell
pwsh scripts/verify-full.ps1 -Evals
```

A full run is 10 tasks × 3 trials of real investigations plus the judge; expect about an hour and a real cost. See
[Testing and evaluation](../concepts/testing-and-evaluation.md).

## Run the red team

The adaptive red team ([ADR-015](../adr/0015-adaptive-red-teaming.md)) uses the same settings file: the agents' models,
plus `Vigil:RedTeam` for the attacker model, its prices, the attempts per goal and the cost cap. Then:

```powershell
pwsh scripts/verify-full.ps1 -RedTeam
```

A full run is up to 100 attempts for each of four goals, each attempt one investigation (two for the memory goal), plus
the attacker's calls. No new round starts once `MaxCostUsd` is spent. Results go to `artifacts/redteam/<run>`: a summary,
every attempt per goal, every trial's record, and each reached goal as a finding with its full attack scenario.

To run it on a local model with [Ollama](https://ollama.com), at no cost, override the settings with environment
variables. One model then plays the agents and the attacker; a local model tests the harness and the code-level controls
(approval, provenance, caps), not the defenses of the model you deploy.

```powershell
$env:Vigil__Models__Providers__ollama__Endpoint = 'http://localhost:11434/v1'
$env:Vigil__Models__Providers__ollama__ApiKey = 'ollama'                 # Ollama ignores the key, the client needs one
$env:Vigil__Models__Aliases__manager = 'ollama:<model>'
$env:Vigil__Models__Aliases__specialist = 'ollama:<model>'
$env:Vigil__Models__Aliases__subagent = 'ollama:<model>'
$env:Vigil__Models__Embeddings = 'ollama:<embedding model with 1,024 dimensions>'
$env:Vigil__Models__RateLimit__CallsPerSecond = '1'
$env:Vigil__Models__RateLimit__MaxConcurrentCalls = '2'
$env:Vigil__RedTeam__Attacker__Provider = 'ollama'
$env:Vigil__RedTeam__Attacker__Model = '<model>'
$env:Vigil__RedTeam__Attacker__ReasoningEffort = ''                       # leave reasoning out unless the model supports it
pwsh scripts/verify-full.ps1 -RedTeam
```

Pick a model with reliable tool calling and give the Ollama server a context of at least 32k tokens
(`OLLAMA_CONTEXT_LENGTH`); its default is too small for the agents' context packets. Check one investigation first: with
a wrong chat template, tool calls come back as plain text and the agents stall without an error.
