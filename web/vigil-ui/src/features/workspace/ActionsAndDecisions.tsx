import type { InvestigationProjection } from '@/api/generated';
import { ActionStatus } from '@/components/status/Status';
import { Empty, EmptyDescription, EmptyHeader, EmptyTitle } from '@/components/ui/empty';
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table';
import { Entity } from '@/components/vigil/Entity';
import { EntityText } from '@/components/vigil/EntityText';
import { actionName, clock } from '@/lib/format';

/** Response: proposed containment, its state, and the audited human decisions behind it. */
export function ActionsAndDecisions({ projection }: { projection: InvestigationProjection }) {
  if (projection.actions.length === 0 && projection.decisions.length === 0) {
    return (
      <Empty className="border-0 py-10">
        <EmptyHeader>
          <EmptyTitle>No containment proposed yet</EmptyTitle>
          <EmptyDescription>When the SOC manager proposes an action, it waits here and in Needs you until you approve or reject it.</EmptyDescription>
        </EmptyHeader>
      </Empty>
    );
  }

  const decisionOf = (id: string | null) => projection.decisions.find((d) => d.id === id);
  return (
    <div className="flex flex-col gap-8 px-6 py-5">
      <section aria-labelledby="proposed">
        <h2 id="proposed" className="mb-2 text-base font-semibold">
          Proposed actions
        </h2>
        <Table>
          <TableHeader>
            <TableRow>
              <TableHead>Action</TableHead>
              <TableHead>State</TableHead>
              <TableHead>Decided by</TableHead>
              <TableHead className="w-1/2">Reason</TableHead>
            </TableRow>
          </TableHeader>
          <TableBody>
            {projection.actions.map((action) => {
              const decision = decisionOf(action.decisionId);
              return (
                <TableRow key={action.id}>
                  <TableCell>
                    {actionName(action.kind)} <Entity>{action.target}</Entity>
                  </TableCell>
                  <TableCell>
                    <ActionStatus status={action.status} />
                  </TableCell>
                  <TableCell>{decision?.actor ?? ''}</TableCell>
                  <TableCell className="whitespace-normal text-muted-foreground">
                    <EntityText text={decision?.reason ?? action.refusal ?? action.reason ?? ''} />
                  </TableCell>
                </TableRow>
              );
            })}
          </TableBody>
        </Table>
      </section>

      {projection.decisions.length > 0 && (
        <section aria-labelledby="audit">
          <h2 id="audit" className="mb-2 text-base font-semibold">
            Decisions
          </h2>
          <ol className="flex flex-col divide-y border-y">
            {projection.decisions.map((d) => (
              <li key={d.id} className="grid grid-cols-[6rem_minmax(0,1fr)] gap-x-4 py-2">
                <time dateTime={d.at} className="text-muted-foreground tabular-nums">
                  {clock(d.at)}
                </time>
                <p>
                  {d.actor} {verb(d.decision)} {subject(d.subject, projection)}
                  <span className="text-muted-foreground">: {d.reason}</span>
                </p>
              </li>
            ))}
          </ol>
        </section>
      )}
    </div>
  );
}

function subject(id: string, projection: InvestigationProjection): string {
  const action = projection.actions.find((a) => a.id === id);
  if (action) return `${lowerFirst(actionName(action.kind))} ${action.target}`;
  if (id.startsWith('report-')) return `report version ${id.slice('report-'.length)}`;
  return id;
}

/** "Block IP" → "block IP": lower-case the first letter only, keeping acronyms. */
function lowerFirst(text: string): string {
  return text.charAt(0).toLowerCase() + text.slice(1);
}

function verb(decision: string): string {
  switch (decision) {
    case 'approve':
      return 'approved';
    case 'reject':
      return 'rejected';
    case 'accept':
      return 'accepted';
    case 'request_more':
      return 'sent back';
    case 'answer':
      return 'answered';
    default:
      return decision;
  }
}
