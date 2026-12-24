// Which subscriptions brought the values of a column the server newly serves (1.6.0, ADR-0103). The server fills such a column only for
// the subscriptions of the run that asks, so "asked" is not "filled": a column is done when every subscription that holds rows of the
// table was covered. Progress lives in g9_meta as { tid: { column: [subscription keys] } } and moves in the transaction of the cursors.
import { G9EPullPartKind, type G9DtBackfillRequest, type G9DtNegotiatedTable, type G9DtSubscriptionDefinition } from '../protocol/dtos.js';
import type { G9StagedPull } from '../client/storeTypes.js';
import type { G9SqliteConnection } from './connection.js';
import { type LocalTable, meta, missingNames, setMeta, type StoreInternals } from './internals.js';
import { asString } from './connection.js';

const COVERED = 'backfill_covered';

type Covered = { [tid: string]: { [column: string]: string[] } };

interface Holder {
  key: string;
  name: string;
  hasCursor: boolean;
}

/** Whether a subscription's definition includes the table; null = the device is not told the definition now (ADR-0048). */
function includes(definitions: readonly G9DtSubscriptionDefinition[], name: string, table: G9DtNegotiatedTable): boolean | null {
  const definition = definitions.find((d) => d.name === name);
  if (!definition) return null;
  return definition.tables.some((t) => t.toLowerCase() === table.name.toLowerCase());
}

async function readHolders(connection: G9SqliteConnection): Promise<Holder[]> {
  const rows = await connection.query('SELECT key, name, cursor IS NOT NULL FROM g9_subscriptions');
  return rows.map((r) => ({ key: asString(r[0]), name: asString(r[1]), hasCursor: Number(r[2]) !== 0 }));
}

function readCovered(text: string | null): Covered {
  if (text === null) return {};
  try {
    const parsed = JSON.parse(text) as unknown;
    return typeof parsed === 'object' && parsed !== null && !Array.isArray(parsed) ? (parsed as Covered) : {};
  } catch {
    return {};
  }
}

const coveredBy = (covered: Covered, tid: number, column: string): readonly string[] => covered[String(tid)]?.[column.toLowerCase()] ?? [];

/** Of `pending`, what a run of these subscriptions can fill: columns at least one of them holds rows of and did not bring yet. */
export async function backfillsFor(store: StoreInternals, connection: G9SqliteConnection, pending: readonly G9DtBackfillRequest[], subscriptions: readonly string[]): Promise<G9DtBackfillRequest[]> {
  if (pending.length === 0) return [];
  const covered = readCovered(await meta(connection, COVERED));
  const definitions = store.definitions.read(await meta(connection, 'definitions_json'));
  const selected = new Set(subscriptions);
  const holders = (await readHolders(connection)).filter((h) => h.hasCursor && selected.has(h.key));
  const out: G9DtBackfillRequest[] = [];
  for (const request of pending) {
    const table = store.byServerId.get(request.tableId);
    if (!table || !table.negotiated) continue;
    const negotiated = table.negotiated;
    const mine = holders.filter((h) => includes(definitions, h.name, negotiated) !== false);
    const columns = request.columns.filter((c) => mine.some((h) => coveredBy(covered, table.tid, c).indexOf(h.key) < 0));
    if (columns.length > 0) out.push({ tableId: request.tableId, columns });
  }
  return out;
}

/**
 * In the transaction that moves the cursors: records what this pull covered - the subscriptions with a backfill part, and those
 * downloaded whole - and returns the tables whose columns are complete now, already persisted.
 */
export async function settleBackfills(store: StoreInternals, connection: G9SqliteConnection, staged: G9StagedPull): Promise<{ table: LocalTable; synced: string[] }[]> {
  const open: { table: LocalTable; negotiated: G9DtNegotiatedTable; missing: string[] }[] = [];
  store.byServerId.forEach((table) => {
    if (!table.negotiated) return;
    const missing = missingNames(table.negotiated.columns.map((c) => c.name), table.syncedColumns);
    if (missing.length > 0) open.push({ table, negotiated: table.negotiated, missing });
  });
  const updates: { table: LocalTable; synced: string[] }[] = [];
  if (open.length === 0) return updates;

  const before = await meta(connection, COVERED);
  const covered = readCovered(before);
  const definitions = store.definitions.read(await meta(connection, 'definitions_json'));
  const holders = await readHolders(connection);
  const whole = new Set<string>();
  for (const cursor of staged.plan.cursors) {
    if (Object.prototype.hasOwnProperty.call(staged.plannedFromCursors, cursor.key) && (staged.plannedFromCursors[cursor.key] ?? null) === null) whole.add(cursor.key);
  }
  for (const { table, negotiated, missing } of open) {
    const asked = staged.backfills.find((b) => b.tableId === negotiated.tableId)?.columns.map((c) => c.toLowerCase()) ?? [];
    const parts = staged.plan.parts.filter((p) => p.kind === G9EPullPartKind.Backfill && p.tableId === negotiated.tableId).map((p) => p.subscriptionKey);
    const columns: { [column: string]: string[] } = {};
    const filled: string[] = [];
    for (const column of missing) {
      const lower = column.toLowerCase();
      const by = new Set(coveredBy(covered, table.tid, column));
      if (asked.indexOf(lower) >= 0) for (const key of parts) by.add(key);
      for (const h of holders) if (whole.has(h.key) && includes(definitions, h.name, negotiated) === true) by.add(h.key);
      // A subscription whose definition the device is not told counts as a holder: its rows are still here, and still without the value.
      if (by.size > 0 && holders.every((h) => !h.hasCursor || by.has(h.key) || includes(definitions, h.name, negotiated) === false)) filled.push(column);
      else if (by.size > 0) columns[lower] = Array.from(by);
    }
    if (Object.keys(columns).length > 0) covered[String(table.tid)] = columns;
    else delete covered[String(table.tid)];
    if (filled.length > 0) updates.push({ table, synced: table.syncedColumns.concat(filled) });
  }
  for (const { table, synced } of updates) {
    await connection.exec('UPDATE g9_tables SET synced_columns = $c WHERE tid = $t', { $c: JSON.stringify(synced), $t: table.tid });
  }
  const after = Object.keys(covered).length === 0 ? null : JSON.stringify(covered);
  if (after !== before) await setMeta(connection, COVERED, after);
  return updates;
}
