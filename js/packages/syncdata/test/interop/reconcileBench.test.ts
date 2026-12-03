/// <reference types="node" />
// A large reconciliation on the TypeScript client (ADR-0083), against the real .NET sample server: three sites of 99,000 pots
// (~297,000 rows, each site under the client's 100,000-row hand-over so an older client repairs it key by key), every version
// changed on the server with the values unchanged ("the server moved databases"), then 1 % of them; the device syncs with a
// forced reconciliation. Counts the driver's round trips - on Lynx each is a bridge call - and the rows they carry.
// Runs only with G9SYNC_RECONCILE_BENCH=1 (and the disposable PostgreSQL). Uses nothing newer than 1.5.24's API, so the same file
// measures an older library.
import { appendFileSync, copyFileSync, existsSync, mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { describe, it } from 'vitest';
import { G9SyncParameters } from '../../src/abstractions/parameters.js';
import { G9ESyncPriority } from '../../src/client/runs.js';
import { G9SyncEngine } from '../../src/client/engine.js';
import { nodeSnapshotFileSink, nodeSqliteDriver, useNodeBrotli } from '../../src/node/index.js';
import { G9ESyncHubProtocol, G9SignalRSyncTransport } from '../../src/signalr/transport.js';
import { G9SqliteSyncStore } from '../../src/sqlite/store.js';
import type { G9SqliteDriver } from '../../src/sqlite/driver.js';
import { postgresAvailable, run, startServer, testServer, type SampleServer } from './harness.js';
import { sampleModel } from './scenario.js';

useNodeBrotli();
const enabled = process.env.G9SYNC_RECONCILE_BENCH === '1' && (await postgresAvailable()) === null;
const label = process.env.G9SYNC_RECONCILE_BENCH_LABEL ?? 'latest';
const PER_SITE = 99_000;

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
      const results = await inner.run(session, statements, options);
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

/** Time spent in each reconciliation step, from the progress callback (an older library reports none). */
function stepTimer(): { progress: (p: unknown) => void; text: () => string } {
  const names = ['none', 'digesting', 'listing', 'fetching', 'applying', 'handed over'];
  const spent = new Map<string, number>();
  let current: string | null = null;
  let since = Date.now();
  return {
    progress: (p) => {
      const step = (p as { reconcileStep?: number }).reconcileStep;
      const name = step === undefined || step === 0 ? null : (names[step] ?? String(step));
      if (name === current) return;
      const now = Date.now();
      if (current !== null) spent.set(current, (spent.get(current) ?? 0) + now - since);
      current = name;
      since = now;
    },
    text: () => [...spent.entries()].map(([name, ms]) => `${name} ${(ms / 1000).toFixed(1)} s`).join(', '),
  };
}

async function psql(server: SampleServer, sql: string): Promise<string> {
  const parts = testServer();
  const psqlPath = process.env.G9SYNC_PSQL || (existsSync('D:\\Apps\\pgsql\\bin\\psql.exe') ? 'D:\\Apps\\pgsql\\bin\\psql.exe' : 'psql');
  return run(psqlPath, ['-h', parts.host ?? 'localhost', '-p', parts.port ?? '5432', '-U', parts.username ?? 'postgres', '-d', server.database, '-v', 'ON_ERROR_STOP=1', '-At', '-c', sql], {
    env: { ...process.env, PGPASSWORD: parts.password ?? process.env.PGPASSWORD ?? '' },
  });
}

describe.skipIf(!enabled)('a large reconciliation on the TypeScript client', () => {
  it('measures every-version-changed and 1 % against a ~297,000-row farm', async () => {
    const server = await startServer();
    const folder = mkdtempSync(join(tmpdir(), 'g9sync-js-reconcile-'));
    const lines: string[] = [];
    try {
      // A third site, and every site's pots up to PER_SITE - written after capture is installed, so every row has a version.
      await psql(server, `INSERT INTO farm."Site" ("Id", "Name", "IsActive") VALUES ('00000000-0000-0000-0000-0000000000c3', 'Third', true) ON CONFLICT DO NOTHING`);
      await psql(
        server,
        `INSERT INTO farm."Pot" ("Id", "SiteId", "Code", "Status", "PlantedAt", "IsDeleted") ` +
          `SELECT gen_random_uuid(), s."Id", 'B-' || g, g % 5, now(), false FROM farm."Site" AS s ` +
          `CROSS JOIN LATERAL generate_series(1, ${PER_SITE} - (SELECT count(*) FROM farm."Pot" AS p WHERE p."SiteId" = s."Id")) AS g`,
      );
      const sites = (await psql(server, `SELECT "Id" FROM farm."Site" ORDER BY "Name"`)).trim().split(/\r?\n/).filter((s) => s.length > 0);

      const baseline = join(folder, 'baseline.db');
      const open = (path: string, counter: Counter) => {
        const driver = counting(nodeSqliteDriver(), counter);
        const store = new G9SqliteSyncStore({ driver, databasePath: path, snapshotFiles: nodeSnapshotFileSink(join(folder, 'files-' + Math.random().toString(36).slice(2))) });
        const transport = new G9SignalRSyncTransport({ url: server.hubUrl, protocol: G9ESyncHubProtocol.MessagePack, client: { transport: 'websockets', logLevel: 'warning' } });
        const engine = new G9SyncEngine(store, transport, sampleModel(), { appVersion: 'reconcile-bench', pullOnChangesAvailable: false });
        return { store, transport, engine };
      };

      {
        const counter: Counter = { calls: 0, statements: 0, rows: 0 };
        const { store, transport, engine } = open(baseline, counter);
        await engine.initialize();
        await engine.subscribe('sites');
        for (const site of sites) await engine.subscribe('site-pots', new G9SyncParameters().setGuid('SiteId', site));
        const started = Date.now();
        const result = await engine.sync({ priority: G9ESyncPriority.UserInteractive });
        if (!result.isSuccess) throw new Error(`first download failed: ${result.error?.code} ${result.error?.message}`);
        lines.push(`first download: ${result.applied} rows in ${((Date.now() - started) / 1000).toFixed(1)} s, ${counter.calls} driver calls`);
        await engine.dispose();
        await transport.dispose();
        await store.dispose();
      }

      {
        // Nothing changed: the device's first digest (a 1.5.25 device caches its row hashes here, once).
        const counter: Counter = { calls: 0, statements: 0, rows: 0 };
        const { store, transport, engine } = open(baseline, counter);
        await engine.initialize();
        const started = Date.now();
        const result = await engine.sync({ priority: G9ESyncPriority.UserInteractive, forceReconcile: true });
        if (!result.isSuccess) throw new Error(`nothing changed failed: ${result.error?.code} ${result.error?.message}`);
        lines.push(`| nothing changed (first digest) | ${((Date.now() - started) / 1000).toFixed(1)} s | | ${result.applied} | ${counter.calls} | ${counter.statements} | ${counter.rows} |`);
        await engine.dispose();
        await transport.dispose();
        await store.dispose();
      }

      for (const [scenario, share] of [
        ['every version changed', 1],
        ['1 % changed', 0.01],
      ] as const) {
        const bump = (sign: string) =>
          `UPDATE g9sync."farm__Pot" AS k SET ver = k.ver ${sign} 1000000000 FROM farm."Pot" AS t WHERE t."Id" = k."Id" ` +
          `AND (('x' || substr(md5(t."Id"::text), 1, 8))::bit(32)::bigint & 1023) < ${Math.round(share * 1024)}`;
        await psql(server, bump('+'));
        // A database the server moved to is freshly written, not 300,000 dead tuples deep: vacuum what the bump left behind.
        await psql(server, 'VACUUM ANALYZE g9sync."farm__Pot"');
        const file = join(folder, `scenario-${share}.db`);
        copyFileSync(baseline, file);
        for (const suffix of ['-wal', '-shm']) if (existsSync(baseline + suffix)) copyFileSync(baseline + suffix, file + suffix);

        const counter: Counter = { calls: 0, statements: 0, rows: 0 };
        const { store, transport, engine } = open(file, counter);
        await engine.initialize();
        const started = Date.now();
        const timer = stepTimer();
        const result = await engine.sync({ priority: G9ESyncPriority.UserInteractive, forceReconcile: true, progress: timer.progress });
        const seconds = (Date.now() - started) / 1000;
        if (!result.isSuccess) throw new Error(`${scenario} failed: ${result.error?.code} ${result.error?.message}`);
        const phases = Object.entries(result.phaseMs)
          .map(([phase, ms]) => `${phase} ${(ms / 1000).toFixed(1)} s`)
          .join(', ');
        lines.push(
          `| ${scenario} | ${seconds.toFixed(1)} s | ${phases}; ${timer.text()} | ${result.applied} | ${counter.calls} | ${counter.statements} | ${counter.rows} |`,
        );
        await engine.dispose();
        await transport.dispose();
        await store.dispose();
        await psql(server, bump('-'));
      }

      {
        // The device's database was synced against ANOTHER environment (1.5.26, the reference app's field report): the server has a
        // new epoch, every version differs and 10 % of the pots the device holds are not there at all.
        await psql(server, 'UPDATE g9sync.install SET epoch = gen_random_uuid() WHERE id = 1');
        await psql(server, 'UPDATE g9sync."farm__Pot" SET ver = ver + 1000000000');
        await psql(server, `DELETE FROM farm."Pot" WHERE (('x' || substr(md5("Id"::text), 9, 8))::bit(32)::bigint & 1023) < 102`);
        await psql(server, 'VACUUM ANALYZE g9sync."farm__Pot"');
        await psql(server, 'VACUUM ANALYZE farm."Pot"');
        {
          // A throwaway device makes the server read a snapshot, and with it the new epoch.
          const { store, transport, engine } = open(join(folder, 'probe.db'), { calls: 0, statements: 0, rows: 0 });
          await engine.initialize();
          await engine.subscribe('sites');
          await engine.sync({ priority: G9ESyncPriority.UserInteractive });
          await engine.dispose();
          await transport.dispose();
          await store.dispose();
        }
        const file = join(folder, 'scenario-environment.db');
        copyFileSync(baseline, file);
        for (const suffix of ['-wal', '-shm']) if (existsSync(baseline + suffix)) copyFileSync(baseline + suffix, file + suffix);
        const counter: Counter = { calls: 0, statements: 0, rows: 0 };
        const { store, transport, engine } = open(file, counter);
        await engine.initialize();
        const started = Date.now();
        const timer = stepTimer();
        let result = await engine.sync({ priority: G9ESyncPriority.UserInteractive, progress: timer.progress });
        if (!result.isSuccess) result = await engine.sync({ priority: G9ESyncPriority.UserInteractive, progress: timer.progress });
        const seconds = (Date.now() - started) / 1000;
        if (!result.isSuccess) throw new Error(`another environment failed: ${result.error?.code} ${result.error?.message}`);
        const phases = Object.entries(result.phaseMs)
          .map(([phase, ms]) => `${phase} ${(ms / 1000).toFixed(1)} s`)
          .join(', ');
        const held = await store.getSubscriptions();
        lines.push(
          `| another environment (new epoch, every version, 10 % gone) | ${seconds.toFixed(1)} s | ${phases}; ${timer.text()} | ${result.applied} | ${counter.calls} | ${counter.statements} | ${counter.rows} | subscriptions ${held.length} |`,
        );
        await engine.dispose();
        await transport.dispose();
        await store.dispose();
      }
    } finally {
      if (process.env.G9SYNC_RECONCILE_BENCH_SERVER_LOG) appendFileSync(process.env.G9SYNC_RECONCILE_BENCH_SERVER_LOG, server.log.join(''));
      await server.stop();
      rmSync(folder, { recursive: true, force: true });
      const report = `\n# TypeScript reconciliation (${label})\n` + lines.join('\n') + '\n';
      console.log(report);
      if (process.env.G9SYNC_RECONCILE_BENCH_OUT) appendFileSync(process.env.G9SYNC_RECONCILE_BENCH_OUT, report);
    }
  });
});
