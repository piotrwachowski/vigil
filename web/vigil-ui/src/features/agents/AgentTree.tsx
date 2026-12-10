import type { ExecutionGraph, GraphNode, ProjectedHumanTask } from '@/api/generated';
import { AgentStateMark } from '@/components/status/Status';
import { agentName, count, duration } from '@/lib/format';
import { cn } from '@/lib/utils';

type Row = {
  id: string;
  depth: number;
  agent: string;
  label: string;
  task: string | null;
  state: string;
  from: number;
  to: number | null;
  ranFrom: number | null;
  detail: string;
};

/**
 * The agents as a tree with a time bar per row.
 * Indentation is delegation; the bar spans hand-over to finish on one shared time axis. Line style carries state
 * alongside colour: solid neutral when done, dashed blue while working, a dashed outline while requested, dashed
 * amber for the analyst. Durations are text, in their own column.
 */
export function AgentTree({ graph, pending, now }: { graph: ExecutionGraph; pending: ProjectedHumanTask[]; now: Date }) {
  const rows = toRows(graph, pending, now);
  if (rows.length === 0) {
    return <p className="px-4 py-6 text-sm text-muted-foreground">The SOC manager starts as soon as the investigation is created.</p>;
  }

  const start = Math.min(...rows.map((r) => r.from));
  // The axis runs to now while anything is open; a finished investigation ends at its last activity (so the live view
  // and a replay of the same moment draw the same tree).
  const open = rows.some((r) => r.to === null);
  const end = Math.max(open ? now.getTime() : 0, ...rows.map((r) => r.to ?? r.from));
  const span = Math.max(1, end - start);
  const at = (t: number) => `${((t - start) / span) * 100}%`;

  return (
    <div role="table" aria-label="Agents" className="text-sm">
      <div role="row" className="sticky top-0 z-10 grid grid-cols-[minmax(15rem,24rem)_minmax(8rem,1fr)_6rem] border-b bg-background text-xs font-medium text-muted-foreground">
        <span role="columnheader" className="px-4 py-2">
          Agent
        </span>
        <span role="columnheader" className="flex justify-between px-3 py-2 tabular-nums">
          <span>Activity</span>
          <span>{duration(span)}</span>
        </span>
        <span role="columnheader" className="px-4 py-2 text-right">
          Duration
        </span>
      </div>
      {rows.map((row) => {
        const finish = row.to ?? now.getTime();
        return (
          <div key={row.id} role="row" className="grid min-h-8 grid-cols-[minmax(15rem,24rem)_minmax(8rem,1fr)_6rem] items-center hover:bg-accent/60">
            <div role="cell" className="flex min-w-0 items-center gap-2 py-1.5 pr-3 pl-4">
              {Array.from({ length: row.depth }, (_, i) => (
                <span key={i} className="-my-1.5 h-8 w-3 shrink-0 border-l border-border" aria-hidden />
              ))}
              <AgentStateMark state={row.state} />
              <span className="shrink-0 font-medium">{row.label}</span>
              {row.task && (
                <span className="truncate text-muted-foreground" title={row.task}>
                  {row.task}
                </span>
              )}
            </div>
            <div role="cell" className="relative h-8 border-l border-border/60 px-3" aria-label={row.detail}>
              <div className="absolute inset-y-0 right-3 left-3">
                {/* Hand-over to start (queued), then the run itself. */}
                {row.ranFrom !== null && row.ranFrom > row.from && (
                  <span className="absolute top-1/2 h-px -translate-y-1/2 bg-border" style={{ left: at(row.from), width: `calc(${at(row.ranFrom)} - ${at(row.from)})` }} />
                )}
                <span
                  className={cn('absolute top-1/2 h-2 min-w-1 -translate-y-1/2 rounded-[2px]', barStyle(row.state))}
                  style={{ left: at(row.ranFrom ?? row.from), width: `max(4px, calc(${at(finish)} - ${at(row.ranFrom ?? row.from)}))` }}
                />
              </div>
            </div>
            <div role="cell" className="px-4 text-right text-muted-foreground tabular-nums">
              {row.state === 'requested' ? 'queued' : duration(finish - (row.ranFrom ?? row.from))}
            </div>
          </div>
        );
      })}
    </div>
  );
}

function barStyle(state: string): string {
  switch (state) {
    case 'completed':
      return 'bg-muted-foreground/45';
    case 'running':
      return 'border border-dashed border-running bg-running/15';
    case 'waiting':
      return 'border border-dashed border-attention-mark bg-attention-tint';
    case 'failed':
      return 'border border-danger bg-danger-tint';
    default:
      return 'border border-dashed border-muted-foreground/60';
  }
}

/** Depth-first rows, children in hand-over order; the analyst appears under the manager while tasks wait. */
function toRows(graph: ExecutionGraph, pending: ProjectedHumanTask[], now: Date): Row[] {
  const children = new Map<string | null, GraphNode[]>();
  for (const node of graph.nodes) {
    const parent = node.kind === 'manager' ? null : (node.parentId ?? null);
    children.set(parent, [...(children.get(parent) ?? []), node]);
  }
  const time = (iso: string | null | undefined) => (iso ? Date.parse(iso) : null);
  const rows: Row[] = [];

  const visit = (node: GraphNode, depth: number) => {
    const from = time(node.requestedAt) ?? time(node.startedAt) ?? now.getTime();
    rows.push({
      id: node.id,
      depth,
      agent: node.agent,
      label: agentName(node.agent),
      task: node.task,
      state: node.state,
      from,
      ranFrom: time(node.startedAt),
      to: time(node.finishedAt),
      detail: `${agentName(node.agent)}: ${node.state === 'completed' ? 'done' : node.state}, ${count(node.modelCalls, 'model call')}, ${count(node.toolCalls, 'tool call')}`,
    });

    if (node.kind === 'manager' && pending.length > 0) {
      const since = Math.min(...pending.map((t) => Date.parse(t.requestedAt)));
      rows.push({
        id: 'analyst',
        depth: depth + 1,
        agent: 'analyst',
        label: 'You',
        task: waitingSummary(pending),
        state: 'waiting',
        from: since,
        ranFrom: since,
        to: null,
        detail: `Waiting for you: ${waitingSummary(pending)}`,
      });
    }

    const kids = [...(children.get(node.id) ?? [])].sort((a, b) => (a.requestedAt ?? '').localeCompare(b.requestedAt ?? ''));
    for (const child of kids) visit(child, depth + 1);
  };

  for (const root of children.get(null) ?? []) visit(root, 0);
  return rows;
}

function waitingSummary(pending: ProjectedHumanTask[]): string {
  const approvals = pending.filter((t) => t.kind === 'approval').length;
  const questions = pending.filter((t) => t.kind === 'information').length;
  const reviews = pending.filter((t) => t.kind === 'review').length;
  return [approvals > 0 && count(approvals, 'approval'), questions > 0 && count(questions, 'question'), reviews > 0 && 'the report to review']
    .filter(Boolean)
    .join(', ');
}
