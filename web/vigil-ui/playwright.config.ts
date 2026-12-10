import { defineConfig, devices } from '@playwright/test';

/**
 * End-to-end tests against the whole stack under Aspire, scripted models (scripts/e2e-ui.ps1 starts it and sets
 * VIGIL_UI_URL). They run one at a time: the resilience test stops and restarts the shared worker.
 */
export default defineConfig({
  testDir: 'e2e',
  fullyParallel: false,
  workers: 1,
  retries: 0,
  timeout: 6 * 60_000,
  expect: { timeout: 15_000 },
  reporter: [['list']],
  use: {
    baseURL: process.env.VIGIL_UI_URL ?? 'http://localhost:5173',
    trace: 'retain-on-failure',
    screenshot: 'only-on-failure',
    // Reduced motion: no transitions, so accessibility checks measure settled colours.
    contextOptions: { reducedMotion: 'reduce' },
  },
  projects: [{ name: 'chromium', use: { ...devices['Desktop Chrome'], viewport: { width: 1440, height: 900 } } }],
});
