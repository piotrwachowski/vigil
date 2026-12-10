import { ArrowRightIcon, FileInputIcon, ReplyIcon } from 'lucide-react';
import { useMemo, useState } from 'react';
import type { EventEnvelope } from '@/api/generated';
import { Empty, EmptyDescription, EmptyHeader, EmptyTitle } from '@/components/ui/empty';
import { Select, SelectContent, SelectGroup, SelectItem, SelectTrigger, SelectValue } from '@/components/ui/select';
import { EntityText } from '@/components/vigil/EntityText';
import { toMessages } from '@/investigation/messages';
import { agentName, clock, count } from '@/lib/format';

const kinds = {
  task: { icon: ArrowRightIcon, label: 'asked' },
  result: { icon: ReplyIcon, label: 'answered' },
  context: { icon: FileInputIcon, label: 'briefed' },
} as const;

/** The Agent Communication Explorer: delegations, results and context packets, filterable by agent. */
export function Messages({ events }: { events: EventEnvelope[] }) {
  const messages = useMemo(() => toMessages(events), [events]);
  const agents = useMemo(() => [...new Set(messages.flatMap((m) => [m.from, m.to]))].filter((a) => a !== 'context_broker').sort(), [messages]);
  const [agent, setAgent] = useState<string>('all');
  const shown = agent === 'all' ? messages : messages.filter((m) => m.from === agent || m.to === agent);

  if (messages.length === 0) {
    return (
      <Empty className="border-0 py-10">
        <EmptyHeader>
          <EmptyTitle>No messages yet</EmptyTitle>
          <EmptyDescription>Delegations between agents, their answers and the context they were given appear here.</EmptyDescription>
        </EmptyHeader>
      </Empty>
    );
  }

  const items = [{ value: 'all', label: 'All agents' }, ...agents.map((a) => ({ value: a, label: agentName(a) }))];
  return (
    <div className="flex flex-col">
      <div className="flex items-center justify-between gap-4 px-6 py-2">
        <p className="text-sm text-muted-foreground">{count(shown.length, 'message')}</p>
        <Select items={items} value={agent} onValueChange={(value) => setAgent(value ?? 'all')}>
          <SelectTrigger size="sm" className="w-52" aria-label="Show messages of">
            <SelectValue />
          </SelectTrigger>
          <SelectContent>
            <SelectGroup>
              {items.map((item) => (
                <SelectItem key={item.value} value={item.value}>
                  {item.label}
                </SelectItem>
              ))}
            </SelectGroup>
          </SelectContent>
        </Select>
      </div>
      <ol className="flex flex-col divide-y border-t" aria-label="Messages">
        {shown.map((m) => {
          const { icon: Icon, label } = kinds[m.kind];
          return (
            <li key={m.seq} className="grid grid-cols-[6rem_1rem_minmax(0,1fr)] items-baseline gap-x-3 px-6 py-2 text-sm">
              <time dateTime={m.at} className="text-muted-foreground tabular-nums">
                {clock(m.at)}
              </time>
              <Icon className="size-3.5 translate-y-0.5 text-muted-foreground" aria-hidden />
              <div className="min-w-0">
                <p>
                  <span className="font-medium">{agentName(m.from)}</span> {label} <span className="font-medium">{agentName(m.to)}</span>
                </p>
                <p className="text-foreground/85">
                  <EntityText text={m.text} />
                </p>
                {m.detail && <p className="truncate text-xs text-muted-foreground">{m.detail}</p>}
              </div>
            </li>
          );
        })}
      </ol>
    </div>
  );
}
