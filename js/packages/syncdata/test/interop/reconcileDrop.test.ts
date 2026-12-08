/// <reference types="node" />
// 1.5.29 (ADR-0087), the field case against the real .NET sample server: the connection drops while a reconciliation fetches and the
// next two connects fail. The run used to fail at once with no `retrying` sample; it now retries like a call, and the groups it
// applied before the drop are not fetched again. The .NET twin: LinkStateTests.A_connection_lost_mid_reconcile_….
import { existsSync, mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { describe, expect, it } from 'vitest';
import { G9SyncParameters } from '../../src/abstractions/parameters.js';
import { G9SyncEngine } from '../../src/client/engine.js';
import type { G9DtSyncLink, G9DtSyncProgress } from '../../src/client/progress.js';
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

/** The link states in order, repeats collapsed. */
const states = (links: G9DtSyncLink[]): string[] =>
  links.map((l) => (l.state === 'retrying' ? `retrying ${l.reason} ${l.attempt}` : l.state)).filter((s, i, all) => i === 0 || s !== all[i - 1]);

describe.skipIf(skip !== null)('a connection lost mid-reconcile (1.5.29)', () => {
  it('is retrying, reconnects, and fetches only what the applied groups left', async () => {
    const server = await startServer();
    const folder = mkdtempSync(join(tmpdir(), 'g9sync-js-reconcile-drop-'));
    const devices: { engine: G9SyncEngine; store: G9SqliteSyncStore; transport: G9FaultInjectingTransport }[] = [];
    try {
      const site = (await psql(server, `SELECT "Id" FROM farm."Site" ORDER BY "Name" LIMIT 1`)).trim();
      const open = async (name: string) => {
        const store = new G9SqliteSyncStore({ driver: nodeSqliteDriver(), databasePath: join(folder, name + '.db') });
        const transport = new G9FaultInjectingTransport(new G9SignalRSyncTransport({ url: server.hubUrl, protocol: G9ESyncHubProtocol.MessagePack, client: { transport: 'websockets', logLevel: 'warning' } }));
        const engine = new G9SyncEngine(store, transport, sampleModel(), {
          appVersion: 'reconcile-drop',
          pullOnChangesAvailable: false,
          fetchKeysPerRequest: 100,
          reconcileApplyRows: 100,
          maxRetries: 5,
          retryBaseDelayMs: 1,
        });
        await engine.initialize();
        await engine.subscribe('site-pots', new G9SyncParameters().setGuid('SiteId', site));
        const first = await engine.sync();
        expect(first.error?.message ?? null).toBeNull();
        // This test is about the REPAIR path: a device that measured cheap repairs (ADR-0091), or its fast first download would make
        // a 15 % difference a download.
        await store.recordPhaseStatistics({ ReconcileFetchPerKRow: 1 });
        const device = { engine, store, transport };
        devices.push(device);
        return device;
      };
      const control = await open('control');
      const device = await open('device');

      // ~15 % of the site's rows change on the server. A forced run reconciles BEFORE it plans its pull, so the reconciliation finds
      // them and fetches them, 100 keys a request and a group (below the hand-over ratio).
      const changed = Number(
        (
          await psql(
            server,
            `WITH c AS (UPDATE farm."Pot" AS t SET "Code" = t."Code" || 'x' WHERE t."SiteId" = '${site}' ` +
              `AND (('x' || substr(md5(t."Id"::text), 1, 8))::bit(32)::bigint & 1023) < 150 RETURNING 1) SELECT count(*) FROM c`,
          )
        ).trim(),
      );
      expect(changed).toBeGreaterThan(400);

      const before = control.transport.callCount(G9ETransportOperation.FetchRows);
      const controlRun = await control.engine.sync({ forceReconcile: true });
      expect(controlRun.error?.message ?? null).toBeNull();
      const controlFetches = control.transport.callCount(G9ETransportOperation.FetchRows) - before;
      expect(controlFetches).toBeGreaterThanOrEqual(4);

      // The third fetch finds the connection gone, and the next two connects fail - the field's shape.
      const fetchesBefore = device.transport.callCount(G9ETransportOperation.FetchRows);
      const inner = device.transport.fetchRows.bind(device.transport);
      let dropped = false;
      device.transport.fetchRows = (request, signal) => {
        if (!dropped && device.transport.callCount(G9ETransportOperation.FetchRows) - fetchesBefore === 2) {
          dropped = true;
          device.transport.disconnect();
          device.transport.faults.failBefore(G9ETransportOperation.Connect, 2);
        }
        return inner(request, signal);
      };
      const samples: G9DtSyncProgress[] = [];
      const handle = device.engine.run({ forceReconcile: true });
      handle.onProgress((p) => samples.push(p));
      const result = await handle.completion;

      expect(result.error?.message ?? null).toBeNull();
      expect(result.outcome).toBe(G9ESyncOutcome.Succeeded);
      expect(dropped).toBe(true);
      expect(result.changes.upserts).toBe(controlRun.changes.upserts);
      expect(states(samples.map((s) => s.link as G9DtSyncLink))).toEqual([
        'ok',
        'retrying connection-lost 1',
        'retrying connection-lost 2',
        'retrying connection-lost 3',
        'ok',
      ]);
      const fetches = device.transport.callCount(G9ETransportOperation.FetchRows) - fetchesBefore;
      expect(fetches).toBeLessThanOrEqual(controlFetches + 2);

      // Settled: the next reconciliation finds nothing.
      const again = await device.engine.sync({ forceReconcile: true });
      expect(again.changes.total).toBe(0);
    } finally {
      for (const d of devices) {
        await d.engine.dispose();
        await d.transport.dispose();
        await d.store.dispose();
      }
      await server.stop();
      rmSync(folder, { recursive: true, force: true });
    }
  }, 900_000);
});
