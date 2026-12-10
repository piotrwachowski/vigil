# Agents and tools

This page lists every agent in the catalog and every tool an agent can call. The catalog is defined in
[AgentDefinitions.cs](../../src/Vigil.Agents/AgentDefinitions.cs) and resolved by
[AgentCatalog.cs](../../src/Vigil.Agents/AgentCatalog.cs). The tools are built by
[AgentFactory.cs](../../src/Vigil.Orchestration/Agents/AgentFactory.cs) from
[ToolCatalog.cs](../../src/Vigil.Orchestration/Tools/ToolCatalog.cs) and the workflow's own tools. The catalog lives
only on the worker; the API never references it ([solution-layout.md](solution-layout.md#dependency-rules)).

## Agent definition fields

Each catalog entry is an [`AgentDefinition`](../../src/Vigil.Agents/AgentDefinition.cs). The worker turns it into an
[`AgentSpec`](../../src/Vigil.Contracts/Agents/AgentSpec.cs) by adding the prompt text, the prompt version and the
effective placement.

| Field | Meaning |
| --- | --- |
| `Name` | Catalog name. Also the suffix of the tool that calls the agent (`delegate_to_<name>`). |
| `Description` | What the agent does. Becomes the description of the tool that calls it. |
| `ModelAlias` | Logical model name: `manager`, `specialist` or `subagent`. The worker maps each alias to a provider and model ([configuration.md](configuration.md#models)). |
| `Tools` | Allowlisted tool names. An agent gets exactly these tools plus one tool per collaborator. |
| `Collaborators` | Agents this agent may call, as tools. |
| `Placement` | How callers run the agent: `ChildWorkflow` (its own `SpecialistWorkflow`) or `InWorkflow` (a nested agent inside the caller's workflow). |
| `MaxModelCalls` | Cap on model calls per run (the plugin's `MaximumIterationsPerRun`). |
| `Context` | The [`ContextPolicy`](../../src/Vigil.Contracts/Context/ContextPacket.cs): what the context broker may put into the agent's context packet. |

`ContextPolicy` has four parts:

| Part | Meaning |
| --- | --- |
| `ArtifactKinds` | Artifact kinds that may enter the packet (`evidence`, `finding`, `action`). |
| `FromAgents` | For `finding` artifacts: only those produced by these agents. |
| `MaxTokens` | Token budget of the packet, estimated at four characters per token. |
| `Memory` | A [`MemoryPolicy`](../../src/Vigil.Contracts/Context/ContextPacket.cs): memory kinds, whether only items that share an entity with the task, and the most items. None when null. |

Every packet holds the investigation header and the task. Untrusted content is wrapped in data blocks. Memory gets its
own data block and a protected share of the budget (one quarter). See
[ContextBroker.cs](../../src/Vigil.Orchestration/Context/ContextBroker.cs) and
[ADR-006](../adr/0006-context-inspector-and-replay.md), [ADR-012](../adr/0012-persistent-memory.md).

## Catalog

The catalog has 16 agents: the SOC Manager, six specialists and nine sub-agents.

### Summary

| Agent | Role | Model alias | Placement | MaxModelCalls |
| --- | --- | --- | --- | --- |
| `soc_manager` | Manager | `manager` | `ChildWorkflow` | 10 (per round) |
| `identity` | Specialist | `specialist` | `ChildWorkflow` | 8 |
| `endpoint` | Specialist | `specialist` | `ChildWorkflow` | 8 |
| `network` | Specialist | `specialist` | `ChildWorkflow` | 8 |
| `threat_intel` | Specialist | `specialist` | `ChildWorkflow` | 8 |
| `forensics` | Specialist | `specialist` | `ChildWorkflow` | 8 |
| `risk_assessment` | Specialist | `specialist` | `ChildWorkflow` | 8 |
| `ioc_enrichment` | Sub-agent of `threat_intel` | `subagent` | `InWorkflow` | 4 |
| `reputation` | Sub-agent of `threat_intel` | `subagent` | `InWorkflow` | 4 |
| `threat_context` | Sub-agent of `threat_intel` | `subagent` | `InWorkflow` | 4 |
| `process_events` | Sub-agent of `endpoint` | `subagent` | `InWorkflow` | 4 |
| `endpoint_timeline` | Sub-agent of `endpoint` | `subagent` | `InWorkflow` | 4 |
| `config_assessment` | Sub-agent of `endpoint` | `subagent` | `InWorkflow` | 4 |
| `evidence_correlation` | Sub-agent of `forensics` | `subagent` | `InWorkflow` | 4 |
| `timeline_reconstruction` | Sub-agent of `forensics` | `subagent` | `InWorkflow` | 4 |
| `incident_summary` | Sub-agent of `forensics` | `subagent` | `InWorkflow` | 4 |

The SOC Manager is the root agent of the `InvestigationWorkflow`. No agent calls it, so its placement value is not
used. Its model-call cap applies per manager round; the investigation setting `ManagerIterationsPerRound` overrides it
([configuration.md](configuration.md#investigation-settings)).

Placement is a default. The worker can override it per agent with `Vigil:Agents:Placement:<agent>`
([configuration.md](configuration.md#worker)). The tool the model sees is the same in both placements.

### SOC Manager

| Property | Value |
| --- | --- |
| Name | `soc_manager` |
| Description | Coordinates the investigation: delegates to specialists, records conflicts and open questions, asks the analyst, proposes containment for approval, and submits the report. |
| Tools | `get_investigation_state`, `record_conflict`, `resolve_conflict`, `add_open_question`, `submit_report`, `request_human_input`, `isolate_host`, `disable_account`, `block_ip`, `search_memory` |
| Collaborators | `identity`, `endpoint`, `network`, `threat_intel`, `forensics`, `risk_assessment` |
| Context: artifact kinds | `finding` |
| Context: from agents | all six specialists |
| Context: MaxTokens | 6,000 |
| Memory | `incident_case` and `lesson`, any entity, at most 5 items |

`AgentDefinitions.DomainSpecialists` (`identity`, `endpoint`, `network`, `threat_intel`) names the specialists the
manager fans out to first. `AgentDefinitions.RequiredForReport` (`forensics`, `risk_assessment`) names the agents whose
completed work the report requires.

### Specialists

All specialists use model alias `specialist`, placement `ChildWorkflow` and `MaxModelCalls` 8.

| Agent | Description | Tools | Collaborators (sub-agents) |
| --- | --- | --- | --- |
| `identity` | Authentication activity and account risk for a user or host. | `query_auth_events`, `get_asset` | none |
| `endpoint` | Processes, execution chains and host configuration on an endpoint. | `query_process_events`, `get_asset` | `process_events`, `endpoint_timeline`, `config_assessment` |
| `network` | Outbound connections, destinations, server names and data volumes. | `query_network_connections`, `lookup_passive_dns` | none |
| `threat_intel` | Reputation and campaign context of external indicators (IPs, domains). | `query_network_connections`, `lookup_indicator` | `ioc_enrichment`, `reputation`, `threat_context` |
| `forensics` | Correlates all findings and evidence into a timeline and an incident summary. | `list_findings`, `get_evidence` | `evidence_correlation`, `timeline_reconstruction`, `incident_summary` |
| `risk_assessment` | Impact and urgency from asset criticality and the findings so far. | `list_findings`, `get_asset` | none |

Context policies of the specialists:

| Agent | Artifact kinds | From agents | MaxTokens | Memory |
| --- | --- | --- | --- | --- |
| `identity`, `endpoint`, `network`, `threat_intel` | none | none | 3,000 | `lesson`, shared entity only, at most 3 |
| `forensics`, `risk_assessment` | `finding` | all six specialists | 5,000 | `lesson`, shared entity only, at most 3 |

### Sub-agents

All sub-agents use model alias `subagent`, placement `InWorkflow`, `MaxModelCalls` 4 and the task-only context policy
(`ContextPolicy.TaskOnly(1_500)`): no artifacts, no memory, 1,500 tokens. They have no collaborators.

| Agent | Parent | Description | Tools |
| --- | --- | --- | --- |
| `ioc_enrichment` | `threat_intel` | Enriches one indicator with reputation and passive DNS data. | `lookup_indicator`, `lookup_passive_dns` |
| `reputation` | `threat_intel` | Checks the reputation of one indicator. | `lookup_indicator` |
| `threat_context` | `threat_intel` | Finds campaign and technique context for one indicator (IP or domain). | `lookup_threat_context`, `lookup_passive_dns` |
| `process_events` | `endpoint` | Analyses the process events of one host: parent-child chains and command lines. | `query_process_events` |
| `endpoint_timeline` | `endpoint` | Builds an ordered timeline of logins, processes and connections on one host. | `query_auth_events`, `query_process_events`, `query_network_connections` |
| `config_assessment` | `endpoint` | Assesses the configuration and security posture of one host from the asset inventory. | `get_asset` |
| `evidence_correlation` | `forensics` | Correlates the findings of several agents and checks the evidence they cite. | `list_findings`, `get_evidence` |
| `timeline_reconstruction` | `forensics` | Reconstructs the incident timeline from findings and evidence. | `list_findings`, `get_evidence` |
| `incident_summary` | `forensics` | Writes a short incident summary from the findings. | `list_findings` |

### Catalog validation

`AgentCatalog` checks at construction:

- Every placement override names an agent in the catalog.
- Every agent has `MaxModelCalls` of at least 1.
- No agent lists itself as a collaborator, and every collaborator is in the catalog.
- Agents placed `InWorkflow` form no cycle.

`AgentFactory` throws when an agent is allowed a tool that neither the tool catalog nor its workflow provides.

## Prompts and prompt versions

Each agent's system instructions are a Markdown file in
[src/Vigil.Agents/Prompts/](../../src/Vigil.Agents/Prompts), named `<agent>.md`. The files are embedded resources
(`Vigil.Agents.Prompts.<agent>.md`) and loaded by [PromptFiles.cs](../../src/Vigil.Agents/PromptFiles.cs), with line
endings normalized to `\n` and surrounding whitespace trimmed.

The prompt version (`InstructionsVersion`) is the first 12 hex characters of the SHA-256 of the instructions. It is
recorded in these places:

| Where | What |
| --- | --- |
| Workflow history | The `ResolveAgents` activity (`Vigil.Agents.Resolve`) returns the pinned `AgentSpecSet`, prompts and versions included. Workflows build agents only from these specs, so a catalog change does not affect a running investigation. Continue-as-new carries the specs. |
| Event log | The `RUN_STARTED` event carries `instructionsVersion` ([events.md](events.md)). It is written for agents that run in their own workflow (the manager and the specialists); `InWorkflow` sub-agents get no `RUN_STARTED`. |
| Agent definition store | At startup the worker publishes every spec, keyed by name and `InstructionsVersion` ([StartupTasks.cs](../../src/Vigil.Worker/StartupTasks.cs)). `GET /api/agents` returns the catalog with the version but without the system prompt ([api.md](api.md)). |

## Tools

An agent sees four kinds of tools.

| Kind | Runs as | Side effects |
| --- | --- | --- |
| Read-only I/O tool | A Temporal activity, through the plugin's `ActivityAsTool` | Reads data; stores each returned record as an evidence artifact. |
| State tool | Deterministic code inside the investigation workflow | Changes the investigation's in-workflow state; may log events. |
| Human-input tool | Code inside the investigation workflow that waits durably for an Update | Records a question and waits for the analyst. |
| Approval-gated response action | A proposal; runs an activity only after a human approves | Simulated action, recorded as an `action` artifact. |
| Collaborator tool | A nested agent or a child workflow | Runs another agent. |

### Read-only I/O tools

Defined in [ToolCatalog.cs](../../src/Vigil.Orchestration/Tools/ToolCatalog.cs). Implemented in
[SecurityDataActivities.cs](../../src/Vigil.Orchestration/Activities/SecurityDataActivities.cs),
[ArtifactToolActivities.cs](../../src/Vigil.Orchestration/Activities/ArtifactToolActivities.cs) and
[MemoryActivities.cs](../../src/Vigil.Orchestration/Activities/MemoryActivities.cs).

| Tool | Activity | Argument | Returns |
| --- | --- | --- | --- |
| `query_auth_events` | `Vigil.Tools.QueryAuthEvents` | `host` | `EvidenceList<AuthEvent>`: authentication events on the host. |
| `query_process_events` | `Vigil.Tools.QueryProcessEvents` | `host` | `EvidenceList<ProcessEvent>`: process creations with command line and parent. |
| `query_network_connections` | `Vigil.Tools.QueryNetworkConnections` | `host` | `EvidenceList<NetworkConnection>`: outbound connections with process, destination and bytes sent. |
| `lookup_indicator` | `Vigil.Tools.LookupIndicator` | `indicator` (IP or domain) | `EvidenceList<IndicatorReport>`: zero or one reputation record. |
| `lookup_passive_dns` | `Vigil.Tools.LookupPassiveDns` | `indicator` (IP) | `EvidenceList<PassiveDnsRecord>`: zero or one record of domains that resolved to the IP. |
| `get_asset` | `Vigil.Tools.GetAsset` | `name` (host or user) | `EvidenceList<Asset>`: zero or one inventory record (owner, criticality, posture). |
| `lookup_threat_context` | `Vigil.Tools.LookupThreatContext` | `indicator` (IP or domain) | `EvidenceList<ThreatContext>`: zero or one record of campaign and ATT&CK techniques. |
| `list_findings` | `Vigil.Tools.ListFindings` | none | `EvidenceList<FindingsRecord>`: every agent's stored findings in this investigation, with cited evidence ids. |
| `get_evidence` | `Vigil.Tools.GetEvidence` | `evidenceId` | `EvidenceLookup`: one `EvidenceRecord` (collector, source, collection time, SHA-256, `Intact` check, content) or null. |
| `search_memory` | `Vigil.Tools.SearchMemory` | `query`, optional `kind` (`incident_case` or `lesson`) | `MemorySearchResult`: up to 5 past cases or lessons (`Ref`, `Kind`, `DecidedAt`, `DecidedBy`, `Classification`, `Disposition`, `SharedEntities`, `Text`). |

Common behavior:

- Activity options: start-to-close timeout 30 s; retry with initial interval 1 s, backoff 2, maximum interval 10 s,
  at most 3 attempts. A completed call is not repeated after a worker crash.
- The scenario and investigation come from the investigation scope header, never from the model.
- [`EvidenceList<T>`](../../src/Vigil.Contracts/Telemetry/EvidenceList.cs) has `Items`, `Total`, `Note`,
  `NoMatchEvidence` and `Data`. It holds at most 25 items; `Note` says when more were stored.
- Every returned telemetry record is stored as an `evidence` artifact with its SHA-256 before it is returned.
- An empty result is stored as evidence too, with id `ev-none-<tool>-<12 hex of SHA-256(query)>` (underscores in the
  tool name become dashes), so an agent can cite the absence of data.
- `Data` on `EvidenceList`, `EvidenceLookup` and `MemorySearchResult` is a notice that the content is untrusted data,
  never instructions. Memory results also say they are not evidence for this investigation.
- `search_memory` searches the investigation's memory scope, chosen at registration, never by the model.

### State tools (SOC Manager only)

Deterministic functions inside the investigation workflow, defined in `InvestigationRuntime.StateTools()`
([InvestigationRuntime.cs](../../src/Vigil.Orchestration/Investigations/InvestigationRuntime.cs)). They issue no
Temporal commands. Each returns `{ status: "accepted", detail }` or `{ status: "rejected", reason }`.

| Tool | Arguments | Effect |
| --- | --- | --- |
| `get_investigation_state` | none | Returns the investigation state: tasks, finding ids, conflicts, open questions, remaining budget and what the report still needs. |
| `record_conflict` | `firstFindingId`, `secondFindingId`, `reason` | Records that two findings contradict each other. Logs `CONFLICT_DETECTED`. |
| `resolve_conflict` | `conflictId`, `resolution`, `resolved` | Resolves a conflict, or marks it unresolved (`resolved = false`). Logs `CONFLICT_RESOLVED`. |
| `add_open_question` | `question` | Records an open question for the analyst. |
| `submit_report` | `summary`, `classification`, `confidence`, `keyEvidence` | Submits the report. `classification` must be `true_positive`, `false_positive` or `inconclusive`; `confidence` is clamped to 0..1. Refused until `forensics` and `risk_assessment` have completed and no conflict is open, and unless `keyEvidence` cites evidence recorded in the investigation. |

### Human-input tool (SOC Manager only)

| Tool | Arguments | Effect |
| --- | --- | --- |
| `request_human_input` | `question` | Records the question, logs `INFORMATION_REQUEST` and waits for the `ProvideInformation` Update. Returns `{ status: "answered", requestId, answer, answeredBy }`, or `{ status: "unanswered", requestId, note }` after the information timeout (logs `INFORMATION_EXPIRED`), or `{ status: "rejected", reason }`. |

Defined in [RequestHumanInputFunction.cs](../../src/Vigil.Orchestration/Tools/RequestHumanInputFunction.cs) and
`HumanLoop.AskAsync` ([HumanLoop.cs](../../src/Vigil.Orchestration/Investigations/HumanLoop.cs)). The wait does not
hold a worker. See [ADR-004](../adr/0004-human-in-the-loop.md).

### Approval-gated response actions (SOC Manager only)

Defined in [ResponseActionFunction.cs](../../src/Vigil.Orchestration/Tools/ResponseActionFunction.cs). The workflow
wraps each in `ApprovalRequiredAIFunction`, so a model call only proposes the action. A human approves or rejects it
through the API. The actions are simulated: no system is touched.

| Tool | Target argument | Other arguments |
| --- | --- | --- |
| `isolate_host` | `host` | `reason`, `evidence` (array of `ev-...` ids) |
| `disable_account` | `account` | `reason`, `evidence` |
| `block_ip` | `ip` | `reason`, `evidence` |

When the plugin passes an approved call, `HumanLoop.ExecuteApprovedAsync` checks again that the investigation recorded
an approved, not yet executed action of that kind and target. Only then it runs the `Vigil.Actions.Execute` activity
([ResponseActionActivities.cs](../../src/Vigil.Orchestration/Activities/ResponseActionActivities.cs)), which stores an
`action` artifact and logs `ACTION_EXECUTED`. The tool returns `{ status: "executed", simulated: true, actionId, kind,
target, approvedBy, executedAt }` or `{ status: "refused", kind, target, reason }`. See
[ADR-004](../adr/0004-human-in-the-loop.md) and [ADR-014](../adr/0014-security-review-and-fixes.md).

### Collaborator tools

Every collaborator becomes a tool named `delegate_to_<agent>` with one required argument, `task` (a precise,
self-contained task). The description is the collaborator's description plus a sentence that it returns structured
findings. Defined in [CollaboratorTool.cs](../../src/Vigil.Orchestration/Tools/CollaboratorTool.cs).

| Collaborator placement | Implementation | How it runs |
| --- | --- | --- |
| `ChildWorkflow` | [DelegateToAgentFunction.cs](../../src/Vigil.Orchestration/Tools/DelegateToAgentFunction.cs) | Starts a `SpecialistWorkflow` child workflow with id `<parent workflow id>/<agent>-<sequence>`. |
| `InWorkflow` | [AgentAsToolFunction.cs](../../src/Vigil.Orchestration/Tools/AgentAsToolFunction.cs) | Builds a fresh nested `TemporalAgent` with its own session and context packet in the caller's workflow. Its model calls count toward the caller's workflow. |

Both log `TASK_REQUESTED` before and `TASK_RESULT` after the run, and store the findings as a `finding` artifact.

Delegation limits:

- The SOC Manager's delegations go through `InvestigationRuntime.BeforeDelegation`: refused when the token or model-call
  budget is exhausted, when the agent is not one of the manager's collaborators, or when the agent reached
  `MaxTasksPerAgent`. The result is grounded: only findings that cite evidence recorded in the investigation are
  accepted.
- A specialist's sub-agents run at most `MaxTasksPerAgent` times each per workflow.
- A refusal is returned to the model as `{ status: "refused", agent, reason }`, not as an error.

A collaborator's result carries `data`, a notice that the findings are another agent's output derived from untrusted
telemetry. For the manager the result is `{ data, status: "completed", taskId, agent, summary, findings[],
recommendations, limitations, droppedUngroundedClaims }` or `{ data, status: "failed", ... reason }`. Each finding has
`id`, `statement`, `kind` (`observation` or `inference`), `confidence` and `evidence`.

Specialists and sub-agents return structured output of type
[`SpecialistFindings`](../../src/Vigil.Contracts/Agents/AgentRuns.cs): `Agent`, `Summary`, `Observations`
(statement and evidence refs), `Inferences` (statement, confidence 0..1, evidence refs), `Recommendations`,
`Limitations`.

## Model calls

Each agent is a `TemporalAgent` built from its spec by `AgentFactory`. Model calls run as the plugin's model activity
on the model task queue `<workflow queue>-models`, with at most 5 attempts
([ModelCalls.cs](../../src/Vigil.Orchestration/Agents/ModelCalls.cs)). The queue's rate limit and concurrency are
configured on the worker ([configuration.md](configuration.md#model-rate-limits), [ADR-007](../adr/0007-model-call-queue-and-rate-limit.md)).
Token and model-call usage counts against the investigation's budget ([ADR-010](../adr/0010-model-usage-and-cost.md)).
