import { type ReactNode, useState } from 'react';
import type { EventEnvelope, InvestigationProjection } from '@/api/generated';
import { InvestigationStatus, Verdict } from '@/components/status/Status';
import { Badge } from '@/components/ui/badge';
import { ScrollArea } from '@/components/ui/scroll-area';
import { Tabs, TabsContent, TabsList, TabsTrigger } from '@/components/ui/tabs';
import { ToggleGroup, ToggleGroupItem } from '@/components/ui/toggle-group';
import { Entity } from '@/components/vigil/Entity';
import { EntityText } from '@/components/vigil/EntityText';
import { AgentTree } from '@/features/agents/AgentTree';
import { ContextInspector } from '@/features/context/ContextInspector';
import { ExecutionGraph } from '@/features/graph/ExecutionGraph';
import { clock, percent } from '@/lib/format';
import type { Connection } from '@/investigation/stream';
import { cn } from '@/lib/utils';
import { Alert, AlertDescription, AlertTitle } from '@/components/ui/alert';
import { PauseCircleIcon } from 'lucide-react';
import { ActionsAndDecisions } from './ActionsAndDecisions';
import { Messages } from './Messages';
import { type HumanCommands, NeedsYou } from './NeedsYou';
import { ReportSheet } from './ReportPanel';
import { Timeline } from './Timeline';
import { Usage } from './Usage';

/**
 * How the workspace is fed: live from the event stream (with how long the agents have been quiet while working), or a
 * replay of a recorded log.
 */
export type Feed = { kind: 'live'; connection: Connection; quietForMs: number | null } | { kind: 'replay'; at: number; of: number };

/** Agents usually report every few seconds; this long without an event while they work is worth telling the analyst. */
const stallAfterMs = 30_000;

/** The Incident Workspace: one investigation, its agents at work, and what waits for the analyst. */
export function Workspace({
  projection,
  events,
  evidence,
  feed,
  commands,
  now,
  actions,
  controls,
}: {
  projection: InvestigationProjection;
  /** The events behind the projection (Messages tab). */
  events: EventEnvelope[];
  /** The Evidence tab's content: findings and evidence, loaded by the caller. */
  evidence: ReactNode;
  feed: Feed;
  commands?: HumanCommands;
  now: Date;
  /** Header actions (e.g. a link to the replay). */
  actions?: ReactNode;
  /** A bar under the header (the replay controls). */
  controls?: ReactNode;
}) {
  const [agentView, setAgentView] = useState<'tree' | 'structure'>('tree');
  const waiting = projection.pending.length;
  const decided = projection.actions.filter((a) => a.status !== 'pending').length;
  const stalled = feed.kind === 'live' && projection.status === 'running' && feed.quietForMs !== null && feed.quietForMs >= stallAfterMs;

  return (
    <div className="grid h-full min-h-0 min-w-0 grid-cols-1 grid-rows-[auto_auto_1fr]">
      <header className="flex flex-col gap-2 border-b px-6 pt-5 pb-4">
        <div className="flex flex-wrap items-center gap-x-4 gap-y-1">
          <InvestigationStatus status={projection.status} />
          <Verdict classification={projection.report?.classification} />
          {projection.report?.confidence != null && <span className="text-sm text-muted-foreground tabular-nums">{percent(projection.report.confidence)} confidence</span>}
          <FeedIndicator feed={feed} />
          {actions}
        </div>
        <h1 className="max-w-[80ch] text-xl font-semibold text-pretty">
          {projection.alert ? <EntityText text={projection.alert} /> : 'Investigation'}
        </h1>
        {stalled && feed.kind === 'live' && (
          <Alert className="mt-1 max-w-[80ch]" role="status">
            <PauseCircleIcon aria-hidden />
            <AlertTitle>No agent activity for {Math.floor(feed.quietForMs! / 1000)} seconds</AlertTitle>
            <AlertDescription>
              The agents may be paused, for example while a worker restarts. Their work is durable and resumes on its own; this
              page updates as soon as it does.
            </AlertDescription>
          </Alert>
        )}
      </header>
      <div className="min-w-0">{controls}</div>

      <div className="grid min-h-0 grid-cols-1 lg:grid-cols-[minmax(0,1fr)_minmax(20rem,24rem)]">
        <Tabs defaultValue="agents" className="min-h-0 gap-0">
          <TabsList variant="line" className="h-10 w-full justify-start gap-4 rounded-none border-b px-6">
            <TabsTrigger value="agents" className="flex-none px-0">
              Agents
            </TabsTrigger>
            <TabsTrigger value="timeline" className="flex-none px-0">
              Timeline
            </TabsTrigger>
            <TabsTrigger value="evidence" className="flex-none px-0">
              Evidence
            </TabsTrigger>
            <TabsTrigger value="messages" className="flex-none px-0">
              Messages
            </TabsTrigger>
            <TabsTrigger value="context" className="flex-none px-0">
              Context
            </TabsTrigger>
            <TabsTrigger value="response" className="flex-none px-0">
              Response <span className="text-muted-foreground tabular-nums">{projection.actions.length > 0 ? `${decided}/${projection.actions.length}` : ''}</span>
            </TabsTrigger>
            <TabsTrigger value="report" className="flex-none px-0">
              Report
            </TabsTrigger>
            <TabsTrigger value="usage" className="flex-none px-0">
              Usage
            </TabsTrigger>
          </TabsList>

          <TabsContent value="agents" className="flex min-h-0 flex-col">
            <div className="flex items-center justify-between gap-4 px-6 py-2">
              <p className="text-sm text-muted-foreground">Who is working on this case, and for how long.</p>
              <ToggleGroup value={[agentView]} onValueChange={(value) => value[0] && setAgentView(value[0] as 'tree' | 'structure')} variant="outline" size="sm" aria-label="Agent view">
                <ToggleGroupItem value="tree">Tree</ToggleGroupItem>
                <ToggleGroupItem value="structure">Structure</ToggleGroupItem>
              </ToggleGroup>
            </div>
            {agentView === 'tree' ? (
              <ScrollArea className="min-h-0 flex-1 border-t bg-card">
                <AgentTree graph={projection.graph} pending={projection.pending} now={now} />
              </ScrollArea>
            ) : (
              <div className="min-h-0 flex-1 border-t bg-surface">
                <ExecutionGraph graph={projection.graph} pending={projection.pending} />
              </div>
            )}
          </TabsContent>
          <TabsContent value="timeline" className="min-h-0">
            <ScrollArea className="h-full bg-card">
              <Timeline entries={projection.timeline} />
            </ScrollArea>
          </TabsContent>
          <TabsContent value="evidence" className="min-h-0">
            <ScrollArea className="h-full">{evidence}</ScrollArea>
          </TabsContent>
          <TabsContent value="messages" className="min-h-0">
            <ScrollArea className="h-full bg-card">
              <Messages events={events} />
            </ScrollArea>
          </TabsContent>
          <TabsContent value="context" className="min-h-0">
            <ContextInspector investigationId={projection.id} events={events} />
          </TabsContent>
          <TabsContent value="response" className="min-h-0">
            <ScrollArea className="h-full bg-card">
              <ActionsAndDecisions projection={projection} />
            </ScrollArea>
          </TabsContent>
          <TabsContent value="report" className="min-h-0">
            <ScrollArea className="h-full">
              <ReportSheet projection={projection} />
            </ScrollArea>
          </TabsContent>
          <TabsContent value="usage" className="min-h-0">
            <ScrollArea className="h-full bg-card">
              <Usage events={events} />
            </ScrollArea>
          </TabsContent>
        </Tabs>

        <aside className="flex min-h-0 flex-col border-l bg-muted/30" aria-label="Your part">
          <ScrollArea className="min-h-0 flex-1">
            <section aria-labelledby="needs-you">
              <h2 id="needs-you" className="flex h-10 items-center gap-2 border-b px-4 text-sm font-semibold">
                Needs you
                {waiting > 0 && <Badge variant="attention">{waiting}</Badge>}
              </h2>
              <NeedsYou projection={projection} commands={commands} now={now} />
            </section>
            <Details projection={projection} />
          </ScrollArea>
        </aside>
      </div>
    </div>
  );
}

function Details({ projection }: { projection: InvestigationProjection }) {
  const rows: [string, ReactNode][] = [
    ['Investigation', <Entity key="id">{projection.id}</Entity>],
    ['Agents involved', projection.graph.nodes.length],
    ['Delegations', projection.counters.delegations],
    ['Model calls', projection.counters.modelCalls],
    ['Tool calls', projection.counters.toolCalls],
    ['Events', projection.eventCount],
    ['Started', clock(projection.startedAt)],
    ['Last activity', clock(projection.updatedAt)],
  ];
  return (
    <section aria-labelledby="details" className="border-t">
      <h2 id="details" className="flex h-10 items-center border-b px-4 text-sm font-semibold">
        Details
      </h2>
      <dl className="grid grid-cols-[auto_minmax(0,1fr)] gap-x-4 gap-y-1.5 px-4 py-3 text-sm">
        {rows.map(([term, value]) => (
          <div key={term} className="contents">
            <dt className="text-muted-foreground">{term}</dt>
            <dd className="truncate text-right tabular-nums">{value}</dd>
          </div>
        ))}
      </dl>
    </section>
  );
}

function FeedIndicator({ feed }: { feed: Feed }) {
  if (feed.kind === 'replay') {
    return (
      <span className="ml-auto text-sm text-muted-foreground tabular-nums">
        Replay, event {feed.at} of {feed.of}
      </span>
    );
  }

  const label: Record<Connection, string> = {
    connecting: 'Catching up…',
    live: 'Live',
    reconnecting: 'Reconnecting…',
    ended: 'Finished',
    'not-found': 'Not found',
  };
  return (
    <span className="ml-auto flex items-center gap-1.5 text-sm text-muted-foreground" role="status">
      <span className={cn('size-2 rounded-full', feed.connection === 'live' ? 'bg-benign' : 'border border-muted-foreground')} aria-hidden />
      {label[feed.connection]}
    </span>
  );
}
