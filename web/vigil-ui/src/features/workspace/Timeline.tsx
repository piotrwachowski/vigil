import { ArrowRightIcon, CheckCheckIcon, CircleAlertIcon, FlagIcon, GavelIcon, PlayIcon, RotateCcwIcon, ShieldAlertIcon, ShieldCheckIcon, ShieldXIcon } from 'lucide-react';
import type { TimelineEntry } from '@/api/generated';
import { EventTypes } from '@/investigation/projector';
import { EntityText } from '@/components/vigil/EntityText';
import { agentName, clock } from '@/lib/format';
import { cn } from '@/lib/utils';

const icons: Record<string, { icon: typeof PlayIcon; tone?: string }> = {
  [EventTypes.investigationStarted]: { icon: PlayIcon },
  [EventTypes.taskRequested]: { icon: ArrowRightIcon, tone: 'text-running' },
  [EventTypes.taskResult]: { icon: CheckCheckIcon, tone: 'text-muted-foreground' },
  [EventTypes.humanApprovalRequired]: { icon: ShieldAlertIcon, tone: 'text-attention-mark' },
  [EventTypes.actionRefused]: { icon: ShieldXIcon, tone: 'text-danger' },
  [EventTypes.actionExecuted]: { icon: ShieldCheckIcon, tone: 'text-muted-foreground' },
  [EventTypes.informationRequest]: { icon: CircleAlertIcon, tone: 'text-attention-mark' },
  [EventTypes.reviewRequested]: { icon: FlagIcon, tone: 'text-attention-mark' },
  [EventTypes.escalation]: { icon: CircleAlertIcon, tone: 'text-attention-mark' },
  [EventTypes.humanDecision]: { icon: GavelIcon },
  [EventTypes.investigationReopened]: { icon: RotateCcwIcon },
  [EventTypes.investigationCompleted]: { icon: FlagIcon },
};

/** The key events, newest last, as the analyst reads the case: delegations, results, actions and decisions. */
export function Timeline({ entries }: { entries: TimelineEntry[] }) {
  return (
    <ol className="flex flex-col py-2" aria-label="Timeline">
      {entries.map((entry) => {
        const { icon: Icon, tone } = icons[entry.type] ?? { icon: PlayIcon };
        return (
          <li key={entry.seq} className="grid grid-cols-[6rem_1rem_minmax(0,1fr)] items-baseline gap-x-3 px-6 py-1.5 text-sm">
            <time dateTime={entry.at} className="text-muted-foreground tabular-nums">
              {clock(entry.at)}
            </time>
            <Icon className={cn('size-3.5 translate-y-0.5 text-muted-foreground', tone)} aria-hidden />
            <p className="min-w-0">
              <span className="font-medium">{agentName(entry.actor)}</span>{' '}
              <span className="text-foreground/85">
                <EntityText text={describe(entry)} />
              </span>
            </p>
          </li>
        );
      })}
    </ol>
  );
}

/**
 * The summary as a sentence after the actor's name. The recorded summaries ("soc_manager → identity: task",
 * "identity: result") name agents by id; here they read as people would say them.
 */
function describe(entry: TimelineEntry): string {
  switch (entry.type) {
    case EventTypes.investigationStarted:
      return 'started the investigation';
    case EventTypes.taskRequested: {
      const match = /^(\S+) → (\S+): ([\s\S]*)$/.exec(entry.summary);
      return match ? `asked ${agentName(match[2])}: ${match[3]}` : entry.summary;
    }
    case EventTypes.humanDecision: {
      const match = /^(\S+): (\S+) (\S+) \(([\s\S]*)\)$/.exec(entry.summary);
      return match ? `${decisionVerb(match[2])} ${match[3]}: ${match[4]}` : entry.summary;
    }
    default: {
      const prefix = `${entry.actor}: `;
      return entry.summary.startsWith(prefix) ? entry.summary.slice(prefix.length) : entry.summary;
    }
  }
}

function decisionVerb(decision: string): string {
  return { approve: 'approved', reject: 'rejected', accept: 'accepted', request_more: 'sent back', answer: 'answered' }[decision] ?? decision;
}
