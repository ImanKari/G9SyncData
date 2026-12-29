import { describe, expect, it } from 'vitest';
import { DownloadTotal } from '../src/client/downloadTotal.js';
import { G9ESyncPhase, G9SyncProgressTracker, type G9DtSyncProgress } from '../src/client/progress.js';

// 1.9.0: "229,237 of 308,124" beside a finished download. Twin of ManySubscriptionsTests.The_total_of_a_download_* and, against a real
// server, ConnectionItemsTests.The_total_of_a_download_*.
describe('the total of a download', () => {
  it('gives way, part by part, to what the parts really carried', () => {
    const total = new DownloadTotal([{ rows: 100 }, { rows: 50 }, { rows: 0 }, { rows: 30 }]);
    expect(total.at(0, 0)).toBe(180);
    expect(total.at(0, 60)).toBe(180);
    expect(total.at(1, 70)).toBe(150); // the first part ended at 70
    expect(total.at(1, 90)).toBe(150);
    expect(total.at(1, 130)).toBe(160); // more than was planned: never fewer than are here
    expect(total.at(3, 130)).toBe(160);
    expect(total.at(4, 135)).toBe(135); // all ended
    expect(total.at(0, 20)).toBe(180); // a broken stream asks for the first part again
  });

  it('random downloads, broken and resumed: never fewer than are here, and the last sample says as many of as many', () => {
    let seed = 7;
    const random = (n: number): number => {
      seed = (Math.imul(seed, 1103515245) + 12345) & 0x7fffffff;
      return seed % n;
    };
    for (let round = 0; round < 300; round++) {
      const parts = Array.from({ length: 1 + random(6) }, () => ({ rows: random(500) }));
      const real = parts.map((p) => random(p.rows + 40));
      const samples: G9DtSyncProgress[] = [];
      const tracker = new G9SyncProgressTracker('run', (p) => samples.push(p), () => 0, 0);
      tracker.plan(G9ESyncPhase.Downloading, 1000);
      tracker.plan(G9ESyncPhase.Applying, 1000);
      tracker.enter(G9ESyncPhase.Downloading, parts.reduce((n, p) => n + p.rows, 0));
      let total = new DownloadTotal(parts);
      let rows = 0;
      let durable = { part: 0, inPart: 0, rows: 0 };
      for (let part = 0, inPart = 0; part < parts.length; ) {
        const take = Math.min(real[part]! - inPart, 1 + random(120));
        rows += take;
        inPart += take;
        if (inPart >= real[part]!) (part++, (inPart = 0));
        tracker.setRowsTotal(total.at(part, rows));
        tracker.report(rows);
        if (random(3) === 0) durable = { part, inPart, rows };
        else if (random(12) === 0) {
          // The stream broke, or the app was closed: on from the last durable point.
          ({ part, inPart, rows } = durable);
          if (random(2) === 0) total = new DownloadTotal(parts);
          tracker.setRowsTotal(total.at(part, rows));
          tracker.report(rows);
        }
      }
      tracker.finishRows(rows, 0);
      const last = samples[samples.length - 1]!;
      expect([last.rowsDone, last.rowsTotal]).toEqual([rows, rows]);
      for (let i = 1; i < samples.length; i++) {
        expect(samples[i]!.overall).toBeGreaterThanOrEqual(samples[i - 1]!.overall);
        expect(samples[i]!.rowsDone).toBeLessThanOrEqual(samples[i]!.rowsTotal);
      }
      expect(last.overall).toBeLessThan(1);
      tracker.dispose();
    }
  });
});
