import { describe, expect, it } from 'vitest';
import type { EventEnvelope } from '@/api/generated';
import { usageOf } from './usage';

let seq = 0;
const call = (agent: string, payload: Record<string, unknown>): EventEnvelope => ({
  seq: ++seq,
  eventId: `wf@run/${seq}#model-1`,
  type: 'MODEL_CALL',
  actor: agent,
  occurredAt: '2026-12-05T10:00:00Z',
  recordedAt: '2026-12-05T10:00:00Z',
  workflowId: 'wf',
  payload: { agent, ...payload },
});

const priced = (amount: number) => ({ amount, currency: 'USD', source: 'local', priceVersion: 'azure-retail-2026-12-05' });

describe('model usage from the event log', () => {
  it('sums tokens and frozen costs per agent, in the order agents first called a model, and in total', () => {
    const usage = usageOf([
      call('soc_manager', { inputTokens: 1200, cachedInputTokens: 1000, outputTokens: 300, reasoningTokens: 100, servedModel: 'gpt-chat-latest-2026-05-05', cost: priced(0.0105) }),
      call('threat_intel', { inputTokens: 800, outputTokens: 200, servedModel: 'gpt-chat-latest-2026-05-05', cost: priced(0.01) }),
      call('soc_manager', { inputTokens: 100, outputTokens: 10, cost: priced(0.0008) }),
      { ...call('threat_intel', {}), type: 'TOOL_CALL_END' },
    ]);

    expect(usage.agents.map((a) => a.agent)).toEqual(['soc_manager', 'threat_intel']);
    expect(usage.agents[0]).toMatchObject({ modelCalls: 2, inputTokens: 1300, cachedInputTokens: 1000, outputTokens: 310, reasoningTokens: 100, pricedCalls: 2, unpricedCalls: 0 });
    expect(usage.agents[0].cost).toBeCloseTo(0.0113, 10);
    expect(usage.total).toMatchObject({ modelCalls: 3, inputTokens: 2100, outputTokens: 510, pricedCalls: 3 });
    expect(usage.total.cost).toBeCloseTo(0.0213, 10);
    expect(usage.currency).toBe('USD');
    expect(usage.servedModels).toEqual(['gpt-chat-latest-2026-05-05']);
    expect(usage.priceVersions).toEqual(['azure-retail-2026-12-05']);
  });

  it('counts a call without a cost as unpriced, not as free', () => {
    const usage = usageOf([call('threat_intel', { inputTokens: 10, outputTokens: 5, servedModel: null, cost: null })]);

    expect(usage.total).toMatchObject({ modelCalls: 1, cost: 0, pricedCalls: 0, unpricedCalls: 1 });
  });

  it('reads model calls recorded before costs existed (tokens only)', () => {
    const usage = usageOf([call('risk_assessment', { inputTokens: 40, outputTokens: 4, totalTokens: 44 })]);

    expect(usage.agents).toEqual([expect.objectContaining({ agent: 'risk_assessment', modelCalls: 1, inputTokens: 40, unpricedCalls: 1 })]);
  });
});
