# Investigation events

Every investigation has an append-only event log. It is the source for the live UI, replay and the audit trail. This
page lists every event type, when it is written, by whom, and what its payload holds.

The types are constants in [`EventTypes`](../../src/Vigil.Contracts/Events/InvestigationEvent.cs). Names follow the
AG-UI vocabulary where one exists (`RUN_STARTED`, `RUN_FINISHED`, `TOOL_CALL_START`, `TOOL_CALL_END`).

## The event record

One entry is an [`InvestigationEvent`](../../src/Vigil.Contracts/Events/InvestigationEvent.cs):

| Field | Meaning |
| --- | --- |
| `EventId` | Deterministic id (see [Event ids](#event-ids)). Writes are idempotent on it. |
| `InvestigationId` | The investigation the event belongs to. |
| `Type` | One of the types below. |
| `Actor` | Who caused it: an agent name, a tool, `vigil` (the system), `context_broker`, or a human's name. |
| `OccurredAt` | When it happened. Workflow time for workflow events, the worker clock for activity events. |
| `Payload` | JSON object; fields per type below. |
| `WorkflowId` | The workflow that wrote it (optional). |
| `TraceId` | OpenTelemetry trace id; set only on tool and model-call events. |

The store wraps it in a [`StoredEvent`](../../src/Vigil.Contracts/Events/InvestigationEvent.cs) with `Seq`, a global,
strictly increasing sequence number, and `RecordedAt`, the database clock at insert time.

Payloads are serialized with `JsonSerializerDefaults.Web`: property names are camelCase, `DateTimeOffset` values are
ISO 8601 strings, and `TimeSpan` values are strings such as `"04:00:00"` or `"1.00:00:00"`. A NUL character in a
workflow event's strings is replaced by U+FFFD, because PostgreSQL `jsonb` rejects `\u0000`
([`WorkflowEvents.Storable`](../../src/Vigil.Orchestration/Events/WorkflowEvents.cs)).

## The event log store

- Port: [`IEventLog`](../../src/Vigil.Contracts/Persistence/Ports.cs) with `AppendAsync`, `ReadAsync` (one
  investigation, after a sequence number) and `ReadAllAsync` (every investigation, for read models).
- PostgreSQL: [`PostgresStores`](../../src/Vigil.Infrastructure/Persistence/PostgresStores.cs), table
  `investigation_events` ([`VigilDbContext`](../../src/Vigil.Infrastructure/Persistence/VigilDbContext.cs)).
  - `seq` is an identity column (`GENERATED ALWAYS`) and the primary key. It is global, so one investigation's
    sequence numbers increase but have gaps.
  - `event_id` has a unique index; an insert uses `ON CONFLICT (event_id) DO NOTHING`, so a retried or replayed write
    never duplicates an event.
  - `payload` is `jsonb`. `recorded_at` defaults to `clock_timestamp()`.
  - Every append runs in one transaction that first takes a transaction-scoped advisory lock. Sequence numbers
    therefore commit in increasing order: a reader that resumes after `seq` n never misses a lower number that commits
    later.
  - The same transaction calls `pg_notify('vigil_events', <investigationId>)`. PostgreSQL delivers the notification
    on commit, after the events are visible.
- In memory (tests and demos): [`InMemoryStores`](../../src/Vigil.Infrastructure/Persistence/InMemoryStores.cs), with
  the same idempotency and ordering under a lock.
- No code updates or deletes events. The API connects with its own login,
  [`vigil_api`](../../src/Vigil.Infrastructure/Persistence/ApiDatabaseRole.cs), which has `SELECT` only, so the API
  cannot change the log. Only the worker writes it.
- Notifications: [`PostgresEventListener`](../../src/Vigil.Infrastructure/Persistence/PostgresEventListener.cs) holds
  one `LISTEN` connection in the API and fans signals out through
  [`EventSignalHub`](../../src/Vigil.Infrastructure/Persistence/EventSignalHub.cs). A signal carries no data;
  subscribers re-read the log from their last sequence number, so a missed or coalesced signal loses nothing. After a
  reconnect the listener signals every subscriber.

The API streams the log as Server-Sent Events, with `seq` as the SSE `id` and the type as the SSE `event`. See
[api.md](api.md) and [ADR-003](../adr/0003-live-ui-transport.md). The read model is built from the log by
[`InvestigationProjector`](../../src/Vigil.Contracts/Projections/InvestigationProjector.cs).

## Event ids

Every id is deterministic, so a retry or a replay writes the same id and the idempotent append skips it.

| Written by | Id form | Source |
| --- | --- | --- |
| Workflow code (buffered, flushed by the `Vigil.Events.Emit` local activity) | `{workflowId}@{runId}#{n}` | [`WorkflowEvents`](../../src/Vigil.Orchestration/Events/WorkflowEvents.cs) |
| Tool activities | `{workflowId}@{runId}/{activityId}#start-{attempt}`, `#error-{attempt}`, `#end` | [`ToolEventsInterceptor`](../../src/Vigil.Orchestration/Interceptors/ToolEventsInterceptor.cs) |
| Model calls | `{workflowId}@{runId}/{activityId}#model-{attempt}` | [`RecordingChatClient`](../../src/Vigil.Worker/Models/RecordingChatClient.cs) |
| Other activities | Derived from the id of the record they write, e.g. `{artifactId}#created` | per type below |

- `n` counts the events one workflow run has added, from 1. The run id keeps ids unique across continue-as-new.
- Activity ids restart in every run, so activity event ids include the run id too
  ([`ActivityEventIds`](../../src/Vigil.Orchestration/Events/ActivityEventIds.cs)).
- Workflow events are buffered and written at step boundaries. Flushes run one at a time, so events are stored in the
  order the workflow added them. A batch leaves the buffer only after it is written.

Ids that appear in payloads:

| Thing | Form |
| --- | --- |
| Investigation workflow | the investigation id |
| Specialist child workflow | `{parentWorkflowId}/{agent}-{n}` |
| Task (manager delegations) | `task-{n}` |
| Context packet | `{workflowId}/ctx-{n}` |
| Findings artifact | `{workflowId}/findings` (child workflow) or `{workflowId}/{agent}-{n}/findings` (in-workflow agent) |
| Proposed action | `action-{n}` |
| Question to the analyst | `info-{n}` |
| Report under review | `report-{n}` |
| Human decision | `decision-{n}` |
| Conflict | `conflict-{n}` |
| Memory item | `{scope}/{investigationId}/{decisionId}/{kind}` |

## Event types

Actors used below: `soc_manager` is the SOC Manager agent; `<agent>` is any agent name; `<human>` is the person who made
the decision (the authenticated user name the API passes to the workflow).

### Investigation lifecycle

#### `INVESTIGATION_STARTED`

- When: once, after the investigation workflow registered the investigation (not again after continue-as-new).
- Where: [`InvestigationWorkflow`](../../src/Vigil.Orchestration/Workflows/InvestigationWorkflow.cs).
- Actor: `vigil`.

| Field | Type | Meaning |
| --- | --- | --- |
| `scenario` | string | The scenario the investigation runs against. |
| `alert` | string | The alert text. |

#### `INVESTIGATION_COMPLETED`

- When: once, as the investigation workflow finishes, right after the manager's `RUN_FINISHED`. The SSE stream ends
  after this event.
- Where: [`InvestigationWorkflow`](../../src/Vigil.Orchestration/Workflows/InvestigationWorkflow.cs).
- Actor: `vigil`.

| Field | Type | Meaning |
| --- | --- | --- |
| `stopReason` | string | `report` (a report was submitted), `budget` (budget exhausted) or `max_rounds`. |
| `classification` | string or null | The report's classification: `true_positive`, `false_positive` or `inconclusive`. |
| `confidence` | number or null | The report's confidence, 0 to 1. |
| `disposition` | string or null | `Accepted` or `Rejected` once the analyst closed the review; null without review. |
| `delegations` | number | Delegations started in the investigation workflow. |
| `findings` | number | Findings returned to the manager by its collaborators. |
| `actions` | array | Each proposed action: `id`, `kind`, `target`, `status` (`Pending`, `Approved`, `Rejected`, `Executed`). |
| `decisions` | number | Human decisions recorded. |

### Agent runs and delegation

#### `RUN_STARTED`

- When: an agent run starts in its own workflow, after its context packet was built (so `CONTEXT_TRANSFERRED` comes
  first). For the manager: once per investigation. For a specialist: once per child workflow. Agents that run inside
  the caller's workflow (`InWorkflow` placement) get no `RUN_STARTED`; their run is bracketed by `TASK_REQUESTED` and
  `TASK_RESULT`.
- Where: [`InvestigationWorkflow`](../../src/Vigil.Orchestration/Workflows/InvestigationWorkflow.cs),
  [`SpecialistWorkflow`](../../src/Vigil.Orchestration/Workflows/SpecialistWorkflow.cs).
- Actor: the agent.

| Field | Type | Meaning |
| --- | --- | --- |
| `agent` | string | Agent name. |
| `parentWorkflowId` | string or null | Specialists only: the workflow that started the child workflow. |
| `instructionsVersion` | string | Version of the agent's prompt, from its pinned spec. |
| `contextPacket` | string | Id of the context packet the agent received. |

#### `RUN_FINISHED`

- When: the manager's run ends (once, before `INVESTIGATION_COMPLETED`), or a specialist's child workflow stored its
  findings.
- Where: [`InvestigationWorkflow`](../../src/Vigil.Orchestration/Workflows/InvestigationWorkflow.cs),
  [`SpecialistWorkflow`](../../src/Vigil.Orchestration/Workflows/SpecialistWorkflow.cs).
- Actor: the agent.

| Field | Type | Meaning |
| --- | --- | --- |
| `agent` | string | Agent name. |
| `summary` | string | Manager: the text of its last response. Specialist: the findings summary. |
| `findings` | object | Specialists only: the findings artifact reference, `{ id, kind, sha256 }`. |

#### `TASK_REQUESTED`

- When: an agent delegates a task to a collaborator through a tool, and the delegation was allowed. A refused
  delegation (cap or budget) returns a refusal to the agent and writes no event.
- Where: [`DelegateToAgentFunction`](../../src/Vigil.Orchestration/Tools/DelegateToAgentFunction.cs) (child workflow),
  [`AgentAsToolFunction`](../../src/Vigil.Orchestration/Tools/AgentAsToolFunction.cs) (in workflow).
- Actor: the calling agent.

| Field | Type | Meaning |
| --- | --- | --- |
| `from` | string | Calling agent. |
| `to` | string | Collaborator agent. |
| `task` | string | The task text. |
| `taskId` | string or null | `task-{n}` when the manager delegates; null for a specialist's own sub-agents. |
| `placement` | string | `ChildWorkflow` or `InWorkflow`. |
| `workflowId` | string | The child workflow id, or the current workflow id for `InWorkflow`. |

#### `TASK_RESULT`

- When: the collaborator returned its findings, after they were stored (`ARTIFACT_CREATED`).
- Where: same as `TASK_REQUESTED`.
- Actor: the collaborator agent.

| Field | Type | Meaning |
| --- | --- | --- |
| `from` | string | Collaborator agent. |
| `to` | string | Calling agent. |
| `taskId` | string or null | As in `TASK_REQUESTED`. |
| `summary` | string | The findings summary. |
| `findings` | string | Id of the findings artifact. |

#### `CONTEXT_TRANSFERRED`

- When: the context broker built, stored and handed a context packet to an agent; once per agent invocation.
- Where: the `Vigil.Context.Build` activity in
  [`InvestigationActivities`](../../src/Vigil.Orchestration/Activities/InvestigationActivities.cs).
- Actor: `context_broker`. Event id: `{packetId}#transferred`.
- See [ADR-006](../adr/0006-context-inspector-and-replay.md).

| Field | Type | Meaning |
| --- | --- | --- |
| `agent` | string | The receiving agent. |
| `requestedBy` | string | Who asked: the delegating agent, or `analyst` for the manager's first packet. |
| `packetId` | string | Packet id, `{workflowId}/ctx-{n}`. |
| `sha256` | string | Hash of the packet text. |
| `estimatedTokens` | number | Estimated size (about four characters per token). |
| `sources` | array | Artifacts included: `{ id, kind, sha256 }` each. |

#### `ARTIFACT_CREATED`

- When: an agent's findings were stored as a `finding` artifact. Evidence artifacts (written by the data tools) and
  action artifacts are stored without this event.
- Where: the `Vigil.Artifacts.StoreFindings` local activity in
  [`InvestigationActivities`](../../src/Vigil.Orchestration/Activities/InvestigationActivities.cs).
- Actor: the agent whose findings these are. Event id: `{artifactId}#created`.

| Field | Type | Meaning |
| --- | --- | --- |
| `artifact` | object | `{ id, kind, sha256 }`; `kind` is `finding`. |
| `summary` | string | The findings summary. |

### Tools and model calls

#### `TOOL_CALL_START`, `TOOL_CALL_ERROR`, `TOOL_CALL_END`

- When: for every activity whose type starts with `Vigil.Tools.` and that runs in an investigation scope.
  `TOOL_CALL_START` per attempt, `TOOL_CALL_ERROR` per failed attempt, `TOOL_CALL_END` once, when an attempt succeeds.
  A tool retried three times yields three starts, two errors and one end. A cancelled attempt writes no error event.
  In-workflow state tools and the response-action tools are not activities and write none of these.
- Where: [`ToolEventsInterceptor`](../../src/Vigil.Orchestration/Interceptors/ToolEventsInterceptor.cs).
- Actor: the tool, i.e. the activity type without the prefix (for example `QueryAuthEvents`, `SearchMemory`).
- `TraceId` is set.

| Type | Fields |
| --- | --- |
| `TOOL_CALL_START` | `tool` (string), `attempt` (number), `arguments` (array of the activity's arguments) |
| `TOOL_CALL_ERROR` | `tool`, `attempt`, `error` (exception type name), `message` (exception message) |
| `TOOL_CALL_END` | `tool`, `attempt`, `durationMs` (number) |

#### `MODEL_CALL`

- When: a model call attempt returned a response, inside the plugin's model-call activity on the worker. It is the
  investigation's usage record. A failed attempt writes no event. A failed write fails the activity, so the record is
  never silently incomplete. Prompts and completions are not copied into the event.
- Where: [`RecordingChatClient`](../../src/Vigil.Worker/Models/RecordingChatClient.cs).
- Actor: the agent, read from the marker in its instructions; `unknown` if absent.
- `TraceId` is set. See [ADR-010](../adr/0010-model-usage-and-cost.md).

| Field | Type | Meaning |
| --- | --- | --- |
| `agent` | string | Agent name. |
| `modelAlias` | string | The model alias the agent uses. |
| `model` | string or null | The model id the response reports. |
| `servedModel` | string or null | The model the provider says it served. |
| `inputTokens` | number or null | Input tokens, including cached ones. |
| `cachedInputTokens` | number or null | Cached input tokens. |
| `outputTokens` | number or null | Output tokens, including reasoning. |
| `reasoningTokens` | number or null | Reasoning tokens. |
| `totalTokens` | number or null | Total tokens. |
| `cost` | object or null | `{ amount, currency, source, priceVersion }` from the configured price table; `source` is `local`. Null without a price. |
| `gatewayCost` | number or null | The gateway's own cost figure, as a cross-check. |
| `gatewayCallId` | string or null | The gateway's call id. |
| `latencyMs` | number | Latency of the call. |
| `attempt` | number | Activity attempt. |
| `finishReason` | string or null | The response's finish reason. |

### Human in the loop

See [ADR-004](../adr/0004-human-in-the-loop.md). All of these are written by
[`HumanLoop`](../../src/Vigil.Orchestration/Investigations/HumanLoop.cs) unless noted.

#### `HUMAN_APPROVAL_REQUIRED`

- When: the manager proposed a response action (`isolate_host`, `disable_account`, `block_ip`) and it passed the policy
  checks. The action now waits for a human decision.
- Actor: `soc_manager`.

| Field | Type | Meaning |
| --- | --- | --- |
| `actionId` | string | `action-{n}`. |
| `kind` | string | The action tool name. |
| `target` | string | Host, account or IP. |
| `reason` | string | The manager's reason. |
| `evidence` | array of string | Cited evidence ids. |
| `dueAt` | string (time) | Response SLA; after it the task is escalated. |

#### `ACTION_REFUSED`

- When: a proposed action failed the policy checks (known action kind, cited evidence recorded in this investigation
  that names the target, not already proposed or rejected). It never reaches a human. See
  [ADR-014](../adr/0014-security-review-and-fixes.md).
- Actor: `soc_manager`.

| Field | Type | Meaning |
| --- | --- | --- |
| `kind` | string | The action tool name. |
| `target` | string | The proposed target. |
| `reason` | string | The manager's reason. |
| `evidence` | array of string | Cited evidence ids. |
| `refusal` | string | Why policy refused it. |

#### `ACTION_EXECUTED`

- When: an action a human approved was carried out (simulated: no system is touched). It is also stored as an `action`
  artifact.
- Where: the `Vigil.Actions.Execute` activity in
  [`ResponseActionActivities`](../../src/Vigil.Orchestration/Activities/ResponseActionActivities.cs).
- Actor: `vigil`. Event id: `{investigationId}/{actionId}#executed`.

| Field | Type | Meaning |
| --- | --- | --- |
| `actionId` | string | `action-{n}`. |
| `kind` | string | The action tool name. |
| `target` | string | The target. |
| `simulated` | boolean | Always `true`. |
| `decisionId` | string | The approving decision. |
| `approvedBy` | string | Who approved it. |
| `record` | object | The action artifact reference, `{ id, kind, sha256 }`. |

#### `INFORMATION_REQUEST`

- When: the manager asked the analyst a question with the `request_human_input` tool.
- Actor: `soc_manager`.

| Field | Type | Meaning |
| --- | --- | --- |
| `requestId` | string | `info-{n}`. |
| `question` | string | The question. |
| `dueAt` | string (time) | Response SLA. |
| `expiresAt` | string (time) | When the manager stops waiting. |

#### `INFORMATION_EXPIRED`

- When: a question reached its timeout unanswered; the manager continues without an answer.
- Actor: `vigil`.

| Field | Type | Meaning |
| --- | --- | --- |
| `requestId` | string | `info-{n}`. |
| `timeout` | string (duration) | The information timeout that applied. |

#### `REVIEW_REQUESTED`

- When: the manager submitted a report and the investigation requires review. Written again for each new report after
  the analyst sent one back.
- Actor: `vigil`.

| Field | Type | Meaning |
| --- | --- | --- |
| `subject` | string | `report-{n}`. |
| `classification` | string | The report's classification. |
| `confidence` | number | The report's confidence. |
| `summary` | string | The report's summary. |
| `dueAt` | string (time) | Response SLA. |

#### `ESCALATION`

- When: a pending approval, question or review passed its response SLA. Once per task; the workflow keeps waiting.
- Actor: `vigil`.

| Field | Type | Meaning |
| --- | --- | --- |
| `subject` | string | `action-{n}`, `info-{n}` or `report-{n}`. |
| `sla` | string (duration) | The SLA that was missed. |
| `escalateTo` | string | Always `soc_lead`. |

#### `HUMAN_DECISION`

- When: a human decided: approved or rejected an action, answered a question, or reviewed the report. This is the audit
  trail. It is written before the workflow answers the command.
- Actor: `<human>`.

| Field | Type | Meaning |
| --- | --- | --- |
| `decisionId` | string | `decision-{n}`. |
| `kind` | string | `Action`, `Information` or `Review`. |
| `subject` | string | The id decided on: `action-{n}`, `info-{n}` or `report-{n}`. |
| `decision` | string | `approve` or `reject` (action); `answered` (question); `accept`, `reject` or `request_more` (review). |
| `actor` | string | Who decided. |
| `reason` | string | The reason. For a question, the answer text. |
| `detail` | string or null | For `request_more`: the analyst's instructions. |
| `outcome` | string | The effect: `"{kind} {target}: Approved"` or `"...: Rejected"` for an action, `answered`, `reopened`, or `closed (Accepted)` / `closed (Rejected)`. |

The API reads this event back to tell a retried command from a different command under the same `Idempotency-Key`
([`InvestigationCommands`](../../src/Vigil.Api/Investigations/InvestigationCommands.cs)).

#### `INVESTIGATION_REOPENED`

- When: the analyst reviewed with `request_more`; the agents continue. Written just before the matching
  `HUMAN_DECISION`.
- Actor: `<human>`.

| Field | Type | Meaning |
| --- | --- | --- |
| `subject` | string | The report sent back, `report-{n}`. |
| `instructions` | string | What to investigate further. |

### Conflicts

Written by the manager's in-workflow state tools in
[`InvestigationRuntime`](../../src/Vigil.Orchestration/Investigations/InvestigationRuntime.cs), only when the domain
accepted the call. They are buffered and stored with the workflow's next flush.

#### `CONFLICT_DETECTED`

- When: the manager called `record_conflict` for two findings that contradict each other.
- Actor: `soc_manager`.

| Field | Type | Meaning |
| --- | --- | --- |
| `conflictId` | string | `conflict-{n}`. |
| `first` | string | First finding id (`finding-{n}`). |
| `firstAgent` | string or null | Agent of the first finding. |
| `second` | string | Contradicting finding id. |
| `secondAgent` | string or null | Agent of the second finding. |
| `reason` | string | Why they contradict. |

#### `CONFLICT_RESOLVED`

- When: the manager called `resolve_conflict`, either resolving the conflict or marking it unresolved.
- Actor: `soc_manager`.

| Field | Type | Meaning |
| --- | --- | --- |
| `conflictId` | string | `conflict-{n}`. |
| `resolved` | boolean | `true` if resolved; `false` if marked unresolved. |
| `resolution` | string | How the evidence settles it, or why it cannot. |

### Persistent memory

See [ADR-012](../adr/0012-persistent-memory.md).

#### `MEMORY_RECORDED`

- When: after a review, a human decision was written to memory: a `lesson` when the analyst opted to teach it, and an
  `incident_case` when the investigation closed with a report. Also written, with `status` `failed`, when the write
  failed for good; the investigation goes on.
- Where: success, the `Vigil.Memory.Record` activity in
  [`MemoryActivities`](../../src/Vigil.Orchestration/Activities/MemoryActivities.cs) (event id `{memoryId}#recorded`,
  `OccurredAt` is the decision time); failure,
  [`InvestigationWorkflow`](../../src/Vigil.Orchestration/Workflows/InvestigationWorkflow.cs).
- Actor: success, `<human>` (the deciding analyst); failure, `vigil`.

| Field | Type | Meaning |
| --- | --- | --- |
| `memoryId` | string | `{scope}/{investigationId}/{decisionId}/{kind}`. |
| `kind` | string | `incident_case` or `lesson`. |
| `status` | string | `in_use`, `conflict` (a lesson contradicting another in use), or `failed`. |
| `decision` | string | The decision id the item came from. |
| `entities` | array of string | Success only: entities the item names. |
| `classification` | string or null | Success only. |
| `disposition` | string or null | Success only. |
| `conflictsWith` | array of string | Success only: ids of lessons it conflicts with. |
| `error` | string | Failure only: the error message. |

#### `MEMORY_STATUS_CHANGED`

- When: a lead took a memory item out of use or put it back. The API starts the `MemoryCuration` workflow; its
  `Vigil.Memory.ChangeStatus` activity changes the status and writes the event. The event goes to the log of the
  investigation the item came from, so it can arrive after that investigation's `INVESTIGATION_COMPLETED`.
- Where: [`MemoryActivities`](../../src/Vigil.Orchestration/Activities/MemoryActivities.cs),
  [`MemoryCurationWorkflow`](../../src/Vigil.Orchestration/Workflows/MemoryCurationWorkflow.cs).
- Actor: the lead. Event id: `{itemId}#status-{curationWorkflowId}`. `WorkflowId` is the curation workflow.

| Field | Type | Meaning |
| --- | --- | --- |
| `memoryId` | string | The item id. |
| `kind` | string | `incident_case` or `lesson`. |
| `previous` | string | Status before. |
| `status` | string | Status after. |
| `reason` | string | The lead's reason. |

#### `MEMORY_UNAVAILABLE`

- When: an agent's context was built without memory because the lookup failed for good: an outage on the last attempt,
  or input the embedding model refused. The packet says so too. Written before that packet's `CONTEXT_TRANSFERRED`.
- Where: the `Vigil.Context.Build` activity in
  [`InvestigationActivities`](../../src/Vigil.Orchestration/Activities/InvestigationActivities.cs).
- Actor: `context_broker`. Event id: `{packetId}#memory-unavailable`.

| Field | Type | Meaning |
| --- | --- | --- |
| `agent` | string | The agent whose context lacks memory. |
| `packetId` | string | The context packet id. |
| `reason` | string | `refused by the embedding model` or `memory lookup failed after every retry`. |

## Typical order

One delegation to a specialist in a child workflow writes, in order: `TASK_REQUESTED` (manager), `CONTEXT_TRANSFERRED`,
`RUN_STARTED`, then `MODEL_CALL` and `TOOL_CALL_*` events as the specialist works, `ARTIFACT_CREATED`, `RUN_FINISHED`
(specialist), and `TASK_RESULT` (manager's workflow). An in-workflow agent writes the same minus `RUN_STARTED` and
`RUN_FINISHED`. Events from different workflows and activities interleave by `seq` in the order they were stored.

An approved action writes `HUMAN_APPROVAL_REQUIRED`, then `HUMAN_DECISION` (`approve`), then `ACTION_EXECUTED` when the
manager's continued run calls the action tool.
