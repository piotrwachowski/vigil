import { afterEach, beforeAll } from 'vitest';
import { applyAppearance } from '@/app/theme';
import '@/index.css';
import { worker } from './msw';

// Component tests run in Chromium with the real stylesheet (axe checks real colours) and MSW for the API. Any /api
// request without a handler fails the test; everything else (Vite's own modules) passes through.
beforeAll(async () => {
  await worker.start({
    quiet: true,
    serviceWorker: { url: '/mockServiceWorker.js' },
    onUnhandledFrame({ frame, defaults }) {
      const request = (frame as { data?: { request?: Request } }).data?.request;
      if (request && new URL(request.url).pathname.startsWith('/api/')) defaults.error();
    },
  });
});

afterEach(() => {
  worker.resetHandlers();
  localStorage.clear();
  applyAppearance('light', 'standard');
});
