/**
 * Line diff for the Context Inspector: what one context packet had that another did not. A longest-common-subsequence
 * diff (packets are tens to a few hundred lines, so O(n·m) is fine), shaped for side-by-side display: unchanged lines
 * side by side, removed lines on the left, added lines on the right, and a removed block followed by an added block
 * paired up row by row as changes.
 */

export type DiffRow =
  | { kind: 'same'; left: string; right: string; leftLine: number; rightLine: number }
  | { kind: 'removed'; left: string; leftLine: number }
  | { kind: 'added'; right: string; rightLine: number }
  | { kind: 'changed'; left: string; right: string; leftLine: number; rightLine: number };

export type DiffStats = { same: number; removed: number; added: number; changed: number };

type Op = { kind: 'same' | 'removed' | 'added'; left?: number; right?: number };

/** The edit script turning `a` into `b`, by longest common subsequence (ties prefer removals first). */
function ops(a: string[], b: string[]): Op[] {
  const n = a.length;
  const m = b.length;
  // lcs[i][j]: LCS length of a[i..] and b[j..].
  const lcs: Uint32Array[] = Array.from({ length: n + 1 }, () => new Uint32Array(m + 1));
  for (let i = n - 1; i >= 0; i--) {
    for (let j = m - 1; j >= 0; j--) {
      lcs[i][j] = a[i] === b[j] ? lcs[i + 1][j + 1] + 1 : Math.max(lcs[i + 1][j], lcs[i][j + 1]);
    }
  }

  const out: Op[] = [];
  let i = 0;
  let j = 0;
  while (i < n && j < m) {
    if (a[i] === b[j]) {
      out.push({ kind: 'same', left: i++, right: j++ });
    } else if (lcs[i + 1][j] >= lcs[i][j + 1]) {
      out.push({ kind: 'removed', left: i++ });
    } else {
      out.push({ kind: 'added', right: j++ });
    }
  }
  while (i < n) out.push({ kind: 'removed', left: i++ });
  while (j < m) out.push({ kind: 'added', right: j++ });
  return out;
}

/** Side-by-side rows of the difference between `before` and `after` (line numbers are 1-based). */
export function diffLines(before: string, after: string): DiffRow[] {
  const a = split(before);
  const b = split(after);
  const script = ops(a, b);
  const rows: DiffRow[] = [];

  for (let k = 0; k < script.length; ) {
    const op = script[k];
    if (op.kind === 'same') {
      rows.push({ kind: 'same', left: a[op.left!], right: b[op.right!], leftLine: op.left! + 1, rightLine: op.right! + 1 });
      k++;
      continue;
    }

    // A run of removals and additions between unchanged lines: pair them up as changes, the rest stay one-sided.
    const removed: number[] = [];
    const added: number[] = [];
    while (k < script.length && script[k].kind !== 'same') {
      if (script[k].kind === 'removed') removed.push(script[k].left!);
      else added.push(script[k].right!);
      k++;
    }
    const pairs = Math.min(removed.length, added.length);
    for (let p = 0; p < pairs; p++) {
      rows.push({ kind: 'changed', left: a[removed[p]], right: b[added[p]], leftLine: removed[p] + 1, rightLine: added[p] + 1 });
    }
    for (const r of removed.slice(pairs)) rows.push({ kind: 'removed', left: a[r], leftLine: r + 1 });
    for (const r of added.slice(pairs)) rows.push({ kind: 'added', right: b[r], rightLine: r + 1 });
  }
  return rows;
}

export function diffStats(rows: DiffRow[]): DiffStats {
  const stats: DiffStats = { same: 0, removed: 0, added: 0, changed: 0 };
  for (const row of rows) stats[row.kind]++;
  return stats;
}

/** Rebuilds either side from the rows (used to check that a diff loses nothing). */
export function sideOf(rows: DiffRow[], side: 'left' | 'right'): string[] {
  const lines: { line: number; text: string }[] = [];
  for (const row of rows) {
    if (side === 'left' && row.kind !== 'added') lines.push({ line: row.leftLine, text: row.left });
    if (side === 'right' && row.kind !== 'removed') lines.push({ line: row.rightLine, text: row.right });
  }
  return lines.sort((x, y) => x.line - y.line).map((l) => l.text);
}

function split(text: string): string[] {
  if (text === '') return [];
  const lines = text.replace(/\r\n?/g, '\n').split('\n');
  if (lines.at(-1) === '') lines.pop();
  return lines;
}
