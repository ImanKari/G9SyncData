/// <reference types="node" />
// The field case of 1.5.28 (D0): a device holds rows the server no longer has - "orphans" - and a forced reconciliation repairs it.
// One site of PER_SITE pots against the real .NET sample server; ORPHANS of them are removed on the server WITHOUT a tombstone
// (capture triggers off, the tracking rows removed too), spread over every bucket, below the hand-over ratio, so the reconciliation
// lists every key of every bucket and the device compares. Logs the engine's step times (event 20020) and the digest's hash fill
// (20124), counts driver calls and rows. Runs with G9SYNC_ORPHAN_BENCH=1 (and the disposable PostgreSQL); run it under
// `node --jitless` (NODE_OPTIONS) for an interpreter like the phone's. Appends to G9SYNC_ORPHAN_BENCH_OUT.
import { appendFileSync, copyFileSync, existsSync, mkdtempSync, rmSync } from 'node:fs';
import { DatabaseSync } from 'node:sqlite';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { describe, it } from 'vitest';
import { G9SyncParameters } from '../../src/abstractions/parameters.js';
import { G9SyncEngine } from '../../src/client/engine.js';
import { G9ESyncPriority, type G9SyncLogger } from '../../src/client/runs.js';
import { nodeSnapshotFileSink, nodeSqliteDriver, useNodeBrotli } from '../../src/node/index.js';
import { G9ESyncHubProtocol, G9SignalRSyncTransport } from '../../src/signalr/transport.js';
import type { G9SqliteDriver } from '../../src/sqlite/driver.js';
import { G9SqliteSyncStore } from '../../src/sqlite/store.js';
import { postgresAvailable, run, startServer, testServer, type SampleServer } from './harness.js';
import { sampleModel } from './scenario.js';

useNodeBrotli();
const enabled = process.env.G9SYNC_ORPHAN_BENCH === '1' && (await postgresAvailable()) === null;
const label = process.env.G9SYNC_ORPHAN_BENCH_LABEL ?? 'latest';
const PER_SITE = Number(process.env.G9SYNC_ORPHAN_BENCH_ROWS ?? 150_000);
const ORPHANS = Number(process.env.G9SYNC_ORPHAN_BENCH_ORPHANS ?? 30_000);

interface Counter {
  calls: number;
  statements: number;
  rows: number;
}

function counting(inner: G9SqliteDriver, counter: Counter): G9SqliteDriver {
  return {
    name: inner.name,
    capabilities: () => inner.capabilities(),
    open: (options) => inner.open(options),
    async run(session, statements, options) {
      counter.calls++;
      counter.statements += statements.length;
      const t0 = Date.now();
      const results = await inner.run(session, statements, options);
      const ms = Date.now() - t0;
      if (process.env.G9SYNC_ORPHAN_BENCH_SLOW && ms >= 50) appendFileSync(process.env.G9SYNC_ORPHAN_BENCH_SLOW, `SLOW ${ms} ms ${statements.length} st: ${statements[0]?.sql.slice(0, 400)}
`);
      for (const result of results) counter.rows += result.rows.length;
      return results;
    },
    begin: (session, mode) => {
      counter.calls++;
      return inner.begin(session, mode);
    },
    commit: (tx) => {
      counter.calls++;
      return inner.commit(tx);
    },
    rollback: (tx) => inner.rollback(tx),
    close: (session) => inner.close(session),
  };
}

async function psql(server: SampleServer, sql: string): Promise<string> {
  const parts = testServer();
  const psqlPath = process.env.G9SYNC_PSQL || (existsSync('D:\\Apps\\pgsql\\bin\\psql.exe') ? 'D:\\Apps\\pgsql\\bin\\psql.exe' : 'psql');
  return run(psqlPath, ['-h', parts.host ?? 'localhost', '-p', parts.port ?? '5432', '-U', parts.username ?? 'postgres', '-d', server.database, '-v', 'ON_ERROR_STOP=1', '-At', '-c', sql], {
    env: { ...process.env, PGPASSWORD: parts.password ?? process.env.PGPASSWORD ?? '' },
  });
}

if (process.env.G9SYNC_ORPHAN_BENCH_SLOW) {
  let last = Date.now();
  (globalThis as { __g9prof?: (l: string) => void }).__g9prof = (l: string) => {
    const now = Date.now();
    appendFileSync(process.env.G9SYNC_ORPHAN_BENCH_SLOW as string, `PROF ${l} +${now - last} ms
`);
    last = now;
  };
}

describe.skipIf(!enabled)('a reconciliation of rows the server no longer has', () => {
  it(`measures ${ORPHANS} orphans among ${PER_SITE} rows`, async () => {
    const server = await startServer();
    const folder = mkdtempSync(join(tmpdir(), 'g9sync-js-orphans-'));
    const lines: string[] = [];
    try {
      const site = (await psql(server, `SELECT "Id" FROM farm."Site" ORDER BY "Name" LIMIT 1`)).trim();
      await psql(
        server,
        `INSERT INTO farm."Pot" ("Id", "SiteId", "Code", "Status", "PlantedAt", "IsDeleted") ` +
          `SELECT gen_random_uuid(), '${site}', 'O-' || g, g % 5, now(), false FROM generate_series(1, ${PER_SITE} - (SELECT count(*) FROM farm."Pot" WHERE "SiteId" = '${site}')) AS g`,
      );

      const logs: string[] = [];
      const logger: G9SyncLogger = {
        log: (_level, eventId, message) => {
          if (eventId === 20020 || eventId === 20124) logs.push(`${eventId} ${message}`);
        },
      };
      const baseline = join(folder, 'baseline.db');
      const open = (path: string, counter: Counter) => {
        const driver = counting(nodeSqliteDriver(), counter);
        const store = new G9SqliteSyncStore({ driver, databasePath: path, snapshotFiles: nodeSnapshotFileSink(join(folder, 'files-' + Math.random().toString(36).slice(2))) });
        const transport = new G9SignalRSyncTransport({ url: server.hubUrl, protocol: G9ESyncHubProtocol.MessagePack, client: { transport: 'websockets', logLevel: 'warning' } });
        const engine = new G9SyncEngine(store, transport, sampleModel(), { appVersion: 'orphan-bench', pullOnChangesAvailable: false, logger });
        return { store, transport, engine };
      };
      const measure = async (name: string, path: string, forceReconcile: boolean) => {
        const counter: Counter = { calls: 0, statements: 0, rows: 0 };
        const { store, transport, engine } = open(path, counter);
        await engine.initialize();
        logs.length = 0;
        const started = Date.now();
        const result = await engine.sync({ priority: G9ESyncPriority.UserInteractive, forceReconcile });
        const seconds = (Date.now() - started) / 1000;
        if (!result.isSuccess) throw new Error(`${name} failed: ${result.error?.code} ${result.error?.message}`);
        const phases = Object.entries(result.phaseMs)
          .filter(([, ms]) => ms >= 50)
          .map(([phase, ms]) => `${phase} ${(ms / 1000).toFixed(1)} s`)
          .join(', ');
        lines.push(`| ${name} | ${seconds.toFixed(1)} s | ${phases} | ${counter.calls} | ${counter.statements} | ${counter.rows} |`);
        for (const log of logs) lines.push(`|  | ${log} | | | | |`);
        await engine.dispose();
        await transport.dispose();
        await store.dispose();
      };

      {
        const counter: Counter = { calls: 0, statements: 0, rows: 0 };
        const { store, transport, engine } = open(baseline, counter);
        await engine.initialize();
        await engine.subscribe('site-pots', new G9SyncParameters().setGuid('SiteId', site));
        const started = Date.now();
        const result = await engine.sync({ priority: G9ESyncPriority.UserInteractive });
        if (!result.isSuccess) throw new Error(`first download failed: ${result.error?.code} ${result.error?.message}`);
        lines.push(`| first download (${result.applied} rows) | ${((Date.now() - started) / 1000).toFixed(1)} s | | ${counter.calls} | ${counter.statements} | ${counter.rows} |`);
        await engine.dispose();
        await transport.dispose();
        await store.dispose();
      }
      const copy = (name: string): string => {
        const file = join(folder, name + '.db');
        copyFileSync(baseline, file);
        for (const suffix of ['-wal', '-shm']) if (existsSync(baseline + suffix)) copyFileSync(baseline + suffix, file + suffix);
        return file;
      };
      // The first digest after a download: every row's hash is computed (and cached) on the device.
      const warm = copy('warm');
      await measure('nothing changed, first digest', warm, true);
      await measure('nothing changed, hashes cached', warm, true);

      // Orphans: gone from the server without a trace a pull could carry.
      await psql(
        server,
        `BEGIN; SET LOCAL session_replication_role = replica; ` +
          `CREATE TEMP TABLE gone ON COMMIT DROP AS SELECT "Id" FROM farm."Pot" WHERE "SiteId" = '${site}' ORDER BY md5("Id"::text || 'orphan') LIMIT ${ORPHANS}; ` +
          `DELETE FROM farm."Pot" WHERE "Id" IN (SELECT "Id" FROM gone); DELETE FROM g9sync."farm__Pot" WHERE "Id" IN (SELECT "Id" FROM gone); COMMIT;`,
      );
      await psql(server, 'VACUUM ANALYZE farm."Pot"');
      await measure(`${ORPHANS} orphans, hashes cached`, warm, true);
      // The field case: a device whose rows came before 1.5.28 (or by rows, not a file) has no cached hash - the reconciliation
      // hashes all of them first.
      const cold = copy('cold');
      const db = new DatabaseSync(cold);
      db.exec('UPDATE g9_rows SET bkt = NULL, rh = NULL, rh_ver = NULL');
      db.close();
      await measure(`${ORPHANS} orphans, no cached hash`, cold, true);
      const pots = Number((await psql(server, `SELECT count(*) FROM farm."Pot" WHERE "SiteId" = '${site}'`)).trim());
      lines.push(`|  | server holds ${pots} pots of the site after the orphans went | | | | |`);
    } finally {
      await server.stop();
      rmSync(folder, { recursive: true, force: true });
      const report =
        `\n# Orphan reconciliation (${label}; ${process.execArgv.concat((process.env.NODE_OPTIONS ?? '').split(' ')).filter((a) => a.startsWith('--jit') || a.startsWith('--no-')).join(' ') || 'jit'})\n` +
        '| Scenario | Wall | Phases | Driver calls | Statements | Rows |\n|---|---|---|---|---|---|\n' +
        lines.join('\n') +
        '\n';
      console.log(report);
      if (process.env.G9SYNC_ORPHAN_BENCH_OUT) appendFileSync(process.env.G9SYNC_ORPHAN_BENCH_OUT, report);
    }
  }, 3_600_000);
});
