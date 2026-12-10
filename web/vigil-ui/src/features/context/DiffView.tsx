import { useMemo } from 'react';
import { type DiffRow, diffLines, diffStats } from '@/investigation/diff';
import { cn } from '@/lib/utils';

/**
 * Two packets side by side. Removed lines are marked "−" on a red tint, added lines "+" on a blue tint (red and blue stay
 * apart for red-green colour-blind readers, and the markers carry the meaning without colour).
 */
export function DiffView({ before, after, beforeLabel, afterLabel }: { before: string; after: string; beforeLabel: string; afterLabel: string }) {
  const rows = useMemo(() => diffLines(before, after), [before, after]);
  const stats = diffStats(rows);
  return (
    <div className="flex flex-col gap-2">
      <p className="text-sm text-muted-foreground tabular-nums">
        {stats.added + stats.changed} lines only in {afterLabel}, {stats.removed + stats.changed} only in {beforeLabel}, {stats.same} the same
      </p>
      <div role="table" aria-label="Side-by-side comparison" className="overflow-x-auto rounded-lg border font-mono text-xs leading-5">
        <div role="row" className="sticky top-0 grid grid-cols-2 border-b bg-muted font-sans text-xs font-medium">
          <span role="columnheader" className="px-3 py-1.5">
            {beforeLabel}
          </span>
          <span role="columnheader" className="border-l px-3 py-1.5">
            {afterLabel}
          </span>
        </div>
        {rows.map((row, i) => (
          <div key={i} role="row" className="grid grid-cols-2">
            <Cell side="left" row={row} />
            <Cell side="right" row={row} />
          </div>
        ))}
      </div>
    </div>
  );
}

function Cell({ side, row }: { side: 'left' | 'right'; row: DiffRow }) {
  const text = side === 'left' ? (row.kind === 'added' ? null : row.left) : row.kind === 'removed' ? null : row.right;
  const line = side === 'left' ? (row.kind === 'added' ? null : row.leftLine) : row.kind === 'removed' ? null : row.rightLine;
  const marked = row.kind !== 'same' && text !== null;
  const marker = !marked ? ' ' : side === 'left' ? '−' : '+';
  return (
    <div
      role="cell"
      className={cn(
        'grid grid-cols-[3rem_1rem_minmax(0,1fr)] whitespace-pre-wrap',
        side === 'right' && 'border-l',
        marked && side === 'left' && 'bg-danger-tint',
        marked && side === 'right' && 'bg-running/10',
        text === null && 'bg-muted/40',
      )}
    >
      <span className="pr-2 text-right text-muted-foreground select-none">{line ?? ''}</span>
      <span className="text-muted-foreground select-none" aria-hidden>
        {marker}
      </span>
      <span className="pr-3 break-all">{text ?? ''}</span>
    </div>
  );
}
