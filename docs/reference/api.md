# HTTP API reference

The Vigil API is an ASP.NET Core minimal API in [Vigil.Api](../../src/Vigil.Api). It starts investigations, serves their
read models and live event stream, records human decisions, and lets a lead curate persistent memory. It never runs
agent code: commands go to Temporal workflows by name, reads come from the PostgreSQL event log and stores.

The machine-readable contract is [docs/api/openapi.json](../api/openapi.json). It is generated from the code and checked
by a snapshot test, so it is the source of truth for schemas. This page adds the rules the schema cannot express.

Sources: [Program.cs](../../src/Vigil.Api/Program.cs),
[InvestigationEndpoints.cs](../../src/Vigil.Api/Investigations/InvestigationEndpoints.cs),
[MemoryEndpoints.cs](../../src/Vigil.Api/Memory/MemoryEndpoints.cs),
[ApiModels.cs](../../src/Vigil.Api/Investigations/ApiModels.cs),
[InvestigationCommands.cs](../../src/Vigil.Api/Investigations/InvestigationCommands.cs),
[EventFeed.cs](../../src/Vigil.Api/Investigations/EventFeed.cs),
[DevAuthentication.cs](../../src/Vigil.Api/Auth/DevAuthentication.cs).

## Endpoints

| Method | Path | Operation | Policy | Success |
| --- | --- | --- | --- | --- |
| GET | `/api/system/info` | `GetSystemInfo` | anonymous | 200 |
| GET | `/health` | health check (all checks) | anonymous | 200 |
| GET | `/alive` | liveness check (`live` tag only) | anonymous | 200 |
| GET | `/openapi/v1.json` | OpenAPI document (Development and Testing only) | anonymous | 200 |
| POST | `/api/investigations` | `CreateInvestigation` | Decide | 201 |
| GET | `/api/investigations` | `ListInvestigations` | Read | 200 |
| GET | `/api/investigations/{id}` | `GetInvestigation` | Read | 200 |
| GET | `/api/investigations/{id}/events` | `StreamInvestigationEvents` (SSE) | Read | 200 |
| GET | `/api/investigations/{id}/context/{packetId}` | `GetContextPacket` | Read | 200 |
| GET | `/api/investigations/{id}/findings` | `ListFindings` | Read | 200 |
| GET | `/api/investigations/{id}/evidence` | `ListEvidence` | Read | 200 |
| POST | `/api/investigations/{id}/review` | `SubmitReview` | Decide | 200 |
| POST | `/api/investigations/{id}/actions/{actionId}/decision` | `DecideAction` | Decide | 200 |
| POST | `/api/investigations/{id}/questions/{requestId}/answer` | `AnswerQuestion` | Decide | 200 |
| GET | `/api/agents` | `ListAgents` | Read | 200 |
| GET | `/api/memory` | `ListMemory` | Read | 200 |
| POST | `/api/memory/status` | `ChangeMemoryStatus` | Curate | 200 |

The health endpoints come from [ServiceDefaultsExtensions.cs](../../src/Vigil.ServiceDefaults/ServiceDefaultsExtensions.cs).
They return only the aggregate status text. The OpenAPI document is mapped by `MapOpenApi()` with its default route.

In the full Docker mode the built UI is copied into the API's `wwwroot` and served as static files, before
authentication. There is no SPA fallback route.

## Authentication and authorization

Authorization is deny-by-default: the fallback policy requires an authenticated user, so any endpoint without explicit
metadata needs one. Public endpoints say `AllowAnonymous`. Endpoints depend only on the named policies, so another
authentication scheme can replace the current one without changing them.

| Policy | Name | Requires | Used for |
| --- | --- | --- | --- |
| Read | `vigil.read` | an authenticated user | investigations, events, context packets, findings, evidence, agents, memory list |
| Decide | `vigil.decide` | authenticated, role `analyst` | create investigations, decide actions, answer questions, review reports |
| Curate | `vigil.curate` | authenticated, role `lead` | take memory items out of use or put them back |

The only scheme today is a local placeholder, `VigilDev` (`DevAuthenticationHandler`):

| Setting | Effect |
| --- | --- |
| `Vigil:Auth:Mode` | `Dev` enables the scheme. Default: `Dev` in the Development and Testing environments, `None` elsewhere. In any other mode nobody is authenticated, so every protected endpoint answers 401 (fails closed). |
| `Vigil:Auth:DevUser` | The single local identity. Default `dev-analyst@vigil.local`. Checked at startup: 1 to 256 characters, no control characters. |
| `Vigil:Auth:DevRoles` | Comma-separated roles. Default `analyst`. The AppHost sets `analyst,lead` for `aspire run` and `analyst` for a Docker deployment. |

Only in the `Testing` environment may a request choose its identity with the `X-Vigil-User` and `X-Vigil-Roles` headers.
Everywhere else those headers are ignored. A header user that is not a valid actor fails authentication (401).

The actor recorded with a human decision is always the authenticated user's name. Request bodies cannot name an actor.

Status codes for authorization:

- **401** when the request is not authenticated (mode other than `Dev`, or an invalid test header).
- **403** when the user lacks the role a policy needs (for example `ChangeMemoryStatus` without `lead`).

See [ADR-014](../adr/0014-security-review-and-fixes.md) for the reasoning.

## Common behaviour

### JSON

- Property names are camelCase (ASP.NET Core web defaults).
- Enums are written and read as their names (`JsonStringEnumConverter`), for example `"ChildWorkflow"`.
- Number handling is strict: a number sent as a JSON string is refused with 400.
- `TimeSpan` values are strings in the form `[d.]hh:mm:ss[.fffffff]`, for example `"04:00:00"` or `"1.00:00:00"`.

### Errors

Errors are [RFC 9457](https://www.rfc-editor.org/rfc/rfc9457) ProblemDetails (`application/problem+json`).

| Status | When |
| --- | --- |
| 400 | Body or parameter validation failed (a `ValidationProblem` with an `errors` map keyed by field), malformed JSON, an invalid `Idempotency-Key`, or a host name not in `AllowedHosts`. |
| 401 | Not authenticated. |
| 403 | Authenticated without the required role. |
| 404 | Unknown investigation, context packet or memory item. |
| 409 | The workflow refused the command (see each endpoint), or the investigation is closed. |
| 422 | An `Idempotency-Key` was reused for a different decision. |

Refused commands are turned into ProblemDetails by `CommandRejectedHandler`, with a `title` and a `detail` message.

### Text fields written by people

Fields marked *human text* below (`[HumanText]`, [HumanTextAttribute.cs](../../src/Vigil.Api/Investigations/HumanTextAttribute.cs))
may contain tab, line feed and carriage return, but no other control characters. The domain applies the same rule to
decisions that reach a workflow another way.

### Response headers

Every response carries:

| Header | Value |
| --- | --- |
| `Content-Security-Policy` | `default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self' data:; connect-src 'self'; object-src 'none'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'` |
| `X-Content-Type-Options` | `nosniff` |
| `Referrer-Policy` | `strict-origin-when-cross-origin` |

Host filtering is on: `AllowedHosts` in [appsettings.json](../../src/Vigil.Api/appsettings.json) is
`localhost;127.0.0.1;[::1]`. Any other `Host` header is answered 400.

### Refused-request log

[RefusedRequestLogging.cs](../../src/Vigil.Api/RefusedRequestLogging.cs) logs a warning (event id 4000, category
`Vigil.Api.RefusedRequests`) for every 401 or 403, and for every other 4xx answer to a request that is not GET or HEAD.
It records method, path, status, actor and endpoint name. It never records the body or the query string. Control
characters in the path and actor are written as `\uXXXX`.

## Idempotency-Key

The three decision endpoints and `ChangeMemoryStatus` accept an optional `Idempotency-Key` request header.
`CreateInvestigation` does not; its idempotency comes from the `id` field.

Decision endpoints (`SubmitReview`, `DecideAction`, `AnswerQuestion`):

1. An empty or whitespace-only header counts as absent.
2. A key has 1 to 128 characters from `A-Z`, `a-z`, `0-9`, `-` and `_` (a UUID fits). Anything else is 400
   `Invalid Idempotency-Key`.
3. The key becomes the Temporal Update id, `{UpdateName}:{key}` (for example `DecideAction:7f3c...`). Temporal returns
   the first result for a repeated Update id within a workflow run, so a retry gets the original receipt.
4. The API then compares the request with the `HUMAN_DECISION` event that the first request recorded: subject (action or
   request id), decision, actor, reason, and for a review the instructions. If they differ, the answer is 422
   `Idempotency-Key reused`. The earlier decision stands; send the new decision with a new key.

`ChangeMemoryStatus`: the key follows the same format rule (400 `Invalid Idempotency-Key`). The curation workflow id is `memory-status-` plus the first 32 hex
digits of SHA-256 over actor, scope, item id, status and key. A repeat of the same request returns the first result
(`UseExisting` while running, `RejectDuplicate` once finished, then the stored result is read). The same key from another
person or with another request is a different change. Without a key every request gets a new random workflow id.

## Investigations

### POST /api/investigations

Creates an investigation from an alert. Starts `InvestigationWorkflow` with Update-with-Start on the `Open` Update, so the
response returns once the investigation is registered and can be read.

Request body (`CreateInvestigationRequest`):

| Field | Type | Required | Rules |
| --- | --- | --- | --- |
| `scenario` | string | yes | 1 to 100 characters, `^[a-z0-9][a-z0-9-]*$`. The synthetic dataset the read-only tools query, e.g. `suspicious-laptop`. |
| `alert` | string | yes | 1 to 8,000 characters, human text. The alert the SOC Manager starts from. |
| `id` | string | no | 3 to 64 characters, `^[a-z0-9][a-z0-9-]*$`. Client-chosen id for idempotent creation. When absent: `inv-{yyyyMMdd-HHmmss}-{8 hex}` (UTC). |
| `settings` | object | no | Budgets, limits and SLAs. Defaults apply when absent. |

`settings` (`InvestigationSettings`, [AgentRuns.cs](../../src/Vigil.Contracts/Agents/AgentRuns.cs); ranges from
[InvestigationLimits.cs](../../src/Vigil.Contracts/Agents/InvestigationLimits.cs)):

| Field | Default | Allowed | Meaning |
| --- | --- | --- | --- |
| `tokenBudget` | 400,000 | 1 to 2,000,000 | Tokens all agents together may spend. |
| `modelCallBudget` | 200 | 1 to 500 | Model calls all agents together may make. |
| `maxTasksPerAgent` | 3 | 1 to 10 | Delegation cap per specialist. |
| `maxRounds` | 6 | 1 to 20 | Manager rounds before the run stops without a report. |
| `continueAsNewAfterEvents` | 0 | 0 to 50,000 | Continue-as-new once history exceeds this many events (0: only when Temporal suggests it). |
| `managerIterationsPerRound` | null | null or 1 to 50 | Overrides the manager's model-call cap per round (null: the catalog value). |
| `requireReview` | true | `false` only in Development and Testing | Wait for the analyst's review before closing. |
| `humanSla` | null (4 hours) | null or 1 minute to 7 days | Response SLA of a human task; past it the task is escalated. |
| `informationTimeout` | null (24 hours) | null or 1 minute to 7 days | How long the manager waits for an answer before continuing without one. |
| `maxReviewCycles` | 3 | 0 to 5 | How often the analyst may send the report back. |

A value out of range is 400 with an `errors` key such as `settings.tokenBudget`. The workflow clamps the settings into
the same ranges again, because Temporal is a second way in.

Responses:

| Status | Body | When |
| --- | --- | --- |
| 201 | `InvestigationTicket` `{ investigationId, status }`, `Location: /api/investigations/{id}` | Created, or the same `id` is still running (the call attaches to it). `status` is the domain status name: `Open`, `Reported` or `Closed`. |
| 400 | ValidationProblem | Field rules, settings ranges, or `requireReview: false` outside Development and Testing. |
| 409 | ProblemDetails `Investigation exists` | The `id` belongs to an investigation that already ran and is closed. Ids are never reused. |

The 409 has three sources. Temporal refuses a duplicate id while it remembers the closed workflow (`RejectDuplicate`).
The investigation registry remembers for good: an id it holds that Temporal no longer knows is refused before starting.
And if another start takes the id between that check and this start, the new workflow's registration refuses it
(`InvestigationExists`), and the API reads that failure and answers the same 409.

### GET /api/investigations

The dashboard. Returns `InvestigationSummary[]`, newest `startedAt` first, then by id.

| Field | Meaning |
| --- | --- |
| `id`, `scenario`, `alert` | Identity and input. |
| `status` | `running`, `awaiting_approval`, `awaiting_answer`, `awaiting_review`, `closed` (analyst accepted or rejected the report) or `completed` (finished without a review). |
| `startedAt`, `updatedAt` | Times from the event log. |
| `classification`, `confidence` | From the current report, if any. |
| `disposition` | How the analyst closed it, if closed. |
| `pendingApprovals`, `pendingQuestions`, `awaitingReview`, `escalated` | Open human tasks. |
| `delegations` | Delegations so far. |
| `lastSeq` | The last event folded in. |

### GET /api/investigations/{id}

The workspace read model, `InvestigationProjection`
([InvestigationProjection.cs](../../src/Vigil.Contracts/Projections/InvestigationProjection.cs)). 404 when no event
exists for the id.

| Field | Meaning |
| --- | --- |
| `id`, `scenario`, `alert`, `status`, `startedAt`, `updatedAt` | As in the summary. |
| `lastSeq`, `eventCount` | The last event folded in (a resume point for the stream) and how many events. |
| `report`, `previousReports` | The report under review (`subject`, `classification`, `confidence`, `summary`) and reports sent back earlier. |
| `disposition` | How the analyst closed it. |
| `pending` | Human tasks: `id`, `kind` (`approval`, `information`, `review`), `summary`, `requestedAt`, `dueAt`, `escalated`. |
| `actions` | Proposed response actions: `id`, `kind`, `target`, `reason`, `evidence`, `status` (`pending`, `approved`, `rejected`, `executed`, `refused`), `decisionId`, `refusal`. |
| `decisions` | Human decisions as audited: `id`, `kind`, `subject`, `decision`, `actor`, `reason`, `detail`, `at`. |
| `counters` | `modelCalls`, `toolCalls`, `tokens`, `delegations`, `results`. |
| `graph` | The agent tree as it ran: `nodes` (manager, specialists, sub-agents) and `edges` (delegations). |
| `timeline` | Key events: `seq`, `at`, `type`, `actor`, `summary`. |
| `conflicts` | Contradictory findings: `first`, `second`, their agents, `reason`, `state` (`open`, `resolved`, `unresolved`), `resolution`. |

The API builds these read models in memory from the event log with `InvestigationProjector`
([ReadModels.cs](../../src/Vigil.Api/Investigations/ReadModels.cs)). Each read first folds in events appended since the
last read. A restarted API rebuilds them from the log.

### GET /api/investigations/{id}/events

The investigation's events as [Server-Sent Events](https://html.spec.whatwg.org/multipage/server-sent-events.html)
(`text/event-stream`). The same code path serves the live view, reconnects and replays. See
[ADR-003](../adr/0003-live-ui-transport.md).

Parameters:

| Name | In | Meaning |
| --- | --- | --- |
| `Last-Event-ID` | header | Resume after this sequence number. Sent by a reconnecting `EventSource`. |
| `fromSeq` | query | Resume after this sequence number. Used when there is no valid `Last-Event-ID`. |

Resume rule (`EventFeed.ResumeAfter`): a `Last-Event-ID` made only of digits wins. Otherwise `fromSeq` is used; a
negative or missing `fromSeq` means 0, the start of the log.

Each SSE message:

| SSE field | Value |
| --- | --- |
| `event` | The event type, for example `TOOL_CALL_END` (see [events.md](events.md)). |
| `id` | The event's sequence number. |
| `data` | An `EventEnvelope` as JSON. |
| `retry` | `2000` (milliseconds) on the first message of a connection only. |

`EventEnvelope`:

| Field | Meaning |
| --- | --- |
| `seq` | Sequence number in the event log. |
| `eventId` | The event's deterministic id. |
| `type` | The event type. |
| `actor` | Who caused it: an agent, a person, or `vigil`. |
| `occurredAt` | When the workflow says it happened. |
| `recordedAt` | When the log stored it. |
| `workflowId` | The workflow that emitted it, if any. |
| `payload` | The event's JSON payload (`{}` when empty). |

Sequence numbers come from one log for all investigations. Within one stream they increase, but they are not
contiguous.

Heartbeat: when no event arrives for `Vigil:Stream:HeartbeatSeconds` (default 15 seconds), the stream sends an SSE
message with `event: heartbeat` and no `id`. Its `data` is an envelope with `type` `heartbeat`, `seq` set to the last
sequence number sent, an empty `eventId`, actor `vigil` and payload `{}`. The stream also re-reads the log at that point,
in case a notification was lost.

End of stream: the stream ends after it sends `INVESTIGATION_COMPLETED`. A client that resumes at or after that event
gets an empty stream that ends at once.

Delivery: subscribers to one investigation share one in-memory tail of its log. New events are found through PostgreSQL
`LISTEN/NOTIFY`; one read per append serves every subscriber. Each subscriber reads pages of up to 200 events at its own
pace.

404 when no event exists for the id (checked before the stream starts).

### GET /api/investigations/{id}/context/{packetId}

A context packet one agent invocation received, and the id of the same agent's previous packet (the diff base for the
Context Inspector, [ADR-006](../adr/0006-context-inspector-and-replay.md)).

`packetId` is a catch-all route segment, because a packet id contains slashes: `{workflowId}/ctx-{n}`.

Response `ContextPacketResponse`:

| Field | Meaning |
| --- | --- |
| `packet.id`, `packet.investigationId`, `packet.agent`, `packet.workflowId` | Identity. |
| `packet.text` | Exactly what the agent was given. |
| `packet.sha256` | Hash of `text`. |
| `packet.estimatedTokens` | Estimate, about four characters per token. |
| `packet.sources` | The artifacts included: `id`, `kind`, `sha256`. |
| `packet.createdAt` | When it was built. |
| `previousPacketId` | The same agent's latest earlier packet, or null. |

404 when the investigation has no packet with that id.

### GET /api/investigations/{id}/findings

Every agent's stored findings (`FindingsRecord[]`, oldest first). These are the same views the agents' `list_findings`
tool returns, read from the artifact store.

| Field | Meaning |
| --- | --- |
| `artifactId` | The findings artifact. |
| `agent` | The agent that wrote them. |
| `summary` | Its summary. |
| `observations` | `statement`, `evidenceRefs`. |
| `inferences` | `statement`, `confidence` (0.0 to 1.0), `evidenceRefs`. |
| `limitations` | What the agent could not establish. |

404 when no event exists for the id.

### GET /api/investigations/{id}/evidence

The evidence the agents' tools collected (`EvidenceRecord[]`, oldest first), with provenance and an integrity check.

| Field | Meaning |
| --- | --- |
| `evidenceId` | The artifact id without the `{investigationId}/` prefix, e.g. `ev-net-001`. |
| `collectedBy`, `source`, `collectedAt` | Provenance. |
| `sha256` | The stored hash. |
| `intact` | True when the SHA-256 of `content` still matches `sha256`, computed on every read. |
| `content` | The evidence as JSON text. |

404 when no event exists for the id.

### POST /api/investigations/{id}/actions/{actionId}/decision

Approves or rejects a proposed response action. Runs the workflow's `DecideAction` Update. See
[ADR-004](../adr/0004-human-in-the-loop.md).

| Field | Type | Required | Rules |
| --- | --- | --- | --- |
| `decision` | string | yes | `approve` or `reject`. |
| `reason` | string | yes | 1 to 2,000 characters, human text. |

`actionId` is the action's id from the read model or the `HUMAN_APPROVAL_REQUIRED` event (`action-n`).

### POST /api/investigations/{id}/questions/{requestId}/answer

Answers a question the SOC Manager asked. Runs the `ProvideInformation` Update.

| Field | Type | Required | Rules |
| --- | --- | --- | --- |
| `answer` | string | yes | 1 to 4,000 characters, human text. |

`requestId` is the question's id (`info-n`).

### POST /api/investigations/{id}/review

Reviews the report under review. Runs the `SubmitReview` Update.

| Field | Type | Required | Rules |
| --- | --- | --- | --- |
| `verdict` | string | yes | `accept` (closes, report stands), `reject` (closes, analyst disagrees) or `request_more` (agents continue). |
| `reason` | string | yes | 1 to 2,000 characters, human text. |
| `instructions` | string | for `request_more` | Up to 4,000 characters, human text. What to investigate further. |
| `teach` | boolean | no | Default false. Keep this correction as a lesson in persistent memory ([ADR-012](../adr/0012-persistent-memory.md)). Only with `reject` or `request_more`. |
| `correctClassification` | string | no | Up to 32 characters, human text. Only with `teach`; one of `true_positive`, `false_positive`, `inconclusive`. |

### Decision responses

All three decision endpoints return 200 with a `DecisionReceipt`:

| Field | Meaning |
| --- | --- |
| `decisionId` | The audited decision, `decision-n`. |
| `subject` | What was decided: `action-n`, `info-n` or `report-n`. |
| `outcome` | The effect, e.g. `isolate_host WS-042: Approved`, `answered`, `reopened`, `closed (Accepted)`. |

Before it returns, the workflow has written a `HUMAN_DECISION` event (and `INVESTIGATION_REOPENED` for `request_more`).

Problem statuses:

| Status | Title | When |
| --- | --- | --- |
| 400 | — | Field rules, or an invalid `Idempotency-Key`. |
| 404 | `Unknown investigation` | No investigation with this id exists. |
| 409 | `Investigation closed` | The investigation exists but its workflow has finished. |
| 409 | `Decision refused` | The workflow's Update validator refused it. Nothing is recorded. The `detail` says why. |
| 422 | `Idempotency-Key reused` | See [Idempotency-Key](#idempotency-key). |

Reasons a validator refuses a decision (`InvalidHumanDecision`, from
[HumanLoop.cs](../../src/Vigil.Orchestration/Investigations/HumanLoop.cs) and
[Investigation.HumanLoop.cs](../../src/Vigil.Domain/Investigation.HumanLoop.cs)):

- Action: the investigation is closed; the action id is unknown; the action is already decided.
- Question: the investigation is closed; the request id is unknown; the question is no longer open (answered or
  expired); the answer is empty.
- Review: the investigation runs without review; no report awaits review; the investigation is closed; `request_more`
  without instructions; `request_more` when the report was already sent back `maxReviewCycles - 1` times; `teach` with
  `accept`; `correctClassification` without `teach` or with an unknown value.
- Any decision: the actor is missing, longer than 256 characters or has control characters; the reason is empty or has
  control characters other than tab and line breaks.

An unknown action or question id is a 409, not a 404: 404 is only for an unknown investigation.

## Agents

### GET /api/agents

The agent catalog as the worker published it: the latest version of each agent (`AgentView[]`). System prompts are not
included; they stay on the worker. `instructionsVersion` identifies the prompt.

| Field | Meaning |
| --- | --- |
| `name`, `description` | The agent. |
| `modelAlias` | The model alias the worker resolves. |
| `instructionsVersion` | Version of the system prompt. |
| `tools`, `collaborators` | Tool names and the agents it may call. |
| `placement` | `ChildWorkflow` or `InWorkflow`. |
| `maxModelCalls` | Model-call cap per run. |
| `context` | Context policy: which artifacts and agents' results it sees, token limit and memory policy. |

See [agents.md](agents.md) for the catalog itself.

## Memory

Persistent memory holds incident cases and lessons written from human decisions ([ADR-012](../adr/0012-persistent-memory.md)).
The API reads the memory store; changes run as the `MemoryCurationWorkflow` on the worker.

### GET /api/memory

The newest items of one memory scope.

| Query | Default | Rules |
| --- | --- | --- |
| `scope` | `default` | 1 to 200 characters. |
| `kind` | all | `incident_case` or `lesson`. |
| `limit` | 100 | 1 to 500. |

Returns `MemoryItemView[]`:

| Field | Meaning |
| --- | --- |
| `id`, `scope`, `kind` | Identity. |
| `investigationId`, `decisionId`, `decidedBy`, `decidedAt` | The human decision that wrote it. |
| `alert`, `entities` | The alert and its normalized (lowercase) identifiers. |
| `classification` | Case: the report's classification. Lesson: the classification the analyst named, if any. |
| `disposition` | Case: `accepted` or `rejected`. |
| `reason` | The analyst's reason. |
| `text` | What the agents are shown. |
| `status` | `in_use`, `not_in_use` or `conflict` (a lesson that contradicts another, out of use until a person settles it). |
| `expiresAt` | Cases expire; lessons do not. |
| `reviewBy` | When a person should look at a lesson again. |
| `conflictsWith` | The lessons this one contradicts. |
| `lastChange` | The last status change by a person: `status`, `actor`, `reason`, `at`. |

Embeddings are not returned.

### POST /api/memory/status

A lead takes a memory item out of use or puts it back.

| Field | Type | Required | Rules |
| --- | --- | --- | --- |
| `itemId` | string | yes | 1 to 512 characters. |
| `status` | string | yes | `not_in_use` or `in_use`. |
| `reason` | string | yes | 1 to 2,000 characters, human text. |
| `scope` | string | no | Up to 200 characters. Default `default`. |

Responses:

| Status | Body | When |
| --- | --- | --- |
| 200 | `MemoryStatusReceipt` `{ itemId, kind, investigationId, previous, status }` | The change was applied (or a keyed repeat returned the first result). |
| 400 | ValidationProblem | Field rules. |
| 403 | ProblemDetails | The user lacks the `lead` role. |
| 404 | `Unknown memory item` | No item with that id in that scope. |
| 409 | `Change refused` | The store refused it, for example putting back in use a lesson that still contradicts another. |

## System

### GET /api/system/info

Anonymous. Returns `{ "service": "Vigil.Api", "version": "<informational version>" }`. The version is the assembly's
informational version, or `unknown`.

### GET /health, GET /alive

Anonymous. `/health` runs every registered health check; `/alive` runs only the checks tagged `live`. Both return the
aggregate status text only. The AppHost uses `/health` as the API's HTTP health check.
