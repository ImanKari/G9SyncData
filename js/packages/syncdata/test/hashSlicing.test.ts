import { describe, expect, it } from 'vitest';
import { createSlicer, HASH_SLICE_MS } from '../src/internal/abort.js';

// A field report from the reference app: hashing a large farm's every row held the Lynx JS thread ~19 s. The reconcile loops now give the event
// loop a turn once a slice has run past its budget, checked every 256 rows.
describe('createSlicer', () => {
  it('never pauses inside the budget, and only on a 256th row', () => {
    let clock = 0;
    const slice = createSlicer(HASH_SLICE_MS, () => clock);
    for (let i = 1; i < 1024; i++) {
      clock += 0.001; // well inside the budget
      expect(slice()).toBeNull();
    }
  });

  it('pauses on the next 256th row once the budget is spent, then starts a new slice', async () => {
    let clock = 0;
    const slice = createSlicer(8, () => clock);
    for (let i = 1; i < 256; i++) expect(slice()).toBeNull();
    clock = 9; // the slice ran past 8 ms
    const pause = slice(); // row 256
    expect(pause).not.toBeNull();
    await pause;
    for (let i = 1; i < 256; i++) expect(slice()).toBeNull();
    expect(slice()).toBeNull(); // row 512: the new slice started at 9, still inside its budget
  });

  it('lets a timer that is due run while a long loop is sliced', async () => {
    let ran = false;
    setTimeout(() => {
      ran = true;
    }, 0);
    const slice = createSlicer(0); // every 256th row pauses
    for (let i = 0; i < 1024 && !ran; i++) {
      const pause = slice();
      if (pause) await pause;
    }
    expect(ran).toBe(true);
  });
});
