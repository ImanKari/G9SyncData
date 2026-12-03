/// <reference types="node" />
import { mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { afterEach, describe, expect, it } from 'vitest';
import { G9EConflictPolicy, G9ESyncColumnType, G9ESyncDirection } from '../src/abstractions/enums.js';
import { G9SyncClientModelBuilder } from '../src/client/model.js';
import type { G9DtHelloResult, G9DtNegotiatedTable, G9DtPushResult } from '../src/protocol/dtos.js';
import { G9ERowBatchOp } from '../src/protocol/rowBatch/format.js';
import { openRowBatchSync } from '../src/protocol/rowBatch/reader.js';
import { nodeSqliteDriver } from '../src/node/index.js';
import type { G9SqlValue } from '../src/sqlite/driver.js';
import { G9SqliteSyncStore } from '../src/sqlite/store.js';

// ADR-0082, the twin of .NET MergeColumnTests at the store level: the device keeps the value a merge column had from the server (its base)
// at the first local edit, uploads it with the change in an Upsert section of the push frame, and drops it once the server accepted the
// change - keeping the value it SENT when the row was edited again meanwhile.

const T = G9ESyncColumnType;
const model = new G9SyncClientModelBuilder()
  .table('farm.Task', 'Task', (t) => t.key('Id').column('Title', T.String).column('CheckList', T.String).column('Status', T.Int32))
  .build();
const KEY = '6f1c2a7e-3b4d-4e5f-8a9b-0c1d2e3f4a51';
const NEW_KEY = '6f1c2a7e-3b4d-4e5f-8a9b-0c1d2e3f4a52';
const BASE = '[{"Id":"a","Done":false}]';

function negotiated(mergeColumns: string[] | undefined): G9DtNegotiatedTable {
  return {
    tableId: 11,
    name: 'farm.Task',
    keyColumn: 'Id',
    keyType: T.Guid,
    columns: [
      { name: 'Title', type: T.String, nullable: true },
      { name: 'CheckList', type: T.String, nullable: true },
      { name: 'Status', type: T.Int32, nullable: false },
    ],
    computedColumns: [],
    readOnlyColumns: [],
    mergeColumns,
    missingColumns: [],
    typeMismatchColumns: [],
    direction: G9ESyncDirection.Bidirectional,
    conflictPolicy: G9EConflictPolicy.ColumnMerge,
  } as unknown as G9DtNegotiatedTable;
}

function hello(mergeColumns: string[] | undefined): G9DtHelloResult {
  return {
    epoch: 'e1',
    serverTimeUtcMs: Date.now(),
    protocolVersion: 1,
    tables: [negotiated(mergeColumns)],
    unknownTables: [],
    definitions: [],
    subscriptions: [],
    maxPushRows: 1000,
    maxPushBytes: 1 << 20,
  } as unknown as G9DtHelloResult;
}

const cleanups: (() => Promise<void>)[] = [];
afterEach(async () => {
  for (const cleanup of cleanups.splice(0)) await cleanup();
});

async function device(mergeColumns: string[] | undefined) {
  const dir = mkdtempSync(join(tmpdir(), 'g9sync-merge-'));
  const driver = nodeSqliteDriver();
  const path = join(dir, 'device.db');
  let store = new G9SqliteSyncStore({ driver, databasePath: path });
  await store.initialize(model);
  await store.saveHello(hello(mergeColumns));
  const session = await driver.open({ path, create: true });
  cleanups.push(async () => {
    await driver.close(session);
    await store.dispose();
    rmSync(dir, { recursive: true, force: true });
  });
  const run = (sql: string, params: G9SqlValue[] = []) => driver.run(session, [{ sql, params }]);
  const rows = async (sql: string, params: G9SqlValue[] = []) => (await driver.run(session, [{ sql, params }]))[0]!.rows as (readonly G9SqlValue[])[];

  // A downloaded task at server version 5 (as an apply writes it: not captured).
  await run('UPDATE g9_ctx SET applying = 1 WHERE id = 1');
  await run("INSERT INTO Task (Id, Title, CheckList, Status) VALUES (?1, 'T', ?2, 0)", [KEY, BASE]);
  await run('INSERT INTO g9_rows (tid, pk, server_ver, local_seq, dirty, dirty_mask, subs, rejected) VALUES (1, ?1, 5, 1, 0, 0, 1, 0)', [KEY]);
  await run('UPDATE g9_ctx SET applying = 0 WHERE id = 1');
  const reopen = async () => {
    await store.dispose();
    store = new G9SqliteSyncStore({ driver, databasePath: path });
    await store.initialize(model);
    return store;
  };
  return { store: () => store, run, rows, reopen };
}

function accepted(batchId: number, keys: string[]): G9DtPushResult {
  return {
    batchId,
    alreadyApplied: false,
    accepted: [{ tableId: 11, keys, versions: keys.map(() => 9), deleted: keys.map(() => false) }],
    rejections: [],
    conflicts: [],
    canonicalFrames: [],
    commandResults: [],
  } as unknown as G9DtPushResult;
}

describe('merge bases (ADR-0082)', () => {
  it('keeps the server value once, at the first edit of the column, in the edit itself', async () => {
    const d = await device(['CheckList']);
    await d.run("UPDATE Task SET Title = 'only the title' WHERE Id = ?1", [KEY]);
    expect(await d.rows('SELECT count(*) FROM g9_merge_base')).toEqual([[0]]);
    await d.run('UPDATE Task SET CheckList = \'[{"Id":"a","Done":true}]\' WHERE Id = ?1', [KEY]);
    await d.run('UPDATE Task SET CheckList = \'[{"Id":"a","Done":true},{"Id":"b"}]\' WHERE Id = ?1', [KEY]);
    expect(await d.rows('SELECT pk, col, value FROM g9_merge_base')).toEqual([[KEY, 1, BASE]]);

    // a row the server never had has no base
    await d.run("INSERT INTO Task (Id, Title, CheckList, Status) VALUES (?1, 'new', '[]', 0)", [NEW_KEY]);
    await d.run('UPDATE Task SET CheckList = \'[{"Id":"x"}]\' WHERE Id = ?1', [NEW_KEY]);
    expect(await d.rows('SELECT count(*) FROM g9_merge_base')).toEqual([[1]]);
  });

  it('uploads the base in an Upsert section after the rows, names the merge columns, and survives a restart', async () => {
    const d = await device(['CheckList']);
    await d.run('UPDATE Task SET CheckList = \'[{"Id":"a","Done":true}]\', Status = 3 WHERE Id = ?1', [KEY]);
    const store = await d.reopen();
    await store.saveHello(hello(['CheckList']));
    const batch = (await store.buildPushBatch([negotiated(['CheckList'])], 100, 1 << 20))!;

    expect(batch.tables).toEqual([{ tableId: 11, columns: ['Title', 'CheckList', 'Status'], mergeColumns: ['CheckList'] }]);
    const reader = openRowBatchSync(batch.frames[0]!);
    expect(reader.nextSection()).toBe(true);
    expect(reader.op).toBe(G9ERowBatchOp.Push);
    expect(reader.nextSection()).toBe(true);
    expect(reader.op).toBe(G9ERowBatchOp.Upsert);
    expect(reader.columnTypes).toEqual([T.String]);
    expect(reader.readRow()).toBe(true);
    expect(reader.key).toBe(KEY);
    expect(Number(reader.version)).toBe(1);
    expect(reader.getString(0)).toBe(BASE);
    expect(reader.readRow()).toBe(false);
  });

  it('sends no base and keeps none when the server merges nothing (an older server)', async () => {
    const d = await device(undefined);
    await d.run('UPDATE Task SET CheckList = \'[]\' WHERE Id = ?1', [KEY]);
    expect(await d.rows('SELECT count(*) FROM g9_merge_base')).toEqual([[0]]);
    expect(await d.rows("SELECT count(*) FROM sqlite_master WHERE name = 'g9_Task_mb'")).toEqual([[0]]);
    const batch = (await d.store().buildPushBatch([negotiated(undefined)], 100, 1 << 20))!;
    expect(batch.tables[0]!.mergeColumns).toBeUndefined();
  });

  it('drops the base once the server accepted the change', async () => {
    const d = await device(['CheckList']);
    await d.run('UPDATE Task SET CheckList = \'[]\' WHERE Id = ?1', [KEY]);
    const batch = (await d.store().buildPushBatch([negotiated(['CheckList'])], 100, 1 << 20))!;
    await d.store().applyPushResult(batch, accepted(batch.batchId, [KEY]));
    expect(await d.rows('SELECT count(*) FROM g9_merge_base')).toEqual([[0]]);
  });

  it('keeps what it SENT as the base of a row edited again before the answer', async () => {
    const d = await device(['CheckList']);
    await d.run('UPDATE Task SET CheckList = \'[{"Id":"a","Done":true}]\' WHERE Id = ?1', [KEY]);
    const batch = (await d.store().buildPushBatch([negotiated(['CheckList'])], 100, 1 << 20))!;
    await d.run('UPDATE Task SET CheckList = \'[{"Id":"a","Done":true},{"Id":"c"}]\' WHERE Id = ?1', [KEY]);
    await d.store().applyPushResult(batch, accepted(batch.batchId, [KEY]));
    expect(await d.rows('SELECT value, pushed, pushed_batch FROM g9_merge_base')).toEqual([['[{"Id":"a","Done":true}]', null, null]]);
  });

  it('keeps the original base when the server refused the change', async () => {
    const d = await device(['CheckList']);
    await d.run('UPDATE Task SET CheckList = \'[{"Id":"a","Done":true}]\' WHERE Id = ?1', [KEY]);
    const batch = (await d.store().buildPushBatch([negotiated(['CheckList'])], 100, 1 << 20))!;
    await d.run('UPDATE Task SET CheckList = \'[]\' WHERE Id = ?1', [KEY]);
    const refused = { ...accepted(batch.batchId, []), accepted: [], rejections: [{ tableId: 11, key: KEY, code: 'APP-NO' }] } as unknown as G9DtPushResult;
    await d.store().applyPushResult(batch, refused);
    expect(await d.rows('SELECT value FROM g9_merge_base')).toEqual([[BASE]]);
  });
});
