import { Link } from '@tanstack/react-router';
import { HistoryIcon } from 'lucide-react';
import { Button } from '@/components/ui/button';
import { Empty, EmptyContent, EmptyDescription, EmptyHeader, EmptyTitle } from '@/components/ui/empty';
import { Skeleton } from '@/components/ui/skeleton';
import { useHumanCommands } from '@/investigation/useHumanCommands';
import { useInvestigation, useNow } from '@/investigation/useInvestigation';
import { LiveEvidence } from './EvidenceView';
import { Workspace } from './Workspace';

/** The workspace of one investigation, live from its event stream, with the analyst's commands wired to the API. */
export function LiveWorkspace({ id }: { id: string }) {
  const live = useInvestigation(id);
  const commands = useHumanCommands(id);
  const now = useNow();

  if (live.connection === 'not-found') {
    return (
      <Empty className="h-full border-0">
        <EmptyHeader>
          <EmptyTitle>No investigation {id}</EmptyTitle>
          <EmptyDescription>It may have been mistyped, or it was never created. The list shows every investigation.</EmptyDescription>
        </EmptyHeader>
        <EmptyContent>
          <Link to="/" className="text-sm font-medium text-primary underline-offset-4 hover:underline">
            Back to investigations
          </Link>
        </EmptyContent>
      </Empty>
    );
  }

  if (!live.loaded) {
    return (
      <div className="flex flex-col gap-3 px-6 py-5" aria-busy="true" aria-label="Loading the investigation">
        <Skeleton className="h-5 w-40" />
        <Skeleton className="h-7 w-2/3" />
        <Skeleton className="mt-4 h-64 w-full" />
      </div>
    );
  }

  const quietForMs = live.lastEventAt === null ? null : Math.max(0, now.getTime() - live.lastEventAt);
  const finished = live.projection.status === 'closed' || live.projection.status === 'completed';
  return (
    <Workspace
      projection={live.projection}
      events={live.events}
      evidence={<LiveEvidence id={id} results={live.projection.counters.results} />}
      feed={{ kind: 'live', connection: live.connection, quietForMs }}
      commands={finished ? undefined : commands}
      now={now}
      actions={
        <Button variant="outline" size="sm" nativeButton={false} render={<Link to="/investigations/$id/replay" params={{ id }} />}>
          <HistoryIcon data-icon="inline-start" />
          Replay
        </Button>
      }
    />
  );
}
