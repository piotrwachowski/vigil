import { describe, expect, it } from 'vitest';
import { diffLines, diffStats, sideOf } from './diff';

// The side-by-side line diff of the Context Inspector.

function random(seed: number) {
  let state = seed >>> 0;
  return (max: number) => {
    state = (state * 1664525 + 1013904223) >>> 0;
    return state % max;
  };
}

describe('diffLines', () => {
  it('finds nothing to change between equal texts', () => {
    const rows = diffLines('a\nb\nc', 'a\nb\nc');
    expect(rows.every((r) => r.kind === 'same')).toBe(true);
    expect(diffStats(rows)).toEqual({ same: 3, removed: 0, added: 0, changed: 0 });
  });

  it('shows an added line on the right only', () => {
    expect(diffLines('a\nc', 'a\nb\nc')).toEqual([
      { kind: 'same', left: 'a', right: 'a', leftLine: 1, rightLine: 1 },
      { kind: 'added', right: 'b', rightLine: 2 },
      { kind: 'same', left: 'c', right: 'c', leftLine: 2, rightLine: 3 },
    ]);
  });

  it('shows a removed line on the left only', () => {
    expect(diffLines('a\nb\nc', 'a\nc')).toEqual([
      { kind: 'same', left: 'a', right: 'a', leftLine: 1, rightLine: 1 },
      { kind: 'removed', left: 'b', leftLine: 2 },
      { kind: 'same', left: 'c', right: 'c', leftLine: 3, rightLine: 2 },
    ]);
  });

  it('pairs a replaced line as a change', () => {
    expect(diffLines('<task>Assess LAPTOP-7</task>\nend', '<task>Assess LAPTOP-12</task>\nend')).toEqual([
      { kind: 'changed', left: '<task>Assess LAPTOP-7</task>', right: '<task>Assess LAPTOP-12</task>', leftLine: 1, rightLine: 1 },
      { kind: 'same', left: 'end', right: 'end', leftLine: 2, rightLine: 2 },
    ]);
  });

  it('keeps the longest common subsequence unchanged', () => {
    const rows = diffLines('x\na\nb\ny\nc', 'a\nz\nb\nc');
    expect(rows.filter((r) => r.kind === 'same').map((r) => (r.kind === 'same' ? r.left : ''))).toEqual(['a', 'b', 'c']);
  });

  it('handles empty texts and Windows line endings', () => {
    expect(diffLines('', '')).toEqual([]);
    expect(diffStats(diffLines('', 'a\nb'))).toEqual({ same: 0, removed: 0, added: 2, changed: 0 });
    expect(diffStats(diffLines('a\r\nb\r\n', 'a\nb'))).toEqual({ same: 2, removed: 0, added: 0, changed: 0 });
  });

  it('loses nothing: each side rebuilds from the rows (random texts)', () => {
    const vocabulary = ['<artifact a/>', '<artifact b/>', '<task>t</task>', 'line', '', '<omitted/>', 'x'];
    for (let seed = 1; seed <= 200; seed++) {
      const next = random(seed);
      const text = () => Array.from({ length: next(12) }, () => vocabulary[next(vocabulary.length)]);
      const [a, b] = [text(), text()];
      const rows = diffLines(a.join('\n'), b.join('\n'));
      expect(sideOf(rows, 'left'), `seed ${seed}`).toEqual(a.join('\n') === '' ? [] : a.join('\n').split('\n').slice(0, a.at(-1) === '' ? -1 : undefined));
      expect(sideOf(rows, 'right'), `seed ${seed}`).toEqual(b.join('\n') === '' ? [] : b.join('\n').split('\n').slice(0, b.at(-1) === '' ? -1 : undefined));
      // Minimal: the unchanged lines are a longest common subsequence.
      expect(diffStats(rows).same, `seed ${seed}`).toBe(lcsLength(a.join('\n') === '' ? [] : a, b.join('\n') === '' ? [] : b));
    }
  });
});

function lcsLength(a: string[], b: string[]): number {
  const trimmed = (x: string[]) => (x.at(-1) === '' ? x.slice(0, -1) : x);
  const [p, q] = [trimmed(a), trimmed(b)];
  const t = Array.from({ length: p.length + 1 }, () => new Array<number>(q.length + 1).fill(0));
  for (let i = p.length - 1; i >= 0; i--) for (let j = q.length - 1; j >= 0; j--) t[i][j] = p[i] === q[j] ? t[i + 1][j + 1] + 1 : Math.max(t[i + 1][j], t[i][j + 1]);
  return t[0][0];
}
