/// <reference types="node" />
// A database created a moment ago has nothing to refetch: the first sync of a fresh store is one plan and one download, no
// reconciliation and no fetch. The twin of tests/G9SyncData.IntegrationTests/FreshDatabaseFirstSyncTests.cs (LES-0100), against the
// real .NET sample server. Also pins the two app-side choices that DO cost a reconciliation on a fresh store, so that a field report
// of "a refetch on a new database" can be read against them: `adoptExistingRows` (one extra reconciliation round trip per
// subscription, rows still downloaded once) and `refetchRows` after the download (the rows come again).
import { existsSync, mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { describe, expect, it } from 'vitest';
import { G9SyncParameters } from '../../src/abstractions/parameters.js';
import { G9SyncEngine } from '../../src/client/engine.js';
import { G9ESyncOutcome, type G9SubscriptionOptions } from '../../src/client/runs.js';
import { nodeSqliteDriver, useNodeBrotli } from '../../src/node/index.js';
import { G9ESyncHubProtocol, G9SignalRSyncTransport } from '../../src/signalr/transport.js';
import { G9SqliteSyncStore } from '../../src/sqlite/store.js';
import { G9ETransportOperation, G9FaultInjectingTransport } from '../../src/testing/index.js';
import { postgresAvailable, run, startServer, testServer, type SampleServer } from './harness.js';
import { sampleModel } from './scenario.js';

useNodeBrotli();
const skip = await postgresAvailable();

async function psql(server: SampleServer, sql: string): Promise<string> {
  const parts = testServer();
  const psqlPath = process.env.G9SYNC_PSQL || (existsSync('D:\\Apps\\pgsql\\bin\\psql.exe') ? 'D:\\Apps\\pgsql\\bin\\psql.exe' : 'psql');
  return run(psqlPath, ['-h', parts.host ?? 'localhost', '-p', parts.port ?? '5432', '-U', parts.username ?? 'postgres', '-d', server.database, '-v', 'ON_ERROR_STOP=1', '-At', '-c', sql], {
    env: { ...process.env, PGPASSWORD: parts.password ?? process.env.PGPASSWORD ?? '' },
  });
}

const OPS = [G9ETransportOperation.PlanPull, G9ETransportOperation.Pull, G9ETransportOperation.Reconcile, G9ETransportOperation.FetchRows] as const;

describe.skipIf(skip !== null)('a fresh database (LES-0100)', () => {
  it('syncs once with no reconciliation or fetch; adoptExistingRows and refetchRows are the app-side choices that add one', async () => {
    const server: SampleServer = await startServer();
    const folder = mkdtempSync(join(tmpdir(), 'g9sync-js-fresh-'));
    const opened: { engine: G9SyncEngine; store: G9SqliteSyncStore; transport: G9FaultInjectingTransport }[] = [];
    try {
      const open = async (name: string) => {
        const store = new G9SqliteSyncStore({ driver: nodeSqliteDriver(), databasePath: join(folder, name + '.db') });
        const transport = new G9FaultInjectingTransport(
          new G9SignalRSyncTransport({ url: server.hubUrl, protocol: G9ESyncHubProtocol.MessagePack, client: { transport: 'websockets', logLevel: 'warning' } }),
        );
        const engine = new G9SyncEngine(store, transport, sampleModel(), { appVersion: 'fresh-' + name, pullOnChangesAvailable: false });
        await engine.initialize();
        const device = { engine, store, transport };
        opened.push(device);
        return device;
      };
      const calls = (transport: G9FaultInjectingTransport): number[] => OPS.map((op) => transport.callCount(op));
      const since = (transport: G9FaultInjectingTransport, before: number[]) => {
        const now = calls(transport);
        return { plan: now[0]! - before[0]!, pull: now[1]! - before[1]!, reconcile: now[2]! - before[2]!, fetch: now[3]! - before[3]! };
      };
      const subscribeAll = async (engine: G9SyncEngine, site: string, options?: G9SubscriptionOptions) => {
        await engine.subscribe('sites', null, options ?? null);
        await engine.subscribe('site-pots', new G9SyncParameters().setGuid('SiteId', site), options ?? null);
      };
      const site = (await psql(server, `SELECT "Id" FROM farm."Site" ORDER BY "Name" LIMIT 1`)).trim();
      expect(site.length).toBe(36);

      // 1. The default: one plan, one pull, nothing else; the next sync is a delta with nothing in it.
      const fresh = await open('fresh');
      await subscribeAll(fresh.engine, site);
      let before = calls(fresh.transport);
      const first = await fresh.engine.sync();
      expect(first.outcome).toBe(G9ESyncOutcome.Succeeded);
      expect(first.downloaded).toBeGreaterThan(1000);
      expect(since(fresh.transport, before)).toEqual({ plan: 1, pull: 1, reconcile: 0, fetch: 0 });
      before = calls(fresh.transport);
      const second = await fresh.engine.sync();
      expect(second.downloaded).toBe(0);
      expect(since(fresh.transport, before).reconcile).toBe(0);

      // 2. adoptExistingRows on an empty store: a reconciliation per subscription, but the rows still come once (the server hands the
      // large one over to the pull; the small one is fetched instead of pulled).
      const adopted = await open('adopted');
      await subscribeAll(adopted.engine, site, { adoptExistingRows: true });
      before = calls(adopted.transport);
      const adoptRun = await adopted.engine.sync();
      expect(adoptRun.outcome).toBe(G9ESyncOutcome.Succeeded);
      const adoptCalls = since(adopted.transport, before);
      expect(adoptCalls.reconcile).toBe(2);
      expect(adoptRun.changes.upserts).toBe(first.changes.upserts);

      // 3. refetchRows after the download (an app-side "served columns changed" refetch): the rows come again.
      const marked = await fresh.engine.refetchRows('Pot');
      expect(marked).toBeGreaterThan(1000);
      before = calls(fresh.transport);
      const refetch = await fresh.engine.sync();
      expect(refetch.outcome).toBe(G9ESyncOutcome.Succeeded);
      // By key since 1.6.0 (ADR-0102), in requests of 2,000 keys; no comparison.
      expect(since(fresh.transport, before)).toEqual({ plan: 1, pull: 1, reconcile: 0, fetch: Math.ceil(marked / 2000) });
      expect(refetch.downloaded).toBeGreaterThanOrEqual(marked);
    } finally {
      for (const d of opened) {
        await d.engine.dispose();
        await d.transport.dispose();
        await d.store.dispose();
      }
      await server.stop();
      try {
        rmSync(folder, { recursive: true, force: true });
      } catch {
        // a late SQLite handle on Windows; the temp folder is disposable
      }
    }
  }, 900_000);
});
