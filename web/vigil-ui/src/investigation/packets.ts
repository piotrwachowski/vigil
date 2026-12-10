import type { ContextPacketResponse, EventEnvelope } from '@/api/generated';
import { objectOf } from './queries';

/** A context packet as the event log announced it (CONTEXT_TRANSFERRED): enough to list and verify it. */
export type PacketSummary = {
  packetId: string;
  agent: string;
  requestedBy: string;
  estimatedTokens: number;
  /** The SHA-256 the event log recorded when the packet was sent. */
  sha256: string;
  sources: number;
  seq: number;
  at: string;
};

const str = (p: unknown, name: string): string => {
  const value = (p as Record<string, unknown> | null)?.[name];
  return typeof value === 'string' ? value : typeof value === 'number' ? String(value) : '';
};

/** Every context packet of an investigation, in the order they were sent. */
export function packetsOf(events: readonly EventEnvelope[]): PacketSummary[] {
  return events
    .filter((e) => e.type === 'CONTEXT_TRANSFERRED')
    .map((e) => {
      const p = e.payload as Record<string, unknown> | null;
      return {
        packetId: str(p, 'packetId'),
        agent: str(p, 'agent'),
        requestedBy: str(p, 'requestedBy'),
        estimatedTokens: Number(str(p, 'estimatedTokens') || 0),
        sha256: str(p, 'sha256'),
        sources: Array.isArray(p?.sources) ? p.sources.length : 0,
        seq: e.seq,
        at: e.occurredAt,
      };
    })
    .filter((packet) => packet.packetId !== '');
}

/**
 * One stored packet and the agent's previous one (the diff base over time). Packet ids contain slashes
 * (`<workflow>/ctx-n`), served by a catch-all route, so each segment is encoded on its own.
 */
export async function fetchPacket(investigationId: string, packetId: string, fetchImpl: typeof fetch = fetch): Promise<ContextPacketResponse> {
  const path = packetId.split('/').map(encodeURIComponent).join('/');
  const response = await fetchImpl(`/api/investigations/${encodeURIComponent(investigationId)}/context/${path}`, { headers: { Accept: 'application/json' } });
  const data = response.ok && (response.headers.get('Content-Type') ?? '').includes('json') ? await response.json() : undefined;
  return objectOf<ContextPacketResponse>({ data, error: response.ok ? undefined : response.status }, `Context packet ${packetId}`);
}

/** SHA-256 of the text as UTF-8, lowercase hex: how the context broker hashes a packet (Evidence.Hash). */
export async function sha256Hex(text: string): Promise<string> {
  const digest = await crypto.subtle.digest('SHA-256', new TextEncoder().encode(text));
  return Array.from(new Uint8Array(digest), (b) => b.toString(16).padStart(2, '0')).join('');
}

export type Integrity = 'verified' | 'changed-since-stored' | 'differs-from-log';

/**
 * Tamper-evidence: the packet's text must hash to the SHA-256 stored with it and to the one the event log recorded
 * when it was sent.
 */
export async function verifyPacket(text: string, storedSha256: string, loggedSha256: string): Promise<Integrity> {
  const actual = await sha256Hex(text);
  if (actual !== storedSha256) return 'changed-since-stored';
  if (actual !== loggedSha256) return 'differs-from-log';
  return 'verified';
}
