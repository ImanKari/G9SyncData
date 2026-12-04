/// <reference types="node" />
import { mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { afterEach, describe, expect, it } from 'vitest';
import { G9EConflictPolicy, G9EMoveOutPolicy, G9ESyncColumnType, G9ESyncDirection } from '../src/abstractions/enums.js';
import { G9SyncParameters } from '../src/abstractions/parameters.js';
import { G9SyncClientModelBuilder } from '../src/client/model.js';
import { G9EApplyStep } from '../src/client/progress.js';
import type { G9ApplyStepProgress } from '../src/client/storeTypes.js';
import type { G9DtHelloResult, G9DtNegotiatedTable, G9DtPullPlan } from '../src/protocol/dtos.js';
import { nodeSqliteDriver } from '../src/node/index.js';
import { beginApply, endApply, foreignTriggerNames, moveOutMany } from '../src/sqlite/apply.js';
import type { G9SqliteDriver, G9SqlValue } from '../src/sqlite/driver.js';
import { G9SqliteSyncStore } from '../src/sqlite/store.js';

// 1.5.26 (LES-0096): the merge-base trigger `g9_{table}_mb` (ADR-0082) is the library's own. 1.5.24/25 recognised only ai/au/ad/ci/cu/cd,
// so a model with a merge column "held a foreign trigger": every move-out went row by row (~8 driver calls a row, ~10 minutes for
// 30,000 rows on a phone), and no apply dropped the library's triggers. Plus the sweep after a hand-over: set-based, with progress.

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

const cleanups: (() => Promise<void>)[] = [];
afterEach(async () => {
  for (const cleanup of cleanups.splice(0)) await cleanup();
});

const key = (i: number): string => `00000000-0000-4000-8000-${i.toString(16).padStart(12, '0')}`;

async function device(rows: number) {
  const dir = mkdtempSync(join(tmpdir(), 'g9sync-triggers-'));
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
  const path = join(dir, 'device.db');
  const store = new G9SqliteSyncStore({ driver, databasePath: path });
  await store.initialize(model);
  await store.saveHello(hello);
  const session = await base.open({ path, create: true });
  cleanups.push(async () => {
    await base.close(session);
    await store.dispose();
    rmSync(dir, { recursive: true, force: true });
  });
  const run = async (sql: string, params: G9SqlValue[] = []) => (await base.run(session, [{ sql, params }]))[0]!.rows;
  const north = await store.ensureSubscription('north', G9SyncParameters.fromValues(null), false, null, false);
  const south = await store.ensureSubscription('south', G9SyncParameters.fromValues(null), false, null, false);
  await run('UPDATE g9_ctx SET applying = 1 WHERE id = 1');
  for (const [table, tid] of [
    ['Task', 1],
    ['Note', 2],
  ] as const) {
    const t = store.byLocal.get(table.toLowerCase())!;
    await run(
      `WITH RECURSIVE g(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM g WHERE i < ?1) INSERT INTO ${table} (Id, ${table === 'Task' ? 'Title' : 'Text'}) ` +
        `SELECT '00000000-0000-4000-8000-' || substr('000000000000' || lower(printf('%x', i + ?2)), -12), 'row ' || i FROM g`,
      [rows, tid * 1_000_000],
    );
    // Every row in north; every tenth also in south (a row another subscription holds stays).
    await run(
      `INSERT INTO g9_rows (tid, pk, server_ver, subs) SELECT ?1, Id, 5, ?2 | CASE WHEN CAST(substr(Id, -4) AS INTEGER) % 10 = 0 THEN ?3 ELSE 0 END FROM ${table}`,
      [t.tid, 2 ** north.slot, 2 ** south.slot],
    );
  }
  await run('UPDATE g9_ctx SET applying = 0 WHERE id = 1');
  return { store, run, counter, north, south };
}

describe('the library recognises its own triggers (1.5.26)', () => {
  it('a model with a merge column holds no foreign trigger', async () => {
    const { store, run } = await device(10);
    expect((await run("SELECT name FROM sqlite_master WHERE type = 'trigger' AND name = 'g9_Task_mb'")).length).toBe(1);
    expect(await foreignTriggerNames(store, store.writer())).toEqual([]);
  });

  it('an apply drops the library triggers, merge base included, and restores them byte for byte', async () => {
    const { store, run } = await device(10);
    const before = await run("SELECT name, sql FROM sqlite_master WHERE type = 'trigger' ORDER BY name");
    expect(before.some((r) => r[0] === 'g9_Task_mb')).toBe(true);
    const connection = store.writer();
    let during: number = -1;
    await store.writeLock.run(() =>
      connection.transaction('immediate', async () => {
        const context = await beginApply(store, connection, { skipTriggers: true });
        expect(context.hasForeignTriggers).toBe(false);
        during = (await connection.query("SELECT count(*) FROM sqlite_master WHERE type = 'trigger' AND name LIKE 'g9_%'"))[0]![0] as number;
        await endApply(context);
      }),
    );
    expect(during).toBe(0);
    expect(await run("SELECT name, sql FROM sqlite_master WHERE type = 'trigger' ORDER BY name")).toEqual(before);
  });

  it('a run of 3,000 move-outs of a merge-column table goes in bulk: a few driver calls, not ~8 a row', async () => {
    const { store, run, counter, north, south } = await device(3000);
    const task = store.byLocal.get('task')!;
    const heldBySouth = (await run('SELECT count(*) FROM g9_rows WHERE tid = ?1 AND (subs & ?2) <> 0', [task.tid, 2 ** south.slot]))[0]![0];
    expect(heldBySouth).toBeGreaterThan(0);
    const keys = (await run('SELECT Id FROM Task ORDER BY Id')).map((r) => String(r[0]));
    const connection = store.writer();
    const before = counter.calls;
    await store.writeLock.run(() =>
      connection.transaction('immediate', async () => {
        const context = await beginApply(store, connection, {});
        await moveOutMany(store, context, task, keys, 'north', north.slot, false, G9EMoveOutPolicy.Delete);
        await endApply(context);
      }),
    );
    expect(counter.calls - before).toBeLessThan(60);
    expect((await run('SELECT count(*) FROM Task'))[0]![0]).toBe(heldBySouth); // the rows south still holds stay
  });
});

describe('the sweep after a hand-over (1.5.26)', () => {
  async function sweep(foreign: boolean) {
    const { store, run, counter } = await device(1500);
    if (foreign) await run('CREATE TRIGGER app_audit AFTER DELETE ON Note BEGIN SELECT 1; END');
    await run("UPDATE g9_subscriptions SET cursor = 'old' WHERE key = 'north'");
    expect(await store.markForSnapshot('north', [TASK, NOTE])).toBe(3000);
    // The snapshot confirmed two thirds of the rows; the rest left the scope.
    await run("UPDATE g9_rows SET unconfirmed = 0 WHERE CAST(substr(pk, -3) AS INTEGER) % 3 <> 0");
    // Every kind the disposal tells apart (1.5.28: decided in SQL): pending changes (the policy decides from their values), a pending
    // command on a clean row (left alone), app rows already gone (a tombstone only), and held rows (every tenth, from the setup).
    await run('UPDATE g9_ctx SET applying = 1 WHERE id = 1');
    await run("UPDATE g9_rows SET dirty = 1, dirty_mask = 1 WHERE substr(pk, -2) IN ('07', '37', '67')");
    await run("DELETE FROM Note WHERE substr(Id, -2) IN ('15', '45', '75')");
    await run("INSERT INTO g9_commands (command_id, seq, name, version, payload, created_utc) VALUES ('c1', 1, 'touch', 1, '{}', 0)");
    await run("INSERT INTO g9_command_rows (command_id, tid, pk) SELECT 'c1', tid, pk FROM g9_rows WHERE substr(pk, -2) IN ('21', '51', '81') AND dirty = 0");
    await run('UPDATE g9_ctx SET applying = 0 WHERE id = 1');
    const plan = {
      token: 't',
      parts: [],
      cursors: [{ key: 'north', cursor: 'new', definitionHash: 'd', authHash: 'a' }],
      totalRows: 0,
      estimatedBytes: 0,
      skipped: [],
    } as unknown as G9DtPullPlan;
    await store.beginStagedPull({ runId: 'r1', plan, createdUtcMs: Date.now(), backfills: [], generation: 'g', plannedFromCursors: { north: null }, stageSequence: 0 });
    const steps: G9ApplyStepProgress[] = [];
    const before = counter.calls;
    const report = await store.applyStagedPull('r1', (_rows, step) => step && steps.push(step), null);
    const calls = counter.calls - before;
    const dump = {
      rows: await run('SELECT tid, pk, server_ver, local_seq, dirty, subs, deleted, unconfirmed FROM g9_rows ORDER BY tid, pk'),
      quarantine: await run('SELECT tid, pk, reason, row_json FROM g9_quarantine ORDER BY tid, pk'),
      revoked: await run('SELECT tid, pk, disposition, reason FROM g9_revoked ORDER BY tid, pk'),
      tasks: await run('SELECT Id FROM Task ORDER BY Id'),
      notes: await run('SELECT Id FROM Note ORDER BY Id'),
      clock: await run('SELECT seq FROM g9_clock'),
      cursor: await run("SELECT cursor FROM g9_subscriptions WHERE key = 'north'"),
    };
    return { dump, steps, calls, report };
  }

  it('moves out what the snapshot did not confirm, set-based, leaving the database the row-by-row path leaves, and reports MovingOut', async () => {
    const bulk = await sweep(false);
    const rowByRow = await sweep(true);
    expect(bulk.dump).toEqual(rowByRow.dump);
    expect(bulk.report.moveOuts).toBe(rowByRow.report.moveOuts);
    expect(bulk.report.changedKeys).toEqual(rowByRow.report.changedKeys);
    expect(bulk.report.revokedDeleted).toBe(rowByRow.report.revokedDeleted);
    expect(bulk.dump.quarantine.length + bulk.dump.revoked.length).toBeGreaterThan(0); // the pending changes were decided
    expect(bulk.dump.cursor).toEqual([['new']]);
    expect(bulk.dump.rows.every((r) => r[7] === 0)).toBe(true);
    const swept = bulk.report.moveOuts;
    expect(swept).toBeGreaterThan(900);
    // Set-based: a handful of calls per table; row by row it is ~8 a row.
    expect(bulk.calls).toBeLessThan(60);
    expect(rowByRow.calls).toBeGreaterThan(swept * 3);
    // Progress: MovingOut from 0 of N to N of N, never silent.
    expect(bulk.steps[0]).toEqual({ step: G9EApplyStep.MovingOut, done: 0, total: swept, table: null });
    expect(bulk.steps[bulk.steps.length - 1]).toMatchObject({ step: G9EApplyStep.MovingOut, done: swept, total: swept });
  });
});
