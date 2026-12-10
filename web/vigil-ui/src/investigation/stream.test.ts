import { describe, expect, it } from 'vitest';
import type { EventEnvelope } from '@/api/generated';
import { loadRecording } from '@/test/recordings';
import { fold } from './projector';
import { type Connection, followInvestigation } from './stream';

const encoder = new TextEncoder();

function sse(items: { event: string; id?: number; data: unknown }[]): string {
  return items.map((i) => `event: ${i.event}\n${i.id !== undefined ? `id: ${i.id}\n` : ''}data: ${JSON.stringify(i.data)}\n\n`).join('');
}

const asSse = (events: EventEnvelope[]) => sse(events.map((e) => ({ event: e.type, id: e.seq, data: e })));

/** A fake API: each request gets the next scripted response, given the `fromSeq` it asked for. */
function server(script: ((fromSeq: number) => Response)[]) {
  const asked: number[] = [];
  const fetch = (async (input: RequestInfo | URL) => {
    const fromSeq = Number(new URL(String(input), 'http://x').searchParams.get('fromSeq'));
    asked.push(fromSeq);
    const next = script.shift();
    if (!next) throw new Error('no more scripted responses');
    return next(fromSeq);
  }) as typeof globalThis.fetch;
  return { fetch, asked };
}

/** A streamed response; with `cutAfterBytes`, the connection resets after that many bytes were read. */
const stream = (body: string, cutAfterBytes?: number) => {
  const bytes = encoder.encode(body);
  let sent = false;
  return new Response(
    new ReadableStream({
      pull(controller) {
        if (!sent) {
          sent = true;
          controller.enqueue(cutAfterBytes === undefined ? bytes : bytes.slice(0, cutAfterBytes));
          if (cutAfterBytes === undefined) controller.close();
          return;
        }
        controller.error(new Error('connection reset'));
      },
    }),
    { status: 200, headers: { 'Content-Type': 'text/event-stream' } },
  );
};

async function follow(fetch: typeof globalThis.fetch) {
  const received: EventEnvelope[] = [];
  const connections: Connection[] = [];
  const controller = new AbortController();
  await followInvestigation('inv-1', {
    afterSeq: 0,
    fetch,
    signal: controller.signal,
    retryMs: 1,
    onEvents: (events) => received.push(...events),
    onConnection: (c) => connections.push(c),
  });
  return { received, connections };
}

describe('followInvestigation', () => {
  const { id, events, expected } = loadRecording('benign');

  it('replays the whole log and stops at INVESTIGATION_COMPLETED', async () => {
    const api = server([() => stream(asSse(events))]);
    const { received, connections } = await follow(api.fetch);

    expect(received.map((e) => e.seq)).toEqual(events.map((e) => e.seq));
    expect(fold(id, received)).toEqual(expected);
    expect(connections).toEqual(['connecting', 'live', 'ended']);
  });

  it('resumes after a dropped connection from the last event it delivered: no gaps, no duplicates', async () => {
    const body = asSse(events);
    const cut = body.indexOf('\n\n', Math.floor(body.length / 3)) + 30; // mid-way through an event
    const api = server([() => stream(body, cut), (fromSeq) => stream(asSse(events.filter((e) => e.seq > fromSeq)))]);
    // Only complete events (ending in a blank line) count as delivered; the half-received one at the cut does not.
    const complete = body.slice(0, cut).split('\n\n').slice(0, -1).join('\n\n');
    const deliveredBeforeDrop = [...complete.matchAll(/^id: (\d+)$/gm)].map((m) => Number(m[1]));
    const { received, connections } = await follow(api.fetch);

    expect(deliveredBeforeDrop.length).toBeGreaterThan(5);
    expect(api.asked).toEqual([0, deliveredBeforeDrop.at(-1)]);
    expect(received.map((e) => e.seq)).toEqual(events.map((e) => e.seq));
    expect(connections).toContain('reconnecting');
    expect(connections.at(-1)).toBe('ended');
  });

  it('reconnects after a clean close before the investigation completed (an API restart)', async () => {
    const half = events.slice(0, Math.floor(events.length / 2));
    const api = server([() => stream(asSse(half)), (fromSeq) => stream(asSse(events.filter((e) => e.seq > fromSeq)))]);
    const { received } = await follow(api.fetch);

    expect(api.asked).toEqual([0, half.at(-1)!.seq]);
    expect(fold(id, received)).toEqual(expected);
  });

  it('keeps going through heartbeats and failed attempts', async () => {
    const heartbeat = sse([{ event: 'heartbeat', data: { type: 'heartbeat', seq: 0 } }]);
    const api = server([
      () => new Response('unavailable', { status: 503 }),
      () => stream(heartbeat + asSse(events)),
    ]);
    const { received, connections } = await follow(api.fetch);

    expect(received).toHaveLength(events.length);
    expect(connections).toEqual(['connecting', 'reconnecting', 'reconnecting', 'live', 'ended']);
  });

  it('reports an unknown investigation and stops', async () => {
    const api = server([() => new Response(null, { status: 404 })]);
    const { received, connections } = await follow(api.fetch);

    expect(received).toHaveLength(0);
    expect(connections).toEqual(['connecting', 'not-found']);
  });
});
