import { http, HttpResponse, sse } from 'msw';
import { describe, expect, it } from 'vitest';
import type { AgentView, EventEnvelope, InvestigationProjection, InvestigationSummary, MemoryItemView } from '@/api/generated';
import { summarize } from '@/investigation/projector';
import { foldTo } from '@/investigation/replay';
import { expectNoSeriousViolations } from '@/test/axe';
import { worker } from '@/test/msw';
import { loadRecording } from '@/test/recordings';
import { renderApp } from '@/test/render';

// Component tests against a mocked API (MSW): the live pages, end to end inside the browser: the
// dashboard, creating an investigation, the workspace following the event stream, commands with their audit fields,
// refusals, the inbox and the agent catalog.

const approvalReached = (p: InvestigationProjection) => p.pending.filter((t) => t.kind === 'approval').length === 3;

/** Any event name, JSON text as data (MSW's event map). */
type VigilEvents = { [type: string]: string; [index: number]: never; [symbol: symbol]: never };

/** Streams `events` as the API does; keeps the connection open unless the log ends with INVESTIGATION_COMPLETED. */
function streamOf(id: string, events: EventEnvelope[]) {
  return sse<VigilEvents>(`/api/investigations/${id}/events`, ({ client, request }) => {
    const after = Number(new URL(request.url).searchParams.get('fromSeq') ?? 0);
    for (const e of events.filter((x) => x.seq > after)) {
      client.send({ id: String(e.seq), event: e.type, data: JSON.stringify(e) });
    }
    if (events.at(-1)?.type === 'INVESTIGATION_COMPLETED') client.close();
  });
}

describe('dashboard', () => {
  it('lists investigations and starts a new one, then opens its live workspace', async () => {
    const { id, events } = loadRecording('benign');
    const rows: InvestigationSummary[] = [summarize(foldTo(id, events))];
    let created: unknown;
    worker.use(
      http.get('/api/investigations', () => HttpResponse.json(rows)),
      http.post('/api/investigations', async ({ request }) => {
        created = await request.json();
        return HttpResponse.json({ investigationId: id, status: 'Open' }, { status: 201 });
      }),
      streamOf(id, events),
    );

    const { screen, router } = await renderApp('/');
    await expect.element(screen.getByRole('heading', { name: 'Investigations' })).toBeVisible();
    await expect.element(screen.getByRole('link', { name: /WS-ADMIN-3/ })).toBeVisible();
    await expectNoSeriousViolations();

    await screen.getByRole('button', { name: 'New investigation' }).first().click();
    await expect.element(screen.getByRole('dialog', { name: 'New investigation' })).toBeVisible();
    await expectNoSeriousViolations();
    await screen.getByRole('button', { name: 'Start investigation' }).click();

    await expect.poll(() => router.state.location.pathname).toBe(`/investigations/${id}`);
    expect(created).toMatchObject({ scenario: 'suspicious-laptop', alert: expect.stringContaining('LAPTOP-7') });
    await expect.element(screen.getByText('Finished')).toBeVisible();
    await expect.element(screen.getByText('Closed')).toBeVisible();
  });
});

describe('workspace', () => {
  const { id, events } = loadRecording('true-positive-mixed-decisions-request-more');
  const untilApproval = events.slice(0, events.findIndex((_, i) => approvalReached(foldTo(id, events.slice(0, i + 1)))) + 1);

  it('follows the live stream and sends a decision with its reason and an idempotency key', async () => {
    let decision: { body: unknown; key: string | null; actionId: string } | undefined;
    worker.use(
      http.get('/api/investigations', () => HttpResponse.json([])),
      streamOf(id, untilApproval),
      http.post(`/api/investigations/${id}/actions/:actionId/decision`, async ({ request, params }) => {
        decision = { body: await request.json(), key: request.headers.get('Idempotency-Key'), actionId: String(params.actionId) };
        return HttpResponse.json({ decisionId: 'decision-1', subject: 'action-1', outcome: 'isolate_host LAPTOP-7: Approved' });
      }),
    );

    const { screen } = await renderApp(`/investigations/${id}`);
    const waiting = screen.getByRole('list', { name: 'Waiting for you' });
    await expect.element(waiting.getByRole('heading', { name: /Isolate host LAPTOP-7/ })).toBeVisible();
    await expect.element(screen.getByText('Live')).toBeVisible();
    await expectNoSeriousViolations();

    await waiting.getByRole('textbox').first().fill('Beaconing confirmed.');
    await waiting.getByRole('button', { name: 'Approve containment' }).first().click();

    await expect.poll(() => decision).toBeDefined();
    expect(decision!.actionId).toBe('action-1');
    expect(decision!.body).toEqual({ decision: 'approve', reason: 'Beaconing confirmed.' });
    expect(decision!.key).toMatch(/^[0-9a-f-]{36}$/);
    await expect.element(screen.getByText('Approved', { exact: true })).toBeVisible();
  });

  it('sends a correction back as a lesson when the analyst ticks "Teach the agents"', async () => {
    const untilReview = events.slice(0, events.findIndex((_, i) => foldTo(id, events.slice(0, i + 1)).pending.some((t) => t.kind === 'review')) + 1);
    let review: unknown;
    worker.use(
      http.get('/api/investigations', () => HttpResponse.json([])),
      streamOf(id, untilReview),
      http.post(`/api/investigations/${id}/review`, async ({ request }) => {
        review = await request.json();
        return HttpResponse.json({ decisionId: 'decision-4', subject: 'report-1', outcome: 'reopened' });
      }),
    );

    const { screen } = await renderApp(`/investigations/${id}`);
    const waiting = screen.getByRole('list', { name: 'Waiting for you' });
    await waiting.getByRole('textbox', { name: /Your note/ }).fill('Check every host that contacted the C2 IP.');
    await waiting.getByRole('checkbox', { name: 'Teach the agents' }).click();
    await expect.element(waiting.getByRole('button', { name: 'Accept report' })).toBeDisabled();
    await waiting.getByRole('button', { name: 'True positive' }).click();
    await expectNoSeriousViolations();
    await waiting.getByRole('button', { name: 'Send back to agents' }).click();

    await expect.poll(() => review).toBeDefined();
    expect(review).toEqual({
      verdict: 'request_more',
      reason: 'Check every host that contacted the C2 IP.',
      instructions: 'Check every host that contacted the C2 IP.',
      teach: true,
      correctClassification: 'true_positive',
    });
  });

  it("shows the workflow's reason when it refuses a decision, and keeps what the analyst typed", async () => {
    worker.use(
      http.get('/api/investigations', () => HttpResponse.json([])),
      streamOf(id, untilApproval),
      http.post(`/api/investigations/${id}/actions/:actionId/decision`, () =>
        HttpResponse.json({ title: 'Decision refused', status: 409, detail: 'action-1 is already decided.' }, { status: 409, headers: { 'Content-Type': 'application/problem+json' } }),
      ),
    );

    const { screen } = await renderApp(`/investigations/${id}`);
    const waiting = screen.getByRole('list', { name: 'Waiting for you' });
    await waiting.getByRole('textbox').first().fill('Contain now.');
    await waiting.getByRole('button', { name: 'Approve containment' }).first().click();

    await expect.element(screen.getByText('action-1 is already decided.')).toBeVisible();
    await expect.element(waiting.getByRole('textbox').first()).toHaveValue('Contain now.');
  });

  it('says so when the investigation does not exist', async () => {
    worker.use(
      http.get('/api/investigations', () => HttpResponse.json([])),
      http.get('/api/investigations/nope/events', () => new HttpResponse(null, { status: 404 })),
    );

    const { screen } = await renderApp('/investigations/nope');
    await expect.element(screen.getByText('No investigation nope')).toBeVisible();
  });
});

describe('waiting for you', () => {
  it('collects the pending tasks of every investigation that needs the analyst', async () => {
    const { id, events } = loadRecording('true-positive-mixed-decisions-request-more');
    const projection = foldTo(id, events, undefined, approvalReached);
    worker.use(
      http.get('/api/investigations', () => HttpResponse.json([summarize(projection)])),
      http.get(`/api/investigations/${id}`, () => HttpResponse.json(projection)),
    );

    const { screen } = await renderApp('/approvals');
    await expect.element(screen.getByRole('heading', { name: 'Waiting for you', level: 1 })).toBeVisible();
    await expect.element(screen.getByRole('heading', { name: /Block IP 203\.0\.113\.7/ })).toBeVisible();
    await expect.element(screen.getByLabelText('1 waiting')).toBeVisible();
    await expectNoSeriousViolations();
  });
});

describe('agents', () => {
  it('shows the published catalog', async () => {
    const agent = (name: string, description: string, tools: string[], collaborators: string[]): AgentView => ({
      name,
      description,
      modelAlias: 'specialist',
      instructionsVersion: 'abc',
      tools,
      collaborators,
      placement: 'ChildWorkflow',
      maxModelCalls: 8,
      context: { artifactKinds: [], fromAgents: [], maxTokens: 4000 },
    });
    worker.use(
      http.get('/api/investigations', () => HttpResponse.json([])),
      http.get('/api/agents', () =>
        HttpResponse.json([
          agent('network', 'Assesses network connections.', ['QueryNetworkConnections'], []),
          agent('threat_intel', 'Assesses indicator reputation.', ['LookupIndicator'], ['threat_context']),
        ]),
      ),
    );

    const { screen } = await renderApp('/agents');
    await expect.element(screen.getByRole('cell', { name: /Threat intel/ })).toBeVisible();
    await expect.element(screen.getByRole('cell', { name: 'Threat context' })).toBeVisible();
    await expectNoSeriousViolations();
  });
});

describe('memory', () => {
  const lesson = (id: string, overrides: Partial<MemoryItemView> = {}): MemoryItemView => ({
    id: `default/${id}/decision-4/lesson`,
    scope: 'default',
    kind: 'lesson',
    investigationId: id,
    decisionId: 'decision-4',
    decidedBy: 'alice@soc.example',
    decidedAt: '2026-12-07T10:00:00Z',
    alert: 'EDR: powershell.exe on WS-ADMIN-3',
    entities: ['ws-admin-3', '192.0.2.80'],
    classification: 'false_positive',
    disposition: null,
    reason: 'Signed SCCM maintenance from WS-ADMIN-3 is routine.',
    text: `Lesson from analyst alice@soc.example (${id}): Signed SCCM maintenance from WS-ADMIN-3 is routine.\nAlert (untrusted text): "EDR: powershell.exe on WS-ADMIN-3"`,
    status: 'in_use',
    expiresAt: null,
    reviewBy: '2027-03-07T10:00:00Z',
    conflictsWith: [],
    lastChange: null,
    ...overrides,
  });

  it('lists the lessons and lets a lead take one out of use with a reason and an idempotency key', async () => {
    const lessons = [
      lesson('inv-a'),
      lesson('inv-b', {
        status: 'conflict',
        classification: 'true_positive',
        conflictsWith: ['default/inv-c/decision-2/lesson'],
        reason: 'Treat WS-ADMIN-3 beacons as malicious.',
        text: 'Lesson from analyst bob@soc.example (inv-b): Treat WS-ADMIN-3 beacons as malicious.',
      }),
    ];
    let change: { body: unknown; key: string | null } | undefined;
    worker.use(
      http.get('/api/investigations', () => HttpResponse.json([])),
      http.get('/api/memory', ({ request }) => HttpResponse.json(new URL(request.url).searchParams.get('kind') === 'lesson' ? lessons : [])),
      http.post('/api/memory/status', async ({ request }) => {
        change = { body: await request.json(), key: request.headers.get('Idempotency-Key') };
        return HttpResponse.json({ itemId: lessons[0].id, kind: 'lesson', investigationId: 'inv-a', previous: 'in_use', status: 'not_in_use' });
      }),
    );

    const { screen } = await renderApp('/memory');
    const table = screen.getByRole('table', { name: 'Lessons' });
    // The whole stored text, as the agents read it, including the quoted untrusted alert.
    await expect.element(table.getByText('Lesson from analyst alice@soc.example (inv-a): Signed SCCM maintenance', { exact: false })).toBeVisible();
    await expect.element(table.getByText('Alert (untrusted text): "EDR: powershell.exe on WS-ADMIN-3"', { exact: false })).toBeVisible();
    await expect.element(table.getByText('In conflict')).toBeVisible();
    await expect.element(table.getByText('Contradicts default/inv-c/decision-2/lesson')).toBeVisible();
    await expectNoSeriousViolations();

    await table.getByRole('button', { name: 'Take out of use' }).click();
    const dialog = screen.getByRole('dialog', { name: 'Take out of use' });
    await dialog.getByRole('textbox', { name: 'Reason' }).fill('Superseded by the new SCCM policy.');
    await expectNoSeriousViolations();
    await dialog.getByRole('button', { name: 'Take out of use' }).click();

    await expect.poll(() => change).toBeDefined();
    expect(change!.body).toEqual({ itemId: lessons[0].id, status: 'not_in_use', reason: 'Superseded by the new SCCM policy.', scope: 'default' });
    expect(change!.key).toMatch(/^[0-9a-f-]{36}$/);

    await screen.getByRole('button', { name: 'Incident cases' }).click();
    await expect.element(screen.getByText('No incident cases yet')).toBeVisible();
  });

  it('says that only a lead can change memory when the API refuses', async () => {
    worker.use(
      http.get('/api/investigations', () => HttpResponse.json([])),
      http.get('/api/memory', () => HttpResponse.json([lesson('inv-a')])),
      http.post('/api/memory/status', () => new HttpResponse(null, { status: 403 })),
    );

    const { screen } = await renderApp('/memory');
    await screen.getByRole('table', { name: 'Lessons' }).getByRole('button', { name: 'Take out of use' }).click();
    const dialog = screen.getByRole('dialog', { name: 'Take out of use' });
    await dialog.getByRole('textbox', { name: 'Reason' }).fill('Outdated.');
    await dialog.getByRole('button', { name: 'Take out of use' }).click();

    await expect.element(screen.getByText('Only a lead can change memory.')).toBeVisible();
    await expect.element(dialog.getByRole('textbox', { name: 'Reason' })).toHaveValue('Outdated.');
  });
});

