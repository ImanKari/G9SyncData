// Twin of G9SyncData.Client.Sqlite/G9CSqliteSyncStore.Query.cs: staging, reconciliation reads, pending counts, change
// feed, rejections, run reports and statistics.
import { G9SyncDigest } from '../abstractions/digest.js';
import { G9SyncKey } from '../abstractions/key.js';
import { G9Long, parseJson } from '../abstractions/long.js';
import { guidToN, tryNormalizeGuid } from '../abstractions/guid.js';
import type {
  G9ChangeFeedEntry,
  G9ChangeFeedKeyFilter,
  G9LocalRowEntry,
  G9PendingSummary,
  G9PendingTable,
  G9ResumePoint,
  G9StagedPull,
  G9SubscriptionPending,
  G9SyncRejection,
  G9ReconcileRecord,
  G9SyncRunReport,
} from '../client/storeTypes.js';
import { validateChangeFeedKeyFilter } from '../client/storeTypes.js';
import type { G9DtNegotiatedTable, G9DtSyncChunk, G9DtTableDigest } from '../protocol/dtos.js';
import { readContinuation, readPullPlan } from '../protocol/wire.js';
import { asLong, asNumber, asOptionalString, asString, statementsOf, type G9SqliteConnection } from './connection.js';
import type { G9SqlValue } from './driver.js';
import { findByServerName, getLocal, persistedJson, readSubscriptions, type LocalTable, type StoreInternals } from './internals.js';
import { isListSlot } from './members.js';
import { allColumnsMask, bit, keyExpression, literal, NOW_MS, quote } from './sql.js';
import { deleteFiles, forgetPendingSegments, persistedPlan, stageFileSegment, takeStagedFiles } from './snapshotFiles.js';
import { formatTicks, ticksOf, ticksToUnixMs } from './values.js';
import { createSlicer } from '../internal/abort.js';

// ================================================================ staging

export async function readStagedRun(connection: G9SqliteConnection, runId: string): Promise<G9StagedPull | null> {
  const rows = await connection.query('SELECT plan_json, backfills_json, created_utc, generation, stage_seq, from_cursors_json FROM g9_stage_runs WHERE run_id = $r', {
    $r: runId,
  });
  const r = rows[0];
  if (!r) return null;
  const backfills = r[1] === null ? [] : (parseJson(asString(r[1])) as { tableId?: number; columns?: string[] }[]);
  const fromCursors = r[5] === null ? {} : (JSON.parse(asString(r[5])) as { [key: string]: string | null });
  return {
    runId,
    plan: readPullPlan(parseJson(asString(r[0]))),
    backfills: (Array.isArray(backfills) ? backfills : []).map((b) => ({ tableId: Number(b.tableId ?? 0), columns: Array.isArray(b.columns) ? b.columns.map(String) : [] })),
    createdUtcMs: asNumber(r[2]),
    generation: asOptionalString(r[3]),
    stageSequence: asNumber(r[4]),
    plannedFromCursors: fromCursors ?? {},
  };
}

export async function getStagedPull(store: StoreInternals, generation: string | null): Promise<G9StagedPull | null> {
  const connection = store.reader();
  const runId =
    generation === null
      ? await connection.scalar('SELECT run_id FROM g9_stage_runs ORDER BY created_utc DESC LIMIT 1')
      : await connection.scalar('SELECT run_id FROM g9_stage_runs WHERE generation = $g ORDER BY created_utc DESC LIMIT 1', { $g: generation });
  return runId === null ? null : readStagedRun(connection, asString(runId));
}

export async function pruneStagedPulls(store: StoreInternals, olderThanUtcMs: number, maxBytes: number, keepGeneration: string | null): Promise<number> {
  let files: string[] = [];
  const pruned = await store.writeLock.run(() =>
    store.writer().transaction('immediate', async () => {
      const connection = store.writer();
      const doomed = (await connection.query('SELECT run_id FROM g9_stage_runs WHERE created_utc < $c', { $c: olderThanUtcMs })).map((r) => asString(r[0]));
      // The byte cap is for the stages nobody is about to resume: newest first, past the cap they go (ADR-0060).
      let kept = 0;
      for (const r of await connection.query(
        'SELECT r.run_id, (SELECT coalesce(sum(length(payload)), 0) FROM g9_stage s WHERE s.run_id = r.run_id) ' +
          '+ (SELECT coalesce(sum(bytes_received), 0) FROM g9_stage_files f WHERE f.run_id = r.run_id) FROM g9_stage_runs r ' +
          'WHERE r.created_utc >= $c AND (r.generation IS NULL OR r.generation <> $g) ORDER BY r.created_utc DESC',
        { $c: olderThanUtcMs, $g: keepGeneration ?? '' },
      )) {
        kept += asNumber(r[1]);
        if (kept > Math.max(0, maxBytes)) doomed.push(asString(r[0]));
      }
      for (const runId of doomed) {
        files = files.concat(await takeStagedFiles(connection, '$r', { $r: runId }));
        await connection.exec('DELETE FROM g9_stage WHERE run_id = $r; DELETE FROM g9_stage_runs WHERE run_id = $r', { $r: runId });
      }
      return doomed.length;
    }),
  );
  await deleteFiles(store, files);
  return pruned;
}

export async function discardAllStagedPulls(store: StoreInternals): Promise<number> {
  let files: string[] = [];
  const count = await store.writeLock.run(() =>
    store.writer().transaction('immediate', async () => {
      const connection = store.writer();
      const count = asNumber(await connection.scalar('SELECT count(*) FROM g9_stage_runs'));
      files = await takeStagedFiles(connection, 'SELECT run_id FROM g9_stage_files');
      await connection.exec('DELETE FROM g9_stage; DELETE FROM g9_stage_runs;');
      return count;
    }),
  );
  await deleteFiles(store, files);
  return count;
}

export async function beginStagedPull(store: StoreInternals, pull: G9StagedPull): Promise<void> {
  let replaced: string[] = [];
  await store.writeLock.run(() =>
    store.writer().transaction('immediate', async () => {
      const connection = store.writer();
      // Only the stage this one replaces goes: the same generation (ADR-0060).
      replaced = await takeStagedFiles(connection, 'SELECT run_id FROM g9_stage_runs WHERE generation IS $g', { $g: pull.generation });
      await connection.exec(
        'DELETE FROM g9_stage WHERE run_id IN (SELECT run_id FROM g9_stage_runs WHERE generation IS $g); DELETE FROM g9_stage_runs WHERE generation IS $g',
        { $g: pull.generation },
      );
      // Read inside the transaction that inserts the run: rows written after it are newer than the stage (ADR-0046).
      const stageSequence = asNumber(await connection.scalar('SELECT seq FROM g9_clock WHERE id = 1'));
      const fromCursors: { [key: string]: string | null } = {};
      for (const key of Object.keys(pull.plannedFromCursors)) fromCursors[key] = pull.plannedFromCursors[key] ?? null;
      await connection.exec(
        'INSERT INTO g9_stage_runs (run_id, plan_json, backfills_json, created_utc, complete, generation, stage_seq, from_cursors_json) VALUES ($r, $p, $b, $c, 0, $g, $s, $f)',
        {
          $r: pull.runId,
          $p: persistedPlan(pull.plan),
          $b: persistedJson(pull.backfills),
          $c: pull.createdUtcMs,
          $g: pull.generation,
          $s: stageSequence,
          // Dictionary<string, string?>: a null value stays (DefaultIgnoreCondition only drops null PROPERTIES).
          $f: JSON.stringify(fromCursors),
        },
      );
    }),
  );
  await deleteFiles(store, replaced);
}

export async function stageChunk(store: StoreInternals, runId: string, chunk: G9DtSyncChunk, durability: (connection: G9SqliteConnection) => Promise<(() => Promise<void>) | null>): Promise<void> {
  await store.writeLock.run(async () => {
    const connection = store.writer();
    if (chunk.file) {
      // A snapshot-file segment goes to its place in the staged file, not into g9_stage (ADR-0072).
      await stageFileSegment(store, runId, chunk);
      return;
    }
    const restore = await durability(connection);
    try {
      // One transaction, one bridge call (a chunk used to cost ~7: PRAGMA reads, begin, insert, commit — LES-0056).
      await connection.runAtomic([
        ...statementsOf('INSERT OR REPLACE INTO g9_stage (run_id, seq, subscription_key, row_count, continuation_json, payload) VALUES ($r, $s, $k, $n, $c, $p)', {
          $r: runId,
          $s: chunk.sequence,
          $k: chunk.subscriptionKey ?? null,
          $n: chunk.rowCount,
          $c: chunk.continuation ? persistedJson(chunk.continuation) : null,
          $p: chunk.payload ?? null,
        }),
        ...(chunk.isFinal ? statementsOf('UPDATE g9_stage_runs SET complete = 1 WHERE run_id = $r', { $r: runId }) : []),
      ]);
    } finally {
      if (restore) await restore();
    }
  });
}

export async function getResumePoint(store: StoreInternals, runId: string): Promise<G9ResumePoint> {
  return store.writeLock.run(() =>
    store.writer().transaction('immediate', async () => {
      const connection = store.writer();
      const flag = await connection.scalar('SELECT complete FROM g9_stage_runs WHERE run_id = $r', { $r: runId });
      const complete = typeof flag === 'number' && flag !== 0;
      // A resumed stream starts at the last durable checkpoint of a snapshot file.
      forgetPendingSegments(store, runId);
      let continuation = null;
      let lastSequence = -1;
      if (!complete) {
        const rows = await connection.query('SELECT seq, continuation_json FROM g9_stage WHERE run_id = $r AND continuation_json IS NOT NULL ORDER BY seq DESC LIMIT 1', { $r: runId });
        const r = rows[0];
        if (r) {
          lastSequence = asNumber(r[0]);
          continuation = readContinuation(parseJson(asString(r[1])));
        }
        await connection.exec('DELETE FROM g9_stage WHERE run_id = $r AND seq > $s', { $r: runId, $s: lastSequence });
      }
      const totals = (
        await connection.query(
          'SELECT coalesce(sum(row_count), 0), coalesce(sum(length(payload)), 0) + (SELECT coalesce(sum(bytes_received), 0) FROM g9_stage_files WHERE run_id = $r) ' +
            'FROM g9_stage WHERE run_id = $r',
          { $r: runId },
        )
      )[0];
      return { continuation, stagedRows: totals ? asNumber(totals[0]) : 0, stagedBytes: totals ? asNumber(totals[1]) : 0, complete };
    }),
  );
}

export async function discardStagedPull(store: StoreInternals, runId: string): Promise<void> {
  let files: string[] = [];
  await store.writeLock.run(() =>
    store.writer().transaction('immediate', async () => {
      const connection = store.writer();
      files = await takeStagedFiles(connection, '$r', { $r: runId });
      await connection.exec('DELETE FROM g9_stage WHERE run_id = $r; DELETE FROM g9_stage_runs WHERE run_id = $r', { $r: runId });
    }),
  );
  forgetPendingSegments(store, runId);
  await deleteFiles(store, files);
}

// ================================================================ reconciliation reads

function computedColumns(local: LocalTable, table: G9DtNegotiatedTable): string[] {
  return table.computedColumns.filter((c) => local.model.indexOf(c) >= 0);
}

/**
 * The member condition of a subscription's rows of table `tid`, on alias `r`: its bit, or the ephemeral membership table. An
 * ephemeral subscription's rows are found FROM its membership list (1.5.31, ADR-0089): `r.pk IN (list)` makes SQLite read the list
 * and look each row up by its key, where the `EXISTS` it replaced scanned every row of the table and probed the list per row - a
 * site of 1,700 rows in a farm table of 120,000 cost 18.6 ms on a desktop and 700-830 ms on a mid-range Android phone, per query.
 */
export const EPHEMERAL_MEMBER_SQL = 'r.pk IN (SELECT e.pk FROM g9_ephemeral_rows e WHERE e.sub_key = $sub AND e.tid = $mt)';

/** The same for a persistent subscription kept as a list (ADR-0113): its own rows, never a scan of the table. */
const LIST_MEMBER_SQL = 'r.pk IN (SELECT e.pk FROM g9_members e WHERE e.slot = $slot AND e.tid = $mt)';

export function memberCondition(
  record: { ephemeral: boolean; slot: number },
  subscriptionKey: string,
  tid: number,
): { sql: string; params: { [name: string]: G9SqlValue | G9Long } } {
  if (isListSlot(record.slot)) return { sql: LIST_MEMBER_SQL, params: { $slot: record.slot, $mt: tid } };
  return record.ephemeral ? { sql: EPHEMERAL_MEMBER_SQL, params: { $sub: subscriptionKey, $mt: tid } } : { sql: '(r.subs & $bit) <> 0', params: { $bit: bit(record.slot) } };
}

/** The member condition on alias `r` for rows met one by one, in any table: the bit, or a lookup in the list. */
function heldCondition(record: { ephemeral: boolean; slot: number }, subscriptionKey: string): { sql: string; params: { [name: string]: G9SqlValue | G9Long } } {
  if (record.ephemeral) return { sql: 'EXISTS (SELECT 1 FROM g9_ephemeral_rows e WHERE e.sub_key = $sub AND e.tid = r.tid AND e.pk = r.pk)', params: { $sub: subscriptionKey } };
  if (isListSlot(record.slot)) return { sql: 'EXISTS (SELECT 1 FROM g9_members e WHERE e.slot = $slot AND e.tid = r.tid AND e.pk = r.pk)', params: { $slot: record.slot } };
  return { sql: '(r.subs & $bit) <> 0', params: { $bit: bit(record.slot) } };
}

/** `GetSubscriptionPendingAsync`: read from the few rows with a pending change (`g9_rows_dirty`), never from the subscription's rows. */
export async function getSubscriptionPending(store: StoreInternals, subscriptionKey: string): Promise<G9SubscriptionPending | null> {
  store.ensureInitialized();
  const connection = store.reader();
  const record = (await readSubscriptions(connection, subscriptionKey))[0];
  if (!record) return null;
  const held = heldCondition(record, subscriptionKey);
  const row = (await connection.query(
    'SELECT coalesce(sum(r.rejected = 0 AND r.dirty <> 2), 0), coalesce(sum(r.rejected = 0 AND r.dirty = 2), 0), coalesce(sum(r.rejected <> 0), 0) ' +
      `FROM g9_rows AS r INDEXED BY g9_rows_dirty WHERE r.dirty <> 0 AND ${held.sql}`,
    held.params,
  ))[0] as readonly G9SqlValue[];
  return { edited: asNumber(row[0]), deleted: asNumber(row[1]), refused: asNumber(row[2]) };
}

/** `GetHeldKeysAsync`: the keys as given, in their order. */
export async function getHeldKeys(store: StoreInternals, subscriptionKey: string, localTable: string, keys: readonly string[]): Promise<string[]> {
  store.ensureInitialized();
  const table = getLocal(store, localTable);
  const connection = store.reader();
  const record = (await readSubscriptions(connection, subscriptionKey))[0];
  if (!record || keys.length === 0) return [];
  const held = heldCondition(record, subscriptionKey);
  const canonical = keys.map((k) => G9SyncKey.tryNormalize(table.model.keyType, k) ?? k);
  const found = new Set<string>();
  for (let i = 0; i < canonical.length; i += 5000) {
    const rows = await connection.query(
      `SELECT r.pk FROM g9_rows AS r WHERE r.tid = $t AND r.pk IN (SELECT value FROM json_each($keys)) AND r.deleted = 0 AND ${held.sql}`,
      { $t: table.tid, $keys: JSON.stringify(canonical.slice(i, i + 5000)), ...held.params },
    );
    for (const r of rows) found.add(asString(r[0]));
  }
  return keys.filter((_, i) => found.has(canonical[i] as string));
}

/** Rows a fill writes per statement (the JSON of 2,000 keys and hashes is ~150 KB). */
const FILL_ROWS = 10_000;

/**
 * Caches the bucket and row hash of every member row whose cache is stale (ADR-0083): `bkt` = the first two bytes of md5(key)
 * (bucket × 256 + cell), `rh` = the row hash, `rh_ver` = the version it was computed for. Hashing is JavaScript (no md5 in SQLite),
 * so it happens once per row version instead of twice per reconciliation; a row whose version changed is hashed again at the next
 * digest. Written in batches under the write lock, each its own short transaction - a cache, so a write that loses a race only
 * leaves a row to be hashed next time.
 */
async function fillRowHashes(store: StoreInternals, local: LocalTable, member: { sql: string; params: { [name: string]: G9SqlValue | G9Long } }): Promise<number> {
  const stale = await store
    .reader()
    .query(`SELECT r.pk, r.server_ver, r.bkt FROM g9_rows r WHERE r.tid = $t AND r.deleted = 0 AND r.dirty <> 2 AND ${member.sql} AND (r.bkt IS NULL OR r.rh_ver IS NOT r.server_ver)`, {
      $t: local.tid,
      ...member.params,
    });
  if (stale.length === 0) return 0;
  const slice = createSlicer();
  for (let i = 0; i < stale.length; i += FILL_ROWS) {
    let json = '[';
    const end = Math.min(stale.length, i + FILL_ROWS);
    for (let j = i; j < end; j++) {
      const pause = slice();
      if (pause) await pause;
      const r = stale[j] as readonly G9SqlValue[];
      const key = asString(r[0]);
      const version = asLong(r[1]);
      // Numbers as JSON number literals: SQLite reads an integer literal that fits int64 exactly. The row hash as its two 32-bit
      // halves, joined in SQL: its decimal text cost 1.6 us a row on an interpreter (1.5.28).
      // A row whose version moved keeps its bucket (a function of its key alone): one hash, not two.
      const hash = G9SyncDigest.getRowHash(key, version);
      const cached = r[2];
      json += (j > i ? ',' : '') + '[' + JSON.stringify(key) + ',' + (cached === null || cached === undefined ? G9SyncDigest.getBucketAndCell(key) : asNumber(cached)) + ',' + hash.hi + ',' + hash.lo + ',' + version.toString() + ']';
    }
    json += ']';
    await store.writeLock.run(() =>
      store.writer().runAtomic(
        statementsOf(
          // An upsert on rows that exist: one keyed write per row, no temp table, no correlated subquery (SQLite 3.24+, as the row
          // metadata upserts). The EXISTS keeps a row disposed since the read from coming back as bare metadata (and resolves the
          // parser's ON CONFLICT ambiguity after a SELECT); a version changed since is caught by rh_ver.
          "INSERT INTO g9_rows (tid, pk, bkt, rh, rh_ver) SELECT $t, json_extract(value, '$[0]'), json_extract(value, '$[1]'), " +
            "(json_extract(value, '$[2]') << 32) | (json_extract(value, '$[3]') & 4294967295), json_extract(value, '$[4]') FROM json_each($j) WHERE EXISTS (SELECT 1 FROM g9_rows AS r WHERE r.tid = $t AND r.pk = json_extract(value, '$[0]')) " +
            'ON CONFLICT (tid, pk) DO UPDATE SET bkt = excluded.bkt, rh = excluded.rh, rh_ver = excluded.rh_ver',
          { $t: local.tid, $j: json },
        ),
      ),
    );
  }
  return stale.length;
}

/** XOR of a group's cached row hashes in SQL (SQLite has no XOR aggregate): bit k's parity from sums of the bits, three lanes at a time. */
const LANE_MASK = '4398048608257'; // bits 0, 21 and 42
function xorSql(): { inner: string; lo: string; hi: string } {
  const sums: string[] = [];
  for (let i = 0; i < 21; i++) sums.push(`sum((r.rh >> ${i}) & ${LANE_MASK}) AS x${i}`);
  sums.push('sum(r.rh < 0) AS x63');
  const bitOf = (k: number): string => (k === 63 ? '(x63 & 1)' : `((x${k % 21} >> ${21 * Math.floor(k / 21)}) & 1)`);
  const lo: string[] = [];
  const hi: string[] = [];
  for (let k = 0; k < 32; k++) lo.push(`(${bitOf(k)} << ${k})`);
  for (let k = 32; k < 64; k++) hi.push(`(${bitOf(k)} << ${k - 32})`);
  return { inner: sums.join(', '), lo: lo.join(' | '), hi: hi.join(' | ') };
}
const XOR_SQL = xorSql();

/** A 32-bit pair from SQL as a G9Long. */
function longOf(hi: G9SqlValue | undefined, lo: G9SqlValue | undefined): G9Long {
  return G9Long.fromBits(asNumber(hi) | 0, asNumber(lo) >>> 0);
}

export async function computeDigest(store: StoreInternals, subscriptionKey: string, table: G9DtNegotiatedTable): Promise<G9DtTableDigest> {
  store.ensureInitialized();
  const local = findByServerName(store, table.name);
  if (!local) throw new RangeError(`'${table.name}' is not a synced table.`);
  const computed = computedColumns(local, table);
  const digests: G9Long[] = [];
  const counts: number[] = [];
  for (let i = 0; i < 256; i++) {
    digests.push(G9Long.ZERO);
    counts.push(0);
  }
  const sample = new DigestSample();
  const connection = store.reader();
  const slice = createSlicer();
  const record = (await readSubscriptions(connection, subscriptionKey))[0];
  if (!record) return { tableId: table.tableId, computedColumns: computed, digests, counts };
  const member = memberCondition(record, subscriptionKey, local.tid);
  if (computed.length === 0) {
    // ONE aggregate over the cached hashes (ADR-0083): the rows never cross the bridge and nothing is hashed twice.
    const fillStarted = Date.now();
    const filled = await fillRowHashes(store, local, member);
    const aggregateStarted = Date.now();
    const rows = await connection.query(
      `SELECT b, c, n, ${XOR_SQL.lo}, ${XOR_SQL.hi} FROM (` +
        `SELECT (r.bkt >> 8) AS b, CASE WHEN (r.bkt >> 8) IN (${G9SyncDigest.SampleBuckets.join(', ')}) THEN (r.bkt & 255) ELSE -1 END AS c, count(*) AS n, ${XOR_SQL.inner} ` +
        `FROM g9_rows r WHERE r.tid = $t AND r.deleted = 0 AND r.dirty <> 2 AND ${member.sql} AND r.bkt IS NOT NULL AND r.rh_ver IS r.server_ver GROUP BY 1, 2)`,
      { $t: local.tid, ...member.params },
    );
    for (const r of rows) {
      const bucket = asNumber(r[0]);
      const cell = asNumber(r[1]);
      const n = asNumber(r[2]);
      const hash = longOf(r[4], r[3]);
      counts[bucket] = (counts[bucket] as number) + n;
      digests[bucket] = (digests[bucket] as G9Long).xor(hash);
      if (cell >= 0) sample.addCell((bucket << 8) | cell, n, hash);
    }
    // A row whose version changed after the fill (another writer): hashed here, exactly as before.
    for (const r of await connection.query(
      `SELECT r.pk, r.server_ver FROM g9_rows r WHERE r.tid = $t AND r.deleted = 0 AND r.dirty <> 2 AND ${member.sql} AND (r.bkt IS NULL OR r.rh_ver IS NOT r.server_ver)`,
      { $t: local.tid, ...member.params },
    )) {
      const key = asString(r[0]);
      const both = G9SyncDigest.getBucketAndCell(key);
      const hash = G9SyncDigest.getRowHash(key, asLong(r[1]));
      counts[both >> 8] = (counts[both >> 8] as number) + 1;
      digests[both >> 8] = (digests[both >> 8] as G9Long).xor(hash);
      sample.addCell(both, 1, hash);
    }
    store.log(
      'debug',
      20124,
      `Digest of ${local.model.localName}: hashed ${filled} rows whose cached hash was stale in ${aggregateStarted - fillStarted} ms, aggregated in ${Date.now() - aggregateStarted} ms`,
    );
  } else {
    for (const entry of await readMemberEntries(connection, local, subscriptionKey, computed)) {
      counts[entry.bucket] = (counts[entry.bucket] as number) + 1;
      digests[entry.bucket] = (digests[entry.bucket] as G9Long).xor(entry.hash);
      if (sample.samples(entry.bucket)) sample.addCell(G9SyncDigest.getBucketAndCell(entry.key), 1, entry.hash);
      const pause = slice();
      if (pause) await pause;
    }
  }
  const digest: G9DtTableDigest = { tableId: table.tableId, computedColumns: computed, digests, counts };
  sample.attachTo(digest);
  return digest;
}

/** The second-level cells of `G9SyncDigest.SampleBuckets` (ADR-0083), attached only to a table large enough to need them. */
class DigestSample {
  private readonly _position: number[] = [];
  private readonly _counts: number[] = [];
  private readonly _digests: G9Long[] = [];

  constructor() {
    for (let i = 0; i < 256; i++) this._position.push(-1);
    G9SyncDigest.SampleBuckets.forEach((bucket, i) => (this._position[bucket] = i));
    for (let i = 0; i < G9SyncDigest.SampleBuckets.length * 256; i++) {
      this._counts.push(0);
      this._digests.push(G9Long.ZERO);
    }
  }

  samples(bucket: number): boolean {
    return (this._position[bucket] as number) >= 0;
  }

  addCell(bucketAndCell: number, rows: number, hash: G9Long): void {
    const at = this._position[bucketAndCell >> 8] as number;
    if (at < 0) return;
    const cell = at * 256 + (bucketAndCell & 255);
    this._counts[cell] = (this._counts[cell] as number) + rows;
    this._digests[cell] = (this._digests[cell] as G9Long).xor(hash);
  }

  attachTo(digest: G9DtTableDigest): void {
    let rows = 0;
    for (const count of digest.counts) rows += count;
    if (rows < G9SyncDigest.SampleMinRows) return;
    digest.sampleBuckets = G9SyncDigest.SampleBuckets.slice();
    digest.sampleCounts = this._counts;
    digest.sampleDigests = this._digests;
  }
}

export async function readLocalEntries(
  store: StoreInternals,
  subscriptionKey: string,
  table: G9DtNegotiatedTable,
  buckets: ReadonlySet<number>,
  serverKeys: ReadonlySet<string>,
): Promise<G9LocalRowEntry[]> {
  store.ensureInitialized();
  const local = findByServerName(store, table.name);
  if (!local) throw new RangeError(`'${table.name}' is not a synced table.`);
  const computed = computedColumns(local, table);
  const entries = new Map<string, G9LocalRowEntry>();
  const connection = store.reader();
  const slice = createSlicer();
  const record = (await readSubscriptions(connection, subscriptionKey))[0];
  if (record && computed.length === 0) {
    // Only the mismatched buckets' rows, their hashes from the cache the digest just filled (ADR-0083); a row without a usable cache
    // entry is hashed here.
    const member = memberCondition(record, subscriptionKey, local.tid);
    const rows = await connection.query(
      'SELECT r.pk, r.server_ver, r.dirty, r.bkt, (r.rh >> 32) & 4294967295, r.rh & 4294967295, (r.bkt IS NOT NULL AND r.rh_ver IS r.server_ver) ' +
        `FROM g9_rows r WHERE r.tid = $t AND r.deleted = 0 AND r.dirty <> 2 AND ${member.sql} ` +
        'AND (r.bkt IS NULL OR r.rh_ver IS NOT r.server_ver OR (r.bkt >> 8) IN (SELECT value FROM json_each($b)))',
      { $t: local.tid, $b: JSON.stringify(Array.from(buckets)), ...member.params },
    );
    for (const r of rows) {
      const pause = slice();
      if (pause) await pause;
      const key = asString(r[0]);
      const version = asLong(r[1]);
      const cached = asNumber(r[6]) !== 0;
      const bucket = cached ? asNumber(r[3]) >> 8 : G9SyncDigest.getBucket(key);
      if (!buckets.has(bucket)) continue;
      const hash = cached ? longOf(r[4], r[5]) : G9SyncDigest.getRowHash(key, version);
      entries.set(key, { key, bucket, version: version.toNumber(), hash, member: true, dirty: asNumber(r[2]) !== 0 });
    }
  } else if (record) {
    for (const entry of await readMemberEntries(connection, local, subscriptionKey, computed)) {
      if (buckets.has(entry.bucket)) entries.set(entry.key, entry);
    }
  }
  const missing: string[] = [];
  serverKeys.forEach((key) => {
    if (!entries.has(key)) missing.push(key);
  });
  for (let i = 0; i < missing.length; i += 5000) {
    const json = JSON.stringify(missing.slice(i, i + 5000));
    for (const entry of await readEntries(connection, local, computed, 'r.deleted = 0 AND r.pk IN (SELECT value FROM json_each($keys))', false, { $keys: json })) {
      entries.set(entry.key, entry);
    }
  }
  return Array.from(entries.values());
}

async function readMemberEntries(connection: G9SqliteConnection, local: LocalTable, subscriptionKey: string, computed: string[]): Promise<G9LocalRowEntry[]> {
  const record = (await readSubscriptions(connection, subscriptionKey))[0];
  if (!record) return [];
  const member = memberCondition(record, subscriptionKey, local.tid);
  return readEntries(connection, local, computed, 'r.deleted = 0 AND r.dirty <> 2 AND ' + member.sql, true, member.params);
}

async function readEntries(
  connection: G9SqliteConnection,
  local: LocalTable,
  computed: string[],
  where: string,
  member: boolean,
  params: { [name: string]: G9SqlValue | G9Long },
): Promise<G9LocalRowEntry[]> {
  const computedTypes = computed.map((name) => (local.model.columns[local.model.indexOf(name)] as { type: number }).type);
  // typeof() next to each computed value: JavaScript cannot tell an INTEGER 5 from a REAL 5.0, and their canonical texts
  // can differ (1E+15 vs 1000000000000000).
  const select =
    'SELECT r.pk, r.server_ver, r.dirty' +
    computed.map((c) => ', b.' + quote(c) + ', typeof(b.' + quote(c) + ')').join('') +
    ' FROM g9_rows r' +
    (computed.length === 0 ? '' : ` LEFT JOIN ${local.quoted} b ON b.${local.keyQuoted} = r.pk`) +
    ' WHERE r.tid = $tid AND ' +
    where;
  const rows = await connection.query(select, { $tid: local.tid, ...params });
  const slice = createSlicer();
  const out: G9LocalRowEntry[] = [];
  for (const r of rows) {
    const pause = slice();
    if (pause) await pause;
    const key = asString(r[0]);
    const version = asLong(r[1]);
    const values: (string | null)[] = [];
    for (let i = 0; i < computed.length; i++) {
      const value = r[3 + i * 2] as G9SqlValue;
      const storage = asString(r[4 + i * 2]);
      values.push(value === null ? null : G9SyncDigest.canonicalText(computedTypes[i] as number, value, storage === 'real' ? 'real' : storage === 'integer' ? 'integer' : undefined));
    }
    out.push({ key, bucket: G9SyncDigest.getBucket(key), version: version.toNumber(), hash: G9SyncDigest.getRowHash(key, version, values), member, dirty: asNumber(r[2]) !== 0 });
  }
  return out;
}

// ================================================================ queries

export async function getPendingSummary(store: StoreInternals): Promise<G9PendingSummary> {
  const connection = store.reader();
  const tables: G9PendingTable[] = (
    await connection.query(
      'SELECT t.local_name, ' +
        'sum(CASE WHEN r.dirty = 1 AND r.rejected = 0 THEN 1 ELSE 0 END), ' +
        'sum(CASE WHEN r.dirty = 2 AND r.rejected = 0 THEN 1 ELSE 0 END), ' +
        'sum(CASE WHEN r.rejected = 1 THEN 1 ELSE 0 END) ' +
        'FROM g9_rows r JOIN g9_tables t ON t.tid = r.tid WHERE r.dirty <> 0 GROUP BY t.local_name ORDER BY t.local_name',
    )
  ).map((r) => ({ localTable: asString(r[0]), upserts: asNumber(r[1]), deletes: asNumber(r[2]), rejected: asNumber(r[3]) }));
  const pendingCommands = asNumber(await connection.scalar('SELECT count(*) FROM g9_commands WHERE state = 0'));
  let totalRows = 0;
  let rejectedRows = 0;
  for (const t of tables) {
    totalRows += t.upserts + t.deletes;
    rejectedRows += t.rejected;
  }
  return { tables, totalRows, rejectedRows, pendingCommands };
}

export async function readChangeFeed(store: StoreInternals, localTable: string, afterSequence: number, limit: number): Promise<G9ChangeFeedEntry[]> {
  store.ensureInitialized();
  const table = getLocal(store, localTable);
  const rows = await store
    .reader()
    .query('SELECT local_seq, pk, (deleted = 1 OR dirty = 2), dirty <> 0 FROM g9_rows WHERE tid = $t AND local_seq > $a ORDER BY local_seq LIMIT $l', {
      $t: table.tid,
      $a: afterSequence,
      $l: Math.max(1, limit),
    });
  return rows.map((r) => ({ sequence: asNumber(r[0]), key: asString(r[1]), deleted: asNumber(r[2]) !== 0, localPending: asNumber(r[3]) !== 0 }));
}

/** `ReadChangeFeedAsync(..., G9CChangeFeedKeyFilter, ...)`: the same read, narrowed in SQL to the selected keys plus every deletion. */
export async function readChangeFeedFiltered(
  store: StoreInternals,
  localTable: string,
  afterSequence: number,
  limit: number,
  keyFilter: G9ChangeFeedKeyFilter,
): Promise<G9ChangeFeedEntry[]> {
  validateChangeFeedKeyFilter(keyFilter);
  store.ensureInitialized();
  const table = getLocal(store, localTable);
  const parameters: { [name: string]: G9SqlValue } = { $g9t: table.tid, $g9a: afterSequence, $g9l: Math.max(1, limit) };
  for (const [name, value] of Object.entries(keyFilter.parameters ?? {})) parameters[name] = value;
  const rows = await store
    .reader()
    .query(
      'SELECT local_seq, pk, (deleted = 1 OR dirty = 2), dirty <> 0 FROM g9_rows ' +
        `WHERE tid = $g9t AND local_seq > $g9a AND (deleted = 1 OR dirty = 2 OR pk IN (${keyFilter.keySql.trim()})) ORDER BY local_seq LIMIT $g9l`,
      parameters,
    );
  return rows.map((r) => ({ sequence: asNumber(r[0]), key: asString(r[1]), deleted: asNumber(r[2]) !== 0, localPending: asNumber(r[3]) !== 0 }));
}

export async function getChangeSequence(store: StoreInternals): Promise<number> {
  store.ensureInitialized();
  return asNumber(await store.reader().scalar('SELECT seq FROM g9_clock WHERE id = 1'));
}

export async function getRejections(store: StoreInternals): Promise<G9SyncRejection[]> {
  const rows = await store
    .reader()
    .query(
      'SELECT t.local_name, j.pk, j.code, j.message, j.sql_state, j.constraint_name, j.column_name, j.details, j.at_utc ' +
        'FROM g9_rejections j JOIN g9_tables t ON t.tid = j.tid JOIN g9_rows r ON r.tid = j.tid AND r.pk = j.pk WHERE r.rejected = 1 ORDER BY j.at_utc',
    );
  return rows.map((r) => ({
    localTable: asString(r[0]),
    key: asString(r[1]),
    code: asString(r[2]),
    message: asOptionalString(r[3]),
    sqlState: asOptionalString(r[4]),
    constraint: asOptionalString(r[5]),
    column: asOptionalString(r[6]),
    details: asOptionalString(r[7]),
    atUtcMs: asNumber(r[8]),
  }));
}

export async function retryRejected(store: StoreInternals, localTable: string | null, key: string | null): Promise<number> {
  store.ensureInitialized();
  let where = 'rejected = 1';
  const params: { [name: string]: G9SqlValue } = {};
  if (localTable !== null) {
    where += ' AND tid = $t';
    params.$t = getLocal(store, localTable).tid;
  }
  if (key !== null) {
    where += ' AND pk = $pk';
    params.$pk = key;
  }
  return store.writeLock.run(() =>
    store.writer().transaction('immediate', async () => {
      const connection = store.writer();
      await connection.exec('DELETE FROM g9_rejections WHERE (tid, pk) IN (SELECT tid, pk FROM g9_rows WHERE ' + where + ')', params);
      return connection.exec('UPDATE g9_rows SET rejected = 0 WHERE ' + where, params);
    }),
  );
}

/**
 * `ResequencePendingAsync` (1.5.22, ADR-0080): gives these PENDING rows new local sequences in exactly this order, after every row
 * queued so far - rows of the batch in flight included (1.5.23). Clean rows and unknown keys are skipped; returns how many moved.
 */
export async function resequencePending(store: StoreInternals, rows: readonly { localTable: string; key: string }[]): Promise<number> {
  store.ensureInitialized();
  if (rows.length === 0) return 0;
  const resolved = rows.map((r) => {
    const table = getLocal(store, r.localTable);
    return { tid: table.tid, key: G9SyncKey.tryNormalize(table.model.keyType, r.key) ?? r.key };
  });
  return store.writeLock.run(() =>
    store.writer().transaction('immediate', async () => {
      const connection = store.writer();
      // Rows of the batch in flight move too (1.5.23, the .NET twin): a moved row leaves that batch's retry; an applied batch's
      // replay acknowledges it by key and its resend is a no-op (ADR-0077).
      const first = asNumber(await connection.scalar('SELECT seq FROM g9_clock WHERE id = 1'));
      const sql = 'UPDATE g9_rows SET local_seq = $s WHERE tid = $t AND pk = $pk AND dirty <> 0';
      let moved = 0;
      for (const row of resolved) {
        const params: { [name: string]: G9SqlValue } = { $s: first + moved + 1, $t: row.tid, $pk: row.key };
        if ((await connection.exec(sql, params)) > 0) moved++;
      }
      if (moved > 0) await connection.exec('UPDATE g9_clock SET seq = seq + $n WHERE id = 1', { $n: moved });
      return moved;
    }),
  );
}

/**
 * `RetryRejectedRowsAsync` (1.5.22, ADR-0080): clears the rejection of exactly these rows - named by SERVER table id and key, as a
 * push result names them - so the same run pushes them once more. Rows no longer rejected are skipped.
 */
export async function retryRejectedRows(store: StoreInternals, rows: readonly { tableId: number; key: string }[]): Promise<number> {
  store.ensureInitialized();
  if (rows.length === 0) return 0;
  return store.writeLock.run(() =>
    store.writer().transaction('immediate', async () => {
      const connection = store.writer();
      let count = 0;
      for (const row of rows) {
        const table = store.byServerId.get(row.tableId);
        if (!table) continue;
        const params = { $t: table.tid, $pk: row.key };
        if ((await connection.exec('UPDATE g9_rows SET rejected = 0 WHERE tid = $t AND pk = $pk AND rejected = 1', params)) === 0) continue;
        await connection.exec('DELETE FROM g9_rejections WHERE tid = $t AND pk = $pk', params);
        count++;
      }
      return count;
    }),
  );
}

export async function markDirty(store: StoreInternals, localTable: string, keys: readonly string[]): Promise<number> {
  store.ensureInitialized();
  const table = getLocal(store, localTable);
  const normalized = keys.map((k) => G9SyncKey.tryNormalize(table.model.keyType, k) ?? k);
  return store.writeLock.run(() =>
    store.writer().transaction('immediate', async () => {
      let marked = 0;
      for (let i = 0; i < normalized.length; i += 5000) {
        const json = JSON.stringify(normalized.slice(i, i + 5000));
        marked += await markPending(store.writer(), table, 'SELECT value AS pk FROM json_each($keys)', { $keys: json }, 'dirty = 1, dirty_mask = ' + literal(allColumnsMask(table.model.columns.length)));
      }
      return marked;
    }),
  );
}

/** Marks the rows `keysSql` selects as pending, giving EACH its own local sequence (LES-0039). */
export async function markPending(connection: G9SqliteConnection, table: LocalTable, keysSql: string, params: { [name: string]: G9SqlValue }, set: string): Promise<number> {
  await connection.exec('CREATE TEMP TABLE IF NOT EXISTS g9_mark (pk TEXT NOT NULL PRIMARY KEY, n INTEGER NOT NULL); DELETE FROM temp.g9_mark;');
  const count = await connection.exec(`INSERT INTO temp.g9_mark (pk, n) SELECT pk, row_number() OVER (ORDER BY pk) FROM (SELECT DISTINCT pk FROM (${keysSql}) WHERE pk IS NOT NULL)`, params);
  if (count === 0) return 0;
  const first = asNumber(await connection.scalar('SELECT seq FROM g9_clock WHERE id = 1'));
  await connection.exec('INSERT OR IGNORE INTO g9_rows (tid, pk) SELECT $t, pk FROM temp.g9_mark', { $t: table.tid });
  const marked = await connection.exec(
    `UPDATE g9_rows SET ${set}, local_seq = $first + m.n, hlc_ms = ${NOW_MS}, rejected = 0, deleted = 0 FROM temp.g9_mark AS m WHERE g9_rows.tid = $t AND g9_rows.pk = m.pk`,
    { $first: first, $t: table.tid },
  );
  await connection.exec('UPDATE g9_clock SET seq = seq + $n WHERE id = 1; DELETE FROM temp.g9_mark;', { $n: count });
  return marked;
}

export async function adoptExistingRows(store: StoreInternals): Promise<number> {
  store.ensureInitialized();
  return store.writeLock.run(() =>
    store.writer().transaction('immediate', async () => {
      let adopted = 0;
      for (const table of store.byLocal.values()) {
        adopted += await store.writer().exec(`INSERT OR IGNORE INTO g9_rows (tid, pk) SELECT $t, ${keyExpression(table.model, 'b')} FROM ${table.quoted} AS b`, { $t: table.tid });
      }
      return adopted;
    }),
  );
}

// ================================================================ reports and statistics

/** The run report as .NET's G9SyncClientJsonContext writes it (camelCase, nulls omitted, DateTime/Guid in .NET text). */
function reportToJson(report: G9SyncRunReport): string {
  const startedTicks = ticksOf(1970, 1, 1, 0, 0, 0, 0).add(G9Long.fromNumber(Math.floor(report.startedUtcMs)).multiplySmall(10000));
  return persistedJson({
    runId: report.runId,
    startedUtc: formatTicks(startedTicks) + 'Z',
    durationMs: report.durationMs,
    outcome: report.outcome,
    priority: report.priority,
    errorCode: report.errorCode,
    errorMessage: report.errorMessage,
    pushed: report.pushed,
    rejected: report.rejected,
    conflicts: report.conflicts,
    downloaded: report.downloaded,
    applied: report.applied,
    downloadedBytes: report.downloadedBytes,
    subscriptions: report.subscriptions,
    phaseMs: report.phaseMs,
    triggersSkipped: report.triggersSkipped,
    foreignTriggers: report.foreignTriggers,
    applyTransactions: report.applyTransactions,
    indexesDeferred: report.indexesDeferred,
    indexRebuildMs: report.indexRebuildMs,
    liveIndexReasons: report.liveIndexReasons,
    reconciles: report.reconciles ?? [],
    dueReconciles: report.dueReconciles ?? [],
    unchangedRows: report.unchangedRows,
  });
}

function reportFromJson(json: string): G9SyncRunReport | null {
  const v = parseJson(json) as { [key: string]: unknown } | null;
  if (!v || typeof v !== 'object') return null;
  const num = (x: unknown) => (typeof x === 'number' ? x : x instanceof G9Long ? x.toNumber() : 0);
  const started = typeof v.startedUtc === 'string' ? Date.parse(v.startedUtc.replace(/(\.\d{3})\d+/, '$1')) : NaN;
  return {
    runId: typeof v.runId === 'string' ? v.runId : '',
    startedUtcMs: isNaN(started) ? 0 : started,
    durationMs: num(v.durationMs),
    outcome: typeof v.outcome === 'string' ? v.outcome : '',
    priority: typeof v.priority === 'string' ? v.priority : '',
    errorCode: typeof v.errorCode === 'string' ? v.errorCode : null,
    errorMessage: typeof v.errorMessage === 'string' ? v.errorMessage : null,
    pushed: num(v.pushed),
    rejected: num(v.rejected),
    conflicts: num(v.conflicts),
    downloaded: num(v.downloaded),
    applied: num(v.applied),
    downloadedBytes: num(v.downloadedBytes),
    subscriptions: Array.isArray(v.subscriptions) ? v.subscriptions.map(String) : [],
    phaseMs: (v.phaseMs as { [phase: string]: number }) ?? {},
    triggersSkipped: typeof v.triggersSkipped === 'boolean' ? v.triggersSkipped : null,
    foreignTriggers: Array.isArray(v.foreignTriggers) ? v.foreignTriggers.map(String) : [],
    applyTransactions: num(v.applyTransactions),
    indexesDeferred: num(v.indexesDeferred),
    indexRebuildMs: num(v.indexRebuildMs),
    liveIndexReasons: (v.liveIndexReasons as { [table: string]: string }) ?? {},
    reconciles: (v.reconciles as G9ReconcileRecord[]) ?? [],
    dueReconciles: (v.dueReconciles as string[]) ?? [],
    unchangedRows: num(v.unchangedRows),
  };
}

export async function saveRunReport(store: StoreInternals, report: G9SyncRunReport, keep: number): Promise<void> {
  const runId = tryNormalizeGuid(report.runId) ? guidToN(report.runId) : report.runId;
  await store.writeLock.run(() =>
    store.writer().transaction('immediate', async () => {
      const connection = store.writer();
      await connection.exec('INSERT OR REPLACE INTO g9_runs (run_id, started_utc, report_json) VALUES ($r, $s, $j)', { $r: runId, $s: report.startedUtcMs, $j: reportToJson(report) });
      await connection.exec('DELETE FROM g9_runs WHERE run_id NOT IN (SELECT run_id FROM g9_runs ORDER BY started_utc DESC LIMIT $k)', { $k: Math.max(1, keep) });
    }),
  );
}

export async function getRecentRunReports(store: StoreInternals, count: number): Promise<G9SyncRunReport[]> {
  const rows = await store.reader().query('SELECT report_json FROM g9_runs ORDER BY started_utc DESC LIMIT $c', { $c: Math.max(1, count) });
  const reports: G9SyncRunReport[] = [];
  for (const r of rows) {
    const report = reportFromJson(asString(r[0]));
    if (report) reports.push(report);
  }
  return reports;
}

export async function getPhaseStatistics(store: StoreInternals): Promise<{ [key: string]: number }> {
  const statistics: { [key: string]: number } = {};
  for (const r of await store.reader().query('SELECT key, value FROM g9_stats')) statistics[asString(r[0])] = asNumber(r[1]);
  return statistics;
}

export async function recordPhaseStatistics(store: StoreInternals, samples: { [key: string]: number }): Promise<void> {
  await store.writeLock.run(() =>
    store.writer().transaction('immediate', async () => {
      for (const key of Object.keys(samples)) {
        const value = samples[key] as number;
        if (!isFinite(value) || value < 0) continue;
        await store
          .writer()
          .exec(
            'INSERT INTO g9_stats (key, value, samples) VALUES ($k, $v, 1) ON CONFLICT(key) DO UPDATE SET value = value * 0.7 + excluded.value * 0.3, samples = samples + 1',
            { $k: key, $v: value },
          );
      }
    }),
  );
}

export async function purgeDeletedFeed(store: StoreInternals, keep: number): Promise<number> {
  return store.writeLock.run(async () => {
    const connection = store.writer();
    const threshold = await connection.scalar('SELECT local_seq FROM g9_rows WHERE deleted = 1 ORDER BY local_seq DESC LIMIT 1 OFFSET $k', { $k: Math.max(0, keep) });
    if (threshold === null) return 0;
    return connection.transaction('immediate', async () => {
      // The floor moves in the same transaction as the purge (ADR-0059).
      const purgedUpTo = await connection.scalar('SELECT max(local_seq) FROM g9_rows WHERE deleted = 1 AND dirty = 0 AND local_seq < $x', { $x: threshold });
      if (purgedUpTo === null) return 0;
      // An accepted local delete leaves its row in the lists that held it, as it leaves its bits: both go with the metadata (ADR-0113).
      for (const list of ['g9_members', 'g9_ephemeral_rows']) {
        if ((await connection.scalar(`SELECT 1 FROM ${list} LIMIT 1`)) === null) continue;
        await connection.exec(`DELETE FROM ${list} WHERE (tid, pk) IN (SELECT tid, pk FROM g9_rows WHERE deleted = 1 AND dirty = 0 AND local_seq < $x)`, { $x: threshold });
      }
      const purged = await connection.exec('DELETE FROM g9_rows WHERE deleted = 1 AND dirty = 0 AND local_seq < $x', { $x: threshold });
      await connection.exec(
        "INSERT INTO g9_meta (key, value) VALUES ('feed_floor_seq', $f) ON CONFLICT(key) DO UPDATE SET value = excluded.value WHERE CAST(value AS INTEGER) < CAST(excluded.value AS INTEGER)",
        { $f: asLong(purgedUpTo).toString() },
      );
      return purged;
    });
  });
}

export async function getChangeFeedFloor(store: StoreInternals): Promise<number> {
  store.ensureInitialized();
  const text = await store.reader().scalar("SELECT value FROM g9_meta WHERE key = 'feed_floor_seq'");
  if (typeof text !== 'string' || !/^[+-]?\d+$/.test(text.trim())) return 0;
  return Number(text.trim());
}

export { ticksToUnixMs };
