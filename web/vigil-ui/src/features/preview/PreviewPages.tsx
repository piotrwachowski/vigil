import { Link, useParams, useSearch } from '@tanstack/react-router';
import type { InvestigationProjection, InvestigationSummary } from '@/api/generated';
import { Dashboard } from '@/features/dashboard/Dashboard';
import type { HumanCommands } from '@/features/workspace/NeedsYou';
import { Workspace } from '@/features/workspace/Workspace';
import { summarize } from '@/investigation/projector';
import { foldTo } from '@/investigation/replay';
import { loadRecording, recordingNames } from '@/test/recordings';

/**
 * Development only: the real views rendered from recorded runs (tests/Vigil.Api.Tests/Recordings), folded to a chosen
 * point. For design review and screenshots without a backend; not part of the production bundle.
 */

/** Interesting moments of each recording, so the dashboard shows every kind of row. */
const moments: Record<string, (p: InvestigationProjection) => boolean> = {
  'true-positive-mixed-decisions-request-more': (p) => p.pending.filter((t) => t.kind === 'approval').length === 3,
  'contradictory-signals': (p) => p.counters.delegations >= 4 && p.graph.nodes.some((n) => n.state === 'running' && n.kind === 'specialist'),
  'insufficient-intel-reject-all': (p) => p.status === 'awaiting_review',
};

function previewStates(): { name: string; projection: InvestigationProjection }[] {
  return recordingNames.map((name) => {
    const { id, events } = loadRecording(name);
    return { name, projection: foldTo(id, events, undefined, moments[name]) };
  });
}

/** "Now" for a recorded run: its last event, so relative times read the same on every render. */
function nowOf(projection: InvestigationProjection): Date {
  return new Date(projection.updatedAt ?? Date.now());
}

export function PreviewDashboard() {
  const states = previewStates();
  const rows: InvestigationSummary[] = states.map((s) => summarize(s.projection));
  const latest = states.map((s) => nowOf(s.projection).getTime()).reduce((a, b) => Math.max(a, b), 0);
  const byId = new Map(states.map((s) => [s.projection.id, s]));
  return (
    <Dashboard
      investigations={rows}
      now={new Date(latest)}
      renderLink={(id, className, children) => {
        const state = byId.get(id)!;
        return (
          <Link to="/preview/$name" params={{ name: state.name }} search={{ at: state.projection.lastSeq }} className={className}>
            {children}
          </Link>
        );
      }}
    />
  );
}

const noCommands: HumanCommands = {
  decide: () => new Promise((resolve) => setTimeout(resolve, 600)),
  answer: () => new Promise((resolve) => setTimeout(resolve, 600)),
  review: () => new Promise((resolve) => setTimeout(resolve, 600)),
};

export function PreviewWorkspace() {
  const { name } = useParams({ strict: false }) as { name: string };
  const { at } = useSearch({ strict: false }) as { at?: number };
  const { id, events } = loadRecording(name);
  const projection = at === undefined ? foldTo(id, events, undefined, moments[name]) : foldTo(id, events, at);
  return (
    <Workspace
      projection={projection}
      events={events.filter((e) => e.seq <= projection.lastSeq)}
      evidence={<p className="px-6 py-5 text-sm text-muted-foreground">Findings and evidence load from the API; the recorded runs hold only events.</p>}
      feed={{ kind: 'replay', at: projection.lastSeq, of: events[events.length - 1].seq }} commands={noCommands} now={nowOf(projection)} />
  );
}
