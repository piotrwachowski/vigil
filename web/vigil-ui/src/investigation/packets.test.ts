import { describe, expect, it } from 'vitest';
import { loadRecording, recordingNames } from '@/test/recordings';
import { fetchPacket, packetsOf, sha256Hex, verifyPacket } from './packets';

// Tamper-evidence: the browser recomputes a packet's hash exactly as the context broker does.

describe('packet integrity', () => {
  it('hashes UTF-8 text like the backend (SHA-256, lowercase hex)', async () => {
    // Reference values from Node's crypto: createHash('sha256').update(text, 'utf8').digest('hex').
    const expected: [string, string][] = [
      ['', 'e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855'],
      ['<context-data>\n<artifact ref="x">LAPTOP-7 → 203.0.113.7</artifact>\n</context-data>\n', '22e36b8a2b3ca3631e54e23b9add3aa30229e397b2b1ebe82ea97e9ade9f6a90'],
      ['ąęłńóśźż ✓', '40e0d02957349132ea731710a825a244173db5b171992e2c591a4d60ef9d69c7'],
    ];
    for (const [text, hash] of expected) {
      expect(await sha256Hex(text)).toBe(hash);
    }
  });

  it('verifies an untouched packet and flags any change', async () => {
    const text = '<task>Assess LAPTOP-7</task>\n';
    const hash = await sha256Hex(text);
    expect(await verifyPacket(text, hash, hash)).toBe('verified');
    expect(await verifyPacket(text.replace('7', '8'), hash, hash)).toBe('changed-since-stored');
    expect(await verifyPacket(text, hash, '0'.repeat(64))).toBe('differs-from-log');
  });

  it('lists every packet the recorded runs sent, with its logged hash and size', () => {
    for (const name of recordingNames) {
      const packets = packetsOf(loadRecording(name).events);
      expect(packets.length, name).toBeGreaterThan(5);
      for (const p of packets) {
        expect(p.packetId).toMatch(/\/ctx-\d+$/);
        expect(p.sha256).toMatch(/^[0-9a-f]{64}$/);
        expect(p.estimatedTokens).toBeGreaterThan(0);
      }
    }
  });

  it('requests packet ids with slashes segment by segment', async () => {
    let url = '';
    const fake = (async (input: RequestInfo | URL) => {
      url = String(input);
      return new Response(JSON.stringify({ packet: { id: 'a' }, previousPacketId: null }), { headers: { 'Content-Type': 'application/json' } });
    }) as typeof fetch;
    await fetchPacket('inv 1', 'inv 1/identity-1/ctx-2', fake);
    expect(url).toBe('/api/investigations/inv%201/context/inv%201/identity-1/ctx-2');
  });
});
