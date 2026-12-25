/// <reference types="node" />
// ADR-0111 (1.7.0) against the real .NET sample server through a proxy that lets only so many bytes a second through: a snapshot file whose
// whole segments never arrive in time comes in smaller messages, and in whole segments again when the link recovers.
// With G9SYNC_SAMPLE_SERVER at an older server the client asks in vain, and still works on a good link.
import { mkdtempSync, rmSync } from 'node:fs';
import { connect, createServer, type AddressInfo, type Socket } from 'node:net';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { describe, expect, it } from 'vitest';
import { G9SyncParameters } from '../../src/abstractions/parameters.js';
import { G9SyncEngine } from '../../src/client/engine.js';
import { G9ESyncOutcome } from '../../src/client/runs.js';
import { nodeSnapshotFileSink, nodeSqliteDriver, useNodeBrotli } from '../../src/node/index.js';
import { G9ESyncHubProtocol, G9SignalRSyncTransport } from '../../src/signalr/transport.js';
import { G9SqliteSyncStore } from '../../src/sqlite/store.js';
import { postgresAvailable, startServer, withServerLog } from './harness.js';
import { sampleModel } from './scenario.js';

useNodeBrotli();
const skip = await postgresAvailable();
const oldServer = !!process.env.G9SYNC_SAMPLE_SERVER;

/** Everything the server sends passes at `rate.bytes` a second (0 = as it comes). */
async function slowly(target: URL, rate: { bytes: number }) {
  const sockets = new Set<Socket>();
  const server = createServer((client) => {
    const upstream = connect(Number(target.port), target.hostname);
    for (const s of [client, upstream]) {
      sockets.add(s);
      s.on('error', () => undefined);
    }
    client.on('close', () => upstream.destroy());
    upstream.on('close', () => client.destroy());
    client.pipe(upstream);
    upstream.on('data', (data: Buffer) => {
      if (rate.bytes === 0) return void client.write(data);
      upstream.pause();
      let at = 0;
      const step = (): void => {
        const size = rate.bytes === 0 ? data.length : Math.max(1, Math.floor(rate.bytes / 20));
        client.write(data.subarray(at, at + size));
        at += size;
        if (at < data.length) setTimeout(step, 50);
        else setTimeout(() => upstream.resume(), 50);
      };
      step();
    });
  });
  await new Promise<void>((resolve) => server.listen(0, '127.0.0.1', resolve));
  return {
    /** Every connection dies now, as when a phone changes its cell. */
    cut: () => {
      for (const s of sockets) s.destroy();
      sockets.clear();
    },
    url: `http://127.0.0.1:${(server.address() as AddressInfo).port}${target.pathname}`,
    close: () => {
      for (const s of sockets) s.destroy();
      server.close();
    },
  };
}

describe.skipIf(skip !== null)('a snapshot file over a slow link (ADR-0111)', () => {
  it('never arrives in whole segments, arrives in smaller messages, and in whole ones again when the link recovers', async () => {
    const server = await startServer();
    const folder = mkdtempSync(join(tmpdir(), 'g9sync-js-slow-'));
    const rate = { bytes: 0 };
    let siteId = '';
    let mayRecover = true;
    let recovery: ReturnType<typeof setTimeout> | undefined;
    const recovers = (ms: number): void => {
      clearTimeout(recovery);
      if (mayRecover) recovery = setTimeout(() => (rate.bytes = 0), ms);
    };
    const proxy = await slowly(new URL(server.hubUrl), rate);
    const device = async (name: string, adaptFileMessages: boolean, protocol: G9ESyncHubProtocol, maxRetries: number, sitesFirst = true) => {
      const driver = nodeSqliteDriver();
      const path = join(folder, name + '.db');
      const store = new G9SqliteSyncStore({ driver, databasePath: path, snapshotFiles: nodeSnapshotFileSink(join(folder, name)) });
      // The limits of a phone (30 s) at a twelfth, so the test takes seconds: a message has 2.5 s to arrive.
      const transport = new G9SignalRSyncTransport({ url: proxy.url, protocol, serverTimeoutMs: 2500, keepAliveIntervalMs: 800, client: { transport: 'websockets', logLevel: 'none' } });
      const held: string[] = [];
      const pull = transport.pull.bind(transport);
      transport.pull = (token, continuation, signal) => {
        if (continuation?.fileHeld) held.push(continuation.fileHeld);
        // An older server has to read past what it does not know, on both protocols.
        return pull(token, oldServer && continuation ? { fileHeld: 'ab:0:5000', ...continuation } : continuation, signal);
      };
      const lines: string[] = [];
      const engine = new G9SyncEngine(store, transport, sampleModel(), {
        appVersion: 'slow',
        pullOnChangesAvailable: false,
        adaptFileMessages,
        maxRetries,
        retryBaseDelayMs: 50,
        logger: { log: (_l, id, m) => void (lines.push(`${id} ${m}`), id === 20041 && (oldServer || /1638|3276/.test(m)) && recovers(oldServer ? 0 : 5000)) },
      });
      await engine.initialize();
      await engine.subscribe('sites');
      const site = async () => (await driver.run(session, [{ sql: 'SELECT Id FROM Site ORDER BY Name LIMIT 1', params: [] }]))[0]!.rows[0]![0] as string;
      const session = await driver.open({ path, create: true });
      if (sitesFirst) {
        expect((await engine.sync()).outcome).toBe(G9ESyncOutcome.Succeeded);
        siteId = await site();
      }
      await engine.subscribe('site-pots', new G9SyncParameters().setGuid('SiteId', siteId));
      const messages = lines.filter.bind(lines, (l: string) => l.startsWith('20040') || l.startsWith('20041'));
      return {
        engine,
        messages,
        held,
        lines: () => lines.filter((l) => /^(20040|20041|20013|20010|20012|20025|20026)/.test(l)),
        pots: async () => Number((await driver.run(session, [{ sql: 'SELECT count(*) FROM Pot', params: [] }]))[0]!.rows[0]![0]),
        close: async () => {
          clearTimeout(recovery); // never into the next device's slow link
          await driver.close(session);
          await engine.dispose();
          await transport.dispose();
          await store.dispose();
        },
      };
    };
    try {
      await withServerLog(server, async () => {
        // The server builds the file once; the devices below find it ready.
        const first = await device('first', true, G9ESyncHubProtocol.MessagePack, 5);
        expect((await first.engine.sync()).outcome).toBe(G9ESyncOutcome.Succeeded);
        expect(await first.pots()).toBe(25_000);
        expect(first.messages()).toEqual([]); // a good link: nothing is asked for
        await first.close();
        if (oldServer) {
          // It reads past the size the client asks for after the break, and goes on with whole segments.
          for (const protocol of [G9ESyncHubProtocol.MessagePack, G9ESyncHubProtocol.Json]) {
            const device1 = await device('old' + protocol, true, protocol, 5);
            rate.bytes = 30_000;
            const run = await device1.engine.sync();
            expect(run.error?.message ?? null).toBeNull();
            expect(await device1.pots()).toBe(25_000);
            expect(device1.messages()[0]!.slice(0, 5)).toBe('20041');
            expect((await device1.engine.sync({ forceReconcile: true })).changes.total).toBe(0);
            await device1.close();
            rate.bytes = 0;
          }
          return;
        }

        const fixed = await device('fixed', false, G9ESyncHubProtocol.MessagePack, 2);
        rate.bytes = 30_000;
        const never = await fixed.engine.sync();
        expect([never.outcome, await fixed.pots()]).toEqual([G9ESyncOutcome.Failed, 0]);
        rate.bytes = 0;
        await fixed.close();

        for (const protocol of [G9ESyncHubProtocol.MessagePack, G9ESyncHubProtocol.Json]) {
          const slow = await device('slow' + protocol, true, protocol, 5, protocol === G9ESyncHubProtocol.MessagePack); // JSON: the rows of 'sites' come in the same pull, before the file
          rate.bytes = 30_000;
          const run = await slow.engine.sync();
          expect(run.error?.message ?? null, slow.lines().join('\n')).toBeNull();
          expect(await slow.pots()).toBe(25_000);
          expect(slow.messages()[0]).toMatch(/^20041 .* 131072 bytes/);
          expect(slow.messages().some((l) => l.startsWith('20040') && l.endsWith('whole segments'))).toBe(true);
          expect((await slow.engine.sync({ forceReconcile: true })).changes.total).toBe(0); // the device holds what the server holds
          await slow.close();
          rate.bytes = 0;
        }
      });

      // ADR-0112: connections that live a third of the time a segment takes. What came of it is held, and the next one goes on behind it.
      mayRecover = false;
      if (!oldServer) {
        await withServerLog(server, async () => {
          for (const protocol of [G9ESyncHubProtocol.MessagePack, G9ESyncHubProtocol.Json]) {
            const cut = await device('cut' + protocol, true, protocol, 5);
            let cuts = 0;
            const cutting = setInterval(() => (cuts++, proxy.cut()), 2200);
            rate.bytes = 60_000;
            try {
              const run = await cut.engine.sync();
              expect(run.error?.message ?? null, cut.lines().join('\n')).toBeNull();
            } finally {
              clearInterval(cutting);
              rate.bytes = 0;
            }
            console.log(`${protocol}: ${cuts} cuts\n${cut.lines().join('\n')}`);
            expect(cuts).toBeGreaterThan(5);
            expect(cut.held.length).toBeGreaterThan(2);
            expect(await cut.pots()).toBe(25_000);
            expect((await cut.engine.sync({ forceReconcile: true })).changes.total).toBe(0);
            await cut.close();
          }
        });
      }
    } finally {
      proxy.close();
      await server.stop();
      try {
        rmSync(folder, { recursive: true, force: true });
      } catch {
        // a late SQLite handle on Windows; the temp folder is disposable
      }
    }
  }, 600_000);
});
