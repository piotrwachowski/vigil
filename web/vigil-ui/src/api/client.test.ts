import { describe, expect, it } from 'vitest';
import { createClient } from './generated/client';
import { createInvestigation, decideAction, getInvestigation } from './generated/sdk.gen';
import type { CreateInvestigationRequest, InvestigationProjection } from './generated/types.gen';

// The generated client (from docs/api/openapi.json) compiles under the UI's strict TypeScript settings (npm run build)
// and talks to the API's routes; these tests pin the routes, methods and bodies it produces.

type Call = { method: string; url: string; body: unknown };

function fakeApi(responses: Record<string, unknown>) {
  const calls: Call[] = [];
  const fetch = async (input: RequestInfo | URL, init?: RequestInit): Promise<Response> => {
    const request = input instanceof Request ? input : new Request(input, init);
    const url = new URL(request.url);
    const text = await request.text();
    calls.push({ method: request.method, url: url.pathname, body: text ? JSON.parse(text) : undefined });
    const body = responses[`${request.method} ${url.pathname}`];
    return new Response(JSON.stringify(body ?? {}), {
      status: body === undefined ? 404 : request.method === 'POST' && url.pathname === '/api/investigations' ? 201 : 200,
      headers: { 'Content-Type': 'application/json' },
    });
  };
  return { client: createClient({ baseUrl: 'http://vigil.test', fetch }), calls };
}

describe('generated API client', () => {
  it('creates an investigation with a typed body', async () => {
    const { client, calls } = fakeApi({ 'POST /api/investigations': { investigationId: 'inv-1', status: 'Open' } });
    const request: CreateInvestigationRequest = { scenario: 'suspicious-laptop', alert: 'EDR alert', id: 'inv-1' };

    const { data } = await createInvestigation({ client, body: request });

    expect(data).toEqual({ investigationId: 'inv-1', status: 'Open' });
    expect(calls).toEqual([{ method: 'POST', url: '/api/investigations', body: request }]);
  });

  it('reads the workspace read model and posts a decision to the action route', async () => {
    const projection: Partial<InvestigationProjection> = { id: 'inv-1', status: 'awaiting_approval', lastSeq: 42 };
    const { client, calls } = fakeApi({
      'GET /api/investigations/inv-1': projection,
      'POST /api/investigations/inv-1/actions/action-1/decision': { decisionId: 'decision-1', subject: 'action-1', outcome: 'Approved' },
    });

    const workspace = await getInvestigation({ client, path: { id: 'inv-1' } });
    const receipt = await decideAction({ client, path: { id: 'inv-1', actionId: 'action-1' }, body: { decision: 'approve', reason: 'Contain it.' } });

    expect(workspace.data?.status).toBe('awaiting_approval');
    expect(receipt.data?.decisionId).toBe('decision-1');
    expect(calls.map((call) => `${call.method} ${call.url}`)).toEqual([
      'GET /api/investigations/inv-1',
      'POST /api/investigations/inv-1/actions/action-1/decision',
    ]);
  });
});
