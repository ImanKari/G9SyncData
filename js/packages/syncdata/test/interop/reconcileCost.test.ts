/// <reference types="node" />
// ADR-0091 (1.5.33): repair or download is the device's call on its own measured costs, for the WHOLE subscription, and the bar moves
// inside a repair group's one transaction. A field report: 145,542 rows repaired key by key on a tablet in 11 minutes, no table reaching
// the 100,000-row per-table threshold, the bar flat for minutes. The twin of
// tests/G9SyncData.IntegrationTests/Recovery/ReconcileCostTests.cs, against the real .NET sample server (25,000 pots a site).
import { existsSync, mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { describe, expect, it } from 'vitest';
import { G9SyncParameters } from '../../src/abstractions/parameters.js';
import { G9SyncEngine } from '../../src/client/engine.js';
import { G9EReconcileStep } from '../../src/client/progress.js';
import { G9ESyncOutcome } from '../../src/client/runs.js';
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

const POTS = 25000;
const LOST = 5000; // 20 %: under the server's 30 % hand-over share, past the 2,000-row floor
const LOSE_ROWS = [
  { sql: 'UPDATE g9_ctx SET applying = 1 WHERE id = 1', params: [] },
  { sql: "DELETE FROM g9_rows WHERE pk IN (SELECT Id FROM Pot WHERE Code > 'P020000')", params: [] },
  { sql: "DELETE FROM Pot WHERE Code > 'P020000'", params: [] },
  { sql: 'UPDATE g9_ctx SET applying = 0 WHERE id = 1', params: [] },
];

describe.skipIf(skip !== null)('reconcile: repair or download, and progress inside a group (ADR-0091)', () => {
  it('a device with slow repairs downloads; one with cheap repairs repairs and reports rows inside the group', async () => {
    const server: SampleServer = await startServer();
    const folder = mkdtempSync(join(tmpdir(), 'g9sync-js-cost-'));
    const driver = nodeSqliteDriver();
    const opened: { engine: G9SyncEngine; store: G9SqliteSyncStore; transport: G9FaultInjectingTransport; close: () => Promise<void> }[] = [];
    try {
      const open = async (name: string) => {
        const path = join(folder, name + '.db');
        const store = new G9SqliteSyncStore({ driver, databasePath: path });
        const transport = new G9FaultInjectingTransport(
          new G9SignalRSyncTransport({ url: server.hubUrl, protocol: G9ESyncHubProtocol.MessagePack, client: { transport: 'websockets', logLevel: 'warning' } }),
        );
        const engine = new G9SyncEngine(store, transport, sampleModel(), { appVersion: 'cost-' + name, pullOnChangesAvailable: false, progressMaxHz: 100000 });
        await engine.initialize();
        const session = await driver.open({ path, create: true });
        const device = { engine, store, transport, close: () => driver.close(session) };
        opened.push(device);
        const count = async (): Promise<number> => (await driver.run(session, [{ sql: 'SELECT count(*) FROM Pot', params: [] }]))[0]!.rows[0]![0] as number;
        const lose = () => driver.run(session, LOSE_ROWS);
        const exec = (sql: string) => driver.run(session, [{ sql, params: [] }]);
        return { ...device, count, lose, exec };
      };
      const siteOf = async (engine: G9SyncEngine): Promise<void> => {
        await engine.subscribe('sites', null, null);
        expect((await engine.sync()).outcome).toBe(G9ESyncOutcome.Succeeded);
      };

      // 1. Slow repairs (50 ms a row measured): 5,000 rows ≈ 250 s against ≈ 15 s to download 25,000 - the subscription is downloaded.
      const slow = await open('slow');
      await siteOf(slow.engine);
      const siteId = (await psql(server, `SELECT "Id" FROM farm."Site" ORDER BY "Name" LIMIT 1`)).trim();
      await slow.engine.subscribe('site-pots', new G9SyncParameters().setGuid('SiteId', siteId), null);
      expect((await slow.engine.sync()).outcome).toBe(G9ESyncOutcome.Succeeded);
      expect(await slow.count()).toBe(POTS);
      // ADR-0093 (1.5.35): a 25,000-row pull is a bulk run and teaches the rates; the old per-row keys are not written.
      const learned = await slow.store.getPhaseStatistics();
      expect(Object.keys(learned)).toEqual(expect.arrayContaining(['DownloadFixedMs', 'ApplyFixedMs', 'DownloadRatePerKRow', 'ApplyRatePerKRow']));
      expect(learned.DownloadPerKRow).toBeUndefined();
      expect(learned.ApplyPerKRow).toBeUndefined();
      await slow.store.recordPhaseStatistics({ ReconcileFetchPerKRow: 50000 });
      await slow.lose();
      expect(await slow.count()).toBe(POTS - LOST);
      let fetches = slow.transport.callCount(G9ETransportOperation.FetchRows);
      const downloaded = await slow.engine.sync({ forceReconcile: true, subscriptions: ['site-pots'] });
      expect(downloaded.outcome).toBe(G9ESyncOutcome.Succeeded);
      expect(slow.transport.callCount(G9ETransportOperation.FetchRows)).toBe(fetches);
      expect(downloaded.downloaded).toBeGreaterThanOrEqual(POTS);
      expect(await slow.count()).toBe(POTS);

      // A by-key fetch of reverted rows (ADR-0090) teaches what a repaired row costs, as a repair does (1.5.35).
      await slow.exec("UPDATE g9_rows SET server_ver = -1 WHERE pk IN (SELECT Id FROM Pot WHERE Code > 'P022000')");
      fetches = slow.transport.callCount(G9ETransportOperation.FetchRows);
      const reverted = await slow.engine.sync({ push: false });
      expect(reverted.outcome).toBe(G9ESyncOutcome.Succeeded);
      expect(slow.transport.callCount(G9ETransportOperation.FetchRows)).toBeGreaterThan(fetches);
      expect(reverted.changes.upserts).toBe(3000);
      expect((await slow.store.getPhaseStatistics()).ReconcileFetchPerKRow).toBeLessThan(50000 * 0.71);

      // 2. Cheap repairs (0.01 ms a row): repaired key by key, and Applying reports rows inside the group's one transaction.
      const cheap = await open('cheap');
      await siteOf(cheap.engine);
      await cheap.engine.subscribe('site-pots', new G9SyncParameters().setGuid('SiteId', siteId), null);
      expect((await cheap.engine.sync()).outcome).toBe(G9ESyncOutcome.Succeeded);
      await cheap.store.recordPhaseStatistics({ ReconcileFetchPerKRow: 10 });
      await cheap.lose();
      fetches = cheap.transport.callCount(G9ETransportOperation.FetchRows);
      const inside = new Set<number>();
      const repaired = await cheap.engine.sync({
        forceReconcile: true,
        subscriptions: ['site-pots'],
        progress: (p) => {
          if (p.reconcileStep === G9EReconcileStep.Applying && p.rowsDone > 0 && p.rowsDone < LOST) inside.add(p.rowsDone);
        },
      });
      expect(repaired.outcome).toBe(G9ESyncOutcome.Succeeded);
      expect(cheap.transport.callCount(G9ETransportOperation.FetchRows)).toBeGreaterThan(fetches);
      expect(repaired.downloaded).toBe(0);
      expect(repaired.changes.upserts).toBe(LOST);
      expect(await cheap.count()).toBe(POTS);
      expect(inside.size).toBeGreaterThan(0);
    } finally {
      for (const d of opened) {
        await d.close();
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
