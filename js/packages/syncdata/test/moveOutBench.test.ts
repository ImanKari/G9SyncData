/// <reference types="node" />
// 30,000 swept rows (the sweep after a hand-over) and 30,000 reconciliation move-outs, with a merge-column table in the model - the
// path a phone took for ~10 minutes in 1.5.25 (the merge-base trigger counted as foreign, LES-0096). Counts driver calls: on Lynx each
// is a bridge call (~2.3 ms measured on the reference app's phone). Runs only with G9SYNC_MOVEOUT_BENCH=1; uses nothing newer than
// 1.5.25's API, so the same file measures the older library. Appends to G9SYNC_MOVEOUT_BENCH_OUT.
import { appendFileSync, mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { describe, it } from 'vitest';
import { G9EConflictPolicy, G9EMoveOutPolicy, G9ESyncColumnType, G9ESyncDirection } from '../src/abstractions/enums.js';
import { G9SyncParameters } from '../src/abstractions/parameters.js';
import { G9SyncClientModelBuilder } from '../src/client/model.js';
import type { G9DtHelloResult, G9DtNegotiatedTable, G9DtPullPlan } from '../src/protocol/dtos.js';
import { nodeSqliteDriver } from '../src/node/index.js';
import { beginApply, endApply, moveOutMany } from '../src/sqlite/apply.js';
import type { G9SqliteDriver, G9SqlValue } from '../src/sqlite/driver.js';
import { G9SqliteSyncStore } from '../src/sqlite/store.js';

const enabled = process.env.G9SYNC_MOVEOUT_BENCH === '1';
const label = process.env.G9SYNC_MOVEOUT_BENCH_LABEL ?? 'latest';
const PER_TABLE = 15_000;
const T = G9ESyncColumnType;
const model = new G9SyncClientModelBuilder()
  .table('farm.Task', 'Task', (t) => t.key('Id').column('Title', T.String).column('CheckList', T.String))
  .table('farm.Note', 'Note', (t) => t.key('Id').column('Text', T.String))
  .build();
const negotiated = (tableId: number, name: string, columns: string[], mergeColumns?: string[]): G9DtNegotiatedTable =>
  ({
    tableId,
    name,
    keyColumn: 'Id',
    keyType: T.Guid,
    columns: columns.map((c) => ({ name: c, type: T.String, nullable: true })),
    computedColumns: [],
    readOnlyColumns: [],
    mergeColumns,
    missingColumns: [],
    typeMismatchColumns: [],
    direction: G9ESyncDirection.Bidirectional,
    conflictPolicy: G9EConflictPolicy.ColumnMerge,
  }) as unknown as G9DtNegotiatedTable;
const TASK = negotiated(11, 'farm.Task', ['Title', 'CheckList'], ['CheckList']);
const NOTE = negotiated(12, 'farm.Note', ['Text']);
const hello = { epoch: 'e1', serverTimeUtcMs: Date.now(), protocolVersion: 1, tables: [TASK, NOTE], unknownTables: [], definitions: [], subscriptions: [], maxPushRows: 1000, maxPushBytes: 1 << 20 } as unknown as G9DtHelloResult;

async function device(folder: string, name: string) {
  const base = nodeSqliteDriver();
  const counter = { calls: 0 };
  const driver: G9SqliteDriver = {
    name: base.name,
    capabilities: () => base.capabilities(),
    open: (o) => base.open(o),
    run: (s, statements, o) => {
      counter.calls++;
      return base.run(s, statements, o);
    },
    begin: (s, m) => {
      counter.calls++;
      return base.begin(s, m);
    },
    commit: (tx) => {
      counter.calls++;
      return base.commit(tx);
    },
    rollback: (tx) => base.rollback(tx),
    close: (s) => base.close(s),
  };
  const path = join(folder, name + '.db');
  const store = new G9SqliteSyncStore({ driver, databasePath: path });
  await store.initialize(model);
  await store.saveHello(hello);
  const session = await base.open({ path, create: true });
  const run = async (sql: string, params: G9SqlValue[] = []) => (await base.run(session, [{ sql, params }]))[0]!.rows;
  const north = await store.ensureSubscription('north', G9SyncParameters.fromValues(null), false, null, false);
  await run('UPDATE g9_ctx SET applying = 1 WHERE id = 1');
  for (const [table, tid] of [
    ['Task', 1],
    ['Note', 2],
  ] as const) {
    const t = store.byLocal.get(table.toLowerCase())!;
    await run(
      `WITH RECURSIVE g(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM g WHERE i < ?1) INSERT INTO ${table} (Id, ${table === 'Task' ? 'Title' : 'Text'}) ` +
        `SELECT '00000000-0000-4000-8000-' || substr('000000000000' || lower(printf('%x', i + ?2)), -12), 'row ' || i FROM g`,
      [PER_TABLE, tid * 1_000_000],
    );
    await run(`INSERT INTO g9_rows (tid, pk, server_ver, subs) SELECT ?1, Id, 5, ?2 FROM ${table}`, [t.tid, 2 ** north.slot]);
  }
  await run('UPDATE g9_ctx SET applying = 0 WHERE id = 1');
  const triggers = (await run("SELECT name FROM sqlite_master WHERE type = 'trigger' AND name = 'g9_Task_mb'")).length;
  return {
    store,
    run,
    counter,
    north,
    triggers,
    close: async () => {
      await base.close(session);
      await store.dispose();
    },
  };
}

describe.skipIf(!enabled)('30,000 move-outs with a merge-column table in the model', () => {
  it('measures the sweep after a hand-over and a reconciliation run of move-outs', async () => {
    const folder = mkdtempSync(join(tmpdir(), 'g9sync-moveout-bench-'));
    const lines: string[] = [];
    try {
      {
        const d = await device(folder, 'sweep');
        await d.run("UPDATE g9_subscriptions SET cursor = 'old' WHERE key = 'north'");
        await d.store.markForSnapshot!('north', [TASK, NOTE]);
        const plan = { token: 't', parts: [], cursors: [{ key: 'north', cursor: 'new', definitionHash: 'd', authHash: 'a' }], totalRows: 0, estimatedBytes: 0, skipped: [] } as unknown as G9DtPullPlan;
        await d.store.beginStagedPull({ runId: 'r1', plan, createdUtcMs: Date.now(), backfills: [], generation: 'g', plannedFromCursors: { north: null }, stageSequence: 0 });
        const calls = d.counter.calls;
        const started = Date.now();
        const report = await d.store.applyStagedPull('r1', null, null);
        const ms = Date.now() - started;
        const n = d.counter.calls - calls;
        lines.push(`| sweep after a hand-over | ${report.moveOuts} | ${(ms / 1000).toFixed(1)} s | ${n} | ~${((n * 2.3) / 1000).toFixed(0)} s | mb trigger: ${d.triggers} |`);
        await d.close();
      }
      {
        const d = await device(folder, 'moveouts');
        const connection = d.store.writer();
        const calls = d.counter.calls;
        const started = Date.now();
        let moveOuts = 0;
        await d.store.writeLock.run(() =>
          connection.transaction('immediate', async () => {
            const context = await beginApply(d.store, connection, {});
            for (const name of ['task', 'note']) {
              const table = d.store.byLocal.get(name)!;
              const keys = (await connection.query(`SELECT pk FROM g9_rows WHERE tid = ${table.tid} ORDER BY pk`)).map((r) => String(r[0]));
              await moveOutMany(d.store, context, table, keys, 'north', d.north.slot, false, G9EMoveOutPolicy.Delete);
            }
            await endApply(context);
            moveOuts = context.report.moveOuts;
          }),
        );
        const ms = Date.now() - started;
        const n = d.counter.calls - calls;
        lines.push(`| reconciliation move-outs | ${moveOuts} | ${(ms / 1000).toFixed(1)} s | ${n} | ~${((n * 2.3) / 1000).toFixed(0)} s | mb trigger: ${d.triggers} |`);
        await d.close();
      }
    } finally {
      rmSync(folder, { recursive: true, force: true });
      const report = `\n# Move-outs with a merge-column table (${label})\n| Scenario | Rows | Node | Driver calls | At 2.3 ms a call (phone) | |\n|---|---|---|---|---|---|\n` + lines.join('\n') + '\n';
      console.log(report);
      if (process.env.G9SYNC_MOVEOUT_BENCH_OUT) appendFileSync(process.env.G9SYNC_MOVEOUT_BENCH_OUT, report);
    }
  }, 1_800_000);
});
