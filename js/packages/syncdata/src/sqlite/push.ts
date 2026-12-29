// Twin of G9SyncData.Client.Sqlite/G9CSqliteSyncStore.Push.cs: dirty rows in local change order become push frames; the
// result clears exactly the rows that were sent (rows edited meanwhile stay dirty), flags rejections and applies canonical
// server rows.
import { G9ESyncColumnType, G9ESyncDirection } from '../abstractions/enums.js';
import { G9SyncErrorCodes } from '../abstractions/errors.js';
import { G9Long } from '../abstractions/long.js';
import { utf8Encode } from '../internal/utf8.js';
import { G9ApplyReport, type G9PushBatch } from '../client/storeTypes.js';
import type { G9DtNegotiatedTable, G9DtPushResult, G9DtTableColumns } from '../protocol/dtos.js';
import { G9EPushRowOp, G9ERowBatchOp } from '../protocol/rowBatch/format.js';
import { G9RowBatchWriter } from '../protocol/rowBatch/writer.js';
import { applyFrame, beginApply, endApply } from './apply.js';
import { completeCommands, readPendingCommands } from './commands.js';
import { asLong, asNumber, asString, type G9SqliteConnection } from './connection.js';
import type { G9SqlValue } from './driver.js';
import { findByServerName, getLocal, keyValue, meta, nowMs, readLocalValues, serializeValues, setMeta, type LocalTable, type StoreInternals } from './internals.js';
import { quote } from './sql.js';
import { estimateEncodedBytes, pushSelectExpression, writeLocalValue } from './values.js';

interface PushColumn {
  name: string;
  type: number;
  local: number;
}

interface PushSection {
  table: LocalTable;
  negotiated: G9DtNegotiatedTable;
  columns: PushColumn[];
  writer: G9RowBatchWriter;
  select: string;
  rows: number;
  /** The pushed merge columns (ADR-0082): index in `columns` and local model index, in base-section order. */
  merges: { j: number; local: number }[];
  /** The base rows of this section: key, presence mask, one value per merge column. */
  bases: { key: string; mask: G9Long; values: (string | null)[] }[];
}

/** The pushed columns the server merges (ADR-0082), String columns only. Twin of .NET `MergeIndexes`. */
function mergeIndexes(negotiated: G9DtNegotiatedTable, columns: readonly PushColumn[]): { j: number; local: number }[] {
  const merges: { j: number; local: number }[] = [];
  const names = (negotiated.mergeColumns ?? []).map((n) => n.toLowerCase());
  if (names.length === 0) return merges;
  for (let j = 0; j < columns.length && merges.length < 62; j++) {
    const column = columns[j] as PushColumn;
    if (column.type === G9ESyncColumnType.String && column.local < 63 && names.indexOf(column.name.toLowerCase()) >= 0) merges.push({ j, local: column.local });
  }
  return merges;
}

const ROW_OVERHEAD = 48;

/**
 * The bases this row uploads (ADR-0082): for every merge column it changed and has a base of, the value it had from the server. Null when
 * there are none - the common case. Twin of .NET `ReadMergeBases`.
 */
function mergeBasesOf(section: PushSection, bases: readonly { col: number; value: string | null }[] | undefined, dirtyMask: G9Long): { mask: G9Long; values: (string | null)[] } | null {
  if (!bases || section.merges.length === 0) return null;
  let mask = G9Long.ZERO;
  const values: (string | null)[] = section.merges.map(() => null);
  for (const base of bases) {
    const index = section.merges.findIndex((m) => m.local === base.col);
    if (index < 0 || !dirtyMask.testBit(base.col)) continue;
    mask = mask.or(G9Long.ONE.shiftLeft(index));
    values[index] = base.value;
  }
  return mask.isZero() ? null : { mask, values };
}

/** Returned by `buildPushBatchOnce` when it forgot an emptied in-flight batch: build again (1.5.23, the .NET twin). */
const FORGOT_INFLIGHT = Symbol('forgot-inflight');

/**
 * The version an edit is pushed against. A row waiting for the server's copy (`server_ver` -1) has the one it held before (ADR-0107); one
 * marked before 1.6.0 lost it (-1 here) and gets the highest version the device has seen of the table: what the server changed after the
 * device's last pull still conflicts, what it changed before does not.
 */
const PUSH_BASE = 'CASE WHEN server_ver >= 0 THEN server_ver ELSE coalesce(base_ver, -1) END';

/**
 * `BuildPushBatchAsync`: the next batch of pending changes, oldest first, within the row and byte budgets. A forgotten in-flight
 * batch (everything it carried was resolved or moved past its bound by `resequencePending`) is followed by the next one at once.
 */
export async function buildPushBatch(store: StoreInternals, tables: readonly G9DtNegotiatedTable[], maxRows: number, maxBytes: number): Promise<G9PushBatch | null> {
  const batch = await buildPushBatchOnce(store, tables, maxRows, maxBytes);
  if (batch !== FORGOT_INFLIGHT) return batch;
  const next = await buildPushBatchOnce(store, tables, maxRows, maxBytes);
  return next === FORGOT_INFLIGHT ? null : next;
}

async function buildPushBatchOnce(
  store: StoreInternals,
  tables: readonly G9DtNegotiatedTable[],
  maxRows: number,
  maxBytes: number,
): Promise<G9PushBatch | null | typeof FORGOT_INFLIGHT> {
  store.ensureInitialized();
  const uploadable = new Map<number, { table: LocalTable; negotiated: G9DtNegotiatedTable; columns: PushColumn[] }>();
  for (const negotiated of tables) {
    if (negotiated.direction === G9ESyncDirection.DownloadOnly) continue;
    const local = findByServerName(store, negotiated.name);
    if (!local) continue;
    const readOnly = new Set<string>();
    for (const c of negotiated.readOnlyColumns) readOnly.add(c.toLowerCase());
    for (const c of negotiated.computedColumns) readOnly.add(c.toLowerCase());
    const columns = negotiated.columns
      .filter((c) => !readOnly.has(c.name.toLowerCase()) && local.model.indexOf(c.name) >= 0)
      .map((c) => ({ name: c.name, type: c.type, local: local.model.indexOf(c.name) }));
    uploadable.set(local.tid, { table: local, negotiated, columns });
  }

  return store.writeLock.run(() =>
    store.writer().transaction('immediate', async () => {
      const connection = store.writer();
      const inflightBatch = await meta(connection, 'inflight_batch_id');
      const inflightMax = await meta(connection, 'inflight_max_seq');
      const offsetText = await meta(connection, 'server_offset_ms');
      const offsetMs = offsetText !== null && /^[+-]?\d+$/.test(offsetText) ? Number(offsetText) : 0;

      const tids = Array.from(uploadable.keys());
      // `+tid`: the unary plus keeps the tid list from driving the plan. Without it SQLite searches the primary key by
      // tid — every row of every uploadable table (486k on a farm device, 16 s on the bridge) — and sorts them, instead
      // of walking the partial g9_rows_dirty index, which holds only the pending rows and is already in local_seq order.
      const sql =
        'SELECT tid, pk, dirty, dirty_mask, ' + PUSH_BASE + ', local_seq, coalesce(hlc_ms, 0) FROM g9_rows WHERE dirty <> 0 AND rejected = 0 AND +tid IN (' +
        tids.join(',') +
        ')' +
        (inflightMax === null ? '' : ' AND local_seq <= $imax') +
        ' ORDER BY local_seq LIMIT $max';
      const commands = await readPendingCommands(store, connection, inflightBatch, Math.max(1, maxRows));
      const pending =
        uploadable.size === 0
          ? []
          : await connection.query(sql, inflightMax === null ? { $max: Math.max(1, maxRows) } : { $max: Math.max(1, maxRows), $imax: Number(inflightMax) });
      const rows = pending.map((r) => ({
        tid: asNumber(r[0]),
        key: asString(r[1]),
        dirty: asNumber(r[2]),
        mask: asLong(r[3]),
        base: asNumber(r[4]),
        seq: asNumber(r[5]),
        hlc: asNumber(r[6]),
      }));

      const seen = new Map<number, number>();
      for (const row of rows) {
        if (row.base >= 0) continue;
        let base = seen.get(row.tid);
        if (base === undefined) seen.set(row.tid, (base = Math.max(0, asNumber(await connection.scalar('SELECT max(server_ver) FROM g9_rows WHERE tid = $t', { $t: row.tid })))));
        row.base = base;
      }

      if (rows.length === 0 && commands.length === 0) {
        if (inflightBatch !== null) {
          // Everything the in-flight batch carried has been resolved another way (or moved past its bound); forget it, and
          // build the next batch at once (1.5.23) - returning null ended the run's push with rows still pending.
          await connection.exec("DELETE FROM g9_meta WHERE key IN ('inflight_batch_id', 'inflight_max_seq')");
          return FORGOT_INFLIGHT;
        }
        return null;
      }

      // Rows are encoded in local_seq order and the batch ends at the first row past the byte budget, so a batch is always
      // a PREFIX of the pending changes. One section (frame) per table.
      const sections = new Map<number, PushSection>();
      let included = 0;
      let includedMaxSequence = 0;
      let budgetUsed = 0;
      let truncated = false;
      const tooLarge: { tid: number; key: string; bytes: number }[] = [];
      const malformed: { tid: number; key: string; column: string | null; problem: string }[] = [];
      // Merge bases (ADR-0082): the table holds only the merge columns edited since the last push, so it is read whole, in one call,
      // and only when a table merges at all.
      const basesByRow = new Map<string, { col: number; value: string | null }[]>();
      let merging = false;
      uploadable.forEach((entry) => {
        if ((entry.negotiated.mergeColumns ?? []).length > 0) merging = true;
      });
      if (merging && rows.length > 0) {
        for (const r of await connection.query('SELECT tid, pk, col, value FROM g9_merge_base')) {
          const id = asNumber(r[0]) + ':' + asString(r[1]);
          const list = basesByRow.get(id) ?? [];
          list.push({ col: asNumber(r[2]), value: r[3] === null || r[3] === undefined ? null : String(r[3]) });
          basesByRow.set(id, list);
        }
      }
      const pushedBases: [number, string, number][] = [];
      for (const row of rows) {
        const entry = uploadable.get(row.tid);
        if (!entry) continue;
        let section = sections.get(row.tid);
        if (!section) {
          const select =
            entry.columns.length === 0
              ? `SELECT 1 FROM ${entry.table.quoted} WHERE ${entry.table.keyQuoted} = $k`
              : `SELECT ${entry.columns.map((c) => pushSelectExpression(quote(c.name), c.type)).join(', ')} FROM ${entry.table.quoted} WHERE ${entry.table.keyQuoted} = $k`;
          const writer = new G9RowBatchWriter();
          writer.beginSection(
            G9ERowBatchOp.Push,
            entry.negotiated.tableId,
            entry.table.model.keyType,
            entry.columns.map((c) => c.type),
          );
          section = { table: entry.table, negotiated: entry.negotiated, columns: entry.columns, writer, select, rows: 0, merges: mergeIndexes(entry.negotiated, entry.columns), bases: [] };
          sections.set(row.tid, section);
        }

        const hlc = row.hlc === 0 ? 0 : row.hlc + offsetMs;
        const { writer } = section;
        // Whatever cannot be written is refused as ONE row: a throw here would fail every push of the device, for ever (LES-0088, LES-0115).
        const write = (op: number, mask: G9Long, values: (() => void) | null): boolean => {
          try {
            writer.beginPushRow(row.key, op, row.seq, row.base, mask, hlc);
            values?.();
            writer.endRow();
            return true;
          } catch (error) {
            writer.discardRow();
            malformed.push({ tid: row.tid, key: row.key, column: null, problem: error instanceof Error ? error.message : String(error) });
            return false;
          }
        };
        const keyBytes = utf8Encode(row.key).length;
        if (row.dirty === 2) {
          const deleteBytes = ROW_OVERHEAD + keyBytes;
          if (included > 0 && budgetUsed + deleteBytes > maxBytes) {
            truncated = true;
            break;
          }
          if (!write(G9EPushRowOp.Delete, G9Long.ZERO, null)) continue;
          section.rows++;
          included++;
          includedMaxSequence = row.seq;
          budgetUsed += deleteBytes;
          continue;
        }

        const found = await connection.query(section.select, { $k: keyValue(section.table, row.key) });
        const values = found[0];
        if (!values) {
          if (!write(G9EPushRowOp.Delete, G9Long.ZERO, null)) continue;
          section.rows++;
          included++;
          includedMaxSequence = row.seq;
          budgetUsed += ROW_OVERHEAD + keyBytes;
          continue;
        }

        // A value its column type cannot carry would throw while the frame is written and fail EVERY push of the device (LES-0088):
        // that row alone is refused here. Twin of .NET FindUnencodable.
        const bad = findUnencodable(values as readonly G9SqlValue[], section.columns, store.options);
        if (bad) {
          malformed.push({ tid: row.tid, key: row.key, column: bad.column, problem: bad.problem });
          continue;
        }

        let rowBytes = ROW_OVERHEAD + keyBytes;
        for (let j = 0; j < section.columns.length; j++) rowBytes += estimateEncodedBytes(values[j] as G9SqlValue, (section.columns[j] as PushColumn).type);
        const baseRow = mergeBasesOf(section, basesByRow.get(row.tid + ':' + row.key), row.mask);
        if (baseRow !== null) {
          rowBytes += ROW_OVERHEAD;
          for (const value of baseRow.values) rowBytes += 5 + (value === null ? 0 : utf8Encode(value).length);
        }
        if (rowBytes > maxBytes) {
          // Can never fit, whatever else the batch carries: reject it here so it does not block every later push.
          tooLarge.push({ tid: row.tid, key: row.key, bytes: rowBytes });
          continue;
        }
        if (included > 0 && budgetUsed + rowBytes > maxBytes) {
          truncated = true;
          break;
        }

        let pushMask = G9Long.ZERO;
        for (let j = 0; j < section.columns.length; j++) {
          if (row.mask.testBit((section.columns[j] as PushColumn).local)) pushMask = pushMask.or(G9Long.ONE.shiftLeft(j));
        }
        const { columns } = section;
        const written = write(G9EPushRowOp.Upsert, pushMask, () => {
          for (let j = 0; j < columns.length; j++) writeLocalValue(writer, values[j] as G9SqlValue, (columns[j] as PushColumn).type, store.options);
        });
        if (!written) continue;
        section.rows++;
        if (baseRow !== null) {
          section.bases.push({ key: row.key, mask: baseRow.mask, values: baseRow.values });
          // The bases this push sends, marked once the batch has its id (ADR-0082).
          for (let m = 0; m < section.merges.length; m++) {
            if (baseRow.mask.testBit(m)) pushedBases.push([row.tid, row.key, section.merges[m]!.local]);
          }
        }
        included++;
        includedMaxSequence = row.seq;
        budgetUsed += rowBytes;
      }

      for (const { tid, key, bytes } of tooLarge) {
        await connection.exec('UPDATE g9_rows SET rejected = 1 WHERE tid = $t AND pk = $pk', { $t: tid, $pk: key });
        await connection.exec(
          'INSERT OR REPLACE INTO g9_rejections (tid, pk, code, message, sql_state, constraint_name, column_name, details, at_utc) ' +
            'VALUES ($t, $pk, $code, $message, NULL, NULL, NULL, NULL, $at)',
          {
            $t: tid,
            $pk: key,
            $code: G9SyncErrorCodes.RejectTooLarge,
            $message: `The row needs about ${bytes} bytes; the server accepts at most ${maxBytes} bytes per push.`,
            $at: nowMs(),
          },
        );
      }

      for (const { tid, key, column, problem } of malformed) {
        await connection.exec('UPDATE g9_rows SET rejected = 1 WHERE tid = $t AND pk = $pk', { $t: tid, $pk: key });
        await connection.exec(
          'INSERT OR REPLACE INTO g9_rejections (tid, pk, code, message, sql_state, constraint_name, column_name, details, at_utc) ' +
            'VALUES ($t, $pk, $code, $message, NULL, NULL, $column, NULL, $at)',
          {
            $t: tid,
            $pk: key,
            $code: G9SyncErrorCodes.RejectMalformed,
            $message: column === null ? `The device cannot write this row for an upload: ${problem}` : `The device holds a value in ${column} that its type cannot carry: ${problem}`,
            $column: column,
            $at: nowMs(),
          },
        );
      }

      const refusedHere = tooLarge.length + malformed.length;
      if (included === 0 && commands.length === 0) {
        if (refusedHere === 0) return null;
        return { batchId: 0, maxSequence: 0, frames: [], tables: [], rowCount: 0, truncated: false, rejectedLocally: refusedHere, commands: [] };
      }

      const frames: Uint8Array[] = [];
      const usedTables: G9DtTableColumns[] = [];
      sections.forEach((section) => {
        if (section.rows === 0) return;
        section.writer.endSection();
        const used: G9DtTableColumns = { tableId: section.negotiated.tableId, columns: section.columns.map((c) => c.name) };
        if (section.bases.length > 0) {
          // The bases ride in an Upsert section of the same frame: key, presence mask (the version field), one String per merge column.
          section.writer.beginSection(
            G9ERowBatchOp.Upsert,
            section.negotiated.tableId,
            section.table.model.keyType,
            section.merges.map(() => G9ESyncColumnType.String),
          );
          for (const base of section.bases) {
            section.writer.beginRow(base.key, base.mask);
            for (const value of base.values) section.writer.writeString(value);
            section.writer.endRow();
          }
          section.writer.endSection();
          used.mergeColumns = section.merges.map((m) => (section.columns[m.j] as PushColumn).name);
        }
        frames.push(section.writer.toFrame({ compressor: store.options.frameCompressor }));
        usedTables.push(used);
      });

      let batchId: number;
      let maxSequence: number;
      if (inflightBatch !== null) {
        batchId = Number(inflightBatch);
        maxSequence = Number(inflightMax);
      } else {
        batchId = Number((await meta(connection, 'next_batch_id')) ?? '1');
        maxSequence = includedMaxSequence;
        await setMeta(connection, 'next_batch_id', String(batchId + 1));
        await setMeta(connection, 'inflight_batch_id', String(batchId));
        await setMeta(connection, 'inflight_max_seq', String(maxSequence));
      }
      for (const item of commands) {
        await connection.exec('UPDATE g9_commands SET batch_id = $b WHERE command_id = $id', { $b: batchId, $id: item.commandId });
      }
      if (pushedBases.length > 0) {
        // One statement marks every base this push sends (pushed_batch = -batch); the merge-base trigger keeps the sent value of a row
        // edited while the push is in flight (ADR-0082). The .NET twin's text.
        await connection.exec(
          'UPDATE g9_merge_base SET pushed = NULL, pushed_batch = -$b WHERE (tid, pk, col) IN ' +
            "(SELECT json_extract(value, '$[0]'), json_extract(value, '$[1]'), json_extract(value, '$[2]') FROM json_each($rows))",
          { $b: batchId, $rows: JSON.stringify(pushedBases) },
        );
      }
      return { batchId, maxSequence, frames, tables: usedTables, rowCount: included, truncated, rejectedLocally: refusedHere, commands };
    }),
  );
}

/** `ForgetUploadedRowsAsync`: removes uploaded rows of an UPLOAD-ONLY table without uploading a delete. */
export async function forgetUploadedRows(store: StoreInternals, localTable: string, keys: readonly string[] | null): Promise<number> {
  store.ensureInitialized();
  const table = getLocal(store, localTable);
  if (!table.negotiated || table.negotiated.direction !== G9ESyncDirection.UploadOnly) {
    throw new Error(`'${localTable}' is not upload-only: deleting its rows locally is a change the server must receive.`);
  }
  return store.writeLock.run(() =>
    store.writer().transaction('immediate', async () => {
      const connection = store.writer();
      await connection.exec('UPDATE g9_ctx SET applying = 1 WHERE id = 1'); // a library write: not captured
      await connection.exec('CREATE TEMP TABLE IF NOT EXISTS g9_forget (pk TEXT PRIMARY KEY); DELETE FROM g9_forget');
      if (keys === null) {
        await connection.exec('INSERT INTO g9_forget (pk) SELECT pk FROM g9_rows WHERE tid = $t AND dirty = 0', { $t: table.tid });
      } else {
        for (const key of keys) {
          await connection.exec('INSERT OR IGNORE INTO g9_forget (pk) SELECT pk FROM g9_rows WHERE tid = $t AND pk = $pk AND dirty = 0', { $t: table.tid, $pk: key });
        }
      }
      const forgotten = asNumber(await connection.scalar('SELECT count(*) FROM g9_forget'));
      await connection.exec(`DELETE FROM ${table.quoted} WHERE CAST(${table.keyQuoted} AS TEXT) IN (SELECT pk FROM g9_forget)`);
      await connection.exec('DELETE FROM g9_members WHERE tid = $t AND pk IN (SELECT pk FROM g9_forget); DELETE FROM g9_rows WHERE tid = $t AND pk IN (SELECT pk FROM g9_forget); DELETE FROM g9_forget', { $t: table.tid });
      await connection.exec('UPDATE g9_ctx SET applying = 0 WHERE id = 1');
      return forgotten;
    }),
  );
}

/** `ApplyPushResultAsync`. */
export async function applyPushResult(store: StoreInternals, batch: G9PushBatch, result: G9DtPushResult, signal?: AbortSignal): Promise<G9ApplyReport> {
  store.ensureInitialized();
  return store.writeLock.run(() =>
    store.writer().transaction('immediate', async () => {
      const connection = store.writer();
      // Before BeginApply: finished commands release their rows, so the canonical rows below replace the optimistic ones.
      const completed = await completeCommands(connection, result.commandResults);
      // Read BEFORE anything below touches the rows: what the device sent for each conflict it may have lost (LES-0072).
      const lost = await readLostConflicts(store, batch, result);
      const context = await beginApply(store, connection, { dirtyAfterSequence: batch.maxSequence, backfills: [], signal });
      context.report.commandsCompleted = completed;

      const acceptSql =
        // A row waiting for the server's copy (-1) goes on waiting: its other columns are still old. Only its base moves (ADR-0107).
        'UPDATE g9_rows SET base_ver = CASE WHEN server_ver < 0 THEN $v ELSE base_ver END, server_ver = CASE WHEN server_ver < 0 AND NOT (local_seq <= $m AND dirty = 2) THEN -1 ELSE $v END, ' +
        'dirty = CASE WHEN local_seq <= $m THEN 0 ELSE dirty END, ' +
        'dirty_mask = CASE WHEN local_seq <= $m THEN 0 ELSE dirty_mask END, ' +
        'deleted = CASE WHEN local_seq <= $m AND dirty = 2 THEN 1 ELSE deleted END, ' +
        'rejected = 0 WHERE tid = $t AND pk = $pk; ' +
        'DELETE FROM g9_rejections WHERE tid = $t AND pk = $pk';
      for (const accepted of result.accepted) {
        const table = store.byServerId.get(accepted.tableId);
        if (!table) continue;
        for (let i = 0; i < accepted.keys.length; i++) {
          await context.queue(acceptSql, { $v: i < accepted.versions.length ? (accepted.versions[i] as number) : 0, $m: batch.maxSequence, $t: table.tid, $pk: accepted.keys[i] as string });
          context.report.accepted++;
        }
      }

      const rejectSql =
        'UPDATE g9_rows SET rejected = 1 WHERE tid = $t AND pk = $pk AND local_seq <= $m; ' +
        'INSERT OR REPLACE INTO g9_rejections (tid, pk, code, message, sql_state, constraint_name, column_name, details, at_utc) ' +
        'VALUES ($t, $pk, $code, $message, $state, $constraint, $column, $details, $now)';
      const now = nowMs();
      for (const rejection of result.rejections) {
        const table = store.byServerId.get(rejection.tableId);
        if (!table) continue;
        await context.queue(rejectSql, {
          $t: table.tid,
          $pk: rejection.key,
          $m: batch.maxSequence,
          $code: rejection.code,
          $message: rejection.message ?? null,
          $state: rejection.sqlState ?? null,
          $constraint: rejection.constraint ?? null,
          $column: rejection.column ?? null,
          $details: rejection.details ?? null,
          $now: now,
        });
        context.report.rejected++;
      }

      context.report.conflicts = result.conflicts.length;
      await context.flush();
      // A replayed answer (alreadyApplied) was encoded when the batch was first sent - possibly under an older model. A section whose
      // columns no longer match this negotiation is not applied; its rows are fetched again by key instead (ADR-0092, LES-0103).
      const replay = result.alreadyApplied ? { batchId: batch.batchId, maxSequence: batch.maxSequence, unread: new Set<string>() } : null;
      for (const frame of result.canonicalFrames) await applyFrame(store, context, frame, null, replay);
      await context.flush();
      await keepLostConflicts(store, context, lost, replay?.unread ?? null);
      await settleMergeBases(store, context, batch, result);

      await endApply(context);
      await connection.exec("DELETE FROM g9_meta WHERE key IN ('inflight_batch_id', 'inflight_max_seq')");
      return context.report;
    }),
  );
}

/**
 * The merge bases after an answer (ADR-0082). A row the server ACCEPTED but the device edited again meanwhile keeps a base - the value
 * this push sent, since its next edit was made on that - and every base whose column is no longer pending goes. Queued with the apply's
 * own statements; one read only when the batch carried bases. Twin of .NET `SettleMergeBases`.
 */
async function settleMergeBases(store: StoreInternals, context: Awaited<ReturnType<typeof beginApply>>, batch: G9PushBatch, result: G9DtPushResult): Promise<void> {
  if (batch.tables.some((t) => (t.mergeColumns ?? []).length > 0)) {
    await context.flush();
    const sent = await context.connection.query('SELECT DISTINCT tid, pk FROM g9_merge_base WHERE pushed_batch = $b', { $b: batch.batchId });
    if (sent.length > 0) {
      const accepted = new Set<string>();
      for (const rows of result.accepted) {
        const table = store.byServerId.get(rows.tableId);
        if (table) for (const key of rows.keys) accepted.add(table.tid + ':' + key);
      }
      for (const refused of [...result.rejections, ...result.conflicts]) {
        const table = store.byServerId.get(refused.tableId);
        if (table) accepted.delete(table.tid + ':' + refused.key);
      }
      const keep = sent.map((r) => [asNumber(r[0]), asString(r[1])] as [number, string]).filter(([tid, key]) => accepted.has(tid + ':' + key));
      if (keep.length > 0) {
        await context.queue(
          "UPDATE g9_merge_base SET value = pushed WHERE pushed_batch = $b AND (tid, pk) IN (SELECT json_extract(value, '$[0]'), json_extract(value, '$[1]') FROM json_each($rows))",
          { $b: batch.batchId, $rows: JSON.stringify(keep) },
        );
      }
    }
  }
  await context.queue(
    'DELETE FROM g9_merge_base WHERE NOT EXISTS (SELECT 1 FROM g9_rows AS r WHERE r.tid = g9_merge_base.tid AND r.pk = g9_merge_base.pk ' +
      'AND r.dirty = 1 AND ((r.dirty_mask >> g9_merge_base.col) & 1) = 1); ' +
      'UPDATE g9_merge_base SET pushed = NULL, pushed_batch = NULL WHERE pushed_batch IS NOT NULL',
  );
}

/** A conflict the device lost, with its row as it was sent. */
interface LostConflict {
  table: LocalTable;
  key: string;
  code: string;
  dirty: number;
  lostMask: G9Long;
  subs: G9Long;
  /** The lists that held it (ADR-0113), when bit 63 is set: list slots, and ephemeral subscription keys. */
  lists: { slots: number[]; ephemeral: string[] } | null;
  version: G9Long;
  values: { [column: string]: G9SqlValue };
}

/**
 * Twin of .NET ReadLostConflicts (LES-0072): the conflicts of this push in which the server kept its own values for something the
 * device changed - the whole change, or the overlapping columns of a column merge - each with the device's row as it was sent.
 */
async function readLostConflicts(store: StoreInternals, batch: G9PushBatch, result: G9DtPushResult): Promise<LostConflict[]> {
  const lost: LostConflict[] = [];
  if (!store.options.keepLostConflicts || result.conflicts.length === 0) return lost;
  const connection = store.writer();
  const pushOrder = new Map(batch.tables.map((t) => [t.tableId, t.columns]));
  for (const conflict of result.conflicts) {
    const table = store.byServerId.get(conflict.tableId);
    if (!table) continue;
    const row = (await connection.query('SELECT dirty, dirty_mask, subs, server_ver, local_seq FROM g9_rows WHERE tid = $t AND pk = $pk', { $t: table.tid, $pk: conflict.key }))[0];
    if (!row) continue;
    const dirty = asNumber(row[0]);
    const mask = asLong(row[1]);
    if (dirty === 0 || asNumber(row[4]) > batch.maxSequence) continue;
    const serverDeleted = conflict.code === G9SyncErrorCodes.ConflictDeleted;
    if (dirty === 2 && serverDeleted) continue; // both sides deleted it: nothing was lost

    // Only what this push CARRIED can have been lost (LES-0086): a column the device changed but never sends - read-only on the
    // server, or not negotiated - was not part of the conflict, and the canonical row simply replaces it.
    const names = pushOrder.get(conflict.tableId);
    let lostMask = names ? mask.and(pushedMask(table, names)) : mask;
    if (dirty === 1 && lostMask.isZero()) continue;
    if (dirty === 1 && conflict.partiallyApplied && !conflict.serverChangedMask.isNegative() && conflict.code === G9SyncErrorCodes.ConflictColumns && names) {
      // The server's bits are in push column order; the device's are model columns.
      lostMask = G9Long.ZERO;
      for (let j = 0; j < names.length && j < 63; j++) {
        if (!conflict.serverChangedMask.testBit(j)) continue;
        const local = table.model.indexOf(names[j] as string);
        if (local >= 0 && mask.testBit(local)) lostMask = lostMask.or(G9Long.ONE.shiftLeft(local));
      }
      if (lostMask.isZero()) continue;
    }

    const subs = asLong(row[2]);
    const lists = subs.isNegative() ? await readLists(connection, table.tid, conflict.key) : null;
    lost.push({ table, key: conflict.key, code: conflict.code, dirty, lostMask, subs, lists, version: asLong(row[3]), values: await readLocalValues(connection, table, conflict.key) });
  }
  return lost;
}

/** Which lists hold a row whose bit 63 is set: a canonical delete clears them, and a kept conflict puts them back with the bit. */
async function readLists(connection: G9SqliteConnection, tid: number, pk: string): Promise<{ slots: number[]; ephemeral: string[] }> {
  const slots = (await connection.query('SELECT slot FROM g9_members WHERE tid = $t AND pk = $pk ORDER BY slot', { $t: tid, $pk: pk })).map((r) => asNumber(r[0]));
  const ephemeral = (await connection.query('SELECT sub_key FROM g9_ephemeral_rows WHERE tid = $t AND pk = $pk ORDER BY sub_key', { $t: tid, $pk: pk })).map((r) => asString(r[0]));
  return { slots, ephemeral };
}

/** The first column whose stored value cannot be written as its type, and why; null when every value encodes. Twin of .NET FindUnencodable. */
function findUnencodable(
  values: readonly G9SqlValue[],
  columns: readonly PushColumn[],
  options: Parameters<typeof writeLocalValue>[3],
): { column: string; problem: string } | null {
  // A throwaway row of the same shape: the real writer is left untouched by a value that fails half-way.
  const scratch = new G9RowBatchWriter();
  scratch.beginSection(G9ERowBatchOp.Push, 0, G9ESyncColumnType.Guid, columns.map((c) => c.type));
  scratch.beginPushRow('00000000-0000-0000-0000-000000000000', G9EPushRowOp.Upsert, 0, 0, G9Long.ZERO, 0);
  for (let j = 0; j < columns.length; j++) {
    const value = values[j] as G9SqlValue;
    const column = columns[j] as PushColumn;
    // A null is written too: the writer checks each value against the column at its own cursor, and a skipped column
    // would hold the next value up against the wrong type.
    try {
      writeLocalValue(scratch, value, column.type, options);
    } catch {
      const text = value instanceof ArrayBuffer ? '<blob>' : String(value);
      return { column: column.name, problem: `'${text.length > 40 ? text.slice(0, 40) + '…' : text}' is not a valid value of type ${column.type}` };
    }
  }
  return null;
}

/** The device's column bits of the columns a push sent for this table (push column order → model order). Twin of .NET PushedMask. */
function pushedMask(table: { model: { indexOf(name: string): number } }, pushed: readonly string[]): G9Long {
  let mask = G9Long.ZERO;
  for (const name of pushed) {
    const local = table.model.indexOf(name);
    if (local >= 0 && local < 63) mask = mask.or(G9Long.ONE.shiftLeft(local));
  }
  return mask;
}

/** Two SQLite values are the same value (a blob by its bytes); a different type counts as different. Twin of .NET SameValue. */
function sameValue(a: unknown, b: unknown, type?: G9ESyncColumnType): boolean {
  if (a instanceof Uint8Array && b instanceof Uint8Array) return a.length === b.length && a.every((x, i) => x === b[i]);
  if (typeof a === 'bigint' || typeof b === 'bigint') return typeof a === typeof b && a === b;
  if (a === b || (a == null && b == null)) return true;
  // A timestamp is the same INSTANT to the microsecond (LES-0086): the device keeps 100 ns, the server microseconds.
  if ((type === G9ESyncColumnType.DateTime || type === G9ESyncColumnType.DateTimeOffset) && typeof a === 'string' && typeof b === 'string') {
    const first = instant(a);
    const second = instant(b);
    if (first && second) return Math.abs((first[0] - second[0]) * 10000 + (first[1] - second[1])) < 10;
  }
  return false;
}

const instantPattern = /^(\d{4})-(\d{2})-(\d{2})[T ](\d{2}):(\d{2}):(\d{2})(?:\.(\d{1,7}))?(Z|[+-]\d{2}:?\d{2})?$/;

/** A timestamp text as [Unix milliseconds, 100 ns units within that millisecond]; no BigInt (Lynx). Twin of .NET Instant. */
function instant(text: string): [number, number] | null {
  const m = instantPattern.exec(text.trim());
  if (!m) return null;
  const fraction = ((m[7] ?? '') + '0000000').slice(0, 7);
  let ms = Date.UTC(Number(m[1]), Number(m[2]) - 1, Number(m[3]), Number(m[4]), Number(m[5]), Number(m[6]), Number(fraction.slice(0, 3)));
  const zone = m[8];
  if (zone && zone !== 'Z') {
    const sign = zone[0] === '-' ? -1 : 1;
    const digits = zone.slice(1).replace(':', '');
    ms -= sign * (Number(digits.slice(0, 2)) * 60 + Number(digits.slice(2, 4))) * 60000;
  }
  return [ms, Number(fraction.slice(3))];
}

/** Twin of .NET KeepLostConflicts: the device's lost values back over the canonical rows, parked as rejections (LES-0072). */
/** `unread`: rows of a replayed answer whose canonical values were not applied (ADR-0092) - every lost column is kept, none reported as the server's. */
async function keepLostConflicts(store: StoreInternals, context: Awaited<ReturnType<typeof beginApply>>, lost: LostConflict[], unread: Set<string> | null): Promise<void> {
  const connection = context.connection;
  for (const item of lost) {
    const table = item.table;
    const key = keyValue(table, item.key);
    const now = await readLocalValues(connection, table, item.key);
    let columnNames: string | null = null;
    let serverValues: string | null = null;
    let lostMask = item.lostMask;
    if (item.dirty === 2) {
      if (Object.keys(now).length > 0) await connection.exec(`DELETE FROM ${table.quoted} WHERE ${table.keyQuoted} = $k`, { $k: key });
    } else if (Object.keys(now).length === 0) {
      // The server deleted it: the device's row comes back as it was sent.
      const all = Object.keys(item.values);
      if (all.length === 0) continue;
      const params: { [name: string]: G9SqlValue } = {};
      all.forEach((column, i) => (params['$v' + i] = item.values[column] as G9SqlValue));
      await connection.exec(`INSERT INTO ${table.quoted} (${all.map(quote).join(', ')}) VALUES (${all.map((_, i) => '$v' + i).join(', ')})`, params);
    } else {
      const lostColumns = table.model.columns.map((c, i) => ({ name: c.name, i })).filter((c) => item.lostMask.testBit(c.i) && c.name in item.values);
      // LES-0085: a column the server already holds with the device's own value lost nothing; when none differs, the row is in sync.
      const unknown = unread?.has(`${table.tid}:${item.key}`) === true;
      const differing = unknown ? lostColumns : lostColumns.filter((c) => !sameValue(item.values[c.name], now[c.name], table.model.columns[c.i]?.type));
      if (lostColumns.length > 0 && differing.length === 0) {
        context.report.conflictsSameValue++;
        continue;
      }
      if (differing.length > 0) lostMask = differing.reduce((m, c) => m.or(G9Long.ONE.shiftLeft(c.i)), G9Long.ZERO);
      const columns = differing.map((c) => c.name);
      if (columns.length > 0) {
        columnNames = columns.join(',');
        const server: { [column: string]: unknown } = {};
        for (const column of columns) server[column] = now[column] ?? null;
        serverValues = unknown ? null : serializeValues(server);
        const params: { [name: string]: G9SqlValue } = { $k: key };
        columns.forEach((column, i) => (params['$v' + i] = item.values[column] as G9SqlValue));
        await connection.exec(`UPDATE ${table.quoted} SET ${columns.map((c, i) => quote(c) + ' = $v' + i).join(', ')} WHERE ${table.keyQuoted} = $k`, params);
      }
    }

    const mask = item.dirty === 2 ? G9Long.ZERO : lostMask;
    if (item.lists !== null) {
      // With the mask below: only for a row the canonical answer left held by nobody.
      const unheld = 'NOT EXISTS (SELECT 1 FROM g9_rows WHERE tid = $t AND pk = $pk AND subs <> 0)';
      await connection.exec(
        `INSERT OR IGNORE INTO g9_members (slot, tid, pk) SELECT value, $t, $pk FROM json_each($slots) WHERE ${unheld}; ` +
          `INSERT OR IGNORE INTO g9_ephemeral_rows (sub_key, tid, pk) SELECT value, $t, $pk FROM json_each($keys) WHERE ${unheld}`,
        { $t: table.tid, $pk: item.key, $slots: JSON.stringify(item.lists.slots), $keys: JSON.stringify(item.lists.ephemeral) },
      );
    }
    await connection.exec(
      'INSERT INTO g9_rows (tid, pk, server_ver, local_seq, subs, dirty, dirty_mask, rejected, deleted) ' +
        'VALUES ($t, $pk, $v, (SELECT seq FROM g9_clock WHERE id = 1) + 1, $subs, $d, $m, 1, 0) ' +
        'ON CONFLICT(tid, pk) DO UPDATE SET dirty = excluded.dirty, dirty_mask = excluded.dirty_mask, rejected = 1, deleted = 0, ' +
        'subs = CASE WHEN g9_rows.subs = 0 THEN excluded.subs ELSE g9_rows.subs END, local_seq = excluded.local_seq; ' +
        'UPDATE g9_clock SET seq = seq + 1 WHERE id = 1',
      { $t: table.tid, $pk: item.key, $v: item.version.toSqlValue(), $subs: item.subs.toSqlValue(), $d: item.dirty, $m: mask.toSqlValue() },
    );
    await connection.exec(
      'INSERT OR REPLACE INTO g9_rejections (tid, pk, code, message, sql_state, constraint_name, column_name, details, at_utc) ' +
        'VALUES ($t, $pk, $code, $message, NULL, NULL, $column, $details, $now)',
      {
        $t: table.tid,
        $pk: item.key,
        $code: item.code,
        $message:
          item.dirty === 2
            ? "The server changed this row after the device last saw it; the device's delete was kept here, not applied."
            : `The server changed ${columnNames ?? 'this row'} after the device last saw it; the device's values were kept here, not applied.`,
        $column: columnNames,
        $details: serverValues,
        $now: nowMs(),
      },
    );
    context.report.conflictsKept++;
    if (context.wantsChangedKey(table.model.localName)) context.addChanged(table.model.localName, item.key);
  }
}
