import { describe, expect, it } from 'vitest';
import { loadRecording, recordingNames } from '@/test/recordings';
import { fold } from './projector';
import { keyFrames, ReplayIndex } from './replay';

// Replay fidelity and seek correctness, over every recorded run shared with the backend.

function random(seed: number) {
  let state = seed >>> 0;
  return (max: number) => {
    state = (state * 1664525 + 1013904223) >>> 0;
    return state % max;
  };
}

describe.each(recordingNames)('replay of %s', (name) => {
  const { id, events, expected } = loadRecording(name);

  it('ends where the live investigation ended: the replay at the final event equals the C# projection', () => {
    for (const every of [1, 7, 50, 1000]) {
      const index = new ReplayIndex(id, events, every);
      expect(index.at(index.length), `every ${every}`).toEqual(expected);
      expect(index.at(index.positionOf(events.at(-1)!.seq))).toEqual(expected);
    }
  });

  it('seeks anywhere to the same state as linear playback to that point (random seeks)', () => {
    const index = new ReplayIndex(id, events, 25);
    // Linear playback, position by position.
    const linear = [fold(id, [])];
    for (let i = 0; i < events.length; i++) linear.push(fold(id, events.slice(0, i + 1)));

    const next = random(name.length * 7919);
    for (let k = 0; k < 300; k++) {
      const position = next(events.length + 1);
      expect(index.at(position), `position ${position}`).toEqual(linear[position]);
    }
    // Every snapshot boundary and its neighbours.
    for (let position = 0; position <= events.length; position += 25) {
      for (const p of [position - 1, position, position + 1].filter((x) => x >= 0 && x <= events.length)) {
        expect(index.at(p), `boundary ${p}`).toEqual(linear[p]);
      }
    }
  });

  it('maps sequence numbers to positions and back', () => {
    const index = new ReplayIndex(id, events);
    for (const [i, e] of events.entries()) {
      expect(index.positionOf(e.seq)).toBe(i + 1);
      expect(index.seqAt(i + 1)).toBe(e.seq);
    }
    expect(index.positionOf(0)).toBe(0);
    expect(index.seqAt(0)).toBe(0);
  });

  it('finds the teaching moments in order: start, delegations, parallel fan-out, decisions, report, end', () => {
    const frames = keyFrames(new ReplayIndex(id, events));
    const kinds = frames.map((f) => f.kind);

    expect(kinds[0]).toBe('start');
    expect(kinds).toContain('delegation');
    expect(kinds).toContain('fan-out');
    expect(kinds).toContain('decision');
    expect(kinds).toContain('synthesis');
    expect(kinds.at(-1)).toBe('completed');
    expect(frames.map((f) => f.position)).toEqual([...frames.map((f) => f.position)].sort((a, b) => a - b));
    expect(kinds.filter((k) => k === 'fan-out')).toHaveLength(1);
  });
});
