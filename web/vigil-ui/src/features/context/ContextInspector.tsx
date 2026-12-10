import { useQuery } from '@tanstack/react-query';
import { ShieldAlertIcon, ShieldCheckIcon } from 'lucide-react';
import { useEffect, useMemo, useState } from 'react';
import { type AgentView, type EventEnvelope, listAgents } from '@/api/generated';
import { Badge } from '@/components/ui/badge';
import { Empty, EmptyDescription, EmptyHeader, EmptyTitle } from '@/components/ui/empty';
import { Progress } from '@/components/ui/progress';
import { ScrollArea } from '@/components/ui/scroll-area';
import { Select, SelectContent, SelectGroup, SelectItem, SelectTrigger, SelectValue } from '@/components/ui/select';
import { Skeleton } from '@/components/ui/skeleton';
import { Entity } from '@/components/vigil/Entity';
import { fetchPacket, type Integrity, type PacketSummary, packetsOf, verifyPacket } from '@/investigation/packets';
import { listOf } from '@/investigation/queries';
import { agentName, clock } from '@/lib/format';
import { cn } from '@/lib/utils';
import { DiffView } from './DiffView';

/**
 * The Context Inspector: exactly what each agent was given. Packets are listed from the event log; the selected packet
 * is loaded from the API, checked against the hash the log recorded, measured against the agent's token budget, and can
 * be compared with the agent's previous packet (over time) or any other packet (between agents).
 */
export function ContextInspector({ investigationId, events }: { investigationId: string; events: readonly EventEnvelope[] }) {
  const packets = useMemo(() => packetsOf(events), [events]);
  const [selected, setSelected] = useState<string | null>(null);
  const [compareWith, setCompareWith] = useState<string>('previous');
  const current = packets.find((p) => p.packetId === selected) ?? packets[0];

  const agents = useQuery({ queryKey: ['agents'], queryFn: async () => listOf<AgentView>(await listAgents(), 'The agent catalog'), staleTime: 60_000 });
  const budgets = useMemo(() => new Map((agents.data ?? []).map((a) => [a.name, a.context.maxTokens])), [agents.data]);

  if (packets.length === 0) {
    return (
      <Empty className="border-0 py-10">
        <EmptyHeader>
          <EmptyTitle>No context sent yet</EmptyTitle>
          <EmptyDescription>Each time an agent starts work, the context broker sends it a packet; they appear here.</EmptyDescription>
        </EmptyHeader>
      </Empty>
    );
  }

  const byAgent = new Map<string, PacketSummary[]>();
  for (const p of packets) byAgent.set(p.agent, [...(byAgent.get(p.agent) ?? []), p]);
  return (
    <div className="grid h-full min-h-0 grid-cols-[17rem_minmax(0,1fr)]">
      <ScrollArea className="min-h-0 border-r">
        <nav aria-label="Context packets" className="flex flex-col gap-4 p-3">
          {[...byAgent.entries()].map(([agent, list]) => (
            <section key={agent} aria-label={agentName(agent)}>
              <h3 className="px-2 pb-1 text-xs font-medium text-muted-foreground">{agentName(agent)}</h3>
              <ul className="flex flex-col gap-0.5">
                {list.map((p, i) => (
                  <li key={p.packetId}>
                    <button
                      type="button"
                      onClick={() => setSelected(p.packetId)}
                      aria-current={p.packetId === current.packetId ? 'true' : undefined}
                      className={cn(
                        'flex w-full flex-col gap-1 rounded-md px-2 py-1.5 text-left text-sm hover:bg-accent',
                        p.packetId === current.packetId && 'bg-accent font-medium',
                      )}
                    >
                      <span className="flex justify-between gap-2">
                        <span>Packet {i + 1}</span>
                        <span className="text-xs text-muted-foreground tabular-nums">{p.estimatedTokens} tokens</span>
                      </span>
                      <Progress value={budgetPercent(p.estimatedTokens, budgets.get(p.agent))} aria-label={`${agentName(p.agent)} packet ${i + 1} of its token budget`} />
                    </button>
                  </li>
                ))}
              </ul>
            </section>
          ))}
        </nav>
      </ScrollArea>
      <ScrollArea className="min-h-0">
        <PacketDetail
          key={current.packetId}
          investigationId={investigationId}
          packet={current}
          packets={packets}
          budget={budgets.get(current.agent)}
          compareWith={compareWith}
          onCompareWith={setCompareWith}
        />
      </ScrollArea>
    </div>
  );
}

function budgetPercent(tokens: number, budget: number | undefined): number {
  return budget ? Math.min(100, Math.round((tokens / budget) * 100)) : 0;
}

function PacketDetail({
  investigationId,
  packet,
  packets,
  budget,
  compareWith,
  onCompareWith,
}: {
  investigationId: string;
  packet: PacketSummary;
  packets: PacketSummary[];
  budget: number | undefined;
  compareWith: string;
  onCompareWith: (value: string) => void;
}) {
  const loaded = useQuery({ queryKey: ['packet', investigationId, packet.packetId], queryFn: () => fetchPacket(investigationId, packet.packetId), staleTime: Infinity });
  const baseId = compareWith === 'previous' ? (loaded.data?.previousPacketId ?? null) : compareWith === 'none' ? null : compareWith;
  const base = useQuery({
    queryKey: ['packet', investigationId, baseId],
    queryFn: () => fetchPacket(investigationId, baseId!),
    enabled: baseId !== null,
    staleTime: Infinity,
  });
  const [integrity, setIntegrity] = useState<Integrity | null>(null);
  useEffect(() => {
    if (!loaded.data) return;
    let current = true;
    void verifyPacket(loaded.data.packet.text, loaded.data.packet.sha256, packet.sha256).then((result) => {
      if (current) setIntegrity(result);
    });
    return () => {
      current = false;
    };
  }, [loaded.data, packet.sha256]);

  if (loaded.isError) {
    return <p className="p-6 text-sm text-muted-foreground">This packet could not be loaded from the API.</p>;
  }
  if (!loaded.data) {
    return (
      <div className="flex flex-col gap-3 p-6">
        <Skeleton className="h-6 w-56" />
        <Skeleton className="h-64 w-full" />
      </div>
    );
  }

  const stored = loaded.data.packet;
  const label = (p: PacketSummary) => `${agentName(p.agent)}, packet ${packets.filter((x) => x.agent === p.agent).indexOf(p) + 1}`;
  const options = [
    { value: 'none', label: 'No comparison' },
    ...(loaded.data.previousPacketId ? [{ value: 'previous', label: `Previous packet of ${agentName(packet.agent)}` }] : []),
    ...packets.filter((p) => p.packetId !== packet.packetId).map((p) => ({ value: p.packetId, label: label(p) })),
  ];
  const value = options.some((o) => o.value === compareWith) ? compareWith : 'none';

  return (
    <div className="flex flex-col gap-5 p-6">
      <header className="flex flex-wrap items-start justify-between gap-4">
        <div className="flex flex-col gap-1">
          <h2 className="text-lg font-semibold">{label(packet)}</h2>
          <p className="text-sm text-muted-foreground">
            Sent {clock(packet.at)} at the request of {agentName(packet.requestedBy)}; <Entity>{packet.packetId}</Entity>
          </p>
        </div>
        <IntegrityBadge integrity={integrity} />
      </header>

      <dl className="grid gap-4 sm:grid-cols-2">
        <div className="flex flex-col gap-2">
          <dt className="text-sm font-medium">Token budget</dt>
          <dd className="flex flex-col gap-1.5">
            <Progress value={budgetPercent(stored.estimatedTokens, budget)} aria-label="Share of the agent's token budget" />
            <span className="text-sm text-muted-foreground tabular-nums">
              About {stored.estimatedTokens} of {budget ?? '?'} tokens ({budgetPercent(stored.estimatedTokens, budget)}%)
            </span>
          </dd>
        </div>
        <div className="flex flex-col gap-2">
          <dt className="text-sm font-medium">Built from {stored.sources.length === 1 ? '1 source' : `${stored.sources.length} sources`}</dt>
          <dd>
            {stored.sources.length === 0 ? (
              <span className="text-sm text-muted-foreground">Only the investigation header and the task (nothing the agent's policy allows was available).</span>
            ) : (
              <ul className="flex flex-col gap-0.5 text-sm">
                {stored.sources.map((s) => (
                  <li key={s.id} className="flex items-baseline gap-2">
                    <Badge variant="outline">{s.kind}</Badge>
                    {/* This investigation's artifacts by their short id; memory from earlier investigations by its full id. */}
                    <Entity className="truncate">{s.id.startsWith(`${investigationId}/`) ? s.id.slice(investigationId.length + 1) : s.id}</Entity>
                    <span className="font-mono text-xs text-muted-foreground">{s.sha256.slice(0, 8)}</span>
                  </li>
                ))}
              </ul>
            )}
          </dd>
        </div>
      </dl>

      <section aria-labelledby="packet-text" className="flex flex-col gap-2">
        <div className="flex flex-wrap items-center justify-between gap-3">
          <h3 id="packet-text" className="text-sm font-medium">
            {baseId ? 'Compared side by side' : 'What the agent received'}
          </h3>
          <Select items={options} value={value} onValueChange={(v) => onCompareWith(v ?? 'none')}>
            <SelectTrigger size="sm" className="w-72" aria-label="Compare with">
              <SelectValue />
            </SelectTrigger>
            <SelectContent>
              <SelectGroup>
                {options.map((o) => (
                  <SelectItem key={o.value} value={o.value}>
                    {o.label}
                  </SelectItem>
                ))}
              </SelectGroup>
            </SelectContent>
          </Select>
        </div>
        {baseId ? (
          base.data ? (
            <DiffView before={base.data.packet.text} after={stored.text} beforeLabel={labelOf(packets, base.data.packet.id, label)} afterLabel={label(packet)} />
          ) : (
            <Skeleton className="h-64 w-full" />
          )
        ) : (
          <pre className="overflow-x-auto rounded-lg border bg-muted/40 p-3 font-mono text-xs leading-5 whitespace-pre-wrap">{stored.text}</pre>
        )}
      </section>
    </div>
  );
}

function labelOf(packets: PacketSummary[], id: string, label: (p: PacketSummary) => string): string {
  const p = packets.find((x) => x.packetId === id);
  return p ? label(p) : id;
}

function IntegrityBadge({ integrity }: { integrity: Integrity | null }) {
  if (integrity === null) return <Skeleton className="h-6 w-40" />;
  if (integrity === 'verified') {
    return (
      <span className="flex items-center gap-1.5 text-sm text-muted-foreground" title="Its SHA-256 matches the stored packet and the event log.">
        <ShieldCheckIcon className="size-4 text-benign" aria-hidden />
        Unchanged since it was sent
      </span>
    );
  }
  return (
    <Badge variant="danger">
      <ShieldAlertIcon data-icon="inline-start" aria-hidden />
      {integrity === 'changed-since-stored' ? 'Changed since it was stored' : 'Differs from the event log'}
    </Badge>
  );
}
