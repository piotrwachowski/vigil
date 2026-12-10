import { defineConfig } from '@hey-api/openapi-ts';

// The typed API client, generated from the reviewed contract (docs/api/openapi.json, OpenAPI 3.2).
// Regenerate with `npm run api:generate`; `npm run api:check` (quality gate) fails when it is stale.
export default defineConfig({
  input: '../../docs/api/openapi.json',
  output: { path: process.env.VIGIL_API_CLIENT_OUT ?? 'src/api/generated' },
  plugins: ['@hey-api/client-fetch', '@hey-api/typescript', '@hey-api/sdk'],
});
