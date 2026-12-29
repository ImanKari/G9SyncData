import { afterEach, describe, expect, it } from 'vitest';
import type { G9SignalRNative } from '@g9tm/signalr-supernetcore-lynx';
import { createLynxSyncTransport } from '../src/transport.js';

// 1.9.0: the headers a host names - on the transport, its `client` or its `lynx` options - are handed to the native module with EVERY
// socket it opens (Android: OkHttp's request, iOS: the NSURLSession request), so they are on the upgrade request of a reconnect too.
const transports: { dispose(): Promise<void> }[] = [];
afterEach(async () => {
  for (const t of transports.splice(0)) await t.dispose();
});

function nativeThatFails(opened: { url: string; headers: Record<string, string> }[], third: () => void): G9SignalRNative {
  return new Proxy({} as Record<string, unknown>, {
    get: (_, name) => {
      if (name === 'then') return undefined;
      if (name !== 'wsOpen') return async () => undefined;
      return async (_id: string, url: string, _protocols: string[], headers: Record<string, string>) => {
        opened.push({ url, headers });
        if (opened.length === 3) third();
        throw new Error('no network');
      };
    },
  }) as unknown as G9SignalRNative;
}

describe('createLynxSyncTransport', () => {
  it('gives the native socket the host’s headers from all three places, on every attempt', async () => {
    const opened: { url: string; headers: Record<string, string> }[] = [];
    let third: () => void = () => undefined;
    const enough = new Promise<void>((resolve) => (third = resolve));
    const transport = createLynxSyncTransport({
      url: 'https://sync.example/g9sync',
      headers: { 'X-App-Platform': 'android', 'X-A': 'transport' },
      query: { build: '7' },
      client: { headers: { 'X-B': 'client' }, logLevel: 'none', reconnectPolicy: { nextRetryDelayInMilliseconds: () => 5 } },
      lynx: { headers: { 'X-A': 'lynx' }, native: nativeThatFails(opened, third) },
    });
    transports.push(transport);
    void transport.connect().catch(() => undefined);
    await enough;
    for (const o of opened) {
      expect(o.headers).toMatchObject({ 'X-App-Platform': 'android', 'X-A': 'lynx', 'X-B': 'client' });
      expect(o.url).toContain('build=7');
    }
  });
});
