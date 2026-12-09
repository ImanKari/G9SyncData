/**
 * What a download and an apply cost on this device (1.5.35, ADR-0093): a FIXED part per run plus a RATE per 1,000 rows, learned apart.
 * Until 1.5.34 one number per phase - ms / rows of every run from 500 rows - was mostly the fixed part of small runs: a field device
 * learned an apply of 3,552 ms per 1,000 rows from 5,737 rows in 21.3 s while its 477,512-row snapshot applied at about 185, and the
 * repair-or-download rule (ADR-0091) predicted ~1,165 s for a download that took ~114 s. A run of `BULK_RUN_ROWS` rows or more teaches
 * the rate (its time beyond the learned fixed part); a smaller run teaches the fixed part (its time beyond its rows at the learned rate).
 * The keys are new, so what the old rule learned is not read. Twin of `G9CSyncEngine.Cost.cs`.
 */

/** Rows from which a run's time is mostly per row and teaches the rate. */
export const BULK_RUN_ROWS = 20_000;

/** What a repaired (or by-key fetched) row costs on this device, fetch + apply (ADR-0091). */
export const STAT_RECONCILE_FETCH_PER_K_ROW = 'ReconcileFetchPerKRow';

/** Rows a repair or a by-key fetch must bring before its cost is learned: where a hand-over can first be decided (1.5.35). */
export const RECONCILE_COST_SAMPLE_ROWS = 2_000;

/** Below this many rows to fetch a repair is always cheaper than a download (the server's `ReconcileHandOverMinRows`). */
export const RECONCILE_HANDOVER_FLOOR = 2_000;

/** One phase's learned cost: `fixed + rows / 1000 × rate`. */
export interface PhaseCost {
  readonly fixedKey: string;
  readonly fixedDefault: number;
  readonly rateKey: string;
  readonly rateDefault: number;
}

export const DOWNLOAD_COST: PhaseCost = { fixedKey: 'DownloadFixedMs', fixedDefault: 300, rateKey: 'DownloadRatePerKRow', rateDefault: 350 };
export const APPLY_COST: PhaseCost = { fixedKey: 'ApplyFixedMs', fixedDefault: 200, rateKey: 'ApplyRatePerKRow', rateDefault: 250 };

export function costFixed(cost: PhaseCost, history: { [key: string]: number }): number {
  const value = history[cost.fixedKey];
  return value !== undefined && value >= 0 ? value : cost.fixedDefault;
}

export function costRate(cost: PhaseCost, history: { [key: string]: number }): number {
  const value = history[cost.rateKey];
  return value !== undefined && value > 0 ? value : cost.rateDefault;
}

export function expectedMs(cost: PhaseCost, history: { [key: string]: number }, rows: number): number {
  return costFixed(cost, history) + (rows / 1000) * costRate(cost, history);
}

/**
 * What one run teaches: from `BULK_RUN_ROWS` rows the rate (its time beyond the fixed part, at least a tenth of its time), below that
 * the fixed part (its time beyond its rows at the learned rate, never negative).
 */
export function sampleCost(cost: PhaseCost, samples: { [key: string]: number }, history: { [key: string]: number }, rows: number, ms: number): void {
  if (rows <= 0 || ms < 0) return;
  if (rows >= BULK_RUN_ROWS) samples[cost.rateKey] = Math.max(ms * 0.1, ms - costFixed(cost, history)) / (rows / 1000);
  else samples[cost.fixedKey] = Math.max(0, ms - (rows / 1000) * costRate(cost, history));
}

/**
 * Repair or download (ADR-0091, ADR-0093): 0 = never hand over; at `threshold` rows to fetch (the subscription's total) always; from
 * 2,000 rows when the predicted repair (rows × learned `ReconcileFetchPerKRow`, default 1,000 ms) costs more than downloading every row
 * of the subscription (a download's and an apply's fixed part plus rows × their rates).
 */
export function decideHandOver(
  threshold: number,
  totalFetch: number,
  subscriptionRows: number,
  history: { [key: string]: number },
): { handOver: boolean; repairMs: number; downloadMs: number } {
  if (threshold <= 0 || totalFetch === 0) return { handOver: false, repairMs: 0, downloadMs: 0 };
  const stored = history[STAT_RECONCILE_FETCH_PER_K_ROW];
  const repairMs = (totalFetch / 1000) * (stored !== undefined && stored > 0 ? stored : 1000);
  const downloadMs = expectedMs(DOWNLOAD_COST, history, subscriptionRows) + expectedMs(APPLY_COST, history, subscriptionRows);
  return { handOver: totalFetch >= threshold || (totalFetch >= RECONCILE_HANDOVER_FLOOR && repairMs > downloadMs), repairMs, downloadMs };
}
