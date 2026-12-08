/// <reference types="node" />
// ADR-0090 (1.5.32): giving ONE refused row up for the server's copy costs that row, not its subscriptions. A field report measured
// `revertRejected` on one row of a large farm: it marked five subscriptions NeedsReconcile, and the sync that followed reconciled all
// five - 145,542 rows applied in 11 minutes, mostly rows the server had changed since the device's cursor, fetched key by key. Now the
// row waits at version -1 and the next pulling run fetches it BY KEY: no digest, no listing, no reconcile call, cursors untouched (the
// pull brings everything else). The twin of tests/G9SyncData.IntegrationTests/Conflicts/RevertByKeyTests.cs, against the real .NET
// sample server.
import { existsSync, mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { describe, expect, it } from 'vitest';
import { G9ESubscriptionState } from '../../src/client/storeTypes.js';
import { G9SyncParameters } from '../../src/abstractions/parameters.js';
import { G9SyncEngine } from '../../src/client/engine.js';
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

const OPS = [G9ETransportOperation.PlanPull, G9ETransportOperation.Pull, G9ETransportOperation.Reconcile, G9ETransportOperation.FetchRows] as const;

describe.skipIf(skip !== null)('revertRejected fetches the row by key (ADR-0090)', () => {
  it('brings back one refused row with one FetchRows and no reconciliation; the pull still brings the server changes', async () => {
    const server: SampleServer = await startServer();
    const folder = mkdtempSync(join(tmpdir(), 'g9sync-js-revert-'));
    const path = join(folder, 'device.db');
    const driver = nodeSqliteDriver();
    const store = new G9SqliteSyncStore({ driver, databasePath: path });
    const transport = new G9FaultInjectingTransport(
      new G9SignalRSyncTransport({ url: server.hubUrl, protocol: G9ESyncHubProtocol.MessagePack, client: { transport: 'websockets', logLevel: 'warning' } }),
    );
    const engine = new G9SyncEngine(store, transport, sampleModel(), { appVersion: 'revert-by-key', pullOnChangesAvailable: false });
    const session = await driver.open({ path, create: true });
    try {
      await engine.initialize();
      const calls = (): number[] => OPS.map((op) => transport.callCount(op));
      const since = (before: number[]) => {
        const now = calls();
        return { plan: now[0]! - before[0]!, pull: now[1]! - before[1]!, reconcile: now[2]! - before[2]!, fetch: now[3]! - before[3]! };
      };
      const one = async (sql: string, params: (string | number)[] = []) => (await driver.run(session, [{ sql, params }]))[0]!.rows[0];

      const site = (await psql(server, `SELECT "Id" FROM farm."Site" ORDER BY "Name" LIMIT 1`)).trim();
      await engine.subscribe('sites', null, null);
      await engine.subscribe('site-pots', new G9SyncParameters().setGuid('SiteId', site), null);
      expect((await engine.sync()).outcome).toBe(G9ESyncOutcome.Succeeded);

      const [pot, other] = (await psql(server, `SELECT "Id" FROM farm."Pot" WHERE "SiteId" = '${site}' ORDER BY "Id" LIMIT 2`)).trim().split(/\r?\n/);
      const serverNote = (await one('SELECT Note FROM Pot WHERE Id = ?1', [pot!]))![0];
      const serverVersion = (await one("SELECT server_ver FROM g9_rows WHERE pk = ?1", [pot!]))![0];

      // An edit the server refused: the app's write (captured, pending), then the refusal as a push would park it.
      await driver.run(session, [{ sql: "UPDATE Pot SET Note = 'refused here' WHERE Id = ?1", params: [pot!] }]);
      await driver.run(session, [
        { sql: 'UPDATE g9_rows SET rejected = 1 WHERE pk = ?1', params: [pot!] },
        { sql: "INSERT INTO g9_rejections (tid, pk, code, message, at_utc) SELECT tid, pk, 'G9S-REJ-CONSTRAINT', 'refused', 0 FROM g9_rows WHERE pk = ?1", params: [pot!] },
      ]);
      // Meanwhile the server changed another row of the same subscription: the pull, not the revert, brings it.
      await psql(server, `UPDATE farm."Pot" SET "Note" = 'changed on the server' WHERE "Id" = '${other}'`);

      expect(await engine.revertRejected('Pot', pot!)).toBe(1);
      // No subscription is sent to a reconciliation for it.
      for (const s of await engine.getSubscriptions()) expect(s.state).not.toBe(G9ESubscriptionState.NeedsReconcile);
      expect(await one('SELECT server_ver, dirty, rejected FROM g9_rows WHERE pk = ?1', [pot!])).toEqual([-1, 0, 0]);

      // The app's "take the server's copy": a run that pulls, with no subscription selected.
      let before = calls();
      const revert = await engine.sync({ push: false, subscriptions: [] });
      expect(revert.outcome).toBe(G9ESyncOutcome.Succeeded);
      const revertCalls = since(before);
      expect({ reconcile: revertCalls.reconcile, fetch: revertCalls.fetch }).toEqual({ reconcile: 0, fetch: 1 });
      expect(revert.changes.upserts).toBe(1);
      expect(await one('SELECT Note FROM Pot WHERE Id = ?1', [pot!])).toEqual([serverNote]);
      expect(await one('SELECT server_ver, dirty, rejected FROM g9_rows WHERE pk = ?1', [pot!])).toEqual([serverVersion, 0, 0]);
      expect(await one("SELECT Note FROM Pot WHERE Id = ?1", [other!])).not.toEqual(['changed on the server']);

      // Nothing left to fetch; the next ordinary sync is a delta that brings the server's change, still without a reconciliation.
      before = calls();
      const next = await engine.sync();
      expect(next.outcome).toBe(G9ESyncOutcome.Succeeded);
      expect(since(before).reconcile).toBe(0);
      expect(since(before).fetch).toBe(0);
      expect(next.downloaded).toBeGreaterThanOrEqual(1);
      expect(await one('SELECT Note FROM Pot WHERE Id = ?1', [other!])).toEqual(['changed on the server']);
    } finally {
      await driver.close(session);
      await engine.dispose();
      await transport.dispose();
      await store.dispose();
      await server.stop();
      try {
        rmSync(folder, { recursive: true, force: true });
      } catch {
        // a late SQLite handle on Windows; the temp folder is disposable
      }
    }
  }, 900_000);
});
