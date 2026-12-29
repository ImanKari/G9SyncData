// Downloaded rows applied set-based (1.6.0, ADR-0108): one JSON text and one driver call for up to a thousand rows instead of three
// statements a row. Over the Lynx bridge the statements, not SQLite, were a third of a first start. The database must be exactly what the
// row path (`applyUpserts`) leaves - values, storage classes, metadata, local sequences, clock, report - so whatever one text cannot carry
// exactly goes row by row, and so does a table whose columns would store a number differently.
import { G9ESyncColumnType } from '../abstractions/enums.js';
import { asNumber, asString, statementsOf } from './connection.js';
import type { ApplyContext } from './apply.js';
import type { G9SqlResult, G9SqlValue } from './driver.js';
import type { LocalTable } from './internals.js';
import { isListSlot, LIST_CONFIRM, newToList } from './members.js';
import { bit, columnType, type G9SqliteStorageOptions, quote } from './sql.js';

/** Rows (and characters) of one chunk: one text stays about a megabyte. */
const CHUNK_ROWS = 1000;
const CHUNK_CHARS = 1_000_000;

export interface UpsertTarget {
  name: string;
  type: number;
  frame: number;
}

export class UpsertChunk {
  private readonly _context: ApplyContext;
  private readonly _table: LocalTable;
  private readonly _membership: G9SqlValue;
  private readonly _create: string;
  private readonly _script: string;
  private readonly _rows: string[] = [];
  private readonly _keys = new Set<string>();
  private _chars = 0;
  private _created = false;

  constructor(context: ApplyContext, table: LocalTable, targets: readonly UpsertTarget[], slot: number, storage: G9SqliteStorageOptions) {
    this._context = context;
    this._table = table;
    this._membership = slot >= 0 ? bit(slot).toSqlValue() : 0;
    const key = table.keyQuoted;
    const main = 'main.' + table.quoted;
    const input = 'temp.g9_in_' + table.tid;
    const names = targets.map((t) => quote(t.name));
    const list = names.map((n) => ', ' + n).join('');
    // CREATE TABLE AS keeps each column's affinity, so a value is converted once, as the table itself would.
    this._create =
      `DROP TABLE IF EXISTS ${input}; ` +
      `CREATE TEMP TABLE g9_in_${table.tid} AS SELECT CAST('' AS TEXT) AS g9_pk, CAST(0 AS INTEGER) AS g9_ver, ${key}${list} FROM ${main} LIMIT 0; ` +
      'CREATE TEMP TABLE IF NOT EXISTS g9_in_changed (r INTEGER PRIMARY KEY, pk TEXT NOT NULL)';
    const values = targets.map((t, i) => {
      const at = `$[${i + 3}`;
      if (columnType(t.type, storage) !== 'REAL') return `, json_extract(value, '${at}]')`;
      return (
        `, CASE json_type(value, '${at}]') WHEN 'array' THEN CAST(json_extract(value, '${at}][0]') AS REAL) / json_extract(value, '${at}][1]') / json_extract(value, '${at}][2]') ` +
        `ELSE json_extract(value, '${at}]') END`
      );
    });
    // The conditions of the row path's metadata statement; "the row upsert changed the row" is the list of changed rows.
    const metadataMoves =
      'g.pk IS NULL OR s.rowid IN (SELECT r FROM temp.g9_in_changed) OR g.server_ver IS NOT s.g9_ver OR (g.subs | $b) <> g.subs OR g.dirty <> 0 ' +
      'OR g.dirty_mask <> 0 OR g.rejected <> 0 OR g.deleted <> 0 OR (g.unconfirmed & $b) <> 0' +
      newToList(slot, '$t', 's.g9_pk');
    this._script =
      `INSERT INTO ${input} (g9_pk, g9_ver, ${key}${list}) SELECT json_extract(value, '$[0]'), json_extract(value, '$[1]'), json_extract(value, '$[2]')${values.join('')} FROM json_each($rows); ` +
      `INSERT INTO temp.g9_in_changed (r, pk) SELECT s.rowid, s.g9_pk FROM ${input} AS s LEFT JOIN ${main} AS m ON m.${key} = s.${key} ` +
      `WHERE m.${key} IS NULL OR ${names.map((n) => `m.${n} IS NOT s.${n}`).join(' OR ')}; ` +
      `INSERT INTO ${main} (${key}${list}) SELECT ${key}${list} FROM ${input} AS s WHERE s.rowid IN (SELECT r FROM temp.g9_in_changed) ORDER BY s.rowid ` +
      `ON CONFLICT(${key}) DO UPDATE SET ${names.map((n) => n + ' = excluded.' + n).join(', ')}; ` +
      'INSERT INTO g9_rows (tid, pk, server_ver, local_seq, subs, dirty, dirty_mask, rejected, deleted) ' +
      'SELECT $t, s.g9_pk, s.g9_ver, (SELECT seq FROM g9_clock WHERE id = 1) + row_number() OVER (ORDER BY s.rowid), $b, 0, 0, 0, 0 ' +
      `FROM ${input} AS s LEFT JOIN g9_rows AS g ON g.tid = $t AND g.pk = s.g9_pk WHERE ${metadataMoves} ` +
      'ON CONFLICT(tid, pk) DO UPDATE SET server_ver = excluded.server_ver, local_seq = excluded.local_seq, subs = subs | excluded.subs, ' +
      'unconfirmed = unconfirmed & ~excluded.subs, dirty = 0, dirty_mask = 0, rejected = 0, deleted = 0; ' +
      'UPDATE g9_clock SET seq = seq + changes() WHERE id = 1 AND changes() > 0; ' +
      (isListSlot(slot) ? `INSERT INTO g9_members (slot, tid, pk) SELECT ${slot}, $t, s.g9_pk FROM ${input} AS s WHERE true ${LIST_CONFIRM}; ` : '') +
      (context.listsWait ? `UPDATE g9_members SET waiting = 0 WHERE tid = $t AND pk IN (SELECT s.g9_pk FROM ${input} AS s) AND waiting <> 0; ` : '') +
      'SELECT count(*) FROM temp.g9_in_changed; ' +
      'SELECT pk FROM temp.g9_in_changed ORDER BY r LIMIT $keys; ' +
      // Nothing of the rows stays behind in the temp tables.
      `DELETE FROM ${input}; DELETE FROM temp.g9_in_changed`;
  }

  get full(): boolean {
    return this._rows.length >= CHUNK_ROWS || this._chars >= CHUNK_CHARS;
  }

  /** Adds a row; false = one text cannot carry it exactly, or its key is already in the chunk: flush, then the row path. */
  add(key: string, version: G9SqlValue, values: readonly G9SqlValue[]): boolean {
    if (this._keys.has(key) || key.indexOf('\u0000') >= 0) return false;
    const row: unknown[] = [key, carried(version)];
    for (const value of values) {
      const text = carried(value);
      if (text === undefined) return false;
      row.push(text);
    }
    const json = JSON.stringify(row);
    this._rows.push(json);
    this._chars += json.length;
    this._keys.add(key);
    return true;
  }

  async flush(): Promise<void> {
    const count = this._rows.length;
    if (count === 0) return;
    const context = this._context;
    await context.flush(); // what other tables and rows queued before
    const name = this._table.model.localName;
    const room = Math.max(0, context.maxChangedKeys - (context.report.changedKeys[name]?.length ?? 0));
    const statements = this._created ? [] : statementsOf(this._create, {});
    for (const statement of statementsOf(this._script, { $rows: '[' + this._rows.join(',') + ']', $t: this._table.tid, $b: this._membership, $keys: room })) statements.push(statement);
    const results = await context.connection.runStatements(statements);
    this._created = true;
    this._rows.length = 0;
    this._chars = 0;
    this._keys.clear();
    const changed = asNumber((results[results.length - 4] as G9SqlResult).rows[0]?.[0] ?? 0);
    context.report.upserts += count;
    context.report.unchangedRows += count - changed;
    for (const r of (results[results.length - 3] as G9SqlResult).rows) context.addChanged(name, asString(r[0]));
  }
}

/** Whether every value lands in the table as the row path binds it: a number into a column of numeric affinity. A Bytes column has no JSON. */
export function columnsTakeJson(targets: readonly UpsertTarget[], declared: ReadonlyMap<string, string>, storage: G9SqliteStorageOptions): boolean {
  return targets.every((t) => {
    if (t.type === G9ESyncColumnType.Bytes) return false;
    const type = declared.get(t.name.toLowerCase());
    if (type === undefined) return false;
    if (columnType(t.type, storage) === 'TEXT') return true;
    // SQLite's affinity rules, in their order.
    const upper = type.toUpperCase();
    if (upper.indexOf('INT') >= 0) return true;
    if (/CHAR|CLOB|TEXT|BLOB/.test(upper) || upper.trim() === '') return false;
    return true;
  });
}

const BITS = new DataView(new ArrayBuffer(8));
const TWO_20 = 1048576;
const TWO_32 = 4294967296;

/**
 * A value as JSON carries it EXACTLY, or undefined. An int64 beyond 2^53 goes as text (the column's affinity makes it an integer). A real
 * whose decimal text is long goes as [mantissa, 2^a, 2^b]: an older SQLite (a phone's own) can read such a text one bit off, two
 * divisions by a power of two cannot.
 */
export function carried(value: G9SqlValue): unknown {
  if (value === null) return null;
  if (typeof value === 'string') return value.indexOf('\u0000') >= 0 ? undefined : value;
  if (typeof value === 'number') {
    if (Number.isSafeInteger(value)) return value;
    if (!Number.isFinite(value)) return undefined;
    const text = String(value);
    if (text.length <= 15 && text.indexOf('e') < 0) return value;
    BITS.setFloat64(0, value);
    const high = BITS.getUint32(0);
    const exponent = (high >>> 20) & 0x7ff;
    const shift = 1075 - exponent; // value = mantissa / 2^shift
    if (exponent === 0 || shift < 1 || shift > 124) return undefined;
    const mantissa = ((high & 0xfffff) + TWO_20) * TWO_32 + BITS.getUint32(4);
    const first = Math.min(62, shift);
    return [value < 0 ? -mantissa : mantissa, Math.pow(2, first), Math.pow(2, shift - first)];
  }
  if (typeof value === 'object' && 'int64' in value) return (value as { int64: string }).int64;
  return undefined;
}
