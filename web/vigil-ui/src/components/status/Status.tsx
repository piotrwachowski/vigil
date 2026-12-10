import {
  BanIcon,
  CheckIcon,
  CircleCheckIcon,
  CircleDashedIcon,
  CircleHelpIcon,
  LoaderCircleIcon,
  LockIcon,
  ShieldAlertIcon,
  ShieldCheckIcon,
  UserRoundIcon,
  XIcon,
} from 'lucide-react';
import type { ReactNode } from 'react';
import { Badge } from '@/components/ui/badge';
import { cn } from '@/lib/utils';
import { investigationLabel, needsPerson, verdictLabel } from './labels';

/**
 * Vigil's status vocabulary. Colour is spent only where a person must act or something is wrong; every state
 * also has a glyph and a word, so nothing depends on colour alone. Normal lifecycle states are plain text.
 */

function Marked({ icon, className, children }: { icon: ReactNode; className?: string; children: ReactNode }) {
  return (
    <span className={cn('inline-flex items-center gap-1.5 text-sm whitespace-nowrap', className)}>
      {icon}
      {children}
    </span>
  );
}

const glyph = 'size-4 shrink-0';

/** Investigation status: waiting for a person is the one tinted chip; everything else is a glyph and a word. */
export function InvestigationStatus({ status }: { status: string }) {
  const label = investigationLabel(status);
  if (needsPerson(status)) {
    return (
      <Badge variant="attention">
        <UserRoundIcon data-icon="inline-start" aria-hidden />
        {label}
      </Badge>
    );
  }
  if (status === 'running') {
    return <Marked icon={<CircleDashedIcon className={cn(glyph, 'text-running')} aria-hidden />}>{label}</Marked>;
  }
  return (
    <Marked icon={<CircleCheckIcon className={cn(glyph, 'text-muted-foreground')} aria-hidden />} className="text-muted-foreground">
      {label}
    </Marked>
  );
}

/** The report's verdict. A true positive is the single solid red element; the rest are coloured words. */
export function Verdict({ classification }: { classification: string | null | undefined }) {
  if (!classification) return null;
  const label = verdictLabel(classification);
  switch (classification) {
    case 'true_positive':
      return (
        <Badge variant="malicious">
          <ShieldAlertIcon data-icon="inline-start" aria-hidden />
          {label}
        </Badge>
      );
    case 'false_positive':
    case 'benign':
      return (
        <Marked icon={<ShieldCheckIcon className={cn(glyph, 'text-benign')} aria-hidden />} className="text-benign">
          {label}
        </Marked>
      );
    default:
      return (
        <Marked icon={<CircleHelpIcon className={cn(glyph, 'text-undetermined')} aria-hidden />} className="text-undetermined">
          {label}
        </Marked>
      );
  }
}

/** A proposed response action. Rejected is a human decision, not an error; refused by policy is the exception. */
export function ActionStatus({ status }: { status: string }) {
  switch (status) {
    case 'pending':
      return (
        <Badge variant="attention-outline">
          <UserRoundIcon data-icon="inline-start" aria-hidden />
          Waiting for approval
        </Badge>
      );
    case 'approved':
      return <Marked icon={<CheckIcon className={cn(glyph, 'text-running')} aria-hidden />} className="text-running">Approved</Marked>;
    case 'executed':
      return <Marked icon={<CircleCheckIcon className={cn(glyph, 'text-muted-foreground')} aria-hidden />}>Executed (simulated)</Marked>;
    case 'rejected':
      return <Marked icon={<BanIcon className={cn(glyph, 'text-muted-foreground')} aria-hidden />}>Rejected</Marked>;
    case 'refused':
      return (
        <Badge variant="danger-outline">
          <LockIcon data-icon="inline-start" aria-hidden />
          Refused by policy
        </Badge>
      );
    default:
      return <span className="text-sm">{status}</span>;
  }
}

const agentStates: Record<string, string> = { requested: 'Requested', running: 'Working', completed: 'Done', failed: 'Failed', waiting: 'Waiting for you' };

/** An agent's state as a glyph (with an accessible name): requested, working, done, failed or waiting for a person. */
export function AgentStateMark({ state, className }: { state: string; className?: string }) {
  const label = agentStates[state] ?? state;
  const common = cn('size-4 shrink-0', className);
  switch (state) {
    case 'running':
      return <LoaderCircleIcon className={cn(common, 'animate-spin text-running [animation-duration:2s]')} role="img" aria-label={label} />;
    case 'completed':
      return <CircleCheckIcon className={cn(common, 'text-muted-foreground')} role="img" aria-label={label} />;
    case 'failed':
      return <XIcon className={cn(common, 'text-danger')} role="img" aria-label={label} />;
    case 'waiting':
      return <UserRoundIcon className={cn(common, 'text-attention')} role="img" aria-label={label} />;
    default:
      return <CircleDashedIcon className={cn(common, 'text-muted-foreground')} role="img" aria-label={label} />;
  }
}
