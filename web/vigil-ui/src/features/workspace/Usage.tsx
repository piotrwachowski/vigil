import type { EventEnvelope } from '@/api/generated';
import { Empty, EmptyDescription, EmptyHeader, EmptyTitle } from '@/components/ui/empty';
import { Table, TableBody, TableCell, TableFooter, TableHead, TableHeader, TableRow } from '@/components/ui/table';
import { Tooltip, TooltipContent, TooltipProvider, TooltipTrigger } from '@/components/ui/tooltip';
import { Entity } from '@/components/vigil/Entity';
import { type Usage as UsageSummary, usageOf } from '@/investigation/usage';
import { agentName, count, tokens, usd, usdDecimals, usdExact } from '@/lib/format';

/**
 * Usage: what each agent's model calls used and cost, from the investigation's MODEL_CALL events (every paid call
 * attempt, retries included). Costs were frozen when the calls were recorded, at the price table version shown.
 */
export function Usage({ events }: { events: readonly EventEnvelope[] }) {
  const usage = usageOf(events);
  if (usage.total.modelCalls === 0) {
    return (
      <Empty className="border-0 py-10">
        <EmptyHeader>
          <EmptyTitle>No model calls yet</EmptyTitle>
          <EmptyDescription>Each time an agent calls a model, its tokens and cost are recorded and appear here.</EmptyDescription>
        </EmptyHeader>
      </Empty>
    );
  }

  const decimals = usdDecimals([...usage.agents.map((a) => a.cost), usage.total.cost]);
  return (
    <TooltipProvider>
      <div className="flex flex-col gap-4 px-6 py-5">
        <Table aria-label="Model usage by agent">
          <TableHeader>
            <TableRow>
              <TableHead>Agent</TableHead>
              <TableHead className="text-right">Model calls</TableHead>
              <TableHead className="text-right">Input tokens</TableHead>
              <TableHead className="text-right">of which cached</TableHead>
              <TableHead className="text-right">Output tokens</TableHead>
              <TableHead className="text-right">of which reasoning</TableHead>
              <TableHead className="text-right">Cost ({usage.currency})</TableHead>
            </TableRow>
          </TableHeader>
          <TableBody>
            {usage.agents.map((a) => (
              <Row key={a.agent} label={agentName(a.agent)} usage={a} decimals={decimals} />
            ))}
          </TableBody>
          <TableFooter>
            <Row label="Total" usage={usage.total} decimals={decimals} />
          </TableFooter>
        </Table>

        <dl className="grid grid-cols-[auto_minmax(0,1fr)] gap-x-4 gap-y-1.5 text-sm">
          <dt className="text-muted-foreground">Served by</dt>
          <dd>{usage.servedModels.length > 0 ? usage.servedModels.map((m) => <Entity key={m}>{m}</Entity>) : 'Not reported by the provider'}</dd>
          <dt className="text-muted-foreground">Prices</dt>
          <dd>{usage.priceVersions.length > 0 ? usage.priceVersions.map((v) => <Entity key={v}>{v}</Entity>) : 'No call was priced'}</dd>
        </dl>
        {usage.total.unpricedCalls > 0 && (
          <p className="max-w-[80ch] text-sm text-muted-foreground" role="note">
            {count(usage.total.unpricedCalls, 'model call')} could not be priced: the price table has no price for the model that served{' '}
            {usage.total.unpricedCalls === 1 ? 'it' : 'them'}, or the provider did not name it. Their tokens are counted; their cost is not included.
          </p>
        )}
        <p className="max-w-[80ch] text-sm text-muted-foreground">
          Every model call attempt is counted, including retries the provider was paid for. Cached tokens are part of the input and
          reasoning tokens part of the output.
        </p>
      </div>
    </TooltipProvider>
  );
}

function Row({ label, usage, decimals }: { label: string; usage: UsageSummary; decimals: 2 | 4 }) {
  return (
    <TableRow>
      <TableCell>{label}</TableCell>
      <TableCell className="text-right tabular-nums">{usage.modelCalls}</TableCell>
      <TableCell className="text-right tabular-nums">{tokens(usage.inputTokens)}</TableCell>
      <TableCell className="text-right tabular-nums">{tokens(usage.cachedInputTokens)}</TableCell>
      <TableCell className="text-right tabular-nums">{tokens(usage.outputTokens)}</TableCell>
      <TableCell className="text-right tabular-nums">{tokens(usage.reasoningTokens)}</TableCell>
      <TableCell className="text-right tabular-nums">
        <Cost usage={usage} decimals={decimals} />
      </TableCell>
    </TableRow>
  );
}

function Cost({ usage, decimals }: { usage: UsageSummary; decimals: 2 | 4 }) {
  if (usage.pricedCalls === 0) return <span className="text-muted-foreground">Not priced</span>;
  const exact = `${usdExact(usage.cost)}${usage.unpricedCalls > 0 ? `, ${count(usage.unpricedCalls, 'unpriced call')} not included` : ''}`;
  return (
    <Tooltip>
      <TooltipTrigger render={<span tabIndex={0} />} aria-label={`${usd(usage.cost, decimals)} (${exact})`}>
        {usd(usage.cost, decimals)}
        {usage.unpricedCalls > 0 && <span aria-hidden> *</span>}
      </TooltipTrigger>
      <TooltipContent>{exact}</TooltipContent>
    </Tooltip>
  );
}
