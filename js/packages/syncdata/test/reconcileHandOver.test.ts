/// <reference types="node" />
import { mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { afterEach, describe, expect, it } from 'vitest';
import { G9SyncDigest } from '../src/abstractions/digest.js';
import { G9ESyncColumnType, G9ESyncDirection } from '../src/abstractions/enums.js';
import { G9Long } from '../src/abstractions/long.js';
import { G9SyncParameters } from '../src/abstractions/parameters.js';
import { G9SyncClientModelBuilder } from '../src/client/model.js';
import { G9EApplyStep, G9EReconcileStep, G9ESyncPhase, G9SyncProgressTracker, type G9DtSyncProgress } from '../src/client/progress.js';
import { nodeSqliteDriver } from '../src/node/index.js';
import type { G9DtNegotiatedTable, G9DtTableDigest } from '../src/protocol/dtos.js';
import type { G9SqlValue } from '../src/sqlite/driver.js';
import { G9SqliteSyncStore } from '../src/sqlite/store.js';

// ADR-0083 on the TypeScript store: a digest from the cached row hashes (one SQL aggregate) equals the digest computed row by row,
// before and after versions change under the cache; the hand-over marks member rows unconfirmed and clears the cursor; the
// reconciliation reports its steps.

const model = new G9SyncClientModelBuilder().table('farm.Note', 'Note', (t) => t.key('Id').column('Text', G9ESyncColumnType.String)).build();
const table: G9DtNegotiatedTable = {
  tableId: 1,
  name: 'farm.Note',
  keyColumn: 'Id',
  keyType: G9ESyncColumnType.Guid,
  columns: [{ name: 'Text', type: G9ESyncColumnType.String, nullable: true }],
  computedColumns: [],
  readOnlyColumns: [],
  missingColumns: [],
  typeMismatchColumns: [],
  direction: G9ESyncDirection.Bidirectional,
  conflictPolicy: 0,
};

const cleanups: (() => Promise<void>)[] = [];
afterEach(async () => {
  for (const cleanup of cleanups.splice(0)) await cleanup();
});

const key = (i: number): string => `00000000-0000-4000-8000-${i.toString(16).padStart(12, '0')}`;

async function open(rows: number) {
  const dir = mkdtempSync(join(tmpdir(), 'g9sync-handover-'));
  const driver = nodeSqliteDriver();
  const path = join(dir, 'device.db');
  const store = new G9SqliteSyncStore({ driver, databasePath: path });
  await store.initialize(model);
  const session = await driver.open({ path, create: true });
  cleanups.push(async () => {
    await driver.close(session);
    await store.dispose();
    rmSync(dir, { recursive: true, force: true });
  });
  const run = (sql: string, params: G9SqlValue[] = []) => driver.run(session, [{ sql, params }]);
  const north = await store.ensureSubscription('north', G9SyncParameters.fromValues(null), false, null, false);
  const south = await store.ensureSubscription('south', G9SyncParameters.fromValues(null), false, null, false);
  await run('UPDATE g9_ctx SET applying = 1 WHERE id = 1');
  // Every row in north; every third also in south; versions 1..7.
  await run(
    `WITH RECURSIVE g(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM g WHERE i < ?1) ` +
      `INSERT INTO g9_rows (tid, pk, server_ver, subs) SELECT 1, '00000000-0000-4000-8000-' || substr('000000000000' || lower(printf('%x', i)), -12), 1 + i % 7, ` +
      `?2 | CASE WHEN i % 3 = 0 THEN ?3 ELSE 0 END FROM g`,
    [rows, 2 ** north.slot, 2 ** south.slot],
  );
  await run('UPDATE g9_ctx SET applying = 0 WHERE id = 1');
  return { store, run, north, south };
}

/** The digest computed row by row from what g9_rows holds - what the store did before ADR-0083. */
async function expected(run: (sql: string, params?: G9SqlValue[]) => Promise<readonly { rows: readonly (readonly G9SqlValue[])[] }[]>, bit: number): Promise<G9DtTableDigest> {
  const digests = Array.from({ length: 256 }, () => G9Long.ZERO);
  const counts = new Array<number>(256).fill(0);
  const sampleDigests = Array.from({ length: 512 }, () => G9Long.ZERO);
  const sampleCounts = new Array<number>(512).fill(0);
  const result = await run('SELECT pk, server_ver FROM g9_rows WHERE tid = 1 AND deleted = 0 AND dirty <> 2 AND (subs & ?1) <> 0', [bit]);
  for (const row of result[0]!.rows) {
    const k = String(row[0]);
    const both = G9SyncDigest.getBucketAndCell(k);
    const hash = G9SyncDigest.getRowHash(k, Number(row[1]));
    const bucket = both >> 8;
    digests[bucket] = digests[bucket]!.xor(hash);
    counts[bucket]!++;
    const at = G9SyncDigest.SampleBuckets.indexOf(bucket);
    if (at >= 0) {
      const cell = at * 256 + (both & 255);
      sampleDigests[cell] = sampleDigests[cell]!.xor(hash);
      sampleCounts[cell]!++;
    }
  }
  return { tableId: 1, computedColumns: [], digests, counts, sampleBuckets: [...G9SyncDigest.SampleBuckets], sampleDigests, sampleCounts };
}

function same(actual: G9DtTableDigest, wanted: G9DtTableDigest): void {
  expect(actual.counts).toEqual(wanted.counts);
  expect(actual.digests.map((d) => d.toString())).toEqual(wanted.digests.map((d) => d.toString()));
  expect(actual.sampleBuckets ?? []).toEqual(wanted.sampleBuckets);
  expect((actual.sampleCounts ?? []).slice()).toEqual(wanted.sampleCounts);
  expect((actual.sampleDigests ?? []).map((d) => d.toString())).toEqual(wanted.sampleDigests!.map((d) => d.toString()));
}

describe('the reconciliation hand-over on the TypeScript store (ADR-0083)', () => {
  it('a digest from cached row hashes equals the row-by-row digest, and follows versions that change under the cache', async () => {
    const { store, run, north, south } = await open(3000);
    same(await store.computeDigest('north', table), await expected(run, 2 ** north.slot));
    same(await store.computeDigest('south', table), await expected(run, 2 ** south.slot));
    const cached = await run('SELECT count(*) FROM g9_rows WHERE rh IS NOT NULL AND rh_ver = server_ver');
    expect(Number(cached[0]!.rows[0]![0])).toBe(3000);

    // Versions change, a row is deleted locally, a row of 2^40: the stale hashes are refreshed, the excluded row is left out.
    await run('UPDATE g9_ctx SET applying = 1 WHERE id = 1');
    await run('UPDATE g9_rows SET server_ver = server_ver + 1000 WHERE (CAST(substr(pk, -4) AS INTEGER) % 5) = 0');
    await run("UPDATE g9_rows SET server_ver = 1099511627776 WHERE pk = ?1", [key(7)]);
    await run("UPDATE g9_rows SET dirty = 2 WHERE pk = ?1", [key(11)]);
    await run('UPDATE g9_ctx SET applying = 0 WHERE id = 1');
    same(await store.computeDigest('north', table), await expected(run, 2 ** north.slot));
  });

  it('a small table sends no sample', async () => {
    const { store } = await open(200);
    const digest = await store.computeDigest('north', table);
    expect(digest.sampleBuckets ?? []).toEqual([]);
    expect(digest.counts.reduce((a, b) => a + b, 0)).toBe(200);
  });

  it('markForSnapshot marks only the subscription’s member rows and clears its cursor', async () => {
    const { store, run, north, south } = await open(300);
    await run("UPDATE g9_subscriptions SET cursor = 'c' WHERE key IN ('north', 'south')");
    expect(store.supportsSnapshotHandOver).toBe(true);
    expect(await store.markForSnapshot('south', [table])).toBe(100);
    const marked = await run('SELECT count(*), sum((subs & ?1) <> 0) FROM g9_rows WHERE unconfirmed <> 0', [2 ** south.slot]);
    expect(marked[0]!.rows[0]!.map(Number)).toEqual([100, 100]);
    const cursors = await run('SELECT key, cursor FROM g9_subscriptions ORDER BY key');
    expect(cursors[0]!.rows.map((r) => [String(r[0]), r[1]])).toEqual([
      ['north', 'c'],
      ['south', null],
    ]);
    expect(north.slot).not.toBe(south.slot);
  });

  it('the progress of a reconciliation carries its step and real counts, and None outside the phase', () => {
    const samples: G9DtSyncProgress[] = [];
    const tracker = new G9SyncProgressTracker('run', (p) => samples.push(p), () => 0, 1000);
    tracker.plan(G9ESyncPhase.Reconciling, 1000);
    tracker.enter(G9ESyncPhase.Reconciling);
    tracker.reportReconcile(G9EReconcileStep.Digesting, 3, 9, 0.1, 'farm.Note', 'north');
    tracker.reportReconcile(G9EReconcileStep.Fetching, 12_000, 40_000, 0.5, 'farm.Note', 'north');
    const last = samples[samples.length - 1]!;
    expect(last.reconcileStep).toBe(G9EReconcileStep.Fetching);
    expect([last.rowsDone, last.rowsTotal, last.table]).toEqual([12_000, 40_000, 'farm.Note']);
    expect(samples.some((s) => s.reconcileStep === G9EReconcileStep.Digesting && s.rowsDone === 3 && s.rowsTotal === 9)).toBe(true);
    tracker.enter(G9ESyncPhase.Applying);
    tracker.report(1);
    expect(samples[samples.length - 1]!.reconcileStep).toBe(G9EReconcileStep.None);
    tracker.dispose();
  });

  it('after a hand-over the Applying bar keeps a tail for moving out, and MovingOut fills it with its own counts (1.5.26)', () => {
    const samples: G9DtSyncProgress[] = [];
    const tracker = new G9SyncProgressTracker('run', (p) => samples.push(p), () => 0, 0);
    tracker.plan(G9ESyncPhase.Applying, 1000);
    tracker.reserveApplyTail(0.1);
    tracker.enter(G9ESyncPhase.Applying, 1000);
    tracker.report(1000);
    const rowsDone = samples[samples.length - 1]!;
    expect(rowsDone.phaseFraction).toBeCloseTo(0.9, 5);
    expect(rowsDone.applyStep).toBe(G9EApplyStep.Rows);
    tracker.reportApplyStep(G9EApplyStep.MovingOut, 0, 30_000, null);
    tracker.reportApplyStep(G9EApplyStep.MovingOut, 15_000, 30_000, 'Pot');
    const half = samples[samples.length - 1]!;
    expect([half.applyStep, half.rowsDone, half.rowsTotal, half.table]).toEqual([G9EApplyStep.MovingOut, 15_000, 30_000, 'Pot']);
    expect(half.phaseFraction).toBeCloseTo(0.95, 5);
    expect(half.overall).toBeGreaterThan(rowsDone.overall);
    tracker.report(1000); // rows again: the phase's own total comes back, the bar never goes back
    const back = samples[samples.length - 1]!;
    expect([back.applyStep, back.rowsTotal]).toEqual([G9EApplyStep.Rows, 1000]);
    expect(back.overall).toBeGreaterThanOrEqual(half.overall);
    tracker.dispose();
  });
});
