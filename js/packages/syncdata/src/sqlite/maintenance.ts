// Housekeeping after a large apply: planner statistics and one WAL checkpoint. Not part of a run (1.6.0, ADR-0104): `PRAGMA optimize`
// held a finished run and the write lock for 38 s on a phone. The apply only leaves a mark; the engine calls `maintain` when the run is
// reported, and it works table by table, each under the write lock for its own time only, and stops when a run is waiting.
import { delay } from '../internal/abort.js';
import { asNumber, asString, type G9SqliteConnection } from './connection.js';
import { meta, nowMs, setMeta, type StoreInternals } from './internals.js';

const DUE = 'maintenance_due';
const OPTIMIZED = 'optimized_utc';
const DAY_MS = 24 * 60 * 60 * 1000;

/** In the apply's last transaction, so an app closed right after a first download still gets its statistics at a later start. */
export async function markMaintenanceDue(store: StoreInternals, connection: G9SqliteConnection, appliedRows: number): Promise<boolean> {
  if (store.options.maintenanceAfterRows <= 0 || appliedRows < store.options.maintenanceAfterRows) return false;
  await setMeta(connection, DUE, '1');
  return true;
}

/** Never throws. Returns whether nothing is left to do. */
export async function maintain(store: StoreInternals, stop: () => boolean): Promise<boolean> {
  if (store.options.maintenanceAfterRows <= 0 || store.maintenanceDue === false) return true;
  const connection = store.writer();
  const started = nowMs();
  try {
    if (store.maintenanceDue === null) store.maintenanceDue = (await meta(store.reader(), DUE)) !== null;
    if (!store.maintenanceDue) return true;
    const last = Number(await meta(store.reader(), OPTIMIZED)) || 0;
    let analyzed = 0;
    if (last > nowMs() || nowMs() - last >= DAY_MS) {
      if (stop()) return false;
      // optimize(3) = what optimize would analyse, as statements, without running them.
      const planned = await store.writeLock.run(() => connection.query('PRAGMA optimize(3)'));
      for (const row of planned) {
        const sql = asString(row[0]);
        if (!/^ANALYZE /i.test(sql)) continue;
        if (stop()) return false;
        await store.writeLock.run(() => connection.exec('PRAGMA analysis_limit = 400; ' + sql));
        analyzed++;
        await delay(0);
      }
      await store.writeLock.run(() => setMeta(connection, OPTIMIZED, String(nowMs())));
    }
    if (stop()) return false;
    await store.writeLock.run(() => checkpoint(store, connection));
    await store.writeLock.run(() => connection.exec('DELETE FROM g9_meta WHERE key = $k', { $k: DUE }));
    store.maintenanceDue = false;
    store.log('debug', 20130, `Maintenance after a run: ${analyzed} table(s) analysed and the WAL checkpointed in ${nowMs() - started} ms`);
    return true;
  } catch (error) {
    // Tried again after the next run that leaves the mark, or at the next start.
    store.maintenanceDue = false;
    store.log('warning', 20114, `Maintenance after an apply failed and was skipped: ${error instanceof Error ? error.message : String(error)}`);
    return true;
  }
}

async function checkpoint(store: StoreInternals, connection: G9SqliteConnection): Promise<void> {
  if (asString(await connection.scalar('PRAGMA journal_mode')).toLowerCase() !== 'wal') return;
  await connection.exec('PRAGMA busy_timeout = 250');
  try {
    const rows = await connection.query('PRAGMA wal_checkpoint(TRUNCATE)');
    if (rows[0] && asNumber(rows[0][0]) !== 0) store.log('debug', 20113, 'The WAL checkpoint after an apply was blocked by a reader; the next one retries');
  } finally {
    await connection.exec('PRAGMA busy_timeout = ' + store.options.busyTimeoutMs);
  }
}
