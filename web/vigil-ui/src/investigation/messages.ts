import type { EventEnvelope } from '@/api/generated';
import { count } from '@/lib/format';
import { EventTypes } from './projector';

export type Message = { seq: number; at: string; kind: 'task' | 'result' | 'context'; from: string; to: string; text: string; detail?: string };

const str = (p: unknown, name: string): string | null => {
  const value = (p as Record<string, unknown> | null)?.[name];
  return typeof value === 'string' ? value : typeof value === 'number' ? String(value) : null;
};

/** What agents said to each other, and what context each was given, from the event log. */
export function toMessages(events: EventEnvelope[]): Message[] {
  const messages: Message[] = [];
  for (const e of events) {
    const p = e.payload;
    if (e.type === EventTypes.taskRequested) {
      messages.push({ seq: e.seq, at: e.occurredAt, kind: 'task', from: str(p, 'from') ?? e.actor, to: str(p, 'to') ?? '?', text: str(p, 'task') ?? '' });
    } else if (e.type === EventTypes.taskResult) {
      messages.push({ seq: e.seq, at: e.occurredAt, kind: 'result', from: str(p, 'from') ?? e.actor, to: str(p, 'to') ?? '?', text: str(p, 'summary') ?? '' });
    } else if (e.type === 'CONTEXT_TRANSFERRED') {
      const tokens = Number(str(p, 'estimatedTokens') ?? 0);
      const sources = Array.isArray((p as Record<string, unknown> | null)?.sources) ? ((p as Record<string, unknown>).sources as unknown[]).length : 0;
      messages.push({
        seq: e.seq,
        at: e.occurredAt,
        kind: 'context',
        from: 'context_broker',
        to: str(p, 'agent') ?? '?',
        text: `Context packet with ${count(sources, 'source')}, about ${tokens} tokens`,
        detail: str(p, 'packetId') ?? undefined,
      });
    }
  }
  return messages;
}
