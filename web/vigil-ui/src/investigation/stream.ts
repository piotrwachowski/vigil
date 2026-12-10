import type { EventEnvelope } from '@/api/generated';
import { EventTypes } from './projector';

/** Where the stream stands: catching up or live, reconnecting after a drop, finished, or no such investigation. */
export type Connection = 'connecting' | 'live' | 'reconnecting' | 'ended' | 'not-found';

export type FollowOptions = {
  /** Resume after this sequence number (0 replays the whole log). */
  afterSeq: number;
  /** Called with each batch of events, in order, as they arrive. */
  onEvents: (events: EventEnvelope[]) => void;
  onConnection: (connection: Connection) => void;
  /** Called on every heartbeat or event: proof the connection is alive even when the agents are quiet. */
  onAlive?: () => void;
  signal: AbortSignal;
  fetch?: typeof globalThis.fetch;
  /** Back-off after a failed attempt; doubles up to 15 s and resets once connected. */
  retryMs?: number;
};

const heartbeat = 'heartbeat';

/**
 * Follows an investigation's event stream: `GET /api/investigations/{id}/events?fromSeq=n`. Unlike a plain
 * EventSource it resumes from the last event it delivered rather than the last id the browser saw, reconnects after any
 * drop (a clean close included) until `INVESTIGATION_COMPLETED`, and reports its connection state.
 */
export async function followInvestigation(id: string, options: FollowOptions): Promise<void> {
  const { onEvents, onConnection, onAlive, signal } = options;
  const fetch = options.fetch ?? globalThis.fetch.bind(globalThis);
  let afterSeq = options.afterSeq;
  let delay = options.retryMs ?? 1000;
  let first = true;

  while (!signal.aborted) {
    onConnection(first ? 'connecting' : 'reconnecting');
    first = false;
    try {
      const response = await fetch(`/api/investigations/${encodeURIComponent(id)}/events?fromSeq=${afterSeq}`, {
        headers: { Accept: 'text/event-stream' },
        signal,
      });
      if (response.status === 404) {
        onConnection('not-found');
        return;
      }
      if (!response.ok || !response.body) throw new Error(`Event stream answered ${response.status}`);
      // Anything else (an HTML page from a dev server or gateway without the API) is a failed attempt, not a stream.
      if (!(response.headers.get('Content-Type') ?? '').includes('text/event-stream')) throw new Error('Not an event stream');

      onConnection('live');
      delay = options.retryMs ?? 1000;
      let completed = false;
      for await (const batch of readSse(response.body, signal)) {
        onAlive?.();
        const events: EventEnvelope[] = [];
        for (const item of batch) {
          if (item.event === heartbeat || !item.data) continue;
          const envelope = JSON.parse(item.data) as EventEnvelope;
          if (envelope.seq <= afterSeq) continue;
          afterSeq = envelope.seq;
          events.push(envelope);
          if (envelope.type === EventTypes.investigationCompleted) completed = true;
        }
        if (events.length > 0) onEvents(events);
      }
      if (completed) {
        onConnection('ended');
        return;
      }
    } catch (error) {
      if (signal.aborted) return;
      void error; // a dropped connection is expected; the loop below reconnects
    }

    if (signal.aborted) return;
    onConnection('reconnecting');
    await sleep(delay, signal);
    delay = Math.min(delay * 2, 15_000);
  }
}

type SseItem = { event?: string; data?: string; id?: string };

/** Parses `text/event-stream` into items, yielding what each network chunk completed. */
async function* readSse(body: ReadableStream<Uint8Array>, signal: AbortSignal): AsyncGenerator<SseItem[]> {
  const reader = body.getReader();
  const decoder = new TextDecoder();
  const cancel = () => void reader.cancel().catch(() => undefined);
  signal.addEventListener('abort', cancel);
  let buffer = '';
  try {
    while (true) {
      const { done, value } = await reader.read();
      if (done) return;
      buffer = (buffer + decoder.decode(value, { stream: true })).replace(/\r\n?/g, '\n');
      const blocks = buffer.split('\n\n');
      buffer = blocks.pop() ?? '';
      const items = blocks.map(parseBlock).filter((item): item is SseItem => item !== null);
      if (items.length > 0) yield items;
    }
  } finally {
    signal.removeEventListener('abort', cancel);
    reader.releaseLock();
  }
}

function parseBlock(block: string): SseItem | null {
  const item: SseItem = {};
  const data: string[] = [];
  for (const line of block.split('\n')) {
    if (line.startsWith(':') || line === '') continue;
    const colon = line.indexOf(':');
    const field = colon < 0 ? line : line.slice(0, colon);
    const value = colon < 0 ? '' : line.slice(colon + 1).replace(/^ /, '');
    if (field === 'event') item.event = value;
    else if (field === 'data') data.push(value);
    else if (field === 'id') item.id = value;
  }
  if (data.length > 0) item.data = data.join('\n');
  return item.event || item.data ? item : null;
}

function sleep(ms: number, signal: AbortSignal): Promise<void> {
  return new Promise((resolve) => {
    const timer = setTimeout(resolve, ms);
    signal.addEventListener('abort', () => {
      clearTimeout(timer);
      resolve();
    });
  });
}
