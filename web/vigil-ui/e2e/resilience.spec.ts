import { expect, test } from '@playwright/test';
import { aspireResource, createInvestigation } from './support';

// Resilience, end to end: the worker is stopped mid-investigation. The workspace tells the analyst that the
// agents have gone quiet, and when the worker is back the investigation continues on the same page, without a reload.
test('a stalled investigation is shown, then continues after the worker restarts, without a page reload', async ({ page }) => {
  const id = await createInvestigation(page);
  await page.goto(`/investigations/${id}`);
  // A marker on the page: a reload would wipe it (in-app navigation and history updates do not).
  await page.evaluate(() => ((window as unknown as { vigilMarker: boolean }).vigilMarker = true));

  // Wait until the specialists are at work, then take the worker away.
  const tree = page.getByRole('table', { name: 'Agents' });
  await expect(tree.getByRole('row', { name: /Identity/ })).toBeVisible({ timeout: 60_000 });
  aspireResource('worker', 'stop');
  try {
    await expect(page.getByText(/No agent activity for \d+ seconds/)).toBeVisible({ timeout: 120_000 });
    await expect(page.getByText('Live')).toBeVisible(); // the stream itself stays up (heartbeats)
  } finally {
    aspireResource('worker', 'start');
  }

  // Durable execution resumes where it stopped; the page follows without a reload.
  const waiting = page.getByRole('list', { name: 'Waiting for you' });
  await expect(waiting.getByRole('heading', { name: /Isolate host LAPTOP-7/ })).toBeVisible({ timeout: 240_000 });
  await expect(page.getByText(/No agent activity for/)).toBeHidden();
  expect(await page.evaluate(() => (window as unknown as { vigilMarker?: boolean }).vigilMarker)).toBe(true);
});
