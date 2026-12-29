// Twin of G9SyncData.Client.Sqlite/G9CSqliteSyncStore.Apply.cs: the apply engine shared by pulls, reconciliation and push
// results. It runs inside one write transaction with g9_ctx.applying = 1, so capture triggers ignore library writes (D-03).
//
// Bridge cost shapes the TypeScript form: on Lynx every driver call is a native round trip, so the row path queues its
// statements and runs them in batches, and the per-row decisions the .NET store makes from a statement's result happen in
// SQL instead — the metadata upsert reads changes() of the row upsert before it, and the clock moves with
// `UPDATE g9_clock … WHERE changes() > 0` right after. The rows, metadata and clock end up exactly as the .NET store
// leaves them (the parity tests compare both stores' databases).
import { G9EMoveOutPolicy } from '../abstractions/enums.js';
import { G9SyncErrorCodes, G9SyncException } from '../abstractions/errors.js';
import { G9Long } from '../abstractions/long.js';
import { createSlicer, delay } from '../internal/abort.js';
import { G9EApplyStep } from '../client/progress.js';
import { G9ApplyReport, G9ERevocationReason, G9ESubscriptionState, REASON_TABLE_NOT_EMPTY, type G9ApplyProgress, type G9ApplySlice } from '../client/storeTypes.js';
import { G9EPullPartKind, type G9DtBackfillRequest, type G9DtNegotiatedTable, type G9DtPullPlan } from '../protocol/dtos.js';
import { G9ERowBatchOp, G9RowBatchFormatError } from '../protocol/rowBatch/format.js';
import { openRowBatch, type G9RowBatchReader } from '../protocol/rowBatch/reader.js';
import { asNumber, asString, G9StatementBatch, statementsOf, type G9SqliteConnection } from './connection.js';
import type { G9DriverStatement, G9SqlResult, G9SqlValue } from './driver.js';
import { findByServerName, keyValue, meta, nowMs, persistedJson, readSubscriptions, type LocalTable, type StoreInternals } from './internals.js';
import { disposeReleasedRow, disposeReleasedRows, REVOKED_REJECTION_CODE } from './revocation.js';
import { heldByPersistent, IN_NO_LIST, isListSlot, LIST_CONFIRM, markListWaiting, newToList } from './members.js';
import { bit, EPHEMERAL_SLOT, MARK_WAITING, quote, TRIGGER_KINDS } from './sql.js';
import { frameValueToSql } from './values.js';
import { settleBackfills } from './backfill.js';
import { markMaintenanceDue } from './maintenance.js';
import { columnsTakeJson, UpsertChunk, type UpsertTarget } from './upsertChunk.js';
import {
  applySnapshotFile,
  attachedSchema,
  attachFiles,
  deleteFiles,
  fileSnapshotTimes,
  readStagedFiles,
  takeStagedFiles,
  verifyStagedFile,
} from './snapshotFiles.js';

const NEXT_SEQ = '(SELECT seq FROM g9_clock WHERE id = 1) + 1';
const BUMP_IF_CHANGED = 'UPDATE g9_clock SET seq = seq + 1 WHERE id = 1 AND changes() > 0';
const BUMP = 'UPDATE g9_clock SET seq = seq + 1 WHERE id = 1';

/** The state of one apply transaction (`ApplyContext`). */
export class ApplyContext {
  readonly connection: G9SqliteConnection;
  readonly batch: G9StatementBatch;
  readonly report = new G9ApplyReport();
  readonly dirty = new Set<string>();
  readonly subscriptions = new Map<string, { slot: number; ephemeral: boolean }>();
  readonly policies = new Map<string, G9EMoveOutPolicy>();
  readonly backfillColumns = new Map<number, readonly string[]>();
  readonly deferredIndexes: { name: string; sql: string }[] = [];
  /** Library triggers dropped for the apply, re-created from this SQL before commit. */
  readonly droppedTriggers: { name: string; sql: string }[] = [];
  rows = 0;
  hasRevoked = false;
  /** The database holds a trigger the library did not create: bulk disposals would not be exact (row by row then). */
  hasForeignTriggers = false;
  private readonly _dirtyTables = new Set<number>();
  private readonly _tableTime = new Map<string, number>();
  private readonly _progress: G9ApplyProgress | null;
  private readonly _maxChangedKeys: number;
  private readonly _signal: AbortSignal | undefined;

  constructor(connection: G9SqliteConnection, progress: G9ApplyProgress | null, maxChangedKeys: number, statementsPerBatch: number, signal?: AbortSignal) {
    this.connection = connection;
    this.batch = new G9StatementBatch(connection, statementsPerBatch);
    this._progress = progress;
    this._maxChangedKeys = maxChangedKeys;
    this._signal = signal;
  }

  /** A subscription of this device is kept as a list (`g9_members`, ADR-0113). */
  hasLists = false;
  /** Rows of a list wait for the server's copy: a delivered row clears the mark. */
  listsWait = false;

  addDirty(tid: number, key: string): void {
    this.dirty.add(tid + '\u0000' + key);
    this._dirtyTables.add(tid);
  }

  isDirty(tid: number, key: string): boolean {
    return this._dirtyTables.has(tid) && this.dirty.has(tid + '\u0000' + key);
  }

  hasDirty(tid: number): boolean {
    return this._dirtyTables.has(tid);
  }

  wantsChangedKey(table: string): boolean {
    const keys = this.report.changedKeys[table];
    return !keys || keys.length < this._maxChangedKeys;
  }

  get maxChangedKeys(): number {
    return this._maxChangedKeys;
  }

  private readonly _chunks = new Map<string, UpsertChunk>();

  /** The set-based writer of a table and slot, kept for the whole apply (its temp table is made once). */
  chunkOf(key: string, make: () => UpsertChunk): UpsertChunk {
    let chunk = this._chunks.get(key);
    if (!chunk) this._chunks.set(key, (chunk = make()));
    return chunk;
  }

  /** Counts rows applied in bulk (a snapshot file's table) and reports progress once for them. */
  advance(rows: number): void {
    if (rows <= 0) return;
    this.rows += rows;
    if (this._progress) this._progress(this.rows);
  }

  /** Reports a step of the apply (moving out) with its own counts; the rows applied so far go with it. */
  reportStep(step: G9EApplyStep, done: number, total: number, table: string | null): void {
    if (this._progress) this._progress(this.rows, { step, done, total, table });
  }

  addChanged(table: string, key: string): void {
    const keys = this.report.changedKeys[table] ?? (this.report.changedKeys[table] = []);
    if (keys.length < this._maxChangedKeys) keys.push(key);
  }

  tick(): void {
    this.rows++;
    if (this._progress && this.rows % 1000 === 0) this._progress(this.rows);
  }

  /** Queues a script; flushes when the batch is full. */
  async queue(script: string, params?: Parameters<G9StatementBatch['add']>[1], callback?: (results: G9SqlResult[]) => void): Promise<void> {
    if (this.batch.add(script, params, callback)) await this.flush();
  }

  /** Runs what is queued (before anything that reads, and at the end). Yields to the event loop between batches. */
  async flush(): Promise<void> {
    if (this.batch.count === 0) return;
    await this.batch.flush(this._signal);
    // Lynx: let the background thread breathe between bridge calls of a long apply.
    await delay(0);
  }

  addTableTime(table: string, rows: number, elapsedMs: number): void {
    this._tableTime.set(table.toLowerCase(), (this._tableTime.get(table.toLowerCase()) ?? 0) + elapsedMs);
    const diagnostics = this.report.diagnostics;
    diagnostics.rowsByTable[table] = (diagnostics.rowsByTable[table] ?? 0) + rows;
    this._tableNames.set(table.toLowerCase(), table);
  }

  private readonly _tableNames = new Map<string, string>();

  publishTableTimes(): void {
    this._tableTime.forEach((ms, lower) => {
      this.report.diagnostics.msByTable[this._tableNames.get(lower) ?? lower] = Math.floor(ms);
    });
  }
}

/**
 * Opens an apply and decides which rows it may not touch (`BeginApply`). `dirtyAfterSequence` narrows the protected set to
 * pending changes after it; `changedAfterSequence` widens it with every row changed after it (ADR-0046).
 */
export async function beginApply(
  store: StoreInternals,
  connection: G9SqliteConnection,
  options: {
    dirtyAfterSequence?: number | null;
    progress?: G9ApplyProgress | null;
    backfills?: readonly G9DtBackfillRequest[];
    snapshotRows?: Map<number, number> | null;
    changedAfterSequence?: number | null;
    protectedRows?: { tid: number; key: string }[] | null;
    skipTriggers?: boolean;
    signal?: AbortSignal;
  },
): Promise<ApplyContext> {
  await connection.exec('UPDATE g9_ctx SET applying = 1 WHERE id = 1');
  const context = new ApplyContext(connection, options.progress ?? null, store.options.maxChangedKeysPerTable, store.options.statementsPerBatch, options.signal);

  if (options.protectedRows) {
    for (const { tid, key } of options.protectedRows) context.addDirty(tid, key);
  } else {
    const rows =
      options.dirtyAfterSequence === null || options.dirtyAfterSequence === undefined
        ? await connection.query('SELECT tid, pk FROM g9_rows WHERE dirty <> 0')
        : await connection.query('SELECT tid, pk FROM g9_rows WHERE dirty <> 0 AND local_seq > $m', { $m: options.dirtyAfterSequence });
    for (const r of rows) context.addDirty(asNumber(r[0]), asString(r[1]));
    if (options.changedAfterSequence !== null && options.changedAfterSequence !== undefined) {
      await readRowsChangedAfter(store, connection, options.changedAfterSequence, (tid, key) => context.addDirty(tid, key));
    }
    // Rows touched by a command the server has not executed yet keep their optimistic state until its result settles them.
    for (const r of await connection.query('SELECT r.tid, r.pk FROM g9_command_rows r JOIN g9_commands c ON c.command_id = r.command_id WHERE c.state = 0')) {
      context.addDirty(asNumber(r[0]), asString(r[1]));
    }
  }

  context.hasRevoked = (await connection.scalar('SELECT 1 FROM g9_revoked LIMIT 1')) !== null;

  const definitions = store.definitions.read(await meta(connection, 'definitions_json'));
  const policyByName = new Map<string, G9EMoveOutPolicy>();
  for (const d of definitions) policyByName.set(d.name, d.moveOutPolicy);
  for (const record of await readSubscriptions(connection, null)) {
    context.subscriptions.set(record.key, { slot: record.slot, ephemeral: record.ephemeral });
    context.policies.set(record.key, policyByName.get(record.name) ?? G9EMoveOutPolicy.Delete);
    if (isListSlot(record.slot)) context.hasLists = true;
  }
  // Only a device with more than 63 persistent subscriptions asks (ADR-0113).
  context.listsWait = context.hasLists && (await connection.scalar('SELECT 1 FROM g9_members INDEXED BY g9_members_waiting WHERE waiting = 1 LIMIT 1')) !== null;
  for (const backfill of options.backfills ?? []) context.backfillColumns.set(backfill.tableId, backfill.columns);

  const diagnostics = context.report.diagnostics;
  diagnostics.transactions = 1;
  const foreign = await foreignTriggerNames(store, connection);
  context.hasForeignTriggers = foreign.length > 0;
  if (store.options.skipTriggersDuringApply) {
    if (foreign.length > 0) {
      for (const name of foreign.slice(0, 10)) diagnostics.foreignTriggers.push(name);
    } else if (options.skipTriggers) {
      // No SQLITE_DBCONFIG_ENABLE_TRIGGER through a driver: the library's own triggers leave for the apply and come back,
      // byte for byte, before the commit (PARITY.md). DDL is transactional: readers never see them gone.
      const rows = await connection.query("SELECT name, sql FROM sqlite_master WHERE type = 'trigger' AND sql IS NOT NULL ORDER BY name");
      for (const r of rows) {
        const name = asString(r[0]);
        if (!isLibraryTrigger(store, name)) continue;
        context.droppedTriggers.push({ name, sql: asString(r[1]) });
      }
      for (const trigger of context.droppedTriggers) await connection.exec('DROP TRIGGER ' + quote(trigger.name));
      if (context.droppedTriggers.length > 0) diagnostics.transactionsWithTriggersSkipped = 1;
    }
  }
  if (options.snapshotRows && store.options.rebuildIndexesAfterRows > 0) await deferIndexes(store, context, options.snapshotRows);
  return context;
}

/** `EndApply`: rebuilds deferred indexes, re-creates dropped triggers, clears the applying flag. */
export async function endApply(context: ApplyContext): Promise<void> {
  await context.flush();
  if (context.deferredIndexes.length > 0) {
    const started = Date.now();
    for (const index of context.deferredIndexes) await context.connection.exec(index.sql);
    context.deferredIndexes.length = 0;
    context.report.diagnostics.indexRebuildMs += Date.now() - started;
  }
  if (context.droppedTriggers.length > 0) {
    for (const trigger of context.droppedTriggers) await context.connection.runStatements([{ sql: trigger.sql, params: [] }]);
    context.droppedTriggers.length = 0;
  }
  context.publishTableTimes();
  await context.connection.exec('UPDATE g9_ctx SET applying = 0 WHERE id = 1');
}

/** `g9_{table}_{kind}` for a table of the model and a kind of `TRIGGER_KINDS` (the list `triggerName` takes its kinds from). */
export function isLibraryTrigger(store: StoreInternals, name: string): boolean {
  const separator = name.lastIndexOf('_');
  if (separator <= 3 || name.slice(0, 3).toLowerCase() !== 'g9_') return false;
  const suffix = name.slice(separator + 1).toLowerCase();
  return (TRIGGER_KINDS as readonly string[]).indexOf(suffix) >= 0 && store.byLocal.has(name.slice(3, separator).toLowerCase());
}

/** The triggers the library did not create. */
export async function foreignTriggerNames(store: StoreInternals, connection: G9SqliteConnection): Promise<string[]> {
  const foreign: string[] = [];
  for (const r of await connection.query("SELECT name FROM sqlite_master WHERE type = 'trigger' ORDER BY name")) {
    const name = asString(r[0]);
    if (!isLibraryTrigger(store, name)) foreign.push(name);
  }
  return foreign;
}

/**
 * Rows changed after a sequence, table by table (`g9_rows_feed (tid, local_seq)` serves each part) — as ONE statement:
 * a query per table cost a bridge call per table on every apply (LES-0055).
 */
export async function readRowsChangedAfter(store: StoreInternals, connection: G9SqliteConnection, sequence: number, add: (tid: number, key: string) => void): Promise<void> {
  const tids = Array.from(store.byLocal.values()).map((table) => table.tid);
  // SQLite allows 500 terms in a compound SELECT: one statement per 400 tables, all in one driver call.
  const statements: G9DriverStatement[] = [];
  for (let i = 0; i < tids.length; i += 400) {
    const sql = tids
      .slice(i, i + 400)
      .map((tid) => `SELECT ${tid} AS tid, pk FROM g9_rows WHERE tid = ${tid} AND local_seq > $c`)
      .join(' UNION ALL ');
    for (const statement of statementsOf(sql, { $c: sequence })) statements.push(statement);
  }
  for (const result of await connection.runStatements(statements)) for (const r of result.rows) add(asNumber(r[0]), asString(r[1]));
}

/** Rows each table receives from snapshot parts of a plan, by server table id. */
export function snapshotRowsByTable(plan: G9DtPullPlan): Map<number, number> {
  const out = new Map<number, number>();
  for (const part of plan.parts) {
    if (part.kind === G9EPullPartKind.Snapshot) out.set(part.tableId, (out.get(part.tableId) ?? 0) + part.rows);
  }
  return out;
}

/** Drops the plain indexes of tables a large snapshot fills (`DeferIndexes`, ADR-0034/0058). */
async function deferIndexes(store: StoreInternals, context: ApplyContext, snapshotRows: Map<number, number>): Promise<void> {
  const connection = context.connection;
  for (const [serverTableId, rows] of Array.from(snapshotRows.entries())) {
    const table = store.byServerId.get(serverTableId);
    if (rows < store.options.rebuildIndexesAfterRows || !table) continue;
    if ((await connection.scalar(`SELECT 1 FROM ${table.quoted} LIMIT 1`)) !== null) {
      const growth = store.options.rebuildIndexesMinimumGrowth;
      const existing = growth > 0 ? asNumber(await connection.scalar(`SELECT count(*) FROM ${table.quoted}`)) : Number.MAX_SAFE_INTEGER;
      if (growth <= 0 || rows < existing * growth) {
        context.report.diagnostics.liveIndexReasons[table.model.localName] = REASON_TABLE_NOT_EMPTY;
        continue;
      }
    }
    const indexes = (
      await connection.query(
        "SELECT m.name, m.sql FROM pragma_index_list($t) AS i JOIN sqlite_master AS m ON m.type = 'index' AND m.name = i.name " +
          'WHERE i.origin = \'c\' AND i."unique" = 0 AND m.sql IS NOT NULL',
        { $t: table.model.localName },
      )
    ).map((r) => ({ name: asString(r[0]), sql: asString(r[1]) }));
    for (const index of indexes) {
      await connection.exec('DROP INDEX ' + quote(index.name));
      context.deferredIndexes.push(index);
    }
    if (indexes.length === 0) continue;
    context.report.diagnostics.deferredIndexes[table.model.localName] = indexes.length;
    store.log('debug', 20111, `G9SyncData loads ${rows} row(s) into ${table.model.localName}: ${indexes.length} index(es) rebuilt after the load`);
  }
}

/**
 * What `downloadDurability` reads of a connection, read ONCE per connection: the store's connections set their journal
 * mode when they open and nobody else touches their `synchronous`, so asking again for every staged chunk only cost two
 * bridge calls per chunk (LES-0056).
 */
const durabilityOf = new WeakMap<G9SqliteConnection, { wal: boolean; synchronous: number }>();

/** `synchronous=NORMAL` while a transaction writes only server-derived data (WAL only); returns the restore action. */
export async function downloadDurability(store: StoreInternals, connection: G9SqliteConnection): Promise<(() => Promise<void>) | null> {
  if (!store.options.synchronousNormalForDownloads) return null;
  let known = durabilityOf.get(connection);
  if (!known) {
    const wal = asString(await connection.scalar('PRAGMA journal_mode')).toLowerCase() === 'wal';
    known = { wal, synchronous: wal ? asNumber(await connection.scalar('PRAGMA synchronous')) : 0 };
    durabilityOf.set(connection, known);
  }
  if (!known.wal) return null;
  const previous = known.synchronous;
  if (previous <= 1) return null;
  await connection.exec('PRAGMA synchronous = NORMAL');
  return async () => {
    await connection.exec('PRAGMA synchronous = ' + previous);
  };
}

/** Applies one frame (`ApplyFrame`). */
export async function applyFrame(
  store: StoreInternals,
  context: ApplyContext,
  frame: Uint8Array,
  subscriptionKey: string | null,
  replay: ReplayedAnswer | null = null,
): Promise<void> {
  let slot = -1;
  let ephemeral = false;
  let policy: G9EMoveOutPolicy = G9EMoveOutPolicy.Delete;
  if (subscriptionKey !== null) {
    const subscription = context.subscriptions.get(subscriptionKey);
    if (subscription) {
      slot = subscription.slot;
      ephemeral = subscription.ephemeral;
      policy = context.policies.get(subscriptionKey) ?? G9EMoveOutPolicy.Delete;
    }
  }
  const reader = await openRowBatch(frame, { maxBodyBytes: store.options.maxDecodedFrameBytes, decompressor: store.options.frameDecompressor });
  while (reader.nextSection()) {
    const table = store.byServerId.get(reader.tableId);
    if (!table || !table.negotiated) continue;
    const started = Date.now();
    const rowsBefore = context.rows;
    switch (reader.op) {
      case G9ERowBatchOp.Upsert:
        if (replay !== null && !matchesNegotiation(reader, table)) await refetchReplayedRows(store, context, reader, table, replay);
        else await applyUpserts(store, context, reader, table, slot, ephemeral ? subscriptionKey : null);
        break;
      case G9ERowBatchOp.Backfill:
        await applyBackfill(store, context, reader, table);
        break;
      case G9ERowBatchOp.Tombstone:
        while (reader.readRow()) await applyTombstone(context, table, reader.key, reader.version);
        break;
      case G9ERowBatchOp.MoveOut: {
        const keys: string[] = [];
        while (reader.readRow()) keys.push(reader.key);
        if (slot >= 0) await moveOutMany(store, context, table, keys, subscriptionKey as string, slot, ephemeral, policy);
        break;
      }
    }
    context.addTableTime(table.model.localName, context.rows - rowsBefore, Date.now() - started);
  }
}

/**
 * The push batch whose stored answer the server replayed (`alreadyApplied`): its id, its highest local sequence, and the rows whose
 * canonical values could not be read (`refetchReplayedRows`; key `tid:pk`).
 */
export interface ReplayedAnswer {
  batchId: number;
  maxSequence: number;
  unread: Set<string>;
}

/** Whether an upsert section is encoded in the table's CURRENT negotiation: the same column count and, in order, the same types. */
function matchesNegotiation(reader: G9RowBatchReader, table: LocalTable): boolean {
  const columns = (table.negotiated as G9DtNegotiatedTable).columns;
  if (reader.columnCount !== columns.length) return false;
  return columns.every((column, i) => reader.columnTypes[i] === column.type);
}

/**
 * A replayed answer's canonical rows in a width this negotiation no longer has (ADR-0092): the batch was applied on the server, only
 * these VALUES cannot be read. Each row the batch carried (local sequence up to the batch's) is settled as a revert is (ADR-0090):
 * clean, server version -1, so this run's by-key fetch brings the server's values in the current width; a row only ephemeral
 * subscriptions hold marks them NeedsReconcile. A row edited after the batch stays pending. A conflict the device lost on such a row is
 * kept by `keepLostConflicts` without comparing values it does not have. Twin of .NET `RefetchReplayedRows`.
 */
async function refetchReplayedRows(store: StoreInternals, context: ApplyContext, reader: G9RowBatchReader, table: LocalTable, replay: ReplayedAnswer): Promise<void> {
  let rows = 0;
  while (reader.readRow()) {
    await context.queue(
      'UPDATE g9_subscriptions SET state = $needs WHERE ephemeral = 1 AND (SELECT subs FROM g9_rows WHERE tid = $t AND pk = $pk AND local_seq <= $m) < 0 ' +
        `AND NOT ${heldByPersistent('(SELECT subs FROM g9_rows WHERE tid = $t AND pk = $pk)', '$t', '$pk')}; ` +
        markListWaiting('tid = $t AND pk = $pk') +
        '; UPDATE g9_rows SET dirty = 0, dirty_mask = 0, rejected = 0, ' + MARK_WAITING + ' WHERE tid = $t AND pk = $pk AND local_seq <= $m',
      { $t: table.tid, $pk: reader.key, $m: replay.maxSequence, $needs: G9ESubscriptionState.NeedsReconcile },
    );
    replay.unread.add(`${table.tid}:${reader.key}`);
    rows++;
  }
  const negotiated = (table.negotiated as G9DtNegotiatedTable).columns.length;
  store.log(
    'warning',
    20129,
    `Push batch ${replay.batchId} was already applied, but the replayed answer's ${table.model.localName} rows are encoded in ${reader.columnCount} columns and ${negotiated} are negotiated now (the model changed since the batch was sent): ${rows} row(s) are fetched again by key`,
  );
}

/** The download row path (`ApplyUpserts`): a guarded upsert and a metadata upsert per row, batched. */
async function applyUpserts(store: StoreInternals, context: ApplyContext, reader: G9RowBatchReader, table: LocalTable, slot: number, ephemeralKey: string | null): Promise<void> {
  const columns = (table.negotiated as G9DtNegotiatedTable).columns;
  if (reader.columnCount !== columns.length) {
    throw new G9RowBatchFormatError(`${table.model.localName}: the frame has ${reader.columnCount} columns, ${columns.length} were negotiated.`);
  }
  const targets: { name: string; type: number; frame: number }[] = [];
  columns.forEach((c, i) => {
    if (table.model.indexOf(c.name) >= 0) targets.push({ name: c.name, type: c.type, frame: i });
  });
  const membership = slot >= 0 ? bit(slot).toSqlValue() : 0;
  const names = targets.map((t) => quote(t.name));
  // The update half is guarded (ADR-0058): a row that already holds exactly these values is not rewritten. IS NOT, so
  // NULLs compare; excluded.* carries the column's affinity.
  const upsertSql =
    `INSERT INTO ${table.quoted} (${table.keyQuoted}${names.map((n) => ', ' + n).join('')}) VALUES (?1${names.map((_, i) => ', ?' + (i + 2)).join('')}) ` +
    (names.length === 0
      ? `ON CONFLICT(${table.keyQuoted}) DO NOTHING`
      : `ON CONFLICT(${table.keyQuoted}) DO UPDATE SET ${names.map((n) => n + ' = excluded.' + n).join(', ')} WHERE ${names.map((n) => n + ' IS NOT excluded.' + n).join(' OR ')}`);
  // One statement for both of the .NET store's metadata statements: when the row upsert just changed the row (changes() of
  // the statement before), the metadata is rewritten; otherwise only when the metadata itself differs.
  const metaSql =
    'INSERT INTO g9_rows (tid, pk, server_ver, local_seq, subs, dirty, dirty_mask, rejected, deleted) VALUES (?1, ?2, ?3, ' +
    NEXT_SEQ +
    ', ?4, 0, 0, 0, 0) ' +
    'ON CONFLICT(tid, pk) DO UPDATE SET server_ver = excluded.server_ver, local_seq = excluded.local_seq, subs = subs | excluded.subs, ' +
    'unconfirmed = unconfirmed & ~excluded.subs, dirty = 0, dirty_mask = 0, rejected = 0, deleted = 0 ' +
    'WHERE changes() > 0 OR server_ver IS NOT excluded.server_ver OR (subs | excluded.subs) <> subs OR dirty <> 0 OR dirty_mask <> 0 OR rejected <> 0 OR deleted <> 0 ' +
    'OR (unconfirmed & excluded.subs) <> 0' +
    newToList(slot, '?1', '?2');
  const dirtyTable = context.hasDirty(table.tid);
  const localName = table.model.localName;
  const minRows = store.options.setBasedApplyRows;
  let bulk =
    minRows > 0 && reader.rowCount >= minRows && ephemeralKey === null && !context.hasRevoked && !context.hasForeignTriggers && targets.length > 0 && (await takesJson(store, context, table, targets))
      ? context.chunkOf(table.tid + '|' + slot, () => new UpsertChunk(context, table, targets, slot, store.options))
      : null;
  let refused = 0;
  // Decoding a frame and building its statements is JavaScript work between two native flushes: give the event loop a turn
  // when a slice runs long, so a large first download never holds the app's taps (a field report from the reference app).
  const slice = createSlicer();

  while (reader.readRow()) {
    const pause = slice();
    if (pause) await pause;
    const key = reader.key;
    if (dirtyTable && context.isDirty(table.tid, key)) {
      if (slot >= 0) await addMembership(context, table, key, slot, ephemeralKey);
      context.report.skippedDirty++;
      context.tick();
      continue;
    }
    const values: G9SqlValue[] = [keyValue(table, key)];
    for (const target of targets) values.push(frameValueToSql(reader, target.frame, target.type, store.options));
    if (bulk !== null) {
      const version = reader.versionLong.toSqlValue();
      let taken = bulk.add(key, version, values);
      if (!taken) {
        await bulk.flush(); // the rows before this one, in their order; a key seen twice then starts the next chunk
        taken = bulk.add(key, version, values);
      }
      if (taken) {
        context.tick();
        if (bulk.full) await bulk.flush();
        continue;
      }
      // Each such row ends a chunk: where they are many, small chunks cost more than the rows would.
      if (++refused >= 4) bulk = null;
    }
    const statements = [
      { sql: upsertSql, params: values },
      { sql: metaSql, params: [table.tid, key, reader.versionLong.toSqlValue(), membership] },
      { sql: BUMP_IF_CHANGED, params: [] },
    ];
    if (ephemeralKey !== null) statements.push({ sql: 'INSERT OR IGNORE INTO g9_ephemeral_rows (sub_key, tid, pk) VALUES (?1, ?2, ?3)', params: [ephemeralKey, table.tid, key] });
    if (isListSlot(slot)) statements.push({ sql: 'INSERT INTO g9_members (slot, tid, pk) VALUES (?1, ?2, ?3) ' + LIST_CONFIRM, params: [slot, table.tid, key] });
    if (context.listsWait) statements.push({ sql: 'UPDATE g9_members SET waiting = 0 WHERE tid = ?1 AND pk = ?2 AND waiting <> 0', params: [table.tid, key] });
    if (context.hasRevoked && slot >= 0) {
      statements.push({ sql: 'DELETE FROM g9_revoked WHERE tid = ?1 AND pk = ?2', params: [table.tid, key] });
      statements.push({ sql: 'DELETE FROM g9_rejections WHERE tid = ?1 AND pk = ?2 AND code = ?3', params: [table.tid, key, REVOKED_REJECTION_CODE] });
    }
    const full = context.batch.addStatements(statements, (results) => {
      const changed = ((results[0] as G9SqlResult).changes ?? 0) > 0;
      if (!changed) context.report.unchangedRows++;
      context.report.upserts++;
      if (changed && context.wantsChangedKey(localName)) context.addChanged(localName, key);
    });
    context.tick();
    if (full) await context.flush();
  }
  if (bulk !== null) await bulk.flush();
}

/** {@link columnsTakeJson} of the table as it is in the database (an app may have made it itself), asked once per store and table. */
async function takesJson(store: StoreInternals, context: ApplyContext, table: LocalTable, targets: readonly UpsertTarget[]): Promise<boolean> {
  let declared = declaredTypes.get(table);
  if (!declared) {
    declared = new Map<string, string>();
    for (const r of await context.connection.query('SELECT name, type FROM pragma_table_info($t)', { $t: table.model.localName })) declared.set(asString(r[0]).toLowerCase(), asString(r[1] ?? ''));
    declaredTypes.set(table, declared);
  }
  return columnsTakeJson(targets, declared, store.options);
}

const declaredTypes = new WeakMap<LocalTable, Map<string, string>>();

/** `ApplyBackfill`: only the backfilled columns of rows the client already holds. */
async function applyBackfill(store: StoreInternals, context: ApplyContext, reader: G9RowBatchReader, table: LocalTable): Promise<void> {
  const names = context.backfillColumns.get((table.negotiated as G9DtNegotiatedTable).tableId);
  if (!names || names.length !== reader.columnCount) {
    while (reader.readRow()) {
      // skip
    }
    return;
  }
  const targets: { name: string; index: number; local: number }[] = [];
  names.forEach((name, i) => {
    const local = table.model.indexOf(name);
    if (local >= 0) targets.push({ name, index: i, local });
  });
  if (targets.length === 0) return;
  const localName = table.model.localName;
  const n = targets.length;
  const sql =
    `UPDATE ${table.quoted} SET ${targets.map((t, i) => quote(t.name) + ' = ?' + (i + 1)).join(', ')} WHERE ${table.keyQuoted} = ?${n + 1} ` +
    `AND (${targets.map((t, i) => quote(t.name) + ' IS NOT ?' + (i + 1)).join(' OR ')})`;
  // A row with a change the server has not seen gets the value too, column by column, unless the user edited that very column or the row
  // already holds a newer version with a value. Its pending change stays as it is: capture is off and no metadata moves.
  const guarded = targets.map((t) => {
    const column = quote(t.name);
    const untouched = t.local < 63 ? `(r.dirty = 0 OR ((r.dirty_mask >> ${t.local}) & 1) = 0)` : 'r.dirty = 0';
    return (
      `UPDATE ${table.quoted} SET ${column} = ?1 WHERE ${table.keyQuoted} = ?2 AND ${column} IS NOT ?1 AND EXISTS (SELECT 1 FROM g9_rows AS r ` +
      `WHERE r.tid = ?3 AND r.pk = ?4 AND r.deleted = 0 AND r.dirty <> 2 AND ${untouched} AND (r.server_ver <= ?5 OR ${table.quoted}.${column} IS NULL))`
    );
  });
  while (reader.readRow()) {
    const key = reader.key;
    const values: G9SqlValue[] = targets.map((t) => frameValueToSql(reader, t.index, (table.model.columns[t.local] as { type: number }).type, store.options));
    const id = keyValue(table, key);
    const version = reader.versionLong.toSqlValue();
    const statements = context.isDirty(table.tid, key)
      ? guarded.map((text, i) => ({ sql: text, params: [values[i] as G9SqlValue, id, table.tid, key, version] }))
      : [{ sql, params: [...values, id] }];
    // Named in changedKeys, so a screen that shows the row reads it again; the version and the local sequence stay.
    const full = context.batch.addStatements(statements, (results) => {
      if (!results.some((r) => (r.changes ?? 0) > 0)) return;
      context.report.upserts++;
      context.addChanged(localName, key);
    });
    context.tick();
    if (full) await context.flush();
  }
}

/** `ApplyTombstone`. */
async function applyTombstone(context: ApplyContext, table: LocalTable, key: string, version: number): Promise<void> {
  if (context.isDirty(table.tid, key)) {
    context.report.skippedDirty++;
    return;
  }
  const localName = table.model.localName;
  const full = context.batch.addStatements(
    [
      { sql: `DELETE FROM ${table.quoted} WHERE ${table.keyQuoted} = ?1`, params: [keyValue(table, key)] },
      {
        sql: 'UPDATE g9_rows SET deleted = 1, subs = 0, server_ver = ?1, local_seq = ' + NEXT_SEQ + ', dirty = 0, dirty_mask = 0 WHERE tid = ?2 AND pk = ?3 AND deleted = 0',
        params: [version, table.tid, key],
      },
      { sql: 'DELETE FROM g9_ephemeral_rows WHERE tid = ?1 AND pk = ?2', params: [table.tid, key] },
      ...(context.hasLists ? [{ sql: 'DELETE FROM g9_members WHERE tid = ?1 AND pk = ?2', params: [table.tid, key] }] : []),
      { sql: BUMP, params: [] },
    ],
    (results) => {
      if (((results[0] as G9SqlResult).changes ?? 0) > 0) {
        context.report.deletes++;
        context.addChanged(localName, key);
      }
    },
  );
  context.tick();
  if (full) await context.flush();
}

/** `MoveOut`: drops the membership; with a Delete policy a row nobody holds goes through the revocation policy. */
export async function moveOut(
  store: StoreInternals,
  context: ApplyContext,
  table: LocalTable,
  key: string,
  subscriptionKey: string,
  slot: number,
  ephemeral: boolean,
  policy: G9EMoveOutPolicy,
): Promise<void> {
  if (ephemeral || isListSlot(slot)) {
    if (ephemeral) context.batch.add('DELETE FROM g9_ephemeral_rows WHERE sub_key = $k AND tid = $t AND pk = $pk', { $k: subscriptionKey, $t: table.tid, $pk: key });
    else context.batch.add('DELETE FROM g9_members WHERE slot = $s AND tid = $t AND pk = $pk', { $s: slot, $t: table.tid, $pk: key });
    context.batch.add('UPDATE g9_rows SET subs = subs & $n WHERE tid = $t AND pk = $pk AND ' + IN_NO_LIST, {
      $n: bit(EPHEMERAL_SLOT).not(),
      $t: table.tid,
      $pk: key,
    });
  } else {
    context.batch.add('UPDATE g9_rows SET subs = subs & $n WHERE tid = $t AND pk = $pk', { $n: bit(slot).not(), $t: table.tid, $pk: key });
  }
  context.report.moveOuts++;
  if (policy !== G9EMoveOutPolicy.Delete) {
    if (context.batch.count >= store.options.statementsPerBatch) await context.flush();
    return;
  }
  // No subscription holds it any more? The revocation policy decides (ADR-0026). It reads the row: run what is queued first.
  await context.flush();
  const removed = await disposeReleasedRow(store, context.connection, table, key, G9ERevocationReason.LeftScope, subscriptionKey, context.report);
  await context.connection.exec(BUMP);
  if (removed) context.addChanged(table.model.localName, key);
}

/**
 * A run of move-outs of one table (a MoveOut section of a frame, or a reconciliation's move-out keys), with the database
 * state the row-by-row {@link moveOut} leaves. Row by row a released row costs ~8 driver calls (flush, read metadata,
 * commands, the app row, the writes, the clock): ~34 ms per row on the Android emulator, minutes for a large office
 * change. Here every membership update is queued and flushed once, then the released rows are disposed in bulk by
 * disposeReleasedRows — read in three queries, decided in the same order, written in batches with each row's explicit
 * local_seq (the clock's value the row-by-row path gives it), the clock moved once by the number of rows. Exact for the
 * same reasons as an unsubscribe (ADR-0071 addendum) plus one: the keys of a run are distinct, so no row's membership
 * update can change another row's decision. Ephemeral subscriptions, a Keep policy, duplicate keys or a foreign trigger
 * take the row-by-row path.
 */
export async function moveOutMany(
  store: StoreInternals,
  context: ApplyContext,
  table: LocalTable,
  keys: readonly string[],
  subscriptionKey: string,
  slot: number,
  ephemeral: boolean,
  policy: G9EMoveOutPolicy,
): Promise<void> {
  if (keys.length === 0) return;
  const reported = keys.length >= MOVE_OUT_PROGRESS_ROWS;
  if (reported) context.reportStep(G9EApplyStep.MovingOut, 0, keys.length, table.model.localName);
  const distinct = new Set(keys).size === keys.length;
  if (keys.length === 1 || ephemeral || policy !== G9EMoveOutPolicy.Delete || !distinct || context.hasForeignTriggers) {
    let done = 0;
    for (const key of keys) {
      await moveOut(store, context, table, key, subscriptionKey, slot, ephemeral, policy);
      if (reported && ++done % 500 === 0) context.reportStep(G9EApplyStep.MovingOut, done, keys.length, table.model.localName);
    }
    if (reported) context.reportStep(G9EApplyStep.MovingOut, keys.length, keys.length, table.model.localName);
    return;
  }
  // The disposal reads the rows: run what is queued first (everything the pull queued before).
  await context.flush();
  // The keys in a keyed temp table, in their order (1.5.26): joined as json_each, SQLite could loop g9_rows outside and the keys
  // inside - 30,000 move-outs took 22 s on Node. ONE statement for the run's memberships instead of one UPDATE per key.
  await context.connection.runStatements(
    statementsOf(
      'CREATE TEMP TABLE IF NOT EXISTS g9_moveout (ord INTEGER PRIMARY KEY, pk TEXT NOT NULL); DELETE FROM temp.g9_moveout; ' +
        'INSERT INTO temp.g9_moveout (ord, pk) SELECT key, value FROM json_each($keys); ' +
        (isListSlot(slot) ? `DELETE FROM g9_members WHERE slot = ${slot} AND tid = $t AND pk IN (SELECT pk FROM temp.g9_moveout); ` : '') +
        'UPDATE g9_rows SET subs = subs & $n WHERE tid = $t AND pk IN (SELECT pk FROM temp.g9_moveout)' +
        (isListSlot(slot) ? ' AND ' + IN_NO_LIST : ''),
      { $n: bit(slot).not(), $t: table.tid, $keys: JSON.stringify(keys) },
    ),
  );
  context.report.moveOuts += keys.length;
  await disposeReleasedRows(
    store,
    context.connection,
    'SELECT $tid AS tid, m.pk AS pk FROM temp.g9_moveout AS m ORDER BY m.ord',
    { $tid: table.tid },
    G9ERevocationReason.LeftScope,
    subscriptionKey,
    context.report,
    (_tid, key) => context.addChanged(table.model.localName, key),
    context.maxChangedKeys,
  );
  await context.connection.exec('DELETE FROM temp.g9_moveout');
  if (reported) context.reportStep(G9EApplyStep.MovingOut, keys.length, keys.length, table.model.localName);
}

/** A run of move-outs this large reports its progress (a MoveOut section of thousands of rows is minutes row by row on a phone). */
const MOVE_OUT_PROGRESS_ROWS = 1000;

/** `AddMembership`. */
export async function addMembership(context: ApplyContext, table: LocalTable, key: string, slot: number, ephemeralKey: string | null): Promise<void> {
  context.batch.add('UPDATE g9_rows SET subs = subs | $b, unconfirmed = unconfirmed & ~$b WHERE tid = $t AND pk = $pk AND deleted = 0', { $b: bit(slot), $t: table.tid, $pk: key });
  if (isListSlot(slot)) {
    context.batch.add(
      'INSERT INTO g9_members (slot, tid, pk, waiting) SELECT $s, tid, pk, server_ver = -1 FROM g9_rows WHERE tid = $t AND pk = $pk AND deleted = 0 ' +
        'ON CONFLICT(slot, tid, pk) DO UPDATE SET unconfirmed = 0 WHERE unconfirmed <> 0',
      { $s: slot, $t: table.tid, $pk: key },
    );
  }
  if (ephemeralKey !== null) context.batch.add('INSERT OR IGNORE INTO g9_ephemeral_rows (sub_key, tid, pk) VALUES ($k, $t, $pk)', { $k: ephemeralKey, $t: table.tid, $pk: key });
}

/** The rows an apply must not touch, read before the first slice commits (`ReadProtectedRows`). */
async function readProtectedRows(store: StoreInternals, connection: G9SqliteConnection, changedAfterSequence: number): Promise<{ tid: number; key: string }[]> {
  const rows: { tid: number; key: string }[] = [];
  for (const r of await connection.query('SELECT tid, pk FROM g9_rows WHERE dirty <> 0')) rows.push({ tid: asNumber(r[0]), key: asString(r[1]) });
  await readRowsChangedAfter(store, connection, changedAfterSequence, (tid, key) => rows.push({ tid, key }));
  for (const r of await connection.query('SELECT r.tid, r.pk FROM g9_command_rows r JOIN g9_commands c ON c.command_id = r.command_id WHERE c.state = 0')) {
    rows.push({ tid: asNumber(r[0]), key: asString(r[1]) });
  }
  return rows;
}

/** `ApplyStagedPullAsync`: atomic, or in committed slices (ADR-0053); cursors move only with the last slice. */
export async function applyStagedPull(
  store: StoreInternals,
  runId: string,
  rowsApplied: G9ApplyProgress | null,
  slices: ((slice: G9ApplySlice) => void) | null,
  readStagedRun: (connection: G9SqliteConnection, runId: string) => Promise<import('../client/storeTypes.js').G9StagedPull | null>,
  signal?: AbortSignal,
): Promise<G9ApplyReport> {
  store.ensureInitialized();
  return store.writeLock.run(async () => {
    const connection = store.writer();
    const restore = await downloadDurability(store, connection);
    try {
      const staged = await readStagedRun(connection, runId);
      if (!staged) throw new G9SyncException(G9SyncErrorCodes.LocalStoreError, 'The staged pull no longer exists.');
      const sequences = (await connection.query('SELECT seq FROM g9_stage WHERE run_id = $r AND payload IS NOT NULL ORDER BY seq', { $r: runId })).map((r) => asNumber(r[0]));

      // Snapshot files (ADR-0072) apply where their part sits in the plan: at the sequence of their first segment. Checked and
      // ATTACHed before the transaction (SQLite cannot attach inside one), detached whatever happens.
      const files = await readStagedFiles(connection, runId);
      for (const file of files) await verifyStagedFile(store, file);
      const units: { sequence: number; file: number }[] = sequences.map((sequence) => ({ sequence, file: -1 }));
      files.forEach((file, i) => units.push({ sequence: file.firstSequence, file: i }));
      units.sort((a, b) => a.sequence - b.sequence || a.file - b.file);
      const detach = await attachFiles(connection, files);
      try {

      // Slicing only pays for itself when someone is listening for the slices (ADR-0053); a LARGE snapshot stays in one
      // transaction with its indexes deferred (ADR-0056/0058).
      const sliceRows = slices === null ? 0 : store.options.applySliceRows;
      const snapshotRows = snapshotRowsByTable(staged.plan);
      let largeSnapshot = files.length > 0;
      if (store.options.rebuildIndexesAfterRows > 0) snapshotRows.forEach((rows) => (largeSnapshot = largeSnapshot || rows >= store.options.rebuildIndexesAfterRows));
      const progressive = sliceRows > 0 && units.length > 1 && !largeSnapshot;
      // Read ONCE, before any slice commits (ADR-0046 + ADR-0053).
      const protectedRows = progressive ? await readProtectedRows(store, connection, staged.stageSequence) : null;
      const skipTriggers = staged.plan.totalRows >= store.options.skipTriggersMinRows && !progressive;

      const total = new G9ApplyReport();
      let appliedTotal = 0;
      let index = 0;
      const started = Date.now();
      let sliceBudget = sliceRows;
      let due = false;

      // do/while: a pull with no payload chunks still writes its cursors and clears its stage, exactly once.
      do {
        if (signal && signal.aborted) throw cancellation();
        const slice: { sequence: number; file: number }[] = [];
        let final = true;
        for (; index < units.length; index++) {
          slice.push(units[index] as { sequence: number; file: number });
          if (!progressive) continue;
          if ((await stagedRowCount(connection, runId, slice.map((unit) => unit.sequence))) >= sliceBudget && index + 1 < units.length) {
            index++;
            final = false;
            break;
          }
        }
        if (store.options.applySliceRowsMax > sliceBudget) sliceBudget = Math.min(store.options.applySliceRowsMax, sliceBudget * 2);

        let context: ApplyContext | null = null;
        let doneFiles: string[] = [];
        const syncedUpdates: { table: LocalTable; synced: string[] }[] = [];
        await connection.transaction('immediate', async () => {
          context = await beginApply(store, connection, {
            progress: rowsApplied,
            backfills: staged.backfills,
            snapshotRows: progressive ? null : snapshotRows,
            changedAfterSequence: staged.stageSequence,
            protectedRows,
            skipTriggers,
            signal,
          });
          for (const unit of slice) {
            if (signal && signal.aborted) throw cancellation();
            if (unit.file >= 0) {
              await applySnapshotFile(store, context, attachedSchema(unit.file), files[unit.file] as (typeof files)[number]);
              continue;
            }
            const sequence = unit.sequence;
            const rows = await connection.query('SELECT payload, subscription_key FROM g9_stage WHERE run_id = $r AND seq = $s', { $r: runId, $s: sequence });
            const row = rows[0];
            if (!row) continue;
            const payload = row[0];
            if (!(payload instanceof ArrayBuffer)) continue;
            await applyFrame(store, context, new Uint8Array(payload), row[1] === null ? null : asString(row[1]));
          }

          if (final) {
            // Cursors move only here, and only when still the one the plan started from (ADR-0060; IS, a first pull plans from NULL).
            // A subscription that came as a file counts its next safety reconciliation from the file's snapshot (ADR-0072).
            const reconciledAt = fileSnapshotTimes(staged.plan);
            // A subscription downloaded from no cursor is complete now: what it held unconfirmed left its scope (ADR-0083).
            for (const cursor of staged.plan.cursors) {
              if (Object.prototype.hasOwnProperty.call(staged.plannedFromCursors, cursor.key) && (staged.plannedFromCursors[cursor.key] ?? null) === null) {
                await sweepUnconfirmed(store, context, cursor.key);
              }
            }
            for (const cursor of staged.plan.cursors) {
              const at = reconciledAt[cursor.key];
              const update =
                'UPDATE g9_subscriptions SET cursor = $c, definition_hash = $d, auth_hash = $a, state = 0, error_code = NULL, last_success_utc = $now' +
                (at === undefined ? '' : ', last_reconcile_utc = $rec') +
                ' WHERE key = $k';
              const params: { [name: string]: G9SqlValue } = { $c: cursor.cursor, $d: cursor.definitionHash, $a: cursor.authHash, $now: nowMs(), $k: cursor.key };
              if (at !== undefined) params['$rec'] = at;
              if (Object.prototype.hasOwnProperty.call(staged.plannedFromCursors, cursor.key)) {
                await context.flush();
                await connection.exec(update + ' AND cursor IS $from', { ...params, $from: staged.plannedFromCursors[cursor.key] ?? null });
              } else {
                await context.flush();
                await connection.exec(update, params);
              }
            }
            await context.flush();
            for (const update of await settleBackfills(store, connection, staged)) syncedUpdates.push(update);
            if (await markMaintenanceDue(store, connection, appliedTotal + context.rows)) due = true;
          }

          await endApply(context);
          const consumed = slice.filter((unit) => unit.file < 0).map((unit) => unit.sequence);
          if (consumed.length > 0) await connection.exec('DELETE FROM g9_stage WHERE run_id = $r AND seq IN (' + consumed.join(',') + ')', { $r: runId });
          if (final) {
            // Everything left of the stage - markers, file checkpoints, file records - goes with the last slice.
            doneFiles = await takeStagedFiles(connection, '$r', { $r: runId });
            await connection.exec('DELETE FROM g9_stage WHERE run_id = $r; DELETE FROM g9_stage_runs WHERE run_id = $r', { $r: runId });
          }
        });
        if (doneFiles.length > 0) {
          await detach();
          await deleteFiles(store, doneFiles);
        }

        const applied = context as unknown as ApplyContext;
        for (const { table, synced } of syncedUpdates) table.syncedColumns = synced;
        appliedTotal += applied.rows;
        total.merge(applied.report);
        rowsApplied?.(appliedTotal);
        slices?.({ report: applied.report, rowsApplied: applied.rows, rowsAppliedTotal: appliedTotal, rowsPlanned: staged.plan.totalRows, isFinal: final });
      } while (index < units.length);

      total.diagnostics.elapsedMs = Date.now() - started;
      if (total.diagnostics.transactions > 0 && appliedTotal > 0) store.log('information', 20112, `G9SyncData applied ${appliedTotal} row(s): ${total.diagnostics.toString()}`);
      if (due) store.maintenanceDue = true;
      return total;
      } finally {
        await detach();
      }
    } finally {
      if (restore) await restore();
    }
  });
}

function cancellation(): Error {
  const error = new Error('The operation was canceled.');
  error.name = 'AbortError';
  return error;
}

async function stagedRowCount(connection: G9SqliteConnection, runId: string, slice: number[]): Promise<number> {
  return asNumber(await connection.scalar('SELECT coalesce(sum(row_count), 0) FROM g9_stage WHERE run_id = $r AND seq IN (' + slice.join(',') + ')', { $r: runId }));
}

/** `ApplyReconcileAsync`. */
export async function applyReconcile(
  store: StoreInternals,
  subscriptionKey: string,
  table: G9DtNegotiatedTable,
  fetchedFrames: readonly Uint8Array[],
  addMembershipKeys: readonly string[],
  moveOutKeys: readonly string[],
  policy: G9EMoveOutPolicy,
  signal?: AbortSignal,
  rowsApplied?: ((rows: number) => void) | null,
): Promise<G9ApplyReport> {
  store.ensureInitialized();
  const local = findByServerName(store, table.name);
  if (!local) throw new RangeError(`'${table.name}' is not a synced table.`);
  return store.writeLock.run(async () => {
    const connection = store.writer();
    const restore = await downloadDurability(store, connection);
    try {
      return await connection.transaction('immediate', async () => {
        // Rows applied so far, every 1,000 (1.5.33, ADR-0091): a reconcile group is one transaction of up to ~20,000 rows.
        const progress: G9ApplyProgress | null = rowsApplied ? (rows: number) => rowsApplied(rows) : null;
        const context = await beginApply(store, connection, { backfills: [], signal, progress });
        context.policies.set(subscriptionKey, policy);
        for (const frame of fetchedFrames) await applyFrame(store, context, frame, subscriptionKey);
        const subscription = context.subscriptions.get(subscriptionKey);
        if (subscription) {
          for (const key of addMembershipKeys) {
            await addMembership(context, local, key, subscription.slot, subscription.ephemeral ? subscriptionKey : null);
            context.report.membershipAdded++;
          }
          await moveOutMany(store, context, local, moveOutKeys, subscriptionKey, subscription.slot, subscription.ephemeral, policy);
        }
        await endApply(context);
        return context.report;
      });
    } finally {
      if (restore) await restore();
    }
  });
}

/**
 * A reconciliation handed over to a snapshot (ADR-0083): every member row of the subscription's tables is marked UNCONFIRMED and
 * the cursor cleared, in one transaction. The snapshot confirms each row it delivers; the sweep after its last slice moves out the
 * rest, under the subscription's policy - pending changes included, exactly like a reconciliation's move-outs (ADR-0026).
 */
export async function markForSnapshot(store: StoreInternals, subscriptionKey: string, tables: readonly G9DtNegotiatedTable[]): Promise<number> {
  store.ensureInitialized();
  return store.writeLock.run(async () => {
    const connection = store.writer();
    return connection.transaction('immediate', async () => {
      const record = (await readSubscriptions(connection, subscriptionKey))[0];
      if (!record || record.ephemeral) return 0;
      let marked = 0;
      for (const table of tables) {
        const local = findByServerName(store, table.name);
        if (!local) continue;
        if (isListSlot(record.slot)) {
          marked += await connection.exec(
            'UPDATE g9_members SET unconfirmed = 1 WHERE slot = $s AND tid = $t AND EXISTS (SELECT 1 FROM g9_rows AS r WHERE r.tid = g9_members.tid AND r.pk = g9_members.pk AND r.deleted = 0)',
            { $s: record.slot, $t: local.tid },
          );
          continue;
        }
        marked += await connection.exec('UPDATE g9_rows SET unconfirmed = unconfirmed | $b WHERE tid = $t AND (subs & $b) <> 0 AND deleted = 0', {
          $b: bit(record.slot),
          $t: local.tid,
        });
      }
      // With the marks: a cleared cursor without them would let the snapshot leave rows that left the scope.
      await connection.exec('UPDATE g9_subscriptions SET cursor = NULL WHERE key = $k', { $k: subscriptionKey });
      return marked;
    });
  });
}

/**
 * After a staged pull that downloaded a subscription from no cursor: its member rows the snapshot did not confirm left the scope.
 * Set-based (1.5.26): the `unconfirmed` bit already marks exactly those rows, so their membership goes in ONE statement and the
 * released rows are disposed table by table through `disposeReleasedRows` - a handful of driver calls per table instead of ~8 per
 * row (30,000 rows took ~10 minutes row by row on a phone). The same database as `moveOut` row by row in (tid, pk) order: each row
 * takes the next clock value whether or not it moved. Row by row only with a foreign trigger. Reports MovingOut per table.
 */
async function sweepUnconfirmed(store: StoreInternals, context: ApplyContext, subscriptionKey: string): Promise<void> {
  const subscription = context.subscriptions.get(subscriptionKey);
  if (!subscription || subscription.ephemeral) return;
  await context.flush();
  const started = Date.now();
  const b = bit(subscription.slot);
  const list = isListSlot(subscription.slot);
  const marked = '(unconfirmed & $b) <> 0 AND (subs & $b) <> 0';
  const counts = new Map<number, number>();
  for (const r of list
    ? await context.connection.query('SELECT tid, count(*) FROM g9_members WHERE slot = $s AND unconfirmed <> 0 GROUP BY tid', { $s: subscription.slot })
    : await context.connection.query(`SELECT tid, count(*) FROM g9_rows WHERE unconfirmed <> 0 AND ${marked} GROUP BY tid`, { $b: b })) {
    counts.set(asNumber(r[0]), asNumber(r[1]));
  }
  let total = 0;
  counts.forEach((n) => (total += n));
  const policy = context.policies.get(subscriptionKey) ?? G9EMoveOutPolicy.Delete;
  let done = 0;
  if (total > 0) {
    context.reportStep(G9EApplyStep.MovingOut, 0, total, null);
    const tables = Array.from(store.byLocal.values())
      .filter((table) => counts.has(table.tid))
      .sort((x, y) => x.tid - y.tid);
    if (context.hasForeignTriggers) {
      // A foreign trigger may read what a disposal writes: row by row, exactly as before.
      for (const table of tables) {
        const found = list
          ? await context.connection.query('SELECT pk FROM g9_members WHERE slot = $s AND tid = $t AND unconfirmed <> 0 ORDER BY pk', { $s: subscription.slot, $t: table.tid })
          : await context.connection.query(`SELECT pk FROM g9_rows WHERE tid = $t AND ${marked} ORDER BY pk`, { $t: table.tid, $b: b });
        const keys = found.map((r) => asString(r[0]));
        for (let i = 0; i < keys.length; i += 500) {
          await moveOutMany(store, context, table, keys.slice(i, i + 500), subscriptionKey, subscription.slot, false, policy);
          done += Math.min(500, keys.length - i);
          context.reportStep(G9EApplyStep.MovingOut, done, total, table.model.localName);
        }
      }
    } else {
      if (list) {
        await context.connection.runStatements(
          statementsOf(
            'DROP TABLE IF EXISTS temp.g9_swept; CREATE TEMP TABLE g9_swept (tid INTEGER NOT NULL, pk TEXT NOT NULL, PRIMARY KEY (tid, pk)) WITHOUT ROWID; ' +
              'INSERT INTO temp.g9_swept (tid, pk) SELECT tid, pk FROM g9_members WHERE slot = $s AND unconfirmed <> 0; ' +
              'DELETE FROM g9_members WHERE slot = $s AND unconfirmed <> 0; ' +
              'UPDATE g9_rows SET subs = subs & $n WHERE (tid, pk) IN (SELECT tid, pk FROM temp.g9_swept) AND ' +
              IN_NO_LIST,
            { $s: subscription.slot, $n: b.not() },
          ),
        );
      } else {
        // Rows of the swept set no longer held by this subscription (a delta moved them out meanwhile) are not part of it.
        await context.connection.exec('UPDATE g9_rows SET unconfirmed = unconfirmed & ~$b WHERE unconfirmed <> 0 AND (unconfirmed & $b) <> 0 AND (subs & $b) = 0', { $b: b });
        await context.connection.exec(`UPDATE g9_rows SET subs = subs & $n WHERE unconfirmed <> 0 AND ${marked}`, { $n: b.not(), $b: b });
      }
      context.report.moveOuts += total;
      for (const table of tables) {
        if (policy === G9EMoveOutPolicy.Delete) {
          // Every swept row of the table, held elsewhere or not: the clock moves for each, as row by row.
          await disposeReleasedRows(
            store,
            context.connection,
            list ? 'SELECT tid, pk FROM temp.g9_swept WHERE tid = $t ORDER BY pk' : 'SELECT tid, pk FROM g9_rows WHERE tid = $t AND unconfirmed <> 0 AND (unconfirmed & $b) <> 0 ORDER BY pk',
            list ? { $t: table.tid } : { $t: table.tid, $b: b },
            G9ERevocationReason.LeftScope,
            subscriptionKey,
            context.report,
            (_tid, key) => context.addChanged(table.model.localName, key),
            context.maxChangedKeys,
          );
        }
        done += counts.get(table.tid) ?? 0;
        context.reportStep(G9EApplyStep.MovingOut, done, total, table.model.localName);
      }
    }
    await context.flush();
  }
  if (list) {
    if (total > 0) await context.connection.exec('DROP TABLE IF EXISTS temp.g9_swept; UPDATE g9_members SET unconfirmed = 0 WHERE slot = $s AND unconfirmed <> 0', { $s: subscription.slot });
  } else await context.connection.exec('UPDATE g9_rows SET unconfirmed = unconfirmed & ~$b WHERE unconfirmed <> 0 AND (unconfirmed & $b) <> 0', { $b: b });
  if (total > 0) {
    store.log('information', 20123, `The snapshot of ${subscriptionKey} did not deliver ${total} row(s) it held before a reconciliation handed over: moved out in ${Date.now() - started} ms`);
  }
}

/** For callers that need a G9Long bit as a bind value. */
export function bitValue(slot: number): G9Long {
  return bit(slot);
}
