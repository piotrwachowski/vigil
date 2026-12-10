import { describe, expect, it } from 'vitest';
import type { EventEnvelope, EvidenceRecord, FindingsRecord, InvestigationProjection } from '@/api/generated';
import { applyAppearance } from '@/app/theme';
import { Dashboard } from '@/features/dashboard/Dashboard';
import { EvidenceView } from '@/features/workspace/EvidenceView';
import type { HumanCommands } from '@/features/workspace/NeedsYou';
import { Usage } from '@/features/workspace/Usage';
import { type Feed, Workspace } from '@/features/workspace/Workspace';
import { summarize } from '@/investigation/projector';
import { foldTo } from '@/investigation/replay';
import { expectNoSeriousViolations } from '@/test/axe';
import { loadRecording, recordingNames } from '@/test/recordings';
import { renderWithProviders } from '@/test/render';

// Component tests: every view renders from the recorded event streams shared with the backend, and has
// no serious accessibility violations, in both themes.

const atApproval = (p: InvestigationProjection) => p.pending.filter((t) => t.kind === 'approval').length === 3;
const atReview = (p: InvestigationProjection) => p.status === 'awaiting_review';

function state(name: string, until?: (p: InvestigationProjection) => boolean) {
  const { id, events } = loadRecording(name);
  const projection = foldTo(id, events, undefined, until);
  return { projection, events: events.filter((e) => e.seq <= projection.lastSeq), now: new Date(projection.updatedAt!) };
}

const replay = (projection: InvestigationProjection): Feed => ({ kind: 'replay', at: projection.lastSeq, of: projection.lastSeq });
const recorded: HumanCommands = { decide: async () => {}, answer: async () => {}, review: async () => {} };

async function renderWorkspace(name: string, until?: (p: InvestigationProjection) => boolean, feed?: Feed) {
  const { projection, events, now } = state(name, until);
  const screen = await renderWithProviders(
    <div style={{ height: 900 }}>
      <Workspace projection={projection} events={events} evidence={<p>Evidence</p>} feed={feed ?? replay(projection)} commands={recorded} now={now} />
    </div>,
  );
  return { screen, projection };
}

describe('dashboard', () => {
  it('lists every recorded investigation, those waiting for the analyst first', async () => {
    const rows = [
      summarize(state('true-positive-mixed-decisions-request-more', atApproval).projection),
      summarize(state('benign').projection),
      summarize(state('insufficient-intel-reject-all', atReview).projection),
    ];
    const screen = await renderWithProviders(
      <Dashboard investigations={rows} now={new Date('2026-12-04T11:00:00Z')} renderLink={(id, className, children) => <a href={`#${id}`} className={className}>{children}</a>} />,
    );

    await expect.element(screen.getByRole('heading', { name: 'Investigations' })).toBeVisible();
    await expect.element(screen.getByText('2 investigations waiting for you')).toBeVisible();
    const statuses = screen.getByRole('row').elements().slice(1).map((row) => row.textContent ?? '');
    expect(statuses[0]).toMatch(/Needs (approval|review)/);
    expect(statuses[1]).toMatch(/Needs (approval|review)/);
    expect(statuses[2]).toMatch(/Closed/);
    await expectNoSeriousViolations();
  });
});

describe.each(recordingNames)('workspace of %s', (name) => {
  it('renders the final state: agents, timeline, response and report', async () => {
    const { screen, projection } = await renderWorkspace(name);

    await expect.element(screen.getByRole('heading', { level: 1 })).toHaveTextContent(projection.alert!);
    // One tree row per agent node (plus the header row).
    expect(screen.getByRole('table', { name: 'Agents' }).getByRole('row').elements()).toHaveLength(projection.graph.nodes.length + 1);
    await expect.element(screen.getByText('Nothing needs you')).toBeVisible();

    await screen.getByRole('tab', { name: 'Timeline' }).click();
    expect(screen.getByRole('list', { name: 'Timeline' }).getByRole('listitem').elements()).toHaveLength(projection.timeline.length);

    await screen.getByRole('tab', { name: /Response/ }).click();
    for (const action of projection.actions) {
      await expect.element(screen.getByRole('row', { name: new RegExp(action.target.replace(/[.]/g, '\\.')) }).first()).toBeVisible();
    }

    await screen.getByRole('tab', { name: 'Report' }).click();
    await expect.element(screen.getByRole('heading', { name: /Report, version/ })).toBeVisible();
    await expectNoSeriousViolations();
  });
});

describe('workspace while the analyst is needed', () => {
  it('shows the three proposed actions, each with its evidence and a reasoned decision form', async () => {
    const { screen } = await renderWorkspace('true-positive-mixed-decisions-request-more', atApproval);
    const waiting = screen.getByRole('list', { name: 'Waiting for you' });

    expect(waiting.getByRole('listitem').elements()).toHaveLength(3);
    await expect.element(waiting.getByRole('heading', { name: /Isolate host LAPTOP-7/ })).toBeVisible();
    await expect.element(screen.getByRole('row', { name: /You.*3 approvals/ })).toBeVisible();
    // The agent's reason is its own claim, labelled as such.
    expect(waiting.getByText("Agent's rationale (unverified):").elements()).toHaveLength(3);
    // Approving needs a reason (it is audited).
    await expect.element(waiting.getByRole('button', { name: 'Approve containment' }).first()).toBeDisabled();
    await waiting.getByRole('textbox').first().fill('Contain now.');
    await expect.element(waiting.getByRole('button', { name: 'Approve containment' }).first()).toBeEnabled();
    await expectNoSeriousViolations();
  });

  it('shows the report to review with its verdict', async () => {
    const { screen } = await renderWorkspace('insufficient-intel-reject-all', atReview);

    await expect.element(screen.getByRole('heading', { name: 'Review the report' })).toBeVisible();
    await expect.element(screen.getByRole('button', { name: 'Send back to agents' })).toBeVisible();
    await expectNoSeriousViolations();
  });

  it('passes the accessibility checks in the dark theme', async () => {
    applyAppearance('dark', 'standard');
    const { screen } = await renderWorkspace('true-positive-mixed-decisions-request-more', atApproval);

    await expect.element(screen.getByRole('heading', { level: 1 })).toBeVisible();
    await expectNoSeriousViolations();
    await screen.getByRole('tab', { name: 'Timeline' }).click();
    await expectNoSeriousViolations();
  });

  it('tells the analyst when the agents have been quiet while working (a stalled worker)', async () => {
    const { screen } = await renderWorkspace('contradictory-signals', (p) => p.counters.delegations >= 2, {
      kind: 'live',
      connection: 'live',
      quietForMs: 45_000,
    });

    await expect.element(screen.getByText('No agent activity for 45 seconds')).toBeVisible();
    await expect.element(screen.getByText(/resumes on its own/)).toBeVisible();
  });
});

describe('messages', () => {
  it('lists delegations, answers and context packets, and filters by agent', async () => {
    const { screen } = await renderWorkspace('benign');
    await screen.getByRole('tab', { name: 'Messages' }).click();
    const list = screen.getByRole('list', { name: 'Messages' });

    const all = list.getByRole('listitem').elements().length;
    expect(all).toBeGreaterThan(10);
    await expect.element(list.getByText(/SOC manager asked Identity/).first()).toBeVisible();
    await expectNoSeriousViolations();
  });
});

describe('evidence', () => {
  const findings: FindingsRecord[] = [
    {
      artifactId: 'inv-1/network-1/findings',
      agent: 'network',
      summary: 'powershell.exe on LAPTOP-7 beaconed to 203.0.113.7.',
      observations: [{ statement: 'powershell.exe connected to 203.0.113.7:443.', evidenceRefs: ['ev-net-001'] }],
      inferences: [{ statement: 'The connection is command and control.', confidence: 0.8, evidenceRefs: ['ev-net-001', 'ev-intel-001', 'ev-pdns-001', 'ev-proc-002'] }],
      limitations: ['No packet capture.'],
    },
  ];
  const evidence: EvidenceRecord[] = [
    { evidenceId: 'ev-net-001', collectedBy: 'network', source: 'QueryNetworkConnections', collectedAt: '2026-12-04T10:51:00Z', sha256: 'a', intact: true, content: '{"remote":"203.0.113.7"}' },
    { evidenceId: 'ev-intel-001', collectedBy: 'threat_intel', source: 'LookupIndicator', collectedAt: '2026-12-04T10:51:01Z', sha256: 'b', intact: false, content: '{}' },
  ];

  it('links each citation to its evidence and flags evidence changed since collection', async () => {
    const screen = await renderWithProviders(<EvidenceView findings={findings} evidence={evidence} />);

    await expect.element(screen.getByRole('heading', { name: 'Network' })).toBeVisible();
    expect(screen.container.textContent).toContain('The connection is command and control. (80% confidence)');
    await expect.element(screen.getByText('Changed since collected')).toBeVisible();
    await screen.getByRole('button', { name: 'ev-intel-001' }).click();
    await expect.element(screen.getByText('{}')).toBeVisible();
    await expectNoSeriousViolations();
  });
});

describe('usage', () => {
  const call = (seq: number, agent: string, payload: Record<string, unknown>): EventEnvelope => ({
    seq,
    eventId: `wf@run/${seq}#model-1`,
    type: 'MODEL_CALL',
    actor: agent,
    occurredAt: '2026-12-05T10:00:00Z',
    recordedAt: '2026-12-05T10:00:00Z',
    workflowId: 'wf',
    payload: { agent, ...payload },
  });
  const cost = (amount: number) => ({ amount, currency: 'USD', source: 'local', priceVersion: 'azure-retail-2026-12-05' });
  const events = [
    call(1, 'soc_manager', { inputTokens: 12000, cachedInputTokens: 10000, outputTokens: 3000, reasoningTokens: 1000, servedModel: 'gpt-chat-latest-2026-05-05', cost: cost(0.105) }),
    call(2, 'threat_intel', { inputTokens: 800, outputTokens: 20, servedModel: 'gpt-chat-latest-2026-05-05', cost: cost(0.0046) }),
    call(3, 'threat_intel', { inputTokens: 900, outputTokens: 30, servedModel: null, cost: null }),
  ];

  for (const theme of ['light', 'dark'] as const) {
    it(`shows tokens and frozen costs per agent with a total, and says which calls are unpriced (${theme})`, async () => {
      applyAppearance(theme, 'standard');
      const screen = await renderWithProviders(<Usage events={events} />);

      const table = screen.getByRole('table', { name: 'Model usage by agent' });
      await expect.element(table.getByRole('row', { name: /SOC manager 1 12,000 10,000 3,000 1,000 \$0\.1050/ })).toBeVisible();
      // One precision for the whole cost column: four decimals, since one amount is below a cent.
      await expect.element(table.getByRole('row', { name: /Threat intel 2 1,700 0 50 0 \$0\.0046/ })).toBeVisible();
      await expect.element(table.getByRole('row', { name: /Total 3 13,700 10,000 3,050 1,000 \$0\.1096/ })).toBeVisible();
      await expect.element(screen.getByText(/1 model call could not be priced/)).toBeVisible();
      await expect.element(screen.getByText('azure-retail-2026-12-05')).toBeVisible();
      await expectNoSeriousViolations();
      applyAppearance('light', 'standard');
    });
  }

  it('says when there are no model calls yet', async () => {
    const screen = await renderWithProviders(<Usage events={[]} />);
    await expect.element(screen.getByText('No model calls yet')).toBeVisible();
  });
});
