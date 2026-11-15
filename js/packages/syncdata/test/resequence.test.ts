/// <reference types="node" />
import { mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { afterEach, describe, expect, it } from 'vitest';
import { G9ESyncColumnType } from '../src/abstractions/enums.js';
import { G9SyncClientModelBuilder } from '../src/client/model.js';
import { nodeSqliteDriver } from '../src/node/index.js';
import type { G9SqlValue } from '../src/sqlite/driver.js';
import { G9SqliteSyncStore } from '../src/sqlite/store.js';

// The twin of .NET 1.5.22 ResequencePendingAsync (ADR-0080). An application that queued 1,243 parents before their 1,243 children
// puts each pair side by side, so one push batch - a prefix of the queue - carries a parent with the row that puts it in scope.

const model = new G9SyncClientModelBuilder()
  .table('farm.Note', 'Note', (t) => t.key('Id').column('Text', G9ESyncColumnType.String))
  .table('farm.Tag', 'Tag', (t) => t.key('Id').column('Text', G9ESyncColumnType.String))
  .build();
const N = (n: number): string => `6f1c2a7e-3b4d-4e5f-8a9b-0c1d2e3f4a5${n}`;

const cleanups: (() => Promise<void>)[] = [];
afterEach(async () => {
  for (const cleanup of cleanups.splice(0)) await cleanup();
});

async function open() {
  const dir = mkdtempSync(join(tmpdir(), 'g9sync-reseq-'));
  const driver = nodeSqliteDriver();
  const path = join(dir, 'device.db');
  const store = new G9SqliteSyncStore({ driver, databasePath: path });
  await store.initialize(model);
  const session = await driver.open({ path, create: true });
  cleanups.push(async () => {
    await driver.close(session);
    await store.dispose();
    rmSync(dir, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  });
  const run = (sql: string, params: G9SqlValue[] = []) => driver.run(session, [{ sql, params }]);
  const all = async (sql: string, params: G9SqlValue[] = []) => (await driver.run(session, [{ sql, params }]))[0]!.rows;
  return { store, run, all };
}

describe('resequencePending (ResequencePendingAsync twin)', () => {
  it('puts each parent next to its child, after everything queued, and leaves values and rejections alone', async () => {
    const { store, run, all } = await open();
    // Captured by the triggers, in this order: two parents (Note), then their children (Tag), then one clean row.
    await run("INSERT INTO Note (Id, Text) VALUES (?1, 'p1')", [N(1)]);
    await run("INSERT INTO Note (Id, Text) VALUES (?1, 'p2')", [N(2)]);
    await run("INSERT INTO Tag (Id, Text) VALUES (?1, 'c1')", [N(3)]);
    await run("INSERT INTO Tag (Id, Text) VALUES (?1, 'c2')", [N(4)]);
    await run('UPDATE g9_rows SET rejected = 1 WHERE pk = ?1', [N(1)]);
    const before = (await all('SELECT max(local_seq) FROM g9_rows'))[0]![0] as number;

    const moved = await store.resequencePending([
      { localTable: 'Note', key: N(1) },
      { localTable: 'Tag', key: N(3).toUpperCase() },
      { localTable: 'Note', key: N(2) },
      { localTable: 'Tag', key: N(4) },
    ]);

    expect(moved).toBe(4);
    const order = (await all('SELECT pk FROM g9_rows ORDER BY local_seq')).map((r) => r[0]);
    expect(order).toEqual([N(1), N(3), N(2), N(4)]);
    const seqs = (await all('SELECT local_seq FROM g9_rows ORDER BY local_seq')).map((r) => r[0] as number);
    expect(seqs[0]).toBe(before + 1);
    expect((await all('SELECT seq FROM g9_clock WHERE id = 1'))[0]![0]).toBe(before + 4);
    expect((await all('SELECT rejected, dirty FROM g9_rows WHERE pk = ?1', [N(1)]))[0]).toEqual([1, 1]);
    expect((await all('SELECT Text FROM Note WHERE Id = ?1', [N(2)]))[0]![0]).toBe('p2');
  });

  it('moves the rows of the batch in flight too (1.5.23), and skips clean rows and unknown keys', async () => {
    const { store, run, all } = await open();
    await run("INSERT INTO Note (Id, Text) VALUES (?1, 'in flight')", [N(1)]);
    await run("INSERT INTO Note (Id, Text) VALUES (?1, 'pending')", [N(2)]);
    await run("INSERT INTO Note (Id, Text) VALUES (?1, 'clean')", [N(3)]);
    await run('UPDATE g9_rows SET dirty = 0, dirty_mask = 0 WHERE pk = ?1', [N(3)]);
    const inflight = (await all('SELECT local_seq FROM g9_rows WHERE pk = ?1', [N(1)]))[0]![0] as number;
    await run("INSERT INTO g9_meta (key, value) VALUES ('inflight_max_seq', ?1)", [String(inflight)]);

    const moved = await store.resequencePending([
      { localTable: 'Note', key: N(2) },
      { localTable: 'Note', key: N(1) },
      { localTable: 'Note', key: N(3) },
      { localTable: 'Note', key: N(9) },
    ]);
    // A tablet upgraded in the middle of a push: 1.5.22 left the in-flight rows in front and the queue crawled on.
    expect(moved).toBe(2);
    expect((await all('SELECT pk FROM g9_rows WHERE dirty <> 0 ORDER BY local_seq', []))).toEqual([[N(2)], [N(1)]]);
    expect((await all('SELECT local_seq FROM g9_rows WHERE pk = ?1', [N(1)]))[0]![0]).toBeGreaterThan(inflight);
  });
});
