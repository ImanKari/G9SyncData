/// <reference types="node" />
import { mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { afterEach, describe, expect, it } from 'vitest';
import { G9SyncDigest } from '../src/abstractions/digest.js';
import { G9EConflictPolicy, G9ESyncColumnType, G9ESyncDirection } from '../src/abstractions/enums.js';
import { G9Long } from '../src/abstractions/long.js';
import { G9SyncParameters } from '../src/abstractions/parameters.js';
import { G9SyncClientModelBuilder } from '../src/client/model.js';
import type { G9DtNegotiatedTable } from '../src/protocol/dtos.js';
import { nodeSqliteDriver } from '../src/node/index.js';
import type { G9SqlValue } from '../src/sqlite/driver.js';
import { EPHEMERAL_MEMBER_SQL } from '../src/sqlite/query.js';
import { G9SqliteSyncStore } from '../src/sqlite/store.js';

// 1.5.31 (ADR-0089): an ephemeral subscription's rows are read FROM its membership list. A site of 1,700 rows in a farm table of 120,000
// made every digest query scan the table and probe the list per row (700-830 ms a query on a mid-range Android phone). The C# twin:
// EphemeralDigestTests.

const model = new G9SyncClientModelBuilder().table('farm.Tree', 'Tree', (t) => t.key('Id').column('Code', G9ESyncColumnType.String)).build();
const TREE = {
  tableId: 1,
  name: 'farm.Tree',
  keyColumn: 'Id',
  keyType: G9ESyncColumnType.String,
  columns: [{ name: 'Code', type: G9ESyncColumnType.String, nullable: true }],
  computedColumns: [],
  readOnlyColumns: [],
  missingColumns: [],
  typeMismatchColumns: [],
  direction: G9ESyncDirection.Bidirectional,
  conflictPolicy: G9EConflictPolicy.ColumnMerge,
} as unknown as G9DtNegotiatedTable;

const cleanups: (() => Promise<void>)[] = [];
afterEach(async () => {
  for (const cleanup of cleanups.splice(0)) await cleanup();
});

describe('an ephemeral subscription is read from its membership list (ADR-0089)', () => {
  it('digest and local entries are exactly its member rows, and SQLite looks each up by key instead of scanning the table', async () => {
    const dir = mkdtempSync(join(tmpdir(), 'g9sync-ephdigest-'));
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

    const site = await store.ensureSubscription('site', G9SyncParameters.fromValues({ site: 'a' }), true, 3_600_000, false);
    const other = await store.ensureSubscription('site', G9SyncParameters.fromValues({ site: 'b' }), true, 3_600_000, false);
    // 6,000 tracked rows; every 20th belongs to site a, every 7th to site b. One member of a is deleted and one is a local insert
    // (dirty 2): neither counts, exactly as before.
    await run(
      'WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < 5999) ' +
        "INSERT INTO g9_rows (tid, pk, server_ver, deleted, dirty) SELECT 1, 'tree-' || i, i + 1, i = 40, CASE WHEN i = 60 THEN 2 ELSE 0 END FROM n",
    );
    await run(`WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 20 FROM n WHERE i < 5980) INSERT INTO g9_ephemeral_rows (sub_key, tid, pk) SELECT ?1, 1, 'tree-' || i FROM n`, [site.key]);
    await run(`WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 7 FROM n WHERE i < 5992) INSERT INTO g9_ephemeral_rows (sub_key, tid, pk) SELECT ?1, 1, 'tree-' || i FROM n`, [other.key]);

    const expected = new Map<string, number>();
    for (let i = 0; i < 6000; i += 20) if (i !== 40 && i !== 60) expected.set('tree-' + i, i + 1);
    const counts = new Array<number>(256).fill(0);
    const digests = new Array<G9Long>(256).fill(G9Long.ZERO);
    for (const [key, version] of expected) {
      const bucket = G9SyncDigest.getBucket(key);
      counts[bucket] = (counts[bucket] as number) + 1;
      digests[bucket] = (digests[bucket] as G9Long).xor(G9SyncDigest.getRowHash(key, G9Long.fromNumber(version)));
    }

    // Twice: the first digest fills the cached hashes, the second reads them.
    for (let pass = 0; pass < 2; pass++) {
      const digest = await store.computeDigest(site.key, TREE);
      expect(digest.counts).toEqual(counts);
      expect(digest.digests.map((d) => d.toString())).toEqual(digests.map((d) => d.toString()));
    }
    const all = new Set<number>();
    for (let b = 0; b < 256; b++) all.add(b);
    const entries = await store.readLocalEntries(site.key, TREE, all, new Set());
    expect(entries.map((e) => e.key).sort()).toEqual([...expected.keys()].sort());
    expect(entries.every((e) => e.member)).toBe(true);

    const plan = (await store.reader().query(`EXPLAIN QUERY PLAN SELECT count(*) FROM g9_rows r WHERE r.tid = $t AND ${EPHEMERAL_MEMBER_SQL}`, { $t: 1, $sub: site.key, $mt: 1 }))
      .map((r) => String(r[3]))
      .join(' | ');
    expect(plan).toMatch(/SEARCH r USING PRIMARY KEY \(tid=\? AND pk=\?\)/);
    expect(plan).not.toMatch(/SCAN r/);
  });
});
