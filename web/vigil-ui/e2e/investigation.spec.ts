import { expect, test } from '@playwright/test';
import { expectAccessible } from './support';

// End to end against Aspire, scripted models: create an investigation, watch the agents work until the report
// is written, approve and reject the proposed containment, accept the report. Accessible at every step.
test('an analyst runs an investigation from alert to accepted report', async ({ page }) => {
  await page.goto('/');
  await expect(page.getByRole('heading', { name: 'Investigations' })).toBeVisible();
  await expectAccessible(page);

  await page.getByRole('button', { name: 'New investigation' }).first().click();
  await expect(page.getByRole('dialog', { name: 'New investigation' })).toBeVisible();
  await expectAccessible(page);
  await page.getByRole('button', { name: 'Start investigation' }).click();
  await expect(page).toHaveURL(/\/investigations\/inv-/);

  // The agents at work, live.
  await expect(page.getByText('Live')).toBeVisible();
  const tree = page.getByRole('table', { name: 'Agents' });
  await expect(tree.getByRole('row', { name: /Identity/ })).toBeVisible({ timeout: 60_000 });
  await expectAccessible(page);

  // The SOC manager proposes containment; each decision needs a reason.
  const waiting = page.getByRole('list', { name: 'Waiting for you' });
  await expect(waiting.getByRole('heading', { name: /Isolate host LAPTOP-7/ })).toBeVisible({ timeout: 180_000 });
  await expect(tree.getByRole('row', { name: /You.*3 approvals/ })).toBeVisible();
  await expectAccessible(page);

  const decide = async (action: RegExp, reason: string, button: 'Approve containment' | 'Reject') => {
    const task = waiting.getByRole('listitem').filter({ has: page.getByRole('heading', { name: action }) });
    await task.getByRole('textbox').fill(reason);
    await task.getByRole('button', { name: button }).click();
    await expect(task).toBeHidden();
  };
  await decide(/Isolate host/, 'Beaconing confirmed; contain now.', 'Approve containment');
  await decide(/Disable account/, 'Reset the password and enforce MFA instead.', 'Reject');
  await decide(/Block IP/, 'Known command-and-control endpoint.', 'Approve containment');

  // Reporting: the manager writes the report and asks the analyst to review it (also a node in the structure view).
  await expect(page.getByRole('heading', { name: 'Review the report' })).toBeVisible({ timeout: 180_000 });
  await page.getByRole('group', { name: 'Agent view' }).getByText('Structure').click();
  await expect(page.getByLabel(/Waiting for you: the report to review/)).toBeVisible();
  await page.getByRole('tab', { name: 'Report' }).click();
  await expect(page.getByRole('heading', { name: 'Report, version 1' })).toBeVisible();
  await expectAccessible(page);

  await page.getByRole('textbox', { name: /Your note/ }).fill('Grounded in the evidence; containment done.');
  await page.getByRole('button', { name: 'Accept report' }).click();
  await expect(page.getByRole('status').getByText('Finished', { exact: true })).toBeVisible({ timeout: 60_000 });

  // The audit trail and the evidence behind the report.
  await page.getByRole('tab', { name: /Response/ }).click();
  await expect(page.getByRole('row', { name: /Disable account.*Rejected.*Reset the password/ })).toBeVisible();
  await expectAccessible(page);
  await page.getByRole('tab', { name: 'Evidence' }).click();
  await expect(page.getByRole('heading', { name: 'Findings' })).toBeVisible();
  await expectAccessible(page);
});
