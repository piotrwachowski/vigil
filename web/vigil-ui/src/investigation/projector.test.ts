import { describe, expect, it } from 'vitest';
import type { InvestigationProjection } from '@/api/generated';
import { loadRecording, recordingNames as names } from '@/test/recordings';
import { apply, emptyProjection, fold, summarize } from './projector';

/** A small seeded generator, so a failing plan can be reproduced. */
function random(seed: number) {
  let state = seed >>> 0;
  return (max: number) => {
    state = (state * 1664525 + 1013904223) >>> 0;
    return state % max;
  };
}

describe('the UI reducer equals the C# reducer', () => {
  it('has recordings to compare', () => {
    expect(names.length).toBeGreaterThanOrEqual(4);
  });

  it.each(names)('folds %s to the recorded projection', (name) => {
    const { id, events, expected } = loadRecording(name);
    expect(fold(id, events)).toEqual(expected);
  });

  it.each(names)('folds %s the same when events arrive in chunks with redeliveries', (name) => {
    const { id, events, expected } = loadRecording(name);
    for (let seed = 1; seed <= 50; seed++) {
      const next = random(seed);
      let state = emptyProjection(id);
      for (let i = 0; i < events.length; i++) {
        state = apply(state, events[i]);
        // A reconnect replays from an earlier point; the reducer skips what it has seen.
        if (next(10) === 0) {
          for (const replayed of events.slice(Math.max(0, i - next(5)), i + 1)) {
            state = apply(state, replayed);
          }
        }
        if (next(20) === 0) {
          state = JSON.parse(JSON.stringify(state)) as InvestigationProjection;
        }
      }
      expect(state, `seed ${seed}`).toEqual(expected);
    }
  });

  it('derives the dashboard row', () => {
    const { id, events } = loadRecording('true-positive-mixed-decisions-request-more');
    const row = summarize(fold(id, events));
    expect(row).toMatchObject({ id, status: 'closed', classification: 'true_positive', disposition: 'Accepted', pendingApprovals: 0, awaitingReview: false });
    expect(row.delegations).toBeGreaterThan(0);
  });
});
