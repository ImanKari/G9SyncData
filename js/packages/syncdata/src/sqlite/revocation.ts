// Twin of G9SyncData.Client.Sqlite/G9CSqliteSyncStore.Revocation.cs: revocation dispositions (ADR-0026). Every path that
// releases a row — a move-out in a pull or a reconciliation, an unsubscribe, an expired ephemeral subscription — ends in
// disposeReleasedRow, which asks the revocation policy what to do with a row NO subscription holds any more.
//
// The local sequence such a row gets is the clock's next value, (SELECT seq FROM g9_clock) + 1; the CALLER moves the
// clock afterwards (unconditionally, like the .NET store's `++sequence`).
import { G9ESyncColumnType } from '../abstractions/enums.js';
import { G9Long } from '../abstractions/long.js';
import { G9SyncKey } from '../abstractions/key.js';
import {
  G9ApplyReport,
  G9ERevocationDisposition,
  G9ERevocationReason,
  G9ESubscriptionState,
  type G9QuarantinedRow,
  type G9RetainedRow,
  type G9RevokedRow,
  type G9RevokedRowEditor,
  type G9WaitingGroup,
  type G9WaitingRow,
} from '../client/storeTypes.js';
import { asLong, asNumber, asOptionalString, asString, G9StatementBatch, statementsOf, type G9Params, type G9SqliteConnection } from './connection.js';
import type { G9SqlValue } from './driver.js';
import { byTid, deserializeValues, findByServerName, getLocal, keyValue, nowMs, readLocalValues, serializeValues, type LocalTable, type StoreInternals } from './internals.js';
import { heldByPersistent, markListWaiting } from './members.js';
import { MARK_WAITING, quote, WAITING } from './sql.js';

export const REVOKED_REJECTION_CODE = 'G9S-REJ-REVOKED';
const NEXT_SEQ = '(SELECT seq FROM g9_clock WHERE id = 1) + 1';

class RowEditor implements G9RevokedRowEditor {
  readonly changed = new Map<string, string>();
  private readonly _values: { [column: string]: G9SqlValue };

  constructor(values: { [column: string]: G9SqlValue }) {
    this._values = values;
  }

  set(column: string, value: unknown): void {
    if (typeof column !== 'string' || column.trim() === '') throw new TypeError('A column is required.');
    const actual = Object.keys(this._values).find((c) => c.toLowerCase() === column.toLowerCase());
    if (actual === undefined) throw new RangeError(`'${column}' is not a column of the row.`);
    this._values[actual] = value as G9SqlValue;
    this.changed.set(actual.toLowerCase(), actual);
  }
}

/** What disposing a released row reads about it before anything is written. */
interface ReleasedRowState {
  /** Another subscription still holds the row. */
  held: boolean;
  dirty: number;
  dirtyMask: G9SqlValue;
  rejected: number;
  /** A pending command touches the row (only looked at when the row has no pending change). */
  pendingCommand: boolean;
  /** The app row; empty when it is gone. */
  values: { [column: string]: G9SqlValue };
}

/** A row with no metadata row: what the per-row path assumes when its first read finds nothing. */
function emptyState(): ReleasedRowState {
  return { held: false, dirty: 0, dirtyMask: 0, rejected: 0, pendingCommand: false, values: {} };
}

interface Statement {
  script: string;
  params: G9Params;
}

/**
 * The revocation decision for one released row, as the statements that carry it out, in the order the .NET store runs
 * them. `seq` is the SQL of the local sequence the row gets when it moves: NEXT_SEQ, or `$seq` with its value in `seqParams`.
 */
function planDisposal(
  store: StoreInternals,
  table: LocalTable,
  key: string,
  state: ReleasedRowState,
  reason: G9ERevocationReason,
  subscriptionKey: string | null,
  report: G9ApplyReport | null,
  seq: string,
  seqParams: G9Params,
): { removed: boolean; statements: Statement[] } {
  if (state.held) return { removed: false, statements: [] };
  // A row touched by a pending command is settled by that command's result, never disposed underneath it.
  if (state.dirty === 0 && state.pendingCommand) return { removed: false, statements: [] };

  const values = state.values;
  if (Object.keys(values).length === 0) {
    const script = 'UPDATE g9_rows SET deleted = 1, dirty = 0, dirty_mask = 0, rejected = 0, local_seq = ' + seq + ' WHERE tid = $t AND pk = $pk';
    return { removed: false, statements: [{ script, params: { ...seqParams, $t: table.tid, $pk: key } }] };
  }

  const editor = new RowEditor(values);
  const row: G9RevokedRow = {
    localTable: table.model.localName,
    key,
    reason,
    subscriptionKey,
    hasPendingChanges: state.dirty !== 0,
    isRejected: state.rejected !== 0,
    values,
  };
  const { rule, disposition } = store.options.revocation.decide(row, editor);
  const now = nowMs();
  const statements: Statement[] = [];

  switch (disposition) {
    case G9ERevocationDisposition.MarkRevoked:
    case G9ERevocationDisposition.Retain: {
      if (editor.changed.size > 0) {
        const columns = Array.from(editor.changed.values());
        const params: G9Params = { $k: keyValue(table, key) };
        columns.forEach((c, i) => (params['$v' + i] = values[c] as G9SqlValue));
        statements.push({ script: `UPDATE ${table.quoted} SET ${columns.map((c, i) => quote(c) + ' = $v' + i).join(', ')} WHERE ${table.keyQuoted} = $k`, params });
      }
      statements.push({
        script: 'INSERT OR REPLACE INTO g9_revoked (tid, pk, disposition, reason, rule, at_utc) VALUES ($t, $pk, $d, $r, $rule, $now)',
        params: { $t: table.tid, $pk: key, $d: disposition, $r: reason, $rule: rule ? rule.name : null, $now: now },
      });
      if (state.dirty !== 0) {
        // Its pending change can no longer be accepted: park it as rejected instead of uploading it on every push.
        statements.push({
          script:
            'UPDATE g9_rows SET rejected = 1 WHERE tid = $t AND pk = $pk; ' +
            'INSERT OR REPLACE INTO g9_rejections (tid, pk, code, message, at_utc) VALUES ($t, $pk, $code, $message, $now)',
          params: { $t: table.tid, $pk: key, $code: REVOKED_REJECTION_CODE, $message: 'The row is no longer visible to this device; its pending change was not uploaded.', $now: now },
        });
      }
      if (report) report.revokedRetained++;
      return { removed: false, statements };
    }
    case G9ERevocationDisposition.Quarantine:
      statements.push({
        script: 'INSERT OR REPLACE INTO g9_quarantine (tid, pk, reason, rule, row_json, had_pending, dirty_mask, at_utc) VALUES ($t, $pk, $r, $rule, $json, $p, $m, $now)',
        params: { $t: table.tid, $pk: key, $r: reason, $rule: rule ? rule.name : null, $json: serializeValues(values), $p: state.dirty !== 0 ? 1 : 0, $m: state.dirtyMask, $now: now },
      });
      statements.push(...removeLocalRowStatements(table, key, seq, seqParams));
      if (report) report.revokedQuarantined++;
      return { removed: true, statements };
    default:
      statements.push(...removeLocalRowStatements(table, key, seq, seqParams));
      if (report) report.revokedDeleted++;
      return { removed: true, statements };
  }
}

/**
 * Applies the revocation policy to a released row (`DisposeReleasedRow`). Rows still held by another subscription are
 * untouched. Returns true when the row left the app's table (deleted or quarantined). Reads the row first, so it sees
 * whatever the caller ran before it; a release of many rows goes through disposeReleasedRows.
 */
export async function disposeReleasedRow(
  store: StoreInternals,
  connection: G9SqliteConnection,
  table: LocalTable,
  key: string,
  reason: G9ERevocationReason,
  subscriptionKey: string | null,
  report: G9ApplyReport | null,
): Promise<boolean> {
  const state = emptyState();
  // Held = the mask, and the lists asked again: a row in a list is never disposed, whatever its bit says (ADR-0113).
  const first = (await connection.query('SELECT subs <> 0 OR EXISTS (SELECT 1 FROM g9_members AS m WHERE m.tid = g9_rows.tid AND m.pk = g9_rows.pk), dirty, dirty_mask, rejected FROM g9_rows WHERE tid = $t AND pk = $pk AND deleted = 0', { $t: table.tid, $pk: key }))[0];
  if (first) {
    state.held = asNumber(first[0]) !== 0;
    state.dirty = asNumber(first[1]);
    state.dirtyMask = first[2] as G9SqlValue;
    state.rejected = asNumber(first[3]);
  }
  if (state.held) return false;
  if (state.dirty === 0) {
    const commands = await connection.scalar(
      'SELECT count(*) FROM g9_command_rows r JOIN g9_commands c ON c.command_id = r.command_id WHERE c.state = 0 AND r.tid = $t AND r.pk = $pk',
      { $t: table.tid, $pk: key },
    );
    state.pendingCommand = asNumber(commands) > 0;
    if (state.pendingCommand) return false;
  }
  state.values = await readLocalValues(connection, table, key);
  const plan = planDisposal(store, table, key, state, reason, subscriptionKey, report, NEXT_SEQ, {});
  for (const statement of plan.statements) await connection.exec(statement.script, statement.params);
  return plan.removed;
}

/**
 * `DisposeReleasedRow` for every row `releasedSql` selects (`SELECT tid, pk …`, in the order the .NET store walks them),
 * then the clock moves once per row of a known table — the database state the row-by-row path leaves, in a handful of
 * driver calls instead of ~6 per row (on Lynx every call crosses the bridge: 25,000 rows took 850 s row by row,
 * LES-0051). Everything is read before anything is written, which is exact because disposing a row writes nothing
 * another released row's decision reads: the store's connections run with foreign keys OFF, and the CALLER must take the
 * row-by-row path when the database holds a foreign trigger. Returns how many rows left the app's tables.
 */
export async function disposeReleasedRows(
  store: StoreInternals,
  connection: G9SqliteConnection,
  releasedSql: string,
  releasedParams: G9Params,
  reason: G9ERevocationReason,
  subscriptionKey: string | null,
  report: G9ApplyReport | null,
  onRemoved?: (tid: number, key: string) => void,
  removedKeysLimit = Number.POSITIVE_INFINITY,
): Promise<number> {
  // The default policy (no rules) decides a clean row without its values: it is deleted. Such rows - most of a released
  // site - are written by a few set statements per table instead of four per row (P2-03: 38,632 rows took 15.2 s, of
  // which ~9.5 s the per-row writes and 2.7 s reading values nobody looked at). A duplicate key keeps the walk.
  if (store.options.revocation.rules.length === 0) {
    const bySet = await disposeReleasedRowsBySet(store, connection, releasedSql, releasedParams, reason, subscriptionKey, report, onRemoved, removedKeysLimit);
    if (bySet !== null) return bySet;
  }
  const released = (await connection.query(releasedSql, releasedParams)).map((r) => ({ tid: asNumber(r[0]), key: asString(r[1]) }));
  if (released.length === 0) return 0;
  const id = (tid: number, key: string): string => tid + '\u001f' + key;

  const states = new Map<string, ReleasedRowState>();
  const stateRows = await connection.query(
    'SELECT r.tid, r.pk, r.subs <> 0 OR EXISTS (SELECT 1 FROM g9_members AS m WHERE m.tid = r.tid AND m.pk = r.pk), r.dirty, r.dirty_mask, r.rejected, ' +
      'EXISTS (SELECT 1 FROM g9_command_rows cr JOIN g9_commands c ON c.command_id = cr.command_id WHERE c.state = 0 AND cr.tid = r.tid AND cr.pk = r.pk) ' +
      `FROM (${releasedSql}) g JOIN g9_rows r ON r.tid = g.tid AND r.pk = g.pk WHERE r.deleted = 0`,
    releasedParams,
  );
  for (const r of stateRows) {
    states.set(id(asNumber(r[0]), asString(r[1])), {
      held: asNumber(r[2]) !== 0,
      dirty: asNumber(r[3]),
      dirtyMask: r[4] as G9SqlValue,
      rejected: asNumber(r[5]),
      pendingCommand: asNumber(r[6]) !== 0,
      values: {},
    });
  }

  // The app rows, one query per table: `SELECT *` of exactly the rows the per-row path reads by key.
  for (const tid of new Set(released.map((r) => r.tid))) {
    const table = byTid(store, tid);
    if (!table) continue;
    const integerKey = table.model.keyType === G9ESyncColumnType.Int32 || table.model.keyType === G9ESyncColumnType.Int64;
    const sql = `SELECT g.pk, t.* FROM (${releasedSql}) g JOIN ${table.quoted} t ON t.${table.keyQuoted} = ${integerKey ? 'CAST(g.pk AS INTEGER)' : 'g.pk'} WHERE g.tid = ${tid}`;
    const result = (await connection.runStatements(statementsOf(sql, releasedParams)))[0];
    if (!result) continue;
    const columns = result.columns.slice(1);
    for (const row of result.rows) {
      const rowId = id(tid, asString(row[0] as G9SqlValue));
      const state = states.get(rowId) ?? emptyState();
      states.set(rowId, state);
      columns.forEach((name, i) => (state.values[name] = row[i + 1] as G9SqlValue));
    }
  }

  const batch = new G9StatementBatch(connection, store.options.statementsPerBatch);
  const base = asLong(await connection.scalar('SELECT seq FROM g9_clock WHERE id = 1'));
  let advanced = 0;
  let removed = 0;
  for (const row of released) {
    const table = byTid(store, row.tid);
    // The .NET store advances its sequence for every released row of a known table, whether or not it moved.
    if (!table) continue;
    const state = states.get(id(row.tid, row.key)) ?? emptyState();
    const plan = planDisposal(store, table, row.key, state, reason, subscriptionKey, report, '$seq', { $seq: base.add(G9Long.fromNumber(++advanced)) });
    if (plan.removed) {
      removed++;
      onRemoved?.(row.tid, row.key);
    }
    for (const statement of plan.statements) if (batch.add(statement.script, statement.params)) await batch.flush();
  }
  await batch.flush();
  if (advanced > 0) await connection.exec('UPDATE g9_clock SET seq = seq + $n WHERE id = 1', { $n: advanced });
  return removed;
}

/**
 * disposeReleasedRows under the default policy: the database state of the walk, decided in SQL (1.5.28). `temp.g9_dispose` takes every
 * released row of a known table in the selector's order - its rowid `ord` is its place in the walk, so its tombstone gets `base + ord`,
 * the value the walk gives it - and its kind: 1 clean with its app row gone (a tombstone only), 2 clean with an app row (removed), 3
 * left alone (held by another subscription, or clean with a pending command), 0 a pending change (decided from its values, as
 * before). Only kind 0 rows and at most `removedKeysLimit` removed keys cross into JavaScript: on an interpreter (Lynx) every row
 * read, keyed and put in a map cost ~0.1 ms, 4 s for 30,000 move-outs whose statements were already sets (the 1.5.28 field report).
 * Null when the selector names a row twice: the walk decides those.
 */
async function disposeReleasedRowsBySet(
  store: StoreInternals,
  connection: G9SqliteConnection,
  releasedSql: string,
  releasedParams: G9Params,
  reason: G9ERevocationReason,
  subscriptionKey: string | null,
  report: G9ApplyReport | null,
  onRemoved: ((tid: number, key: string) => void) | undefined,
  removedKeysLimit: number,
): Promise<number | null> {
  const known = Array.from(store.byLocal.values(), (t) => t.tid);
  if (known.length === 0) return 0;
  const knownSql = known.join(', ');
  await connection.exec(
    'DROP TABLE IF EXISTS temp.g9_dispose; ' +
      'CREATE TEMP TABLE g9_dispose (ord INTEGER PRIMARY KEY, tid INTEGER NOT NULL, pk TEXT NOT NULL, kind INTEGER NOT NULL DEFAULT 1, UNIQUE (tid, pk))',
  );
  // INSERT … SELECT keeps the selector's order: the rowids are the walk's places.
  const inserted = await connection.exec(`INSERT OR IGNORE INTO temp.g9_dispose (tid, pk) SELECT g.tid, g.pk FROM (${releasedSql}) AS g WHERE g.tid IN (${knownSql})`, releasedParams);
  const selected = asNumber(await connection.scalar(`SELECT count(*) FROM (${releasedSql}) AS g WHERE g.tid IN (${knownSql})`, releasedParams));
  if (inserted !== selected) {
    await connection.exec('DROP TABLE temp.g9_dispose');
    return null;
  }
  if (inserted === 0) {
    await connection.exec('DROP TABLE temp.g9_dispose');
    return 0;
  }
  // The kinds, as planDisposal decides them from the metadata alone (a row without live metadata is clean).
  const live = 'SELECT 1 FROM g9_rows AS r WHERE r.tid = g9_dispose.tid AND r.pk = g9_dispose.pk AND r.deleted = 0';
  const command =
    'EXISTS (SELECT 1 FROM g9_command_rows cr JOIN g9_commands c ON c.command_id = cr.command_id WHERE c.state = 0 AND cr.tid = r.tid AND cr.pk = r.pk)';
  await connection.exec(
    `UPDATE temp.g9_dispose SET kind = 3 WHERE EXISTS (${live} AND (r.subs <> 0 OR EXISTS (SELECT 1 FROM g9_members AS m WHERE m.tid = r.tid AND m.pk = r.pk) OR (r.dirty = 0 AND ${command}))); ` +
      `UPDATE temp.g9_dispose SET kind = 0 WHERE kind = 1 AND EXISTS (${live} AND r.dirty <> 0)`,
  );

  const base = asLong(await connection.scalar('SELECT seq FROM g9_clock WHERE id = 1'));
  const decided: { ord: number; tid: number; key: string }[] = [];
  const tids = (await connection.query('SELECT DISTINCT tid FROM temp.g9_dispose ORDER BY tid')).map((r) => asNumber(r[0]));
  for (const tid of tids) {
    const table = byTid(store, tid) as LocalTable;
    const integerKey = table.model.keyType === G9ESyncColumnType.Int32 || table.model.keyType === G9ESyncColumnType.Int64;
    const keyOf = integerKey ? 'CAST(d.pk AS INTEGER)' : 'd.pk';
    // A clean row whose app row is there is removed (kind 2); one whose app row is gone gets its tombstone only (kind 1).
    await connection.exec(
      `UPDATE temp.g9_dispose SET kind = 2 WHERE tid = ${tid} AND kind = 1 AND EXISTS (SELECT 1 FROM ${table.quoted} t WHERE t.${table.keyQuoted} = ${keyOf.replace('d.pk', 'g9_dispose.pk')}); ` +
        `DELETE FROM ${table.quoted} WHERE ${table.keyQuoted} IN (SELECT ${keyOf} FROM temp.g9_dispose AS d WHERE d.tid = ${tid} AND d.kind = 2)`,
    );

    // Rows with a pending change: decided from their values, as the walk decides them.
    const pending = await connection.query(
      'SELECT d.ord, d.pk, r.dirty, r.dirty_mask, r.rejected FROM temp.g9_dispose AS d JOIN g9_rows AS r ON r.tid = d.tid AND r.pk = d.pk ' +
        `WHERE d.tid = ${tid} AND d.kind = 0 ORDER BY d.ord`,
    );
    if (pending.length === 0) continue;
    const result = (await connection.runStatements(statementsOf(`SELECT d.pk, t.* FROM temp.g9_dispose AS d JOIN ${table.quoted} t ON t.${table.keyQuoted} = ${keyOf} WHERE d.tid = ${tid} AND d.kind = 0`, {})))[0];
    const values = new Map<string, { [column: string]: G9SqlValue }>();
    if (result) {
      const columns = result.columns.slice(1);
      for (const row of result.rows) {
        const v: { [column: string]: G9SqlValue } = {};
        columns.forEach((name, i) => (v[name] = row[i + 1] as G9SqlValue));
        values.set(asString(row[0] as G9SqlValue), v);
      }
    }
    const batch = new G9StatementBatch(connection, store.options.statementsPerBatch);
    for (const r of pending) {
      const ord = asNumber(r[0]);
      const key = asString(r[1]);
      const state: ReleasedRowState = { held: false, dirty: asNumber(r[2]), dirtyMask: r[3] as G9SqlValue, rejected: asNumber(r[4]), pendingCommand: false, values: values.get(key) ?? {} };
      const plan = planDisposal(store, table, key, state, reason, subscriptionKey, report, '$seq', { $seq: base.add(G9Long.fromNumber(ord)) });
      if (plan.removed) decided.push({ ord, tid, key });
      for (const statement of plan.statements) if (batch.add(statement.script, statement.params)) await batch.flush();
    }
    await batch.flush();
  }

  // The clean rows' metadata, as removeLocalRowStatements and the tombstone-only branch of planDisposal write it.
  await connection.exec(
    'UPDATE g9_rows SET deleted = 1, dirty = 0, dirty_mask = 0, rejected = 0, ' +
      'local_seq = $base + (SELECT d.ord FROM temp.g9_dispose AS d WHERE d.tid = g9_rows.tid AND d.pk = g9_rows.pk) ' +
      'WHERE (tid, pk) IN (SELECT tid, pk FROM temp.g9_dispose WHERE kind IN (1, 2)); ' +
      'DELETE FROM g9_rejections WHERE (tid, pk) IN (SELECT tid, pk FROM temp.g9_dispose WHERE kind = 2); ' +
      'DELETE FROM g9_revoked WHERE (tid, pk) IN (SELECT tid, pk FROM temp.g9_dispose WHERE kind = 2)',
    { $base: base },
  );
  await connection.exec('UPDATE g9_clock SET seq = seq + $n WHERE id = 1', { $n: inserted });

  const clean = asNumber(await connection.scalar('SELECT count(*) FROM temp.g9_dispose WHERE kind = 2'));
  if (report) report.revokedDeleted += clean;
  if (onRemoved && removedKeysLimit > 0) {
    // The first removed keys in walk order - all a capped change list keeps.
    const limit = Number.isFinite(removedKeysLimit) ? Math.floor(removedKeysLimit) : -1;
    const removedRows = (await connection.query('SELECT ord, tid, pk FROM temp.g9_dispose WHERE kind = 2 ORDER BY ord LIMIT $n', { $n: limit })).map((r) => ({
      ord: asNumber(r[0]),
      tid: asNumber(r[1]),
      key: asString(r[2]),
    }));
    for (const d of decided) removedRows.push(d);
    removedRows.sort((a, b) => a.ord - b.ord);
    const count = limit < 0 ? removedRows.length : Math.min(limit, removedRows.length);
    for (let i = 0; i < count; i++) onRemoved(removedRows[i]!.tid, removedRows[i]!.key);
  }
  await connection.exec('DROP TABLE temp.g9_dispose');
  return clean + decided.length;
}

function removeLocalRowStatements(table: LocalTable, key: string, seq: string, seqParams: G9Params): Statement[] {
  return [
    { script: `DELETE FROM ${table.quoted} WHERE ${table.keyQuoted} = $k`, params: { $k: keyValue(table, key) } },
    {
      script:
        'UPDATE g9_rows SET deleted = 1, dirty = 0, dirty_mask = 0, rejected = 0, local_seq = ' +
        seq +
        ' WHERE tid = $t AND pk = $pk; ' +
        'DELETE FROM g9_rejections WHERE tid = $t AND pk = $pk; DELETE FROM g9_revoked WHERE tid = $t AND pk = $pk',
      params: { ...seqParams, $t: table.tid, $pk: key },
    },
  ];
}

/**
 * `RevertRejectedAsync` (LES-0070): gives up the local change of rejected rows and takes the server's copy. A row the server never had
 * (`server_ver = 0` and held by no subscription) is removed locally. Any other drops its pending change and gets `server_ver = -1`: the
 * digest hashes key + server_ver, not the values, and a server reports version 0 for every row unchanged since its tracking began, so
 * "forget the version" (0) would leave the hash equal and the local values in place for good. -1 is a version no server issues: the
 * reconcile fetches the row and the apply writes the server's values and real version. The subscriptions holding the row become
 * NeedsReconcile, so their next sync of any kind does it (offline now is fine). A library write: capture is silent, nothing uploads.
 */
export async function revertRejected(store: StoreInternals, localTable: string | null, key: string | null): Promise<number> {
  store.ensureInitialized();
  let where = 'rejected = 1';
  const params: G9Params = {};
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
      const rows = await connection.query('SELECT tid, pk, (server_ver = 0 AND subs = 0) FROM g9_rows WHERE ' + where, params);
      if (rows.length === 0) return 0;
      await connection.exec('UPDATE g9_ctx SET applying = 1 WHERE id = 1');
      for (const r of rows) {
        const tid = asNumber(r[0]);
        const pk = asString(r[1]);
        const table = byTid(store, tid);
        if (!table) continue;
        if (asNumber(r[2]) === 1) {
          for (const statement of removeLocalRowStatements(table, pk, NEXT_SEQ, {})) await connection.exec(statement.script, statement.params);
          await connection.exec('UPDATE g9_clock SET seq = seq + 1 WHERE id = 1');
          continue;
        }
        // 1.5.32 (ADR-0090): a row a persistent subscription holds is fetched BY KEY by the next pulling run (`readRevertedRows`), so
        // its holders are not reconciled - a reconcile of a farm cost minutes for one row. Only a row nothing but an ephemeral
        // subscription holds (a shared bit, no subscription to fetch it through) still marks its holders NeedsReconcile.
        await connection.exec(
          'DELETE FROM g9_rejections WHERE tid = $t AND pk = $pk; ' +
            'UPDATE g9_subscriptions SET state = $needs WHERE ephemeral = 1 AND (SELECT subs FROM g9_rows WHERE tid = $t AND pk = $pk) < 0 ' +
            `AND NOT ${heldByPersistent('(SELECT subs FROM g9_rows WHERE tid = $t AND pk = $pk)', '$t', '$pk')}; ` +
            markListWaiting('tid = $t AND pk = $pk') +
            '; UPDATE g9_rows SET dirty = 0, dirty_mask = 0, rejected = 0, ' + MARK_WAITING + ' WHERE tid = $t AND pk = $pk',
          { $t: tid, $pk: pk, $needs: G9ESubscriptionState.NeedsReconcile },
        );
      }
      await connection.exec('UPDATE g9_ctx SET applying = 0 WHERE id = 1');
      return rows.length;
    }),
  );
}

/**
 * `ReadRevertedRowsAsync` (1.5.32, ADR-0090): the rows waiting for the server's copy - clean (no pending change, no refusal; a
 * reverted local delete is included, it comes back) at `server_ver = -1` - once per PERSISTENT subscription holding each, in slot
 * order, with the table's server name. The whole list at once: the engine reads it in pages (`readWaitingRows`). Served by the
 * partial index `g9_rows_waiting`.
 */
export async function readRevertedRows(store: StoreInternals): Promise<{ subscriptionKey: string; table: string; key: string }[]> {
  store.ensureInitialized();
  const rows = await store
    .reader()
    .query(
      'SELECT s.key, r.tid, r.pk, s.slot FROM g9_rows AS r JOIN g9_subscriptions AS s ON ((r.subs >> s.slot) & 1) = 1 ' +
        'WHERE r.server_ver = -1 AND r.dirty = 0 AND r.rejected = 0 AND s.ephemeral = 0 AND s.slot < 63 ' +
        'UNION ALL SELECT s.key, r.tid, r.pk, s.slot FROM g9_rows AS r JOIN g9_members AS m ON m.tid = r.tid AND m.pk = r.pk JOIN g9_subscriptions AS s ON s.slot = m.slot ' +
        'WHERE r.server_ver = -1 AND r.dirty = 0 AND r.rejected = 0 AND r.subs < 0 AND s.ephemeral = 0 ORDER BY 2, 3, 4',
    );
  const result: { subscriptionKey: string; table: string; key: string }[] = [];
  for (const r of rows) {
    const table = byTid(store, asNumber(r[1]));
    if (table) result.push({ subscriptionKey: asString(r[0]), table: table.model.serverName, key: asString(r[2]) });
  }
  return result;
}

/** Pending rows marked before 1.6.0, whose base is lost (ADR-0107), each through its first persistent subscription with a cursor. */
export async function readBaselessRows(store: StoreInternals): Promise<{ subscriptionKey: string; table: string; key: string }[]> {
  store.ensureInitialized();
  const rows = await store
    .reader()
    .query(
      'SELECT coalesce((SELECT s.key FROM g9_subscriptions AS s WHERE ((r.subs >> s.slot) & 1) = 1 AND s.ephemeral = 0 AND s.slot < 63 AND s.cursor IS NOT NULL ORDER BY s.slot LIMIT 1), ' +
        '(SELECT s.key FROM g9_members AS m JOIN g9_subscriptions AS s ON s.slot = m.slot WHERE m.tid = r.tid AND m.pk = r.pk AND s.ephemeral = 0 AND s.cursor IS NOT NULL ORDER BY s.slot LIMIT 1)), r.tid, r.pk ' +
        'FROM g9_rows AS r WHERE r.dirty <> 0 AND r.rejected = 0 AND r.server_ver < 0 AND r.base_ver IS NULL ORDER BY r.local_seq',
    );
  const result: { subscriptionKey: string; table: string; key: string }[] = [];
  for (const r of rows) {
    const table = byTid(store, asNumber(r[1]));
    if (table && r[0] !== null) result.push({ subscriptionKey: asString(r[0]), table: table.model.serverName, key: asString(r[2]) });
  }
  return result;
}

export async function learnBases(store: StoreInternals, serverName: string, versions: readonly { key: string; version: string }[]): Promise<void> {
  store.ensureInitialized();
  const table = findByServerName(store, serverName);
  if (!table || versions.length === 0) return;
  await store.writeLock.run(() =>
    store.writer().exec(
      "UPDATE g9_rows SET base_ver = (SELECT CAST(json_extract(v.value, '$[1]') AS INTEGER) FROM json_each($v) AS v WHERE json_extract(v.value, '$[0]') = g9_rows.pk) " +
        "WHERE tid = $t AND server_ver < 0 AND base_ver IS NULL AND pk IN (SELECT json_extract(value, '$[0]') FROM json_each($v))",
      { $t: table.tid, $v: JSON.stringify(versions.map((x) => [x.key, x.version])) },
    ),
  );
}

/**
 * The distinct memberships among the waiting rows and their persistent holders (ADR-0102). One index seek per membership, never a walk
 * over the rows: 100,000 waiting rows of one farm are one step. Rows of a list slot (ADR-0113) are a group of their own, `L<slot>`, found
 * from the marks in `g9_members`: a row in several lists is in several groups and stops waiting with the first that fetches it.
 */
export async function readWaitingGroups(store: StoreInternals): Promise<G9WaitingGroup[]> {
  store.ensureInitialized();
  const leastSlot = 'SELECT min(slot) FROM g9_members INDEXED BY g9_members_waiting WHERE waiting = 1';
  const least = `SELECT min(subs) FROM g9_rows INDEXED BY g9_rows_waiting WHERE ${WAITING}`;
  const rows = await store
    .reader()
    .query(
      `WITH RECURSIVE m(subs) AS (SELECT (${least}) UNION ALL SELECT (${least} AND subs > m.subs) FROM m WHERE m.subs IS NOT NULL), ` +
        `l(slot) AS (SELECT (${leastSlot}) UNION ALL SELECT (${leastSlot} AND slot > l.slot) FROM l WHERE l.slot IS NOT NULL) ` +
        'SELECT CAST(m.subs AS TEXT), s.key, 0, m.subs, s.slot FROM m JOIN g9_subscriptions AS s ON ((m.subs >> s.slot) & 1) = 1 ' +
        'WHERE m.subs IS NOT NULL AND s.ephemeral = 0 AND s.slot < 63 ' +
        "UNION ALL SELECT 'L' || l.slot, s.key, 1, l.slot, s.slot FROM l JOIN g9_subscriptions AS s ON s.slot = l.slot WHERE s.ephemeral = 0 ORDER BY 3, 4, 5",
    );
  const groups = new Map<string, G9WaitingGroup>();
  for (const r of rows) {
    const id = asString(r[0]);
    let group = groups.get(id);
    if (!group) groups.set(id, (group = { id, holders: [] }));
    group.holders.push(asString(r[1]));
  }
  return Array.from(groups.values());
}

/** One page of a membership's waiting rows in (table, key) order, after a row already read (ADR-0102). */
export async function readWaitingRows(store: StoreInternals, group: string, after: G9WaitingRow | null, limit: number): Promise<G9WaitingRow[]> {
  store.ensureInitialized();
  const list = group.charAt(0) === 'L';
  const from = list
    ? 'g9_members AS w INDEXED BY g9_members_waiting WHERE waiting = 1 AND slot = CAST($g AS INTEGER) ' +
      'AND EXISTS (SELECT 1 FROM g9_rows AS r WHERE r.tid = w.tid AND r.pk = w.pk AND r.server_ver = -1 AND r.dirty = 0 AND r.rejected = 0)'
    : `g9_rows INDEXED BY g9_rows_waiting WHERE ${WAITING} AND subs = CAST($g AS INTEGER)`;
  const id = list ? group.slice(1) : group;
  const rows = await store
    .reader()
    .query(
      `SELECT tid, pk FROM ${from}` + (after === null ? '' : ' AND (tid, pk) > ($t, $pk)') + ' ORDER BY tid, pk LIMIT $n',
      after === null ? { $g: id, $n: limit } : { $g: id, $t: after.tid, $pk: after.key, $n: limit },
    );
  return rows.map((r) => {
    const tid = asNumber(r[0]);
    return { tid, table: byTid(store, tid)?.model.serverName ?? null, key: asString(r[1]) };
  });
}

/** Canonical keys of `keys` (a GUID key in any spelling finds its row), distinct, as JSON pages of 5000; `[null]` = the whole table. */
function keyPages(table: LocalTable, keys: readonly string[] | null): (string | null)[] {
  if (keys === null) return [null];
  const canonical = [...new Set(keys.map((k) => G9SyncKey.tryNormalize(table.model.keyType, k) ?? k))];
  const pages: string[] = [];
  for (let i = 0; i < canonical.length; i += 5000) pages.push(JSON.stringify(canonical.slice(i, i + 5000)));
  return pages;
}

/**
 * `RefetchRowsAsync` (1.5.19): the next sync fetches these rows again and overwrites their values. Every CLEAN row a subscription
 * holds (no pending change, no rejection, not deleted) gets `server_ver = -1` - a version no server issues - and waits in the list the
 * engine drains by key after its pull (ADR-0102). Only a row nothing but an ephemeral subscription holds still marks its holders
 * NeedsReconcile (until 1.5.46 every holder was, and a farm was compared whole for a few rows). Metadata only: the app's table and the change feed are untouched, nothing uploads.
 */
export async function refetchRows(store: StoreInternals, localTable: string, keys: readonly string[] | null): Promise<number> {
  store.ensureInitialized();
  const table = getLocal(store, localTable);
  const pages = keyPages(table, keys);
  return store.writeLock.run(() =>
    store.writer().transaction('immediate', async () => {
      const connection = store.writer();
      const clean = 'tid = $t AND dirty = 0 AND rejected = 0 AND deleted = 0 AND subs <> 0';
      let marked = 0;
      for (const page of pages) {
        const where = clean + (page === null ? '' : ' AND pk IN (SELECT value FROM json_each($keys))');
        const params: G9Params = page === null ? { $t: table.tid } : { $t: table.tid, $keys: page };
        // An ephemeral subscription's bit is shared, so nothing can fetch such a row by key: its holders are reconciled.
        await connection.exec(
          `UPDATE g9_subscriptions SET state = $needs WHERE ephemeral = 1 AND EXISTS (SELECT 1 FROM g9_rows WHERE ${where} AND subs < 0 ` +
            `AND NOT ${heldByPersistent('g9_rows.subs', 'g9_rows.tid', 'g9_rows.pk')})`,
          { ...params, $needs: G9ESubscriptionState.NeedsReconcile },
        );
        await connection.exec(
          markListWaiting(
            `tid = $t${page === null ? '' : ' AND pk IN (SELECT value FROM json_each($keys))'} ` +
              'AND EXISTS (SELECT 1 FROM g9_rows AS r WHERE r.tid = g9_members.tid AND r.pk = g9_members.pk AND r.dirty = 0 AND r.rejected = 0 AND r.deleted = 0)',
          ),
          params,
        );
        marked += await connection.exec('UPDATE g9_rows SET ' + MARK_WAITING + ' WHERE ' + where, params);
      }
      return marked;
    }),
  );
}

/**
 * `ReleaseUnclaimedRowsAsync` (1.5.19): disposes rows of one table that no subscription holds and the server never claimed
 * (`server_ver = 0`), not decided before (revoked, quarantined), not an ephemeral member and not in a pending command - reason
 * Unclaimed, capture off, nothing uploads. A pending change (and a refused one) only with `includePending`: then the revocation
 * policy decides it like any released row (the default quarantines it, the refusal with it).
 */
export async function releaseUnclaimedRows(store: StoreInternals, localTable: string, keys: readonly string[] | null, includePending: boolean): Promise<G9ApplyReport> {
  store.ensureInitialized();
  const table = getLocal(store, localTable);
  const pages = keyPages(table, keys);
  const report = new G9ApplyReport();
  const where =
    'r.tid = $t AND r.subs = 0 AND r.deleted = 0 AND r.server_ver = 0' +
    (includePending ? '' : ' AND r.dirty = 0 AND r.rejected = 0') +
    ' AND NOT EXISTS (SELECT 1 FROM g9_revoked v WHERE v.tid = r.tid AND v.pk = r.pk)' +
    ' AND NOT EXISTS (SELECT 1 FROM g9_quarantine q WHERE q.tid = r.tid AND q.pk = r.pk)' +
    ' AND NOT EXISTS (SELECT 1 FROM g9_ephemeral_rows e WHERE e.tid = r.tid AND e.pk = r.pk)' +
    ' AND NOT EXISTS (SELECT 1 FROM g9_members m WHERE m.tid = r.tid AND m.pk = r.pk)' +
    ' AND NOT EXISTS (SELECT 1 FROM g9_command_rows cr JOIN g9_commands c ON c.command_id = cr.command_id WHERE c.state = 0 AND cr.tid = r.tid AND cr.pk = r.pk)';
  await store.writeLock.run(() =>
    store.writer().transaction('immediate', async () => {
      const connection = store.writer();
      // Every page is read BEFORE anything is disposed (.NET collects the whole list first), each in key order.
      await connection.exec('DROP TABLE IF EXISTS temp.g9_unclaimed; CREATE TEMP TABLE g9_unclaimed (n INTEGER PRIMARY KEY, tid INTEGER NOT NULL, pk TEXT NOT NULL)');
      for (const page of pages) {
        const byKeys = page === null ? '' : ' AND r.pk IN (SELECT value FROM json_each($keys))';
        await connection.exec(
          `INSERT INTO temp.g9_unclaimed (tid, pk) SELECT r.tid, r.pk FROM g9_rows r WHERE ${where}${byKeys} ORDER BY r.pk`,
          page === null ? { $t: table.tid } : { $t: table.tid, $keys: page },
        );
      }
      if (asNumber(await connection.scalar('SELECT count(*) FROM temp.g9_unclaimed')) > 0) {
        // Capture OFF: a release is local housekeeping and must never reach the server as a delete.
        await connection.exec('UPDATE g9_ctx SET applying = 1 WHERE id = 1');
        const max = store.options.maxChangedKeysPerTable;
        await disposeReleasedRows(store, connection, 'SELECT tid, pk FROM temp.g9_unclaimed ORDER BY n', {}, G9ERevocationReason.Unclaimed, null, report, (_tid, key) => {
          const changed = report.changedKeys[table.model.localName] ?? (report.changedKeys[table.model.localName] = []);
          if (changed.length < max) changed.push(key);
        }, max);
        await connection.exec('UPDATE g9_ctx SET applying = 0 WHERE id = 1');
      }
      await connection.exec('DROP TABLE temp.g9_unclaimed');
    }),
  );
  return report;
}

/** `RemoveLocalRow`: the row leaves the app's table; its metadata becomes a tombstone at the clock's next value. */
export async function removeLocalRow(connection: G9SqliteConnection, table: LocalTable, key: string): Promise<void> {
  for (const statement of removeLocalRowStatements(table, key, NEXT_SEQ, {})) await connection.exec(statement.script, statement.params);
}

// ================================================================ holding area and retained rows

export async function getQuarantined(store: StoreInternals): Promise<G9QuarantinedRow[]> {
  store.ensureInitialized();
  const rows = await store
    .reader()
    .query('SELECT t.local_name, q.pk, q.reason, q.rule, q.had_pending, q.row_json, q.at_utc FROM g9_quarantine q JOIN g9_tables t ON t.tid = q.tid ORDER BY q.at_utc');
  return rows.map((r) => ({
    localTable: asString(r[0]),
    key: asString(r[1]),
    reason: asNumber(r[2]) as G9ERevocationReason,
    rule: asOptionalString(r[3]),
    hadPendingChanges: asNumber(r[4]) !== 0,
    values: deserializeValues(asString(r[5])),
    atUtcMs: asNumber(r[6]),
  }));
}

/** Puts a quarantined row back as a pending local change (capture is ON: the restored values upload on the next push). */
export async function restoreQuarantined(store: StoreInternals, localTable: string, key: string): Promise<number> {
  store.ensureInitialized();
  const table = getLocal(store, localTable);
  return store.writeLock.run(() =>
    store.writer().transaction('immediate', async () => {
      const connection = store.writer();
      const rows = await connection.query('SELECT row_json, dirty_mask, had_pending FROM g9_quarantine WHERE tid = $t AND pk = $pk', { $t: table.tid, $pk: key });
      const first = rows[0];
      if (!first) return 0;
      const values = deserializeValues(asString(first[0]));
      const mask = asNumber(first[2]) !== 0 ? asLong(first[1]) : null;
      const exists = Object.keys(await readLocalValues(connection, table, key)).length > 0;
      const lookup = (name: string): string | undefined => Object.keys(values).find((c) => c.toLowerCase() === name.toLowerCase());
      if (exists) {
        // Only the columns the user had changed are written back, so newer server values of the others survive.
        const columns: string[] = [];
        table.model.columns.forEach((c, i) => {
          const actual = lookup(c.name);
          if (actual !== undefined && (mask === null || mask.isZero() || mask.testBit(i))) columns.push(actual);
        });
        if (columns.length > 0) {
          const params: { [name: string]: G9SqlValue } = { $k: keyValue(table, key) };
          columns.forEach((c, i) => (params['$v' + i] = values[c] as G9SqlValue));
          await connection.exec(`UPDATE ${table.quoted} SET ${columns.map((c, i) => quote(c) + ' = $v' + i).join(', ')} WHERE ${table.keyQuoted} = $k`, params);
        }
      } else {
        const columns = Object.keys(values);
        const params: { [name: string]: G9SqlValue } = {};
        columns.forEach((c, i) => (params['$v' + i] = values[c] as G9SqlValue));
        await connection.exec(`INSERT INTO ${table.quoted} (${columns.map(quote).join(', ')}) VALUES (${columns.map((_, i) => '$v' + i).join(', ')})`, params);
      }
      await connection.exec('DELETE FROM g9_quarantine WHERE tid = $t AND pk = $pk', { $t: table.tid, $pk: key });
      return 1;
    }),
  );
}

export async function discardQuarantined(store: StoreInternals, localTable: string | null, key: string | null): Promise<number> {
  store.ensureInitialized();
  const tid = localTable === null ? null : getLocal(store, localTable).tid;
  return store.writeLock.run(() =>
    store.writer().exec('DELETE FROM g9_quarantine WHERE ($t IS NULL OR tid = $t) AND ($pk IS NULL OR pk = $pk)', { $t: tid, $pk: key }),
  );
}

export async function getRetained(store: StoreInternals): Promise<G9RetainedRow[]> {
  store.ensureInitialized();
  const rows = await store.reader().query('SELECT t.local_name, r.pk, r.disposition, r.reason, r.rule, r.at_utc FROM g9_revoked r JOIN g9_tables t ON t.tid = r.tid ORDER BY r.at_utc');
  return rows.map((r) => ({
    localTable: asString(r[0]),
    key: asString(r[1]),
    disposition: asNumber(r[2]) as G9ERevocationDisposition,
    reason: asNumber(r[3]) as G9ERevocationReason,
    rule: asOptionalString(r[4]),
    atUtcMs: asNumber(r[5]),
  }));
}

/** Re-checks rows retained by a RetainWhile rule; deletes those no longer retained (`ReevaluateRetainedAsync`). */
export async function reevaluateRetained(store: StoreInternals): Promise<number> {
  store.ensureInitialized();
  return store.writeLock.run(() =>
    store.writer().transaction('immediate', async () => {
      const connection = store.writer();
      const retained = (await connection.query('SELECT tid, pk, reason, rule, disposition FROM g9_revoked')).map((r) => ({
        tid: asNumber(r[0]),
        key: asString(r[1]),
        reason: asNumber(r[2]),
        rule: asOptionalString(r[3]),
        disposition: asNumber(r[4]),
      }));
      if (retained.length === 0) return 0;
      await connection.exec('UPDATE g9_ctx SET applying = 1 WHERE id = 1');
      let deleted = 0;
      for (const entry of retained) {
        const table = byTid(store, entry.tid);
        if (!table) continue;
        const subs = asLong(
          await connection.scalar('SELECT coalesce(max(subs), 0) FROM g9_rows WHERE tid = $t AND pk = $pk AND deleted = 0', { $t: entry.tid, $pk: entry.key }),
        );
        if (!subs.isZero()) {
          // Visible again: no longer revoked, and a pending change parked by the revocation may upload again.
          await connection.exec(
            'DELETE FROM g9_revoked WHERE tid = $t AND pk = $pk; DELETE FROM g9_rejections WHERE tid = $t AND pk = $pk AND code = $code; ' +
              'UPDATE g9_rows SET rejected = 0 WHERE tid = $t AND pk = $pk AND NOT EXISTS (SELECT 1 FROM g9_rejections WHERE tid = $t AND pk = $pk)',
            { $t: entry.tid, $pk: entry.key, $code: REVOKED_REJECTION_CODE },
          );
          continue;
        }
        if (entry.disposition !== G9ERevocationDisposition.Retain) continue;
        const values = await readLocalValues(connection, table, entry.key);
        const rule = entry.rule === null ? null : store.options.revocation.find(entry.rule);
        const row: G9RevokedRow = {
          localTable: table.model.localName,
          key: entry.key,
          reason: entry.reason as G9ERevocationReason,
          subscriptionKey: null,
          hasPendingChanges: false,
          isRejected: false,
          values,
        };
        if (rule && rule.retainWhile && Object.keys(values).length > 0 && rule.retainWhile(row)) continue;
        await removeLocalRow(connection, table, entry.key);
        await connection.exec('UPDATE g9_clock SET seq = seq + 1 WHERE id = 1');
        deleted++;
      }
      await connection.exec('UPDATE g9_ctx SET applying = 0 WHERE id = 1');
      return deleted;
    }),
  );
}
