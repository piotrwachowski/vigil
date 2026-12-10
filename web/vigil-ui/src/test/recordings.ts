import type { EventEnvelope, InvestigationProjection } from '@/api/generated';

/**
 * Recorded investigation runs shared with the backend (tests/Vigil.Api.Tests/Recordings): each event log (real runs
 * through the API on scripted models) and the C# reducer's fold of it. Re-record with VIGIL_RECORD_EVENTS=1 and
 * VIGIL_UPDATE_SNAPSHOTS=1 in tests/Vigil.Api.Tests. Loaded through Vite, so the same fixtures serve unit tests in Node
 * and component tests in the browser.
 */

type StoredEvent = {
  seq: number;
  recordedAt: string;
  event: { eventId: string; type: string; actor: string; occurredAt: string; payload: string; workflowId: string | null };
};

type RecordingFile = { investigationId: string; events: StoredEvent[] };

const logs = import.meta.glob<RecordingFile>('../../../../tests/Vigil.Api.Tests/Recordings/*.events.json', { eager: true, import: 'default' });
const projections = import.meta.glob<InvestigationProjection>('../../../../tests/Vigil.Api.Tests/Recordings/*.projection.json', {
  eager: true,
  import: 'default',
});

export type Recording = { name: string; id: string; events: EventEnvelope[]; expected: InvestigationProjection };

const nameOf = (path: string) => path.slice(path.lastIndexOf('/') + 1).replace(/\.(events|projection)\.json$/, '');

/** The recording names, sorted. */
export const recordingNames: string[] = Object.keys(logs).map(nameOf).sort();

/** A recording as the API streams it: `EventEnvelope`s, with the payload as JSON rather than a string. */
export function loadRecording(name: string): Recording {
  const log = Object.entries(logs).find(([path]) => nameOf(path) === name)?.[1];
  const expected = Object.entries(projections).find(([path]) => nameOf(path) === name)?.[1];
  if (!log || !expected) {
    throw new Error(`No recording named ${name}; known: ${recordingNames.join(', ')}`);
  }

  const events = log.events.map(
    (stored): EventEnvelope => ({
      seq: stored.seq,
      eventId: stored.event.eventId,
      type: stored.event.type,
      actor: stored.event.actor,
      occurredAt: stored.event.occurredAt,
      recordedAt: stored.recordedAt,
      workflowId: stored.event.workflowId,
      payload: JSON.parse(stored.event.payload || '{}'),
    }),
  );
  return { name, id: log.investigationId, events, expected };
}
