# Merge benchmark (ADR-0082)

Run 2026-12-03 00:31 UTC · 2,000-row pushes · 10 measured pushes per cell (after 2 warm-up)

- **Machine:** X64, 24 logical cores
- **OS / runtime:** Microsoft Windows 10.0.26200 / .NET 10.0.15
- **PostgreSQL:** 18.6 (Debian 18.6-1.pgdg13+2) (loopback, same machine)

Server time to push the 2,000 rows (`PushAsync`, each batch one transaction; batches split by the Hello's byte budget as the device
splits them). "Today" is the same table under ColumnMerge without a merge: an overlapping row is a G9S-CON-COLUMNS conflict there;
with the merge it is merged and returned as a canonical row.

| List | Overlap | Today p50 / p95 | Merge p50 / p95 | Merged rows | Frame bytes today / merge | Pushes today / merge |
|---|---|---|---|---|---|---|
| 10 | 0 % | 132 ms / 170 ms | 135 ms / 164 ms | 0 | 51 KB / 62 KB | 1 / 1 |
| 10 | 1 % | 123 ms / 169 ms | 139 ms / 152 ms | 20 | 51 KB / 62 KB | 1 / 1 |
| 10 | 100 % | 122 ms / 145 ms | 413 ms / 421 ms | 2,000 | 51 KB / 62 KB | 1 / 1 |
| 100 | 0 % | 321 ms / 361 ms | 321 ms / 346 ms | 0 | 57 KB / 95 KB | 1 / 1 |
| 100 | 1 % | 331 ms / 417 ms | 354 ms / 492 ms | 20 | 57 KB / 96 KB | 1 / 1 |
| 100 | 100 % | 294 ms / 331 ms | 1,562 ms / 2,530 ms | 2,000 | 57 KB / 96 KB | 1 / 1 |
| 1,000 | 0 % | 2,678 ms / 3,563 ms | 2,789 ms / 4,951 ms | 0 | 61 KB / 108 KB | 2 / 3 |
| 1,000 | 1 % | 2,597 ms / 3,942 ms | 2,800 ms / 3,100 ms | 20 | 62 KB / 108 KB | 2 / 3 |
| 1,000 | 100 % | 1,898 ms / 2,048 ms | 13,052 ms / 13,306 ms | 2,000 | 60 KB / 107 KB | 2 / 3 |

Device (.NET SQLite store, this machine): a local `UPDATE` of every row's list (2,000 rows, 100-element lists), the
capture triggers included. The merged table also keeps each row's base, once.

| Local edit of 2,000 rows | p50 / p95 |
|---|---|
| Plain table | 446 ms / 789 ms |
| Merged table (bases kept: 2,000) | 476 ms / 819 ms |

| Sync pushing those 2,000 rows (push, answer, canonical rows), median of 3 | |
|---|---|
| Plain table | 1,147 ms |
| Merged table (bases uploaded; nothing overlaps) | 1,745 ms |
