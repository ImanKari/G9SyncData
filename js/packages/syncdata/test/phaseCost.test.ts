import { describe, expect, it } from 'vitest';
import { APPLY_COST, DOWNLOAD_COST, decideHandOver, sampleCost } from '../src/client/phaseCost.js';

/**
 * ADR-0093 (1.5.35): a download's and an apply's cost is a fixed part plus a rate, learned apart, so the repair-or-download rule
 * (ADR-0091) hands over when the device really downloads faster. A field device learned one number per phase from small runs -
 * an apply of 3,552 ms per 1,000 rows - while its 477,512-row snapshot applied at about 185, and kept repairing key by key.
 * The .NET twin: `tests/G9SyncData.Tests/Client/PhaseCostTests.cs`.
 */
type Stats = { [key: string]: number };

/** Samples merged as the stores merge them (EWMA 0.7 / 0.3, the first sample as is). */
function learn(history: Stats, samples: Stats): void {
  for (const [key, value] of Object.entries(samples)) {
    const old = history[key];
    history[key] = old === undefined ? value : old * 0.7 + value * 0.3;
  }
}

function run(history: Stats, rows: number, downloadMs: number, applyMs: number): void {
  const samples: Stats = {};
  sampleCost(DOWNLOAD_COST, samples, history, rows, downloadMs);
  sampleCost(APPLY_COST, samples, history, rows, applyMs);
  learn(history, samples);
}

describe('phase cost (ADR-0093)', () => {
  it('a small run teaches the fixed part and a bulk run the rate', () => {
    const history: Stats = {};
    let samples: Stats = {};
    sampleCost(APPLY_COST, samples, history, 5_737, 21_300);
    expect(Object.keys(samples)).toEqual(['ApplyFixedMs']);
    expect(samples.ApplyFixedMs).toBeCloseTo(21_300 - 5.737 * 250, 3);
    learn(history, samples);

    samples = {};
    sampleCost(APPLY_COST, samples, history, 477_512, 88_500);
    expect(Object.keys(samples)).toEqual(['ApplyRatePerKRow']);
    expect(samples.ApplyRatePerKRow).toBeCloseTo((88_500 - history.ApplyFixedMs!) / 477.512, 3);

    // Never negative, never below a tenth of the run.
    samples = {};
    sampleCost(APPLY_COST, samples, { ApplyRatePerKRow: 10_000 }, 1_000, 500);
    expect(samples.ApplyFixedMs).toBe(0);
    samples = {};
    sampleCost(APPLY_COST, samples, { ApplyFixedMs: 1_000_000 }, 20_000, 10_000);
    expect(samples.ApplyRatePerKRow).toBeCloseTo(50, 3);
  });

  it("the field device's runs hand a large repair over where the old rule repaired", () => {
    const history: Stats = { DownloadPerKRow: 799, ApplyPerKRow: 3_552, ReconcileFetchPerKRow: 1_450 };
    run(history, 5_737, 2_000, 21_300);
    run(history, 3_854, 1_500, 19_900);
    run(history, 477_512, 25_000, 88_500);

    const decision = decideHandOver(100_000, 60_000, 200_000, history);
    expect(decision.repairMs).toBeCloseTo(87_000, 0);
    expect(decision.downloadMs).toBeGreaterThan(40_000);
    expect(decision.downloadMs).toBeLessThan(70_000);
    expect(decision.handOver).toBe(true);
    expect(200 * (799 + 3_552)).toBeGreaterThan(decision.repairMs);
    expect(decideHandOver(100_000, 5_000, 200_000, history).handOver).toBe(false);
  });
});
