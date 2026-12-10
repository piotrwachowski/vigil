import type { EventEnvelope, InvestigationProjection } from '@/api/generated';
import { agentName } from '@/lib/format';
import { apply, emptyProjection, EventTypes } from './projector';

/** Folds a log up to `at` (inclusive), or to the first point where `until` holds: a replay position. */
export function foldTo(id: string, events: EventEnvelope[], at?: number, until?: (p: InvestigationProjection) => boolean): InvestigationProjection {
  let state = emptyProjection(id);
  for (const event of events) {
    if (at !== undefined && event.seq > at) break;
    state = apply(state, event);
    if (until?.(state)) break;
  }
  return state;
}

/**
 * Random access into an investigation's history (Investigation Replay). The log is folded once; a snapshot of the
 * projection is kept every `every` events, so the state at any position is the nearest snapshot plus at most
 * `every - 1` events. Positions are indices into the log: 0 is before the first event, `length` after the last.
 */
export class ReplayIndex {
  readonly id: string;
  readonly events: readonly EventEnvelope[];
  readonly every: number;
  private readonly snapshots: InvestigationProjection[];

  constructor(id: string, events: readonly EventEnvelope[], every = 50) {
    this.id = id;
    this.events = events;
    this.every = Math.max(1, every);
    this.snapshots = [emptyProjection(id)];
    let state = this.snapshots[0];
    for (let i = 0; i < events.length; i++) {
      state = apply(state, events[i]);
      if ((i + 1) % this.every === 0) this.snapshots.push(state);
    }
  }

  get length(): number {
    return this.events.length;
  }

  /** The projection after the first `position` events. */
  at(position: number): InvestigationProjection {
    const p = Math.max(0, Math.min(this.events.length, Math.floor(position)));
    const k = Math.floor(p / this.every);
    let state = this.snapshots[k];
    for (let i = k * this.every; i < p; i++) state = apply(state, this.events[i]);
    return state;
  }

  /** The position just after the event with sequence number `seq` (or the last event before it). */
  positionOf(seq: number): number {
    let lo = 0;
    let hi = this.events.length;
    while (lo < hi) {
      const mid = (lo + hi) >>> 1;
      if (this.events[mid].seq <= seq) lo = mid + 1;
      else hi = mid;
    }
    return lo;
  }

  /** The sequence number of the event at `position` (the last one applied), 0 at the start. */
  seqAt(position: number): number {
    return position <= 0 ? 0 : this.events[Math.min(position, this.events.length) - 1].seq;
  }
}

export type KeyFrameKind = 'start' | 'delegation' | 'fan-out' | 'conflict' | 'approval' | 'decision' | 'synthesis' | 'completed';

/** A moment worth jumping to; `position` is just after its event. */
export type KeyFrame = { position: number; seq: number; kind: KeyFrameKind; label: string };

const str = (p: unknown, name: string): string => {
  const value = (p as Record<string, unknown> | null)?.[name];
  return typeof value === 'string' || typeof value === 'number' || typeof value === 'boolean' ? String(value) : '';
};

/**
 * The teaching moments of an investigation: the start, each delegation, the parallel fan-out (the first time two or
 * more specialists work at once), conflicts, approval requests, human decisions, the report (synthesis) and the end.
 */
export function keyFrames(index: ReplayIndex): KeyFrame[] {
  const frames: KeyFrame[] = [];
  let state = emptyProjection(index.id);
  let fannedOut = false;
  index.events.forEach((e, i) => {
    state = apply(state, e);
    const position = i + 1;
    const p = e.payload;
    const add = (kind: KeyFrameKind, label: string) => frames.push({ position, seq: e.seq, kind, label });
    switch (e.type) {
      case EventTypes.investigationStarted:
        add('start', 'Investigation started');
        break;
      case EventTypes.taskRequested:
        add('delegation', `${agentName(str(p, 'from') || e.actor)} asked ${agentName(str(p, 'to'))}`);
        break;
      case EventTypes.conflictDetected:
        add('conflict', `Conflict: ${agentName(str(p, 'firstAgent'))} and ${agentName(str(p, 'secondAgent'))} disagree`);
        break;
      case EventTypes.humanApprovalRequired:
        add('approval', `Approval requested: ${str(p, 'kind').replace(/_/g, ' ')} ${str(p, 'target')}`);
        break;
      case EventTypes.humanDecision:
        add('decision', `${str(p, 'actor') || e.actor} ${str(p, 'decision').replace(/_/g, ' ')} ${str(p, 'subject')}`);
        break;
      case EventTypes.reviewRequested:
        add('synthesis', `Report written: ${str(p, 'classification').replace(/_/g, ' ')}`);
        break;
      case EventTypes.investigationCompleted:
        add('completed', 'Investigation completed');
        break;
      default:
        break;
    }
    if (!fannedOut) {
      const working = state.graph.nodes.filter((n) => n.kind === 'specialist' && n.state === 'running').length;
      if (working >= 2) {
        fannedOut = true;
        add('fan-out', `${working} specialists working in parallel`);
      }
    }
  });
  return frames;
}
