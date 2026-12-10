import { http, HttpResponse, sse } from 'msw';
import { describe, expect, it } from 'vitest';
import { cleanup } from 'vitest-browser-react';
import type { AgentView, EventEnvelope } from '@/api/generated';
import { sha256Hex } from '@/investigation/packets';
import { keyFrames, ReplayIndex } from '@/investigation/replay';
import { expectNoSeriousViolations } from '@/test/axe';
import { worker } from '@/test/msw';
import { loadRecording } from '@/test/recordings';
import { renderApp } from '@/test/render';

// Component tests against a mocked API: Investigation Replay and the Context Inspector.

type VigilEvents = { [type: string]: string; [index: number]: never; [symbol: symbol]: never };

function streamOf(id: string, events: EventEnvelope[]) {
  return sse<VigilEvents>(`/api/investigations/${id}/events`, ({ client, request }) => {
    const after = Number(new URL(request.url).searchParams.get('fromSeq') ?? 0);
    for (const e of events.filter((x) => x.seq > after)) client.send({ id: String(e.seq), event: e.type, data: JSON.stringify(e) });
    if (events.at(-1)?.type === 'INVESTIGATION_COMPLETED') client.close();
  });
}

const agent = (name: string, maxTokens: number): AgentView => ({
  name,
  description: '',
  modelAlias: 'specialist',
  instructionsVersion: 'v',
  tools: [],
  collaborators: [],
  placement: 'ChildWorkflow',
  maxModelCalls: 8,
  context: { artifactKinds: [], fromAgents: [], maxTokens },
});

/** Rendered markup, with React's per-mount generated ids (useId: _r_…_) normalized: they differ between two mounts. */
const html = (selector: string) => (document.querySelector(selector)?.innerHTML ?? '').replace(/_r_[0-9a-z]+_/g, '_r_');

describe('investigation replay', () => {
  const { id, events } = loadRecording('contradictory-signals');
  const index = new ReplayIndex(id, events);
  const frames = keyFrames(index);
  const conflict = frames.find((f) => f.kind === 'conflict')!;

  it('opens at the linked step and moves between key moments, conflict included', async () => {
    worker.use(http.get('/api/investigations', () => HttpResponse.json([])), streamOf(id, events));
    const { screen, router } = await renderApp(`/investigations/${id}/replay?seq=${conflict.seq}`);

    await expect.element(screen.getByText(new RegExp(`Step ${conflict.position} of ${events.length}`))).toBeVisible();
    await expect.element(screen.getByRole('button', { name: /Conflict: .* disagree/ })).toHaveAttribute('aria-current', 'step');
    // The key moments scroll in their own row; the page never grows wider than the window.
    expect(document.documentElement.scrollWidth).toBeLessThanOrEqual(window.innerWidth);
    await screen.getByRole('tab', { name: 'Timeline' }).click();
    await expect.element(screen.getByRole('list', { name: 'Timeline' }).getByText(/disagree/)).toBeVisible();
    await expectNoSeriousViolations();

    await screen.getByRole('button', { name: 'Next key moment' }).click();
    const next = frames.find((f) => f.position > conflict.position)!;
    await expect.element(screen.getByText(new RegExp(`Step ${next.position} of`))).toBeVisible();
    await expect.poll(() => router.state.location.search).toEqual({ seq: next.seq });

    await screen.getByRole('button', { name: 'Previous step' }).click();
    await expect.element(screen.getByText(new RegExp(`Step ${next.position - 1} of`))).toBeVisible();
    await screen.getByRole('button', { name: 'To the start' }).click();
    await expect.element(screen.getByText(new RegExp(`Step 0 of`))).toBeVisible();
  });

  it('plays forward on its own', async () => {
    worker.use(http.get('/api/investigations', () => HttpResponse.json([])), streamOf(id, events));
    const { screen } = await renderApp(`/investigations/${id}/replay?seq=${events[0].seq}`);
    await expect.element(screen.getByText(/Step 1 of/)).toBeVisible();

    await screen.getByRole('button', { name: '16 times speed' }).click();
    await screen.getByRole('button', { name: 'Play' }).click();
    await expect.poll(() => Number(/Step (\d+) of/.exec(document.body.textContent ?? '')?.[1] ?? 0), { timeout: 5000 }).toBeGreaterThan(20);
    await screen.getByRole('button', { name: 'Pause' }).click();
  });

  it('renders the final step exactly as the live view renders the finished investigation (replay fidelity)', async () => {
    worker.use(http.get('/api/investigations', () => HttpResponse.json([])), streamOf(id, events));
    const live = await renderApp(`/investigations/${id}`);
    await expect.element(live.screen.getByText('Finished')).toBeVisible();
    const liveTree = html('[role="table"][aria-label="Agents"]');
    const liveAside = html('aside[aria-label="Your part"]');
    await live.screen.getByRole('tab', { name: 'Timeline' }).click();
    const liveTimeline = html('[aria-label="Timeline"]');
    // Unmount through the library, so its automatic cleanup stays consistent for the following tests.
    await cleanup();

    const replay = await renderApp(`/investigations/${id}/replay?seq=${events.at(-1)!.seq}`);
    await expect.element(replay.screen.getByText(new RegExp(`Step ${events.length} of ${events.length}`))).toBeVisible();
    const replayTree = html('[role="table"][aria-label="Agents"]');
    const at = [...replayTree].findIndex((c, i) => c !== liveTree[i]);
    expect(replayTree, `first difference at ${at}: live …${liveTree.slice(at - 80, at + 80)}… replay …${replayTree.slice(at - 80, at + 80)}…`).toBe(liveTree);
    expect(html('aside[aria-label="Your part"]')).toBe(liveAside);
    await replay.screen.getByRole('tab', { name: 'Timeline' }).click();
    expect(html('[aria-label="Timeline"]')).toBe(liveTimeline);
  });
});

describe('context inspector', () => {
  const id = 'inv-ctx';
  const texts = {
    first: '<investigation id="inv-ctx"/>\n<task>Assess LAPTOP-7</task>\n<context-data>\n<artifact ref="a">intel</artifact>\n</context-data>\n',
    second: '<investigation id="inv-ctx"/>\n<task>Assess LAPTOP-7 again</task>\n<context-data>\n<artifact ref="a">intel</artifact>\n<artifact ref="b">network</artifact>\n</context-data>\n',
    other: '<investigation id="inv-ctx"/>\n<task>Check the account</task>\n',
  };

  async function scenario(tamperSecond = false) {
    const packets = [
      { packetId: `${id}/threat_intel-1/ctx-1`, agent: 'threat_intel', text: texts.first, previous: null },
      { packetId: `${id}/threat_intel-1/ctx-2`, agent: 'threat_intel', text: texts.second, previous: `${id}/threat_intel-1/ctx-1` },
      { packetId: `${id}/identity-1/ctx-1`, agent: 'identity', text: texts.other, previous: null },
    ];
    // The identity packet holds an artifact of this investigation and a lesson remembered from an earlier one.
    const sources: Record<string, { id: string; kind: string; sha256: string }[]> = {
      [`${id}/identity-1/ctx-1`]: [
        { id: `${id}/ev-auth-001`, kind: 'evidence', sha256: 'a1b2c3d4e5f6' },
        { id: 'default/inv-earlier/decision-4/lesson', kind: 'lesson', sha256: 'f6e5d4c3b2a1' },
      ],
    };
    const events: EventEnvelope[] = [
      { seq: 1, eventId: 'e1', type: 'INVESTIGATION_STARTED', actor: 'vigil', occurredAt: '2026-12-04T10:00:00Z', recordedAt: '2026-12-04T10:00:00Z', workflowId: id, payload: { alert: 'EDR: test', scenario: 's' } },
    ];
    for (const [i, p] of packets.entries()) {
      events.push({
        seq: i + 2,
        eventId: `e${i + 2}`,
        type: 'CONTEXT_TRANSFERRED',
        actor: 'context_broker',
        occurredAt: `2026-12-04T10:00:0${i + 1}Z`,
        recordedAt: `2026-12-04T10:00:0${i + 1}Z`,
        workflowId: id,
        payload: { agent: p.agent, sha256: await sha256Hex(p.text), sources: [], packetId: p.packetId, requestedBy: 'soc_manager', estimatedTokens: Math.ceil(p.text.length / 4) },
      });
    }
    worker.use(
      http.get('/api/investigations', () => HttpResponse.json([])),
      http.get('/api/agents', () => HttpResponse.json([agent('threat_intel', 100), agent('identity', 50)])),
      streamOf(id, events),
      http.get(`/api/investigations/${id}/context/*`, async ({ request }) => {
        const packetId = decodeURIComponent(new URL(request.url).pathname.split('/context/')[1]);
        const p = packets.find((x) => x.packetId === packetId)!;
        const stored = tamperSecond && p === packets[1] ? p.text.replace('network', 'n3twork') : p.text;
        return HttpResponse.json({
          packet: { id: p.packetId, investigationId: id, agent: p.agent, workflowId: id, text: stored, sha256: await sha256Hex(p.text), estimatedTokens: Math.ceil(p.text.length / 4), sources: sources[p.packetId] ?? [], createdAt: '2026-12-04T10:00:00Z' },
          previousPacketId: p.previous,
        });
      }),
    );
    const { screen } = await renderApp(`/investigations/${id}`);
    await screen.getByRole('tab', { name: 'Context' }).click();
    return screen;
  }

  it('shows each packet with its token budget and integrity, and compares it with the previous one', async () => {
    const screen = await scenario();
    await expect.element(screen.getByText('Unchanged since it was sent')).toBeVisible();
    await expect.element(screen.getByText(/About \d+ of 100 tokens/)).toBeVisible();

    await screen.getByRole('navigation', { name: 'Context packets' }).getByRole('button', { name: /Packet 2/ }).click();
    await expect.element(screen.getByRole('heading', { name: 'Threat intel, packet 2' })).toBeVisible();
    await screen.getByRole('combobox', { name: 'Compare with' }).click();
    await screen.getByRole('option', { name: 'Previous packet of Threat intel' }).click();
    const diff = screen.getByRole('table', { name: 'Side-by-side comparison' });
    await expect.element(diff).toBeVisible();
    await expect.element(screen.getByText(/2 lines only in Threat intel, packet 2, 1 only in Threat intel, packet 1/)).toBeVisible();
    await expectNoSeriousViolations();
  });

  it('lists the sources a packet was built from: artifacts of this investigation by short id, remembered items by full id', async () => {
    const screen = await scenario();
    await screen.getByRole('navigation', { name: 'Context packets' }).getByRole('region', { name: 'Identity' }).getByRole('button', { name: /Packet 1/ }).click();
    await expect.element(screen.getByText('Built from 2 sources')).toBeVisible();
    await expect.element(screen.getByText('ev-auth-001', { exact: true })).toBeVisible();
    await expect.element(screen.getByText('default/inv-earlier/decision-4/lesson', { exact: true })).toBeVisible();
    await expect.element(screen.getByText('lesson', { exact: true })).toBeVisible();
  });

  it('flags a packet whose stored text no longer matches its hash', async () => {
    const screen = await scenario(true);
    await screen.getByRole('navigation', { name: 'Context packets' }).getByRole('button', { name: /Packet 2/ }).click();
    await expect.element(screen.getByText('Changed since it was stored')).toBeVisible();
  });
});
