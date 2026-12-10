import { useQuery } from '@tanstack/react-query';
import { Link } from '@tanstack/react-router';
import { getInvestigation, type InvestigationProjection } from '@/api/generated';
import { needsPerson } from '@/components/status/labels';
import { InvestigationStatus } from '@/components/status/Status';
import { Empty, EmptyDescription, EmptyHeader, EmptyTitle } from '@/components/ui/empty';
import { Skeleton } from '@/components/ui/skeleton';
import { EntityText } from '@/components/vigil/EntityText';
import { objectOf, useInvestigationList } from '@/investigation/queries';
import { NeedsYou } from '@/features/workspace/NeedsYou';
import { useHumanCommands } from '@/investigation/useHumanCommands';
import { useNow } from '@/investigation/useInvestigation';
import { count } from '@/lib/format';

/** Waiting for you: every approval, question and review across investigations, oldest investigation first. */
export function Inbox() {
  const list = useInvestigationList();
  const waiting = (list.data ?? []).filter((i) => needsPerson(i.status)).sort((a, b) => (a.startedAt ?? '').localeCompare(b.startedAt ?? ''));

  return (
    <div className="flex h-full min-h-0 flex-col">
      <header className="px-6 pt-6 pb-4">
        <h1 className="text-2xl font-semibold tracking-tight">Waiting for you</h1>
        <p className="text-sm text-muted-foreground">
          {list.isPending ? 'Loading…' : waiting.length === 0 ? 'Nothing is waiting for you.' : `${count(waiting.length, 'investigation')} need a decision.`}
        </p>
      </header>
      <div className="min-h-0 flex-1 overflow-auto px-6 pb-6">
        {!list.isPending && waiting.length === 0 ? (
          <Empty className="border-0">
            <EmptyHeader>
              <EmptyTitle>All caught up</EmptyTitle>
              <EmptyDescription>Approvals, questions and reports to review appear here as the agents raise them.</EmptyDescription>
            </EmptyHeader>
          </Empty>
        ) : (
          <ol className="mx-auto flex max-w-3xl flex-col gap-4">
            {waiting.map((inv) => (
              <InboxItem key={inv.id} id={inv.id} />
            ))}
          </ol>
        )}
      </div>
    </div>
  );
}

function InboxItem({ id }: { id: string }) {
  const commands = useHumanCommands(id);
  const now = useNow();
  const workspace = useQuery({
    queryKey: ['investigation', id],
    queryFn: async () => objectOf<InvestigationProjection>(await getInvestigation({ path: { id } }), `Investigation ${id}`),
    refetchInterval: 3000,
  });

  return (
    <li className="rounded-lg border bg-card">
      {workspace.data ? (
        <>
          <header className="flex flex-col gap-1 border-b px-4 py-3">
            <InvestigationStatus status={workspace.data.status} />
            <Link to="/investigations/$id" params={{ id }} className="font-medium hover:underline">
              <EntityText text={workspace.data.alert ?? id} />
            </Link>
          </header>
          <NeedsYou projection={workspace.data} commands={commands} now={now} />
        </>
      ) : (
        <div className="flex flex-col gap-2 p-4">
          <Skeleton className="h-5 w-32" />
          <Skeleton className="h-5 w-2/3" />
        </div>
      )}
    </li>
  );
}
