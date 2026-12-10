import { expect, test } from '@playwright/test';
import { attendUntilClosed, createInvestigation, expectAccessible } from './support';

// End to end against Aspire, scripted models: replay a completed investigation step by step and through its
// key frames: delegation, parallel fan-out, conflict, the report (synthesis) and the human decision. A link to a step
// opens that step.
test('a completed investigation replays step by step through its key frames', async ({ page }) => {
  const id = await createInvestigation(page, 'contradictory-signals');
  await attendUntilClosed(page, id);

  await page.goto(`/investigations/${id}/replay`);
  const replay = page.getByRole('group', { name: 'Replay' });
  await expect(replay.getByText(/Step 1 of \d+/)).toBeVisible();
  await expectAccessible(page);

  // Step by step.
  for (let step = 2; step <= 6; step++) {
    await replay.getByRole('button', { name: 'Next step' }).click();
    await expect(replay.getByText(new RegExp(`Step ${step} of`))).toBeVisible();
  }

  const moments = page.getByRole('list', { name: 'Key moments' });
  const tree = page.getByRole('table', { name: 'Agents' });

  // Delegation: the manager hands a task to a specialist, who appears in the tree.
  const delegation = moments.getByRole('button', { name: /^SOC manager asked / }).first();
  const delegate = /asked (.+)$/.exec((await delegation.textContent()) ?? '')![1];
  await delegation.click();
  await expect(tree.getByRole('row', { name: new RegExp(delegate) }).first()).toBeVisible();

  // Parallel fan-out: two or more specialists at work at the same time.
  await moments.getByRole('button', { name: /specialists working in parallel/ }).click();
  await expect.poll(() => tree.getByRole('img', { name: 'Working' }).count()).toBeGreaterThanOrEqual(2);

  // Conflict: two findings contradict each other; the timeline says who disagrees about what.
  await moments.getByRole('button', { name: /^Conflict: .* disagree$/ }).click();
  await page.getByRole('tab', { name: 'Timeline' }).click();
  await expect(page.getByRole('list', { name: 'Timeline' }).getByText(/disagree/).last()).toBeVisible();
  await expectAccessible(page);

  // Synthesis: the SOC manager wrote the report and asked the analyst to review it.
  await moments.getByRole('button', { name: /^Report written/ }).click();
  await expect(page.getByRole('heading', { name: 'Review the report' })).toBeVisible();

  // Human decision: the analyst accepted the report (audited, with the actor).
  const decision = moments.getByRole('button', { name: /accept report-1$/ });
  await decision.click();
  await expect(page.getByRole('list', { name: 'Timeline' }).getByText(/accepted report-1/)).toBeVisible();
  await expect(page.getByText('Nothing needs you')).toBeVisible();

  // A link to this step opens this step.
  const step = (await replay.getByText(/Step \d+ of \d+/).textContent())!.match(/Step \d+ of \d+/)![0];
  expect(page.url()).toMatch(/[?&]seq=\d+/);
  await page.reload();
  await expect(page.getByRole('group', { name: 'Replay' }).getByText(new RegExp(step))).toBeVisible();
});
