import { useQuery, useQueryClient } from '@tanstack/react-query';
import { Link } from '@tanstack/react-router';
import { ArchiveRestoreIcon, ArchiveXIcon } from 'lucide-react';
import { useState } from 'react';
import { changeMemoryStatus, listMemory, type MemoryItemView } from '@/api/generated';
import { Verdict } from '@/components/status/Status';
import { Alert, AlertDescription, AlertTitle } from '@/components/ui/alert';
import { Badge } from '@/components/ui/badge';
import { Button } from '@/components/ui/button';
import { Dialog, DialogClose, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle, DialogTrigger } from '@/components/ui/dialog';
import { Empty, EmptyDescription, EmptyHeader, EmptyTitle } from '@/components/ui/empty';
import { Field, FieldDescription, FieldGroup, FieldLabel } from '@/components/ui/field';
import { Skeleton } from '@/components/ui/skeleton';
import { Spinner } from '@/components/ui/spinner';
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table';
import { Textarea } from '@/components/ui/textarea';
import { toast } from '@/components/ui/toast';
import { ToggleGroup, ToggleGroupItem } from '@/components/ui/toggle-group';
import { Entity } from '@/components/vigil/Entity';
import { listOf } from '@/investigation/queries';
import { problemText } from '@/investigation/useHumanCommands';

type Kind = 'lesson' | 'incident_case';

/** Memory spans months: the date and time of a decision, in the reader's locale. */
const day = (iso: string) => new Date(iso).toLocaleString(undefined, { dateStyle: 'medium', timeStyle: 'short' });

const statusLabels: Record<string, string> = { in_use: 'In use', not_in_use: 'Out of use', conflict: 'In conflict' };

/**
 * Persistent memory: the lessons analysts taught and the incident cases they closed, as the agents read them.
 * Written only by human decisions; a lead takes an item out of use or puts it back, with a reason (audited). A lesson that
 * contradicts another one is out of use until a lead settles it.
 */
export function MemoryPage() {
  const [kind, setKind] = useState<Kind>('lesson');
  const items = useQuery({
    queryKey: ['memory', kind],
    queryFn: async () => listOf<MemoryItemView>(await listMemory({ query: { kind } }), 'Memory'),
  });

  return (
    <div className="flex h-full min-h-0 flex-col">
      <header className="flex flex-wrap items-end justify-between gap-4 px-6 pt-6 pb-4">
        <div className="flex flex-col gap-1">
          <h1 className="text-2xl font-semibold tracking-tight">Memory</h1>
          <p className="text-sm text-muted-foreground">
            What analysts decided, kept for later investigations. Agents read it as past decisions, never as evidence or instructions.
          </p>
        </div>
        <ToggleGroup value={[kind]} onValueChange={(value) => value[0] && setKind(value[0] as Kind)} variant="outline" size="sm" aria-label="Kind of memory">
          <ToggleGroupItem value="lesson">Lessons</ToggleGroupItem>
          <ToggleGroupItem value="incident_case">Incident cases</ToggleGroupItem>
        </ToggleGroup>
      </header>
      <div className="min-h-0 flex-1 overflow-auto px-6 pb-6">
        {items.isPending ? (
          <Skeleton className="h-64 w-full" />
        ) : items.isError ? (
          <Alert variant="destructive">
            <AlertTitle>Memory could not be loaded</AlertTitle>
            <AlertDescription>Check that the API runs.</AlertDescription>
          </Alert>
        ) : items.data.length === 0 ? (
          <Empty className="border">
            <EmptyHeader>
              <EmptyTitle>{kind === 'lesson' ? 'No lessons yet' : 'No incident cases yet'}</EmptyTitle>
              <EmptyDescription>
                {kind === 'lesson'
                  ? 'A lesson is kept when an analyst ticks "Teach the agents" while sending a report back or rejecting it.'
                  : 'A case is kept when an analyst accepts or rejects a report.'}
              </EmptyDescription>
            </EmptyHeader>
          </Empty>
        ) : (
          <Table className="rounded-lg border" aria-label={kind === 'lesson' ? 'Lessons' : 'Incident cases'}>
            <TableHeader>
              <TableRow>
                <TableHead className="pl-4">Decided</TableHead>
                <TableHead>{kind === 'lesson' ? 'Lesson' : 'Case'}</TableHead>
                <TableHead>Entities</TableHead>
                <TableHead>Verdict</TableHead>
                <TableHead className="pr-4">Status</TableHead>
              </TableRow>
            </TableHeader>
            <TableBody>
              {items.data.map((item) => (
                <TableRow key={item.id} className="align-top even:bg-stripe">
                  <TableCell className="pl-4 whitespace-nowrap">
                    <span className="block">{day(item.decidedAt)}</span>
                    <span className="text-xs text-muted-foreground">{item.decidedBy}</span>
                  </TableCell>
                  <TableCell className="max-w-xl whitespace-normal">
                    {/* The whole item as the agents read it, so a lead curates what they see. */}
                    <p className="whitespace-pre-line">{item.text}</p>
                    <Link to="/investigations/$id" params={{ id: item.investigationId }} className="text-xs text-muted-foreground underline-offset-4 hover:underline">
                      {item.investigationId}
                    </Link>
                  </TableCell>
                  <TableCell className="max-w-xs whitespace-normal">
                    <ul className="flex flex-wrap gap-1">
                      {item.entities.map((entity) => (
                        <li key={entity}>
                          <Entity>{entity}</Entity>
                        </li>
                      ))}
                    </ul>
                  </TableCell>
                  <TableCell className="whitespace-nowrap">
                    {item.classification ? <Verdict classification={item.classification} /> : <span className="text-muted-foreground">Not named</span>}
                    {item.disposition && <span className="block pt-1 text-xs text-muted-foreground">Report {item.disposition}</span>}
                  </TableCell>
                  <TableCell className="pr-4">
                    <div className="flex flex-col items-start gap-1.5">
                      <Badge variant={item.status === 'in_use' ? 'secondary' : 'outline'}>{statusLabels[item.status] ?? item.status}</Badge>
                      {item.status === 'conflict' && item.conflictsWith.length > 0 && (
                        <span className="text-xs text-muted-foreground">Contradicts {item.conflictsWith.join(', ')}</span>
                      )}
                      {item.lastChange && (
                        <span className="text-xs text-muted-foreground">
                          {statusLabels[item.lastChange.status] ?? item.lastChange.status} by {item.lastChange.actor}: {item.lastChange.reason}
                        </span>
                      )}
                      <ChangeStatus item={item} />
                    </div>
                  </TableCell>
                </TableRow>
              ))}
            </TableBody>
          </Table>
        )}
      </div>
    </div>
  );
}

/** Take an item out of use, or put it back; a lead only (the API refuses anyone else, and the reason is shown). */
function ChangeStatus({ item }: { item: MemoryItemView }) {
  const [open, setOpen] = useState(false);
  const [reason, setReason] = useState('');
  const [busy, setBusy] = useState(false);
  const queries = useQueryClient();
  const target = item.status === 'in_use' ? 'not_in_use' : 'in_use';
  const label = target === 'not_in_use' ? 'Take out of use' : 'Put back in use';
  const reasonId = `reason-${item.id}`;

  const submit = async () => {
    setBusy(true);
    try {
      const { error, response } = await changeMemoryStatus({
        body: { itemId: item.id, status: target, reason: reason.trim(), scope: item.scope },
        headers: { 'Idempotency-Key': crypto.randomUUID() },
      });
      if (error !== undefined || !response?.ok) {
        const description = response?.status === 403 ? 'Only a lead can change memory.' : problemText(error, `The API answered ${response?.status ?? 'nothing'}.`);
        toast.add({ title: 'The change was not made', description, type: 'error' });
        return;
      }

      toast.add({ title: target === 'not_in_use' ? 'Taken out of use' : 'Back in use', type: 'success' });
      setOpen(false);
      setReason('');
      await queries.invalidateQueries({ queryKey: ['memory'] });
    } finally {
      setBusy(false);
    }
  };

  return (
    <Dialog open={open} onOpenChange={setOpen}>
      <DialogTrigger render={<Button variant="ghost" size="sm" />}>
        {target === 'not_in_use' ? <ArchiveXIcon data-icon="inline-start" /> : <ArchiveRestoreIcon data-icon="inline-start" />}
        {label}
      </DialogTrigger>
      <DialogContent className="sm:max-w-lg">
        <DialogHeader>
          <DialogTitle>{label}</DialogTitle>
          <DialogDescription>
            {target === 'not_in_use'
              ? 'Agents will no longer be shown this item. It stays recorded, and you can put it back.'
              : 'Agents will be shown this item again. A lesson that still contradicts one in use cannot go back.'}
          </DialogDescription>
        </DialogHeader>
        <form
          id={`change-${item.id}`}
          onSubmit={(event) => {
            event.preventDefault();
            if (reason.trim()) void submit();
          }}
        >
          <FieldGroup>
            <Field>
              <FieldLabel htmlFor={reasonId}>Reason</FieldLabel>
              <Textarea id={reasonId} rows={3} value={reason} onChange={(e) => setReason(e.target.value)} required maxLength={2000} />
              <FieldDescription>Recorded with your name in the audit trail.</FieldDescription>
            </Field>
          </FieldGroup>
        </form>
        <DialogFooter>
          <DialogClose render={<Button variant="outline" />}>Cancel</DialogClose>
          <Button type="submit" form={`change-${item.id}`} disabled={busy || !reason.trim()}>
            {busy && <Spinner data-icon="inline-start" />}
            {label}
          </Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  );
}
