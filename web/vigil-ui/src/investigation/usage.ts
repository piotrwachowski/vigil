import type { EventEnvelope } from '@/api/generated';

/**
 * Model usage of one agent (or of the whole investigation), summed from its MODEL_CALL events, the record of every paid
 * call attempt. Token counts follow the OpenTelemetry GenAI conventions: cached tokens are part of the input,
 * reasoning tokens part of the output. Costs were computed and frozen when each call was recorded; a call without a
 * cost (a model the price table does not know) is counted as unpriced, never as free.
 */
export type Usage = {
  modelCalls: number;
  inputTokens: number;
  cachedInputTokens: number;
  outputTokens: number;
  reasoningTokens: number;
  /** Sum of the priced calls' costs, in {@link InvestigationUsage.currency}. */
  cost: number;
  pricedCalls: number;
  unpricedCalls: number;
};

export type AgentUsage = Usage & { agent: string };

export type InvestigationUsage = {
  agents: AgentUsage[];
  total: Usage;
  currency: string;
  /** The builds that served the calls, as the provider named them. */
  servedModels: string[];
  /** The price table versions the costs were computed with. */
  priceVersions: string[];
};

const empty = (): Usage => ({ modelCalls: 0, inputTokens: 0, cachedInputTokens: 0, outputTokens: 0, reasoningTokens: 0, cost: 0, pricedCalls: 0, unpricedCalls: 0 });

const num = (p: Record<string, unknown> | null | undefined, name: string): number => {
  const value = p?.[name];
  return typeof value === 'number' && Number.isFinite(value) ? value : 0;
};

const str = (p: Record<string, unknown> | null | undefined, name: string): string | null => {
  const value = p?.[name];
  return typeof value === 'string' && value !== '' ? value : null;
};

function add(usage: Usage, p: Record<string, unknown> | null, cost: Record<string, unknown> | null): void {
  usage.modelCalls += 1;
  usage.inputTokens += num(p, 'inputTokens');
  usage.cachedInputTokens += num(p, 'cachedInputTokens');
  usage.outputTokens += num(p, 'outputTokens');
  usage.reasoningTokens += num(p, 'reasoningTokens');
  if (cost && typeof cost.amount === 'number') {
    usage.cost += cost.amount;
    usage.pricedCalls += 1;
  } else {
    usage.unpricedCalls += 1;
  }
}

/** Model usage per agent (in the order the agents first called a model) and in total. */
export function usageOf(events: readonly EventEnvelope[]): InvestigationUsage {
  const agents = new Map<string, AgentUsage>();
  const total = empty();
  const servedModels = new Set<string>();
  const priceVersions = new Set<string>();
  let currency = 'USD';

  for (const e of events) {
    if (e.type !== 'MODEL_CALL') continue;
    const p = e.payload as Record<string, unknown> | null;
    const cost = p?.cost && typeof p.cost === 'object' ? (p.cost as Record<string, unknown>) : null;
    const agent = str(p, 'agent') ?? e.actor;
    if (!agents.has(agent)) agents.set(agent, { agent, ...empty() });
    add(agents.get(agent)!, p, cost);
    add(total, p, cost);

    const served = str(p, 'servedModel');
    if (served) servedModels.add(served);
    const version = str(cost, 'priceVersion');
    if (version) priceVersions.add(version);
    currency = str(cost, 'currency') ?? currency;
  }

  return { agents: [...agents.values()], total, currency, servedModels: [...servedModels], priceVersions: [...priceVersions] };
}
