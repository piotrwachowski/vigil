import type {
  EventEnvelope,
  ExecutionGraph,
  GraphEdge,
  GraphNode,
  InvestigationProjection,
  InvestigationSummary,
  ProjectedAction,
  ProjectedDecision,
  TimelineEntry,
} from '@/api/generated';

/**
 * The UI's copy of `Vigil.Contracts.Projections.InvestigationProjector`: folds an investigation's events into its
 * workspace read model. Pure and deterministic, and kept equal to the C# reducer by a shared fixture test: the fold of
 * every recorded run in `tests/Vigil.Api.Tests/Recordings` must equal the `*.projection.json` the C# reducer recorded.
 * A change here needs the same change there (and the reverse).
 */

export const InvestigationStatuses = {
  running: 'running',
  awaitingApproval: 'awaiting_approval',
  awaitingAnswer: 'awaiting_answer',
  awaitingReview: 'awaiting_review',
  /** The analyst accepted or rejected the report. */
  closed: 'closed',
  /** Finished without a review (no report, or review not required). */
  completed: 'completed',
} as const;

export const EventTypes = {
  investigationStarted: 'INVESTIGATION_STARTED',
  runStarted: 'RUN_STARTED',
  runFinished: 'RUN_FINISHED',
  taskRequested: 'TASK_REQUESTED',
  taskResult: 'TASK_RESULT',
  modelCall: 'MODEL_CALL',
  toolCallEnd: 'TOOL_CALL_END',
  humanApprovalRequired: 'HUMAN_APPROVAL_REQUIRED',
  actionRefused: 'ACTION_REFUSED',
  actionExecuted: 'ACTION_EXECUTED',
  informationRequest: 'INFORMATION_REQUEST',
  informationExpired: 'INFORMATION_EXPIRED',
  reviewRequested: 'REVIEW_REQUESTED',
  escalation: 'ESCALATION',
  humanDecision: 'HUMAN_DECISION',
  investigationReopened: 'INVESTIGATION_REOPENED',
  investigationCompleted: 'INVESTIGATION_COMPLETED',
  conflictDetected: 'CONFLICT_DETECTED',
  conflictResolved: 'CONFLICT_RESOLVED',
} as const;

const manager = 'soc_manager';

type Payload = Record<string, unknown>;

export function emptyProjection(id: string): InvestigationProjection {
  return {
    id,
    scenario: null,
    alert: null,
    status: InvestigationStatuses.running,
    startedAt: null,
    updatedAt: null,
    lastSeq: 0,
    eventCount: 0,
    report: null,
    previousReports: [],
    disposition: null,
    pending: [],
    actions: [],
    decisions: [],
    counters: { modelCalls: 0, toolCalls: 0, tokens: 0, delegations: 0, results: 0 },
    graph: { nodes: [], edges: [] },
    timeline: [],
    conflicts: [],
  };
}

export function fold(id: string, events: Iterable<EventEnvelope>): InvestigationProjection {
  let state = emptyProjection(id);
  for (const event of events) {
    state = apply(state, event);
  }
  return state;
}

/** Applies one event. Events at or before `lastSeq` are skipped, so a redelivered event changes nothing. */
export function apply(state: InvestigationProjection, e: EventEnvelope): InvestigationProjection {
  if (e.seq <= state.lastSeq) {
    return state;
  }

  const p = asPayload(e.payload);
  let next: InvestigationProjection = { ...state, lastSeq: e.seq, eventCount: state.eventCount + 1, updatedAt: e.occurredAt };

  switch (e.type) {
    case EventTypes.investigationStarted:
      next = {
        ...next,
        scenario: str(p, 'scenario'),
        alert: str(p, 'alert'),
        startedAt: e.occurredAt,
        graph: upsert(next.graph, node(state.id, manager, 'manager', state.id, null, 'running', null, e.occurredAt, e.occurredAt)),
      };
      break;
    case EventTypes.runStarted:
      next = { ...next, graph: setState(next.graph, nodeOf(next.graph, e.workflowId, e.actor), 'running', e.occurredAt) };
      break;
    case EventTypes.runFinished:
      next = { ...next, graph: setState(next.graph, nodeOf(next.graph, e.workflowId, e.actor), 'completed', e.occurredAt) };
      break;
    case EventTypes.taskRequested:
      next = requested(next, e, p);
      break;
    case EventTypes.taskResult:
      next = result(next, e, p);
      break;
    case EventTypes.modelCall:
      next = modelCall(next, e, p);
      break;
    case EventTypes.toolCallEnd:
      next = toolCall(next, e);
      break;
    case EventTypes.humanApprovalRequired:
      next = {
        ...next,
        actions: [
          ...next.actions,
          {
            id: str(p, 'actionId') ?? '?',
            kind: str(p, 'kind') ?? '?',
            target: str(p, 'target') ?? '?',
            reason: str(p, 'reason'),
            evidence: strings(p, 'evidence'),
            status: 'pending',
            decisionId: null,
            refusal: null,
          },
        ],
        pending: [
          ...next.pending,
          {
            id: str(p, 'actionId') ?? '?',
            kind: 'approval',
            summary: `${text(str(p, 'kind'))} ${text(str(p, 'target'))}: ${text(str(p, 'reason'))}`,
            requestedAt: e.occurredAt,
            dueAt: time(p, 'dueAt'),
            escalated: false,
          },
        ],
      };
      break;
    case EventTypes.actionRefused:
      next = {
        ...next,
        actions: [
          ...next.actions,
          {
            id: `refused-${next.actions.filter((a) => a.status === 'refused').length + 1}`,
            kind: str(p, 'kind') ?? '?',
            target: str(p, 'target') ?? '?',
            reason: str(p, 'reason'),
            evidence: strings(p, 'evidence'),
            status: 'refused',
            decisionId: null,
            refusal: str(p, 'refusal'),
          },
        ],
      };
      break;
    case EventTypes.actionExecuted: {
      const actionId = str(p, 'actionId');
      next = { ...next, actions: next.actions.map((a) => (a.id === actionId ? { ...a, status: 'executed' } : a)) };
      break;
    }
    case EventTypes.informationRequest:
      next = {
        ...next,
        pending: [
          ...next.pending,
          {
            id: str(p, 'requestId') ?? '?',
            kind: 'information',
            summary: str(p, 'question') ?? '',
            requestedAt: e.occurredAt,
            dueAt: time(p, 'dueAt'),
            escalated: false,
          },
        ],
      };
      break;
    case EventTypes.informationExpired: {
      const requestId = str(p, 'requestId');
      next = { ...next, pending: next.pending.filter((t) => t.id !== requestId) };
      break;
    }
    case EventTypes.reviewRequested: {
      const confidence = num(p, 'confidence');
      next = {
        ...next,
        report: { subject: str(p, 'subject') ?? 'report', classification: str(p, 'classification'), confidence, summary: str(p, 'summary') },
        pending: [
          ...next.pending,
          {
            id: str(p, 'subject') ?? 'report',
            kind: 'review',
            summary: `${text(str(p, 'classification'))} (${fixed2(confidence)}): ${text(str(p, 'summary'))}`,
            requestedAt: e.occurredAt,
            dueAt: time(p, 'dueAt'),
            escalated: false,
          },
        ],
      };
      break;
    }
    case EventTypes.escalation: {
      const subject = str(p, 'subject');
      next = { ...next, pending: next.pending.map((t) => (t.id === subject ? { ...t, escalated: true } : t)) };
      break;
    }
    case EventTypes.humanDecision:
      next = decision(next, e, p);
      break;
    case EventTypes.conflictDetected:
      next = {
        ...next,
        conflicts: [
          ...next.conflicts,
          {
            id: str(p, 'conflictId') ?? '?',
            first: str(p, 'first') ?? '?',
            firstAgent: str(p, 'firstAgent'),
            second: str(p, 'second') ?? '?',
            secondAgent: str(p, 'secondAgent'),
            reason: str(p, 'reason') ?? '',
            state: 'open',
            resolution: null,
          },
        ],
      };
      break;
    case EventTypes.conflictResolved: {
      const conflictId = str(p, 'conflictId');
      next = {
        ...next,
        conflicts: next.conflicts.map((c) =>
          c.id === conflictId ? { ...c, state: str(p, 'resolved') === 'true' ? 'resolved' : 'unresolved', resolution: str(p, 'resolution') } : c,
        ),
      };
      break;
    }
    case EventTypes.investigationReopened:
      next = {
        ...next,
        previousReports: next.report ? [...next.previousReports, next.report] : next.previousReports,
        report: null,
      };
      break;
    case EventTypes.investigationCompleted: {
      const classification = str(p, 'classification');
      const confidence = num(p, 'confidence');
      const current = next.report;
      next = {
        ...next,
        disposition: str(p, 'disposition'),
        report: current
          ? { ...current, classification: classification ?? current.classification, confidence: confidence ?? current.confidence }
          : classification !== null
            ? { subject: 'report', classification, confidence, summary: null }
            : null,
        pending: [],
        graph: setState(next.graph, state.id, 'completed', e.occurredAt),
      };
      break;
    }
    default:
      break;
  }

  return { ...next, status: statusOf(next, e.type), timeline: timeline(next.timeline, e, p) };
}

/** The dashboard row of a projection. */
export function summarize(projection: InvestigationProjection): InvestigationSummary {
  return {
    id: projection.id,
    scenario: projection.scenario,
    alert: projection.alert,
    status: projection.status,
    startedAt: projection.startedAt,
    updatedAt: projection.updatedAt,
    classification: projection.report?.classification ?? null,
    confidence: projection.report?.confidence ?? null,
    disposition: projection.disposition,
    pendingApprovals: projection.pending.filter((t) => t.kind === 'approval').length,
    pendingQuestions: projection.pending.filter((t) => t.kind === 'information').length,
    awaitingReview: projection.pending.some((t) => t.kind === 'review'),
    escalated: projection.pending.filter((t) => t.escalated).length,
    delegations: projection.counters.delegations,
    lastSeq: projection.lastSeq,
  };
}

function statusOf(state: InvestigationProjection, type: string): string {
  if (type === EventTypes.investigationCompleted || state.status === InvestigationStatuses.closed || state.status === InvestigationStatuses.completed) {
    return state.disposition === null ? InvestigationStatuses.completed : InvestigationStatuses.closed;
  }

  return state.pending.some((t) => t.kind === 'approval')
    ? InvestigationStatuses.awaitingApproval
    : state.pending.some((t) => t.kind === 'information')
      ? InvestigationStatuses.awaitingAnswer
      : state.pending.some((t) => t.kind === 'review')
        ? InvestigationStatuses.awaitingReview
        : InvestigationStatuses.running;
}

function decision(state: InvestigationProjection, e: EventEnvelope, p: Payload): InvestigationProjection {
  const subject = str(p, 'subject') ?? '?';
  const verdict = str(p, 'decision') ?? '?';
  const record: ProjectedDecision = {
    id: str(p, 'decisionId') ?? '?',
    kind: str(p, 'kind') ?? '?',
    subject,
    decision: verdict,
    actor: str(p, 'actor') ?? e.actor,
    reason: str(p, 'reason') ?? '',
    detail: str(p, 'detail'),
    at: e.occurredAt,
  };
  return {
    ...state,
    decisions: [...state.decisions, record],
    pending: state.pending.filter((t) => t.id !== subject),
    actions: state.actions.map(
      (a): ProjectedAction =>
        a.id === subject && a.status === 'pending' ? { ...a, status: verdict === 'approve' ? 'approved' : 'rejected', decisionId: record.id } : a,
    ),
  };
}

function requested(state: InvestigationProjection, e: EventEnvelope, p: Payload): InvestigationProjection {
  const caller = e.workflowId ?? state.id;
  const to = str(p, 'to') ?? '?';
  const placement = str(p, 'placement') ?? 'ChildWorkflow';
  const parent = nodeOf(state.graph, caller, str(p, 'from') ?? e.actor);
  let id: string;
  let added: GraphNode;
  if (placement === 'InWorkflow') {
    const prefix = `${caller}/${to}#`;
    id = `${prefix}${state.graph.nodes.filter((n) => n.id.startsWith(prefix)).length + 1}`;
    added = node(id, to, 'subagent', caller, parent, 'running', str(p, 'task'), e.occurredAt, e.occurredAt);
  } else {
    id = str(p, 'workflowId') ?? `${caller}/${to}`;
    added = node(id, to, 'specialist', id, parent, 'requested', str(p, 'task'), e.occurredAt);
  }

  return {
    ...state,
    counters: { ...state.counters, delegations: state.counters.delegations + 1 },
    graph: {
      nodes: [...state.graph.nodes.filter((n) => n.id !== id), added],
      edges: [
        ...state.graph.edges,
        { id, from: parent ?? caller, to: id, callerWorkflowId: caller, taskId: str(p, 'taskId'), placement, state: 'requested' },
      ],
    },
  };
}

function result(state: InvestigationProjection, e: EventEnvelope, p: Payload): InvestigationProjection {
  const caller = e.workflowId ?? state.id;
  const agent = str(p, 'from') ?? e.actor;
  const edge = findLast(
    state.graph.edges,
    (x) => x.callerWorkflowId === caller && x.state === 'requested' && state.graph.nodes.some((n) => n.id === x.to && n.agent === agent),
  );
  let graph = state.graph;
  if (edge) {
    // C# records compare by value: every edge equal to the matched one completes.
    graph = setState({ ...graph, edges: graph.edges.map((x) => (sameEdge(x, edge) ? { ...x, state: 'completed' } : x)) }, edge.to, 'completed', e.occurredAt);
  }

  return { ...state, graph, counters: { ...state.counters, results: state.counters.results + 1 } };
}

function modelCall(state: InvestigationProjection, e: EventEnvelope, p: Payload): InvestigationProjection {
  const tokens = Math.trunc(num(p, 'totalTokens') ?? 0);
  const counters = { ...state.counters, modelCalls: state.counters.modelCalls + 1, tokens: state.counters.tokens + tokens };
  const id = nodeOf(state.graph, e.workflowId, str(p, 'agent') ?? e.actor);
  return {
    ...state,
    counters,
    graph: id === null ? state.graph : update(state.graph, id, (n) => ({ ...n, modelCalls: n.modelCalls + 1, tokens: n.tokens + tokens })),
  };
}

function toolCall(state: InvestigationProjection, e: EventEnvelope): InvestigationProjection {
  const counters = { ...state.counters, toolCalls: state.counters.toolCalls + 1 };
  const root = state.graph.nodes.some((n) => n.id === e.workflowId) ? e.workflowId : null;
  return {
    ...state,
    counters,
    graph: root === null ? state.graph : update(state.graph, root, (n) => ({ ...n, toolCalls: n.toolCalls + 1 })),
  };
}

/** The node of `agent` in `workflowId`: the workflow's own node, else its latest sub-agent node. */
function nodeOf(graph: ExecutionGraph, workflowId: string | null, agent: string): string | null {
  if (workflowId === null) {
    return null;
  }

  return (
    graph.nodes.find((n) => n.id === workflowId && n.agent === agent)?.id ??
    findLast(graph.nodes, (n) => n.workflowId === workflowId && n.agent === agent && n.state !== 'completed')?.id ??
    findLast(graph.nodes, (n) => n.workflowId === workflowId && n.agent === agent)?.id ??
    null
  );
}

function node(
  id: string,
  agent: string,
  kind: string,
  workflowId: string,
  parentId: string | null,
  state: string,
  task: string | null,
  requestedAt: string,
  startedAt: string | null = null,
): GraphNode {
  return { id, agent, kind, workflowId, parentId, state, task, modelCalls: 0, toolCalls: 0, tokens: 0, requestedAt, startedAt, finishedAt: null };
}

function upsert(graph: ExecutionGraph, added: GraphNode): ExecutionGraph {
  return graph.nodes.some((n) => n.id === added.id) ? graph : { ...graph, nodes: [...graph.nodes, added] };
}

/** Moves a node on (a completed node stays completed); notes when it first ran and when it completed. */
function setState(graph: ExecutionGraph, id: string | null, nodeState: string, at: string): ExecutionGraph {
  return id === null
    ? graph
    : update(graph, id, (n) =>
        n.state === 'completed' ? n : { ...n, state: nodeState, startedAt: n.startedAt ?? at, finishedAt: nodeState === 'completed' ? at : n.finishedAt },
      );
}

function update(graph: ExecutionGraph, id: string, change: (n: GraphNode) => GraphNode): ExecutionGraph {
  return { ...graph, nodes: graph.nodes.map((n) => (n.id === id ? change(n) : n)) };
}

function sameEdge(a: GraphEdge, b: GraphEdge): boolean {
  return (
    a.id === b.id &&
    a.from === b.from &&
    a.to === b.to &&
    a.callerWorkflowId === b.callerWorkflowId &&
    a.taskId === b.taskId &&
    a.placement === b.placement &&
    a.state === b.state
  );
}

function timeline(entries: TimelineEntry[], e: EventEnvelope, p: Payload): TimelineEntry[] {
  const s = (name: string) => text(str(p, name));
  let summary: string | null;
  switch (e.type) {
    case EventTypes.investigationStarted:
      summary = `Investigation started: ${s('alert')}`;
      break;
    case EventTypes.taskRequested:
      summary = `${s('from')} → ${s('to')}: ${s('task')}`;
      break;
    case EventTypes.taskResult:
      summary = `${s('from')}: ${s('summary')}`;
      break;
    case EventTypes.humanApprovalRequired:
      summary = `Approval required for ${s('actionId')}: ${s('kind')} ${s('target')}`;
      break;
    case EventTypes.actionRefused:
      summary = `Refused by policy: ${s('kind')} ${s('target')} (${s('refusal')})`;
      break;
    case EventTypes.actionExecuted:
      summary = `Executed (simulated) ${s('actionId')}: ${s('kind')} ${s('target')}`;
      break;
    case EventTypes.informationRequest:
      summary = `Question ${s('requestId')}: ${s('question')}`;
      break;
    case EventTypes.informationExpired:
      summary = `Question ${s('requestId')} expired unanswered`;
      break;
    case EventTypes.reviewRequested:
      summary = `Report ${s('subject')} awaits review: ${s('classification')}`;
      break;
    case EventTypes.escalation:
      summary = `Escalated ${s('subject')} (SLA missed)`;
      break;
    case EventTypes.humanDecision:
      summary = `${s('actor')}: ${s('decision')} ${s('subject')} (${s('reason')})`;
      break;
    case EventTypes.investigationReopened:
      summary = `Reopened: ${s('instructions')}`;
      break;
    case EventTypes.conflictDetected:
      summary = `Conflict ${s('conflictId')}: ${s('firstAgent')} and ${s('secondAgent')} disagree: ${s('reason')}`;
      break;
    case EventTypes.conflictResolved:
      summary = str(p, 'resolved') === 'true' ? `Resolved ${s('conflictId')}: ${s('resolution')}` : `${s('conflictId')} left unresolved: ${s('resolution')}`;
      break;
    case EventTypes.investigationCompleted: {
      const disposition = str(p, 'disposition');
      summary = `Completed: ${str(p, 'classification') ?? 'no report'}${disposition !== null ? `, ${disposition}` : ''}`;
      break;
    }
    default:
      summary = null;
  }

  return summary === null ? entries : [...entries, { seq: e.seq, at: e.occurredAt, type: e.type, actor: e.actor, summary }];
}

function asPayload(payload: unknown): Payload {
  return typeof payload === 'object' && payload !== null && !Array.isArray(payload) ? (payload as Payload) : {};
}

/** A string property; numbers and booleans as their JSON text (as the C# reducer reads them). */
function str(p: Payload, name: string): string | null {
  const value = p[name];
  if (typeof value === 'string') return value;
  if (typeof value === 'number' || typeof value === 'boolean') return String(value);
  return null;
}

function num(p: Payload, name: string): number | null {
  const value = p[name];
  return typeof value === 'number' ? value : null;
}

/** A timestamp property, kept as sent when it parses. */
function time(p: Payload, name: string): string | null {
  const value = str(p, name);
  return value !== null && !Number.isNaN(Date.parse(value)) ? value : null;
}

function strings(p: Payload, name: string): string[] {
  const value = p[name];
  return Array.isArray(value) ? value.filter((v): v is string => typeof v === 'string') : [];
}

/** C# interpolates null as an empty string. */
function text(value: string | null): string {
  return value ?? '';
}

/** C# `{value:0.00}`; null formats as an empty string. */
function fixed2(value: number | null): string {
  return value === null ? '' : value.toFixed(2);
}

function findLast<T>(items: readonly T[], predicate: (item: T) => boolean): T | undefined {
  for (let i = items.length - 1; i >= 0; i--) {
    if (predicate(items[i])) return items[i];
  }
  return undefined;
}
