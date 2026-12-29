/// <reference types="node" />
// 1.9.0: the host's own headers and query values go with every connect, a reconnect's too. A real HTTP server reads the upgrade request.
import { createServer } from 'node:http';
import type { AddressInfo } from 'node:net';
import { afterEach, describe, expect, it } from 'vitest';
import { G9SignalRSyncTransport } from '../src/signalr/transport.js';

const closers: (() => Promise<void>)[] = [];
afterEach(async () => {
  for (const close of closers.splice(0)) await close();
});

describe('headers and query values of the host', () => {
  it('reach the server with the upgrade request of every connection', async () => {
    const seen: { url: string; platform: unknown }[] = [];
    let second: () => void = () => undefined;
    const twice = new Promise<void>((resolve) => (second = resolve));
    const server = createServer((_, response) => response.writeHead(404).end());
    server.on('upgrade', (request, socket) => {
      seen.push({ url: request.url ?? '', platform: request.headers['x-app-platform'] });
      socket.destroy(); // the connect fails and is tried again: the next connection carries them too
      if (seen.length === 2) second();
    });
    await new Promise<void>((resolve) => server.listen(0, '127.0.0.1', resolve));
    closers.push(() => new Promise((resolve) => server.close(() => resolve())));
    const transport = new G9SignalRSyncTransport({
      url: `http://127.0.0.1:${(server.address() as AddressInfo).port}/g9sync?tenant=1`,
      headers: { 'X-App-Platform': 'android' },
      query: { platform: 'an droid&', empty: '' },
      client: { transport: 'websockets', skipNegotiation: true, logLevel: 'none', reconnectPolicy: { nextRetryDelayInMilliseconds: () => 10 } },
    });
    closers.push(() => transport.dispose());
    void transport.connect().catch(() => undefined);
    await twice;
    for (const s of seen.slice(0, 2)) {
      expect(s.platform).toBe('android');
      expect(s.url).toMatch(/^\/g9sync\?tenant=1&platform=an%20droid%26&empty=/);
    }
  });

  it('a transport without them asks for exactly its URL', () => {
    let url = '';
    new G9SignalRSyncTransport({
      url: 'https://sync.example/g9sync',
      createClient: (o) => {
        url = o.url;
        expect(o.headers).toBeUndefined();
        return { connection: {}, on: () => undefined } as never;
      },
    });
    expect(url).toBe('https://sync.example/g9sync');
  });
});
