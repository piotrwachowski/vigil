// Fails when src/api/generated differs from what docs/api/openapi.json generates (the client is stale).
import { execSync } from 'node:child_process';
import { mkdtempSync, readdirSync, readFileSync, rmSync, statSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, relative } from 'node:path';

const committed = 'src/api/generated';
const fresh = mkdtempSync(join(tmpdir(), 'vigil-api-client-'));

function files(root) {
  return readdirSync(root).flatMap((name) => {
    const path = join(root, name);
    return statSync(path).isDirectory() ? files(path) : [path];
  });
}

try {
  execSync('npx openapi-ts', { stdio: 'ignore', env: { ...process.env, VIGIL_API_CLIENT_OUT: fresh } });
  const expected = files(fresh).map((path) => relative(fresh, path)).sort();
  const actual = files(committed).map((path) => relative(committed, path)).sort();
  const stale = expected.filter((name) => !actual.includes(name) || readFileSync(join(fresh, name), 'utf8') !== readFileSync(join(committed, name), 'utf8'));
  const extra = actual.filter((name) => !expected.includes(name));
  if (stale.length > 0 || extra.length > 0) {
    console.error(`The API client is stale (${[...stale, ...extra].join(', ')}). Run: npm run api:generate`);
    process.exit(1);
  }
  console.log(`API client up to date (${expected.length} files).`);
} finally {
  rmSync(fresh, { recursive: true, force: true });
}
