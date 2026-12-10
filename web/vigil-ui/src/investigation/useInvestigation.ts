import { useEffect, useRef, useState } from 'react';
import type { EventEnvelope, InvestigationProjection } from '@/api/generated';
import { apply, emptyProjection } from './projector';
import { type Connection, followInvestigation } from './stream';

export type LiveInvestigation = {
  projection: InvestigationProjection;
  /** The events folded so far, in order (the Messages view reads them). */
  events: EventEnvelope[];
  connection: Connection;
  /** When the last event (not heartbeat) arrived, as the browser saw it; for stall detection. */
  lastEventAt: number | null;
  /** True once the replay of the log so far has been applied (the first batch after connecting). */
  loaded: boolean;
};

/**
 * One investigation, live: replays its log from the start through the shared reducer, then follows new events.
 * Events are applied once per animation frame, so a replay of hundreds of events renders a handful of times.
 */
export function useInvestigation(id: string, fetchImpl?: typeof globalThis.fetch): LiveInvestigation {
  const [state, setState] = useState<LiveInvestigation>(() => ({
    projection: emptyProjection(id),
    events: [],
    connection: 'connecting',
    lastEventAt: null,
    loaded: false,
  }));
  const pending = useRef<EventEnvelope[]>([]);
  const frame = useRef<number | null>(null);

  useEffect(() => {
    const controller = new AbortController();
    pending.current = [];
    setState({ projection: emptyProjection(id), events: [], connection: 'connecting', lastEventAt: null, loaded: false });

    const flush = () => {
      frame.current = null;
      const batch = pending.current;
      pending.current = [];
      if (batch.length === 0) return;
      setState((current) => ({
        ...current,
        projection: batch.reduce(apply, current.projection),
        events: [...current.events, ...batch],
        lastEventAt: Date.now(),
        loaded: true,
      }));
    };

    void followInvestigation(id, {
      afterSeq: 0,
      signal: controller.signal,
      fetch: fetchImpl,
      onEvents: (events) => {
        pending.current.push(...events);
        frame.current ??= requestAnimationFrame(flush);
      },
      onConnection: (connection) => {
        // "Ended" means every event is applied: apply what still waits for the next frame first.
        if (connection === 'ended' && frame.current !== null) {
          cancelAnimationFrame(frame.current);
          flush();
        }
        setState((current) => ({ ...current, connection, loaded: current.loaded || connection === 'ended' || connection === 'not-found' }));
      },
      onAlive: () => setState((current) => (current.loaded ? current : { ...current, loaded: true })),
    });

    return () => {
      controller.abort();
      if (frame.current !== null) cancelAnimationFrame(frame.current);
      frame.current = null;
    };
  }, [id, fetchImpl]);

  return state;
}

/** A clock that ticks every `ms`, for relative times and stall detection in live views. */
export function useNow(ms = 1000): Date {
  const [now, setNow] = useState(() => new Date());
  useEffect(() => {
    const timer = setInterval(() => setNow(new Date()), ms);
    return () => clearInterval(timer);
  }, [ms]);
  return now;
}
