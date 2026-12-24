/// <reference types="node" />
// ADR-0102 (1.6.0) against the real .NET sample server: a run pulls and leaves a due comparison to the host; the comparison the host
// asks for runs after a pull, finds a row that left without a trace, and is served from the digests a cut one left; a refetch of a
// whole table comes by key in commits, a cut one goes on where it stopped.
import { existsSync, mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { describe, expect, it } from 'vitest';
import { G9SyncParameters } from '../../src/abstractions/parameters.js';
import { G9SyncEngine } from '../../src/client/engine.js';
import { G9ESyncOutcome } from '../../src/client/runs.js';
import { nodeSqliteDriver, useNodeBrotli } from '../../src/node/index.js';
import { G9ESyncHubProtocol, G9SignalRSyncTransport } from '../../src/signalr/transport.js';
import { G9SqliteSyncStore } from '../../src/sqlite/store.js';
import { G9ETransportOperation, G9FaultInjectingTransport } from '../../src/testing/index.js';
import { postgresAvailable, run, startServer, testServer, withServerLog, type SampleServer } from './harness.js';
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

describe.skipIf(skip !== null)('new data before checking (ADR-0102), against the sample server', () => {
  it('defers a due comparison, does it on request, and refetches a table by key through cuts', async () => {
    const server = await startServer();
    const folder = mkdtempSync(join(tmpdir(), 'g9sync-js-pullfirst-'));
    const path = join(folder, 'device.db');
    const driver = nodeSqliteDriver();
    const store = new G9SqliteSyncStore({ driver, databasePath: path });
    const transport = new G9FaultInjectingTransport(
      new G9SignalRSyncTransport({ url: server.hubUrl, protocol: G9ESyncHubProtocol.MessagePack, client: { transport: 'websockets', logLevel: 'warning' } }),
    );
    const engine = new G9SyncEngine(store, transport, sampleModel(), { appVersion: 'pull-first', pullOnChangesAvailable: false, deferDueReconciles: true, maxRetries: 0 });
    const session = await driver.open({ path, create: true });
    const one = async (sql: string, params: (string | number)[] = []) => (await driver.run(session, [{ sql, params }]))[0]!.rows[0]!;
    const count = (op: G9ETransportOperation): number => transport.callCount(op);
    try {
      await withServerLog(server, async () => {
        await engine.initialize();
        const [north, south] = (await psql(server, `SELECT "Id" FROM farm."Site" ORDER BY "Name" LIMIT 2`)).trim().split(/\r?\n/);
        const key = (await engine.subscribe('site-pots', new G9SyncParameters().setGuid('SiteId', north!))).key;
        expect((await engine.sync()).outcome).toBe(G9ESyncOutcome.Succeeded);
        const pots = Number((await one('SELECT count(*) FROM Pot'))[0]);
        expect(pots).toBeGreaterThan(20000);

        // ---- the clock alone
        await driver.run(session, [{ sql: 'UPDATE g9_subscriptions SET last_reconcile_utc = 1000', params: [] }]);
        const moved = (await psql(server, `SELECT "Id" FROM farm."Pot" WHERE "SiteId" = '${north}' ORDER BY "Id" LIMIT 1`)).trim();
        await psql(server, `UPDATE farm."Pot" SET "SiteId" = '${south}', "Code" = 'MOVED-1' WHERE "Id" = '${moved}'`);
        const due = await engine.sync({ push: false });
        expect(count(G9ETransportOperation.Reconcile)).toBe(0);
        expect(due.dueReconciles).toContain(key);
        const compared = await engine.reconcileSubscriptions([key]).completion;
        expect(compared.error?.message ?? null).toBeNull();
        expect(compared.reconciles).toEqual([{ key, reason: 'requested' }]);
        expect(compared.dueReconciles).not.toContain(key);
        expect(count(G9ETransportOperation.Reconcile)).toBe(1);
        expect(Number((await one('SELECT count(*) FROM Pot WHERE Id = ?1', [moved]))[0])).toBe(0);

        // ---- a table fetched again, cut twice
        expect(await engine.refetchRows('Pot')).toBe(pots - 1);
        await driver.run(session, [
          { sql: 'UPDATE g9_ctx SET applying = 1 WHERE id = 1', params: [] },
          { sql: "UPDATE Pot SET Code = 'stale'", params: [] },
          { sql: 'UPDATE g9_ctx SET applying = 0 WHERE id = 1', params: [] },
        ]);
        const waiting = async () => Number((await one('SELECT count(*) FROM g9_rows WHERE server_ver = -1 AND subs <> 0'))[0]);
        for (let i = 0; i < 2; i++) {
          const before = await waiting();
          const fetches = count(G9ETransportOperation.FetchRows);
          const inner = transport.fetchRows.bind(transport);
          transport.fetchRows = (request, signal) => {
            if (count(G9ETransportOperation.FetchRows) - fetches === 2) transport.faults.breakStreamAfter(G9ETransportOperation.FetchRows, 1);
            return inner(request, signal);
          };
          const cut = await engine.sync({ push: false });
          transport.fetchRows = inner;
          expect(cut.outcome).toBe(G9ESyncOutcome.Failed);
          expect(before - (await waiting()), `cut ${i}: ${cut.error?.message}`).toBeGreaterThanOrEqual(4000);
        }
        const rest = await engine.sync({ push: false });
        expect(rest.error?.message ?? null).toBeNull();
        expect(await waiting()).toBe(0);
        expect(count(G9ETransportOperation.Reconcile)).toBe(1); // no comparison for a refetch
        expect(Number((await one("SELECT count(*) FROM Pot WHERE Code = 'stale'"))[0])).toBe(0);
        expect(Number((await one('SELECT count(*) FROM Pot'))[0])).toBe(pots - 1);
        // The device is what the server holds: a forced comparison finds nothing.
        expect((await engine.sync({ push: false, forceReconcile: true })).changes.total).toBe(0);
      });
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
  }, 600_000);
});
