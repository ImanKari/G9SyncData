# Move-outs with a merge-column table in the model (1.5.26, ADR-0084)

Node, `test/moveOutBench.test.ts` (G9SYNC_MOVEOUT_BENCH=1): two tables of 15,000 rows, one with a merge column (its `mb` trigger present). The phone column multiplies driver calls by ~2.3 ms a bridge call (measured on the reference app's phone). Before = 1.5.25 (db05d25), same file, same machine, 2026-12-04.

## Move-outs with a merge-column table (before)
| Scenario | Rows | Node | Driver calls | At 2.3 ms a call (phone) | |
|---|---|---|---|---|---|
| sweep after a hand-over | 30000 | 462.7 s | 210024 | ~483 s | mb trigger: 1 |
| reconciliation move-outs | 30000 | 464.9 s | 210012 | ~483 s | mb trigger: 1 |

## Move-outs with a merge-column table (1.5.26)
| Scenario | Rows | Node | Driver calls | At 2.3 ms a call (phone) | |
|---|---|---|---|---|---|
| sweep after a hand-over | 30000 | 0.5 s | 48 | ~0 s | mb trigger: 1 |
| reconciliation move-outs | 30000 | 0.4 s | 38 | ~0 s | mb trigger: 1 |
