import AxeBuilder from '@axe-core/playwright';
import { execFileSync } from 'node:child_process';
import { resolve } from 'node:path';
import { expect, type Page } from '@playwright/test';

/** The repository root (where `aspire` finds the running AppHost). */
export const repoRoot = resolve(import.meta.dirname, '..', '..', '..');

/** Zero serious or critical WCAG 2.2 A/AA violations on the page as it is now. */
export async function expectAccessible(page: Page) {
  const results = await new AxeBuilder({ page }).withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa']).analyze();
  const serious = results.violations
    .filter((v) => v.impact === 'serious' || v.impact === 'critical')
    .map((v) => `${v.id}: ${v.help} (${v.nodes.map((n) => n.target.join(' ')).slice(0, 3).join(', ')})`);
  expect(serious, serious.join('\n')).toEqual([]);
}

/** Runs an Aspire resource command (start, stop) on the running AppHost. */
export function aspireResource(resource: string, command: 'start' | 'stop') {
  execFileSync('aspire', ['resource', resource, command, '--non-interactive', '--nologo'], {
    cwd: repoRoot,
    stdio: 'inherit',
    shell: process.platform === 'win32',
  });
}

/** Alerts of the simulated data sets (Vigil.Simulation). */
export const alerts = {
  'suspicious-laptop':
    'EDR: winword.exe spawned powershell.exe with an encoded command on LAPTOP-7 (user j.doe); outbound HTTPS to 203.0.113.7. Earlier: several failed logins for j.doe.',
  'contradictory-signals': 'NDR: LAPTOP-12 (user m.kowalski) connected to 198.51.100.77, an IP on a threat-intelligence block list.',
} as const;

/** Starts an investigation through the API and returns its id. */
export async function createInvestigation(page: Page, scenario: keyof typeof alerts = 'suspicious-laptop'): Promise<string> {
  const response = await page.request.post('/api/investigations', { data: { scenario, alert: alerts[scenario] } });
  expect(response.status()).toBe(201);
  return ((await response.json()) as { investigationId: string }).investigationId;
}

type Workspace = { status: string; pending: { id: string; kind: string }[] };

/** An analyst working through the API: approves every action, answers every question, accepts the report. */
export async function attendUntilClosed(page: Page, id: string, timeoutMs = 240_000) {
  const deadline = Date.now() + timeoutMs;
  const done = new Set<string>();
  while (Date.now() < deadline) {
    const workspace = (await (await page.request.get(`/api/investigations/${id}`)).json()) as Workspace;
    if (workspace.status === 'closed' || workspace.status === 'completed') return;
    for (const task of workspace.pending.filter((t) => !done.has(`${t.kind}:${t.id}`))) {
      const path =
        task.kind === 'approval'
          ? `/api/investigations/${id}/actions/${task.id}/decision`
          : task.kind === 'information'
            ? `/api/investigations/${id}/questions/${task.id}/answer`
            : `/api/investigations/${id}/review`;
      const data =
        task.kind === 'approval'
          ? { decision: 'approve', reason: 'Contain now.' }
          : task.kind === 'information'
            ? { answer: 'No additional context.' }
            : { verdict: 'accept', reason: 'Grounded in the evidence.' };
      const response = await page.request.post(path, { data });
      expect(response.ok(), `${task.kind} ${task.id}`).toBe(true);
      done.add(`${task.kind}:${task.id}`);
    }
    await page.waitForTimeout(500);
  }
  throw new Error(`Investigation ${id} did not close in time.`);
}
