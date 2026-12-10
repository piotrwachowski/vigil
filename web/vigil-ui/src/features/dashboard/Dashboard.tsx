import type { ReactNode } from 'react';
import type { InvestigationSummary } from '@/api/generated';
import { useAppearance } from '@/app/theme';
import { needsPerson } from '@/components/status/labels';
import { InvestigationStatus, Verdict } from '@/components/status/Status';
import { Empty, EmptyContent, EmptyDescription, EmptyHeader, EmptyTitle } from '@/components/ui/empty';
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table';
import { ToggleGroup, ToggleGroupItem } from '@/components/ui/toggle-group';
import { EntityText } from '@/components/vigil/EntityText';
import { count, percent, relative } from '@/lib/format';
import { cn } from '@/lib/utils';

const order = (status: string) => (needsPerson(status) ? 0 : status === 'running' ? 1 : 2);

/** The SOC dashboard: every investigation, those waiting for a person first, then those in progress. */
export function Dashboard({
  investigations,
  now,
  renderLink,
  actions,
}: {
  investigations: InvestigationSummary[];
  now: Date;
  /** Renders the row's link to the workspace (the whole row is clickable through it). */
  renderLink: (id: string, className: string, children: ReactNode) => ReactNode;
  actions?: ReactNode;
}) {
  const { density, setDensity } = useAppearance();
  const sorted = [...investigations].sort((a, b) => order(a.status) - order(b.status) || (b.updatedAt ?? '').localeCompare(a.updatedAt ?? ''));
  const waiting = investigations.filter((i) => needsPerson(i.status)).length;
  const running = investigations.filter((i) => i.status === 'running').length;

  return (
    <div className="flex h-full min-h-0 flex-col">
      <header className="flex flex-wrap items-end justify-between gap-4 px-6 pt-6 pb-4">
        <div className="flex flex-col gap-1">
          <h1 className="text-2xl font-semibold tracking-tight">Investigations</h1>
          <p className="text-sm text-muted-foreground">
            {waiting > 0 ? `${count(waiting, 'investigation')} waiting for you` : 'Nothing is waiting for you'}
            {running > 0 && `, ${count(running, 'investigation')} in progress`}
          </p>
        </div>
        <div className="flex items-center gap-3">
          <ToggleGroup
            value={[density]}
            onValueChange={(value) => value[0] && setDensity(value[0] as 'comfortable' | 'compact')}
            variant="outline"
            size="sm"
            aria-label="Row density"
          >
            <ToggleGroupItem value="comfortable">Comfortable</ToggleGroupItem>
            <ToggleGroupItem value="compact">Compact</ToggleGroupItem>
          </ToggleGroup>
          {actions}
        </div>
      </header>

      {sorted.length === 0 ? (
        <Empty className="flex-1 border-0">
          <EmptyHeader>
            <EmptyTitle>No investigations yet</EmptyTitle>
            <EmptyDescription>Start one from an alert. The agents begin at once, and you follow along here.</EmptyDescription>
          </EmptyHeader>
          {actions && <EmptyContent>{actions}</EmptyContent>}
        </Empty>
      ) : (
        <div className="min-h-0 flex-1 overflow-auto px-6 pb-6">
          <Table className="rounded-lg border">
            <TableHeader className="sticky top-0 bg-background">
              <TableRow>
                <TableHead className="pl-4">Alert</TableHead>
                <TableHead className="w-44">Status</TableHead>
                <TableHead className="w-40">Verdict</TableHead>
                <TableHead className="w-24 text-right">Agents</TableHead>
                <TableHead className="w-32 pr-4 text-right">Last activity</TableHead>
              </TableRow>
            </TableHeader>
            <TableBody>
              {sorted.map((inv) => (
                <TableRow key={inv.id} className={cn('relative even:bg-stripe', density === 'compact' ? 'h-8' : 'h-10')}>
                  <TableCell className={cn('max-w-0 pl-4 whitespace-normal', density === 'compact' ? 'py-1' : 'py-2')}>
                    {renderLink(
                      inv.id,
                      'line-clamp-1 after:absolute after:inset-0 hover:underline focus-visible:underline',
                      inv.alert ? <EntityText text={inv.alert} /> : inv.id,
                    )}
                    {needsPerson(inv.status) && <Waiting inv={inv} />}
                  </TableCell>
                  <TableCell>
                    <InvestigationStatus status={inv.status} />
                  </TableCell>
                  <TableCell>
                    <span className="flex items-center gap-2">
                      <Verdict classification={inv.classification} />
                      {inv.confidence != null && <span className="text-muted-foreground tabular-nums">{percent(inv.confidence)}</span>}
                    </span>
                  </TableCell>
                  <TableCell className="text-right tabular-nums">{inv.delegations}</TableCell>
                  <TableCell className="pr-4 text-right text-muted-foreground tabular-nums">{relative(inv.updatedAt, now)}</TableCell>
                </TableRow>
              ))}
            </TableBody>
          </Table>
        </div>
      )}
    </div>
  );
}

function Waiting({ inv }: { inv: InvestigationSummary }) {
  const parts = [
    inv.pendingApprovals > 0 && count(inv.pendingApprovals, 'approval'),
    inv.pendingQuestions > 0 && count(inv.pendingQuestions, 'question'),
    inv.awaitingReview && 'the report to review',
    inv.escalated > 0 && `${inv.escalated} past due`,
  ].filter(Boolean);
  return <span className="block text-xs text-attention">{parts.join(', ')}</span>;
}
