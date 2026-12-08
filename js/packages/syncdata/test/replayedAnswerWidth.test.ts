/// <reference types="node" />
import { mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { afterEach, describe, expect, it } from 'vitest';
import { G9EConflictPolicy, G9ESyncColumnType, G9ESyncDirection } from '../src/abstractions/enums.js';
import { G9SyncErrorCodes } from '../src/abstractions/errors.js';
import { G9Long } from '../src/abstractions/long.js';
import { G9SyncParameters } from '../src/abstractions/parameters.js';
import { G9SyncClientModelBuilder } from '../src/client/model.js';
import type { G9PushBatch } from '../src/client/storeTypes.js';
import type { G9DtHelloResult, G9DtNegotiatedTable, G9DtPushResult } from '../src/protocol/dtos.js';
import { G9ERowBatchOp } from '../src/protocol/rowBatch/format.js';
import { G9RowBatchWriter } from '../src/protocol/rowBatch/writer.js';
import { nodeSqliteDriver } from '../src/node/index.js';
import type { G9SqlValue } from '../src/sqlite/driver.js';
import { G9SqliteSyncStore } from '../src/sqlite/store.js';

// ADR-0092, the twin of .NET SqliteSyncStoreTests.A_replayed_answer_in_an_older_width_is_fetched_again_by_key_instead_of_failing_every_sync:
// the answer to a batch was lost, the app was updated (a column added), and the server replayed the stored answer - its canonical rows
// in the OLD width. Every sync failed ("the frame has 2 columns, 3 were negotiated") and the device was stuck.

const T = G9ESyncColumnType;
const model = new G9SyncClientModelBuilder()
  .table('farm.Trip', 'Trip', (t) => t.key('Id').column('Text', T.String).column('Extra', T.String).column('Mode', T.Int32))
  .build();
const SETTLED = '6f1c2a7e-3b4d-4e5f-8a9b-0c1d2e3f4a51';
const EDITED_AFTER = '6f1c2a7e-3b4d-4e5f-8a9b-0c1d2e3f4a52';
const CURRENT = '6f1c2a7e-3b4d-4e5f-8a9b-0c1d2e3f4a53';

const negotiated = {
  tableId: 11,
  name: 'farm.Trip',
  keyColumn: 'Id',
  keyType: T.Guid,
  columns: [
    { name: 'Text', type: T.String, nullable: true },
    { name: 'Extra', type: T.String, nullable: true },
    { name: 'Mode', type: T.Int32, nullable: true },
  ],
  computedColumns: [],
  readOnlyColumns: [],
  missingColumns: [],
  typeMismatchColumns: [],
  direction: G9ESyncDirection.Bidirectional,
  conflictPolicy: G9EConflictPolicy.ColumnMerge,
} as unknown as G9DtNegotiatedTable;

const hello = {
  epoch: 'e1',
  serverTimeUtcMs: Date.now(),
  protocolVersion: 1,
  tables: [negotiated],
  unknownTables: [],
  definitions: [],
  subscriptions: [],
  maxPushRows: 1000,
  maxPushBytes: 1 << 20,
} as unknown as G9DtHelloResult;

const cleanups: (() => Promise<void>)[] = [];
afterEach(async () => {
  for (const cleanup of cleanups.splice(0)) await cleanup();
});

async function device(keepLostConflicts = false) {
  const dir = mkdtempSync(join(tmpdir(), 'g9sync-replay-'));
  const driver = nodeSqliteDriver();
  const path = join(dir, 'device.db');
  const store = new G9SqliteSyncStore({ driver, databasePath: path, keepLostConflicts });
  await store.initialize(model);
  await store.saveHello(hello);
  const subscription = await store.ensureSubscription('trips', new G9SyncParameters(), false, null, false);
  const session = await driver.open({ path, create: true });
  cleanups.push(async () => {
    await driver.close(session);
    await store.dispose();
    rmSync(dir, { recursive: true, force: true });
  });
  const run = (sql: string, params: G9SqlValue[] = []) => driver.run(session, [{ sql, params }]);
  const one = async (sql: string, params: G9SqlValue[] = []) => (await driver.run(session, [{ sql, params }]))[0]!.rows[0] as readonly G9SqlValue[] | undefined;

  // Three trips the subscription holds at version 5, each edited by the device (pending at sequences 1-3); the batch covers them.
  await run('UPDATE g9_ctx SET applying = 1 WHERE id = 1');
  let seq = 0;
  for (const key of [SETTLED, EDITED_AFTER, CURRENT]) {
    await run("INSERT INTO Trip (Id, Text, Extra, Mode) VALUES (?1, 'mine', 'mine-extra', 2)", [key]);
    await run('INSERT INTO g9_rows (tid, pk, server_ver, local_seq, dirty, dirty_mask, subs, rejected) VALUES (1, ?1, 5, ?2, 1, 4, ?3, 0)', [
      key,
      ++seq,
      1 << subscription.slot,
    ]);
  }
  // Edited again AFTER the batch was built.
  await run('UPDATE g9_rows SET local_seq = 7, dirty_mask = 5 WHERE pk = ?1', [EDITED_AFTER]);
  await run('UPDATE g9_clock SET seq = 10 WHERE id = 1');
  await run('UPDATE g9_ctx SET applying = 0 WHERE id = 1');
  return { store, one, subscription };
}

const batch: G9PushBatch = {
  batchId: 1,
  maxSequence: 3,
  frames: [],
  tables: [{ tableId: 11, columns: ['Text', 'Extra', 'Mode'] }],
  rowCount: 3,
  truncated: false,
  rejectedLocally: 0,
  commands: [],
};

/** The stored answer: two rows in the width of the OLD model (no Mode), one in the current width. */
function answer(alreadyApplied: boolean, lostOnSettled = false): G9DtPushResult {
  const writer = new G9RowBatchWriter();
  writer.beginSection(G9ERowBatchOp.Upsert, 11, T.Guid, [T.String, T.String]);
  for (const key of [SETTLED, EDITED_AFTER]) {
    writer.beginRow(key, 20);
    writer.writeString('old');
    writer.writeString('old-extra');
    writer.endRow();
  }
  writer.endSection();
  writer.beginSection(G9ERowBatchOp.Upsert, 11, T.Guid, [T.String, T.String, T.Int32]);
  writer.beginRow(CURRENT, 21);
  writer.writeString('server');
  writer.writeString('server-extra');
  writer.writeInt32(3);
  writer.endRow();
  writer.endSection();
  return {
    batchId: 1,
    alreadyApplied,
    accepted: lostOnSettled
      ? [{ tableId: 11, keys: [EDITED_AFTER, CURRENT], versions: [20, 21], deleted: [false, false] }]
      : [{ tableId: 11, keys: [SETTLED, EDITED_AFTER, CURRENT], versions: [20, 20, 21], deleted: [false, false, false] }],
    rejections: [],
    conflicts: lostOnSettled
      ? [{ tableId: 11, key: SETTLED, code: G9SyncErrorCodes.ConflictServerWins, serverChangedMask: G9Long.MINUS_ONE, partiallyApplied: false }]
      : [],
    canonicalFrames: [writer.toFrame({ compression: 0 })],
    commandResults: [],
  } as unknown as G9DtPushResult;
}

describe('a replayed push answer in an older width (ADR-0092)', () => {
  it('fetches its rows again by key instead of failing every sync; a fresh answer in that width is still an error', async () => {
    const { store, one, subscription } = await device();

    await expect(store.applyPushResult(batch, answer(false))).rejects.toThrow(/the frame has 2 columns, 3 were negotiated/);

    const report = await store.applyPushResult(batch, answer(true));

    expect(report.accepted).toBe(3);
    const state = async (key: string) => (await one('SELECT dirty, dirty_mask, server_ver FROM g9_rows WHERE pk = ?1', [key]))?.map(Number);
    expect(await state(SETTLED)).toEqual([0, 0, -1]);
    expect(await one('SELECT Text, Extra, Mode FROM Trip WHERE Id = ?1', [SETTLED])).toEqual(['mine', 'mine-extra', 2]);
    const editedAfter = await state(EDITED_AFTER);
    expect(editedAfter?.[0]).toBe(1);
    expect(editedAfter?.[2]).toBe(20);
    expect(await state(CURRENT)).toEqual([0, 0, 21]);
    expect(await one('SELECT Text, Extra, Mode FROM Trip WHERE Id = ?1', [CURRENT])).toEqual(['server', 'server-extra', 3]);
    expect(await store.readRevertedRows()).toEqual([{ subscriptionKey: subscription.key, table: 'farm.Trip', key: SETTLED }]);
  });

  it('keeps a conflict the device lost on such a row with every lost column, naming no server values it never read', async () => {
    const { store, one } = await device(true);

    const report = await store.applyPushResult(batch, answer(true, true));

    expect(report.conflictsKept).toBe(1);
    expect(report.conflictsSameValue).toBe(0);
    expect(await one('SELECT Text, Extra, Mode FROM Trip WHERE Id = ?1', [SETTLED])).toEqual(['mine', 'mine-extra', 2]);
    const meta = await one('SELECT dirty, rejected, server_ver FROM g9_rows WHERE pk = ?1', [SETTLED]);
    expect(meta?.map(Number)).toEqual([1, 1, -1]);
    const rejection = (await store.getRejections()).find((r) => r.key === SETTLED);
    expect(rejection?.code).toBe(G9SyncErrorCodes.ConflictServerWins);
    expect(rejection?.column).toBe('Mode');
    expect(rejection?.details ?? null).toBeNull();
    expect(await store.readRevertedRows()).toEqual([]);
  });
});
