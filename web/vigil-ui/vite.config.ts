import { fileURLToPath, URL } from 'node:url';
import tailwindcss from '@tailwindcss/vite';
import react from '@vitejs/plugin-react';
import { playwright } from '@vitest/browser-playwright';
import { msw } from 'msw/vite';
import { defineConfig } from 'vitest/config';

// The AppHost injects the API's endpoints (WithReference(api)) as API_HTTPS / API_HTTP.
const apiTarget = process.env.API_HTTPS ?? process.env.API_HTTP;

// No page may frame the UI, so a hidden frame cannot trick an analyst into approving, accepting or curating (CSP
// frame-ancestors, with X-Frame-Options for older browsers).
// The built UI gets the same from the API. Not in Vitest's test mode: browser tests run inside an iframe.
const frameHeaders = {
  'Content-Security-Policy': "frame-ancestors 'none'",
  'X-Frame-Options': 'DENY',
};

export default defineConfig(({ mode }) => ({
  plugins: [react(), tailwindcss()],
  resolve: {
    alias: { '@': fileURLToPath(new URL('./src', import.meta.url)) },
  },
  preview: {
    headers: frameHeaders,
  },
  server: {
    headers: mode === 'test' ? undefined : frameHeaders,
    // Tests and the dev-only preview read the recorded runs in tests/Vigil.Api.Tests/Recordings.
    fs: { allow: ['../..'] },
    proxy: apiTarget
      ? {
          '/api': { target: apiTarget, changeOrigin: true, secure: false },
        }
      : undefined,
  },
  test: {
    projects: [
      {
        extends: true,
        test: {
          name: 'unit',
          include: ['src/**/*.test.ts'],
          environment: 'node',
          // CSS is stubbed in tests, except the theme tokens, whose contrast src/theme.test.ts asserts.
          css: { include: [/src\/index\.css/] },
        },
      },
      {
        extends: true,
        // Serves MSW's service worker to the test browser only (never part of a build).
        plugins: [msw({ mode: 'worker-only' })],
        test: {
          name: 'browser',
          include: ['src/**/*.browser.test.tsx'],
          setupFiles: ['src/test/browser-setup.ts'],
          css: true,
          browser: {
            enabled: true,
            headless: true,
            // Reduced motion: no transitions, so axe measures settled colours (as users who ask for it see them).
            provider: playwright({ contextOptions: { reducedMotion: 'reduce' } }),
            instances: [{ browser: 'chromium', viewport: { width: 1440, height: 900 } }],
          },
        },
      },
    ],
  },
}));
