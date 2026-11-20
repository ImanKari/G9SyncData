# Performance: server measurements

Dated measurements of the server side. The method: `performance.md`.

## Contents
- the reference app pilot against a production copy — 2026-09-16
- Scope benchmark (v2 visibility) — 2026-09-16
- Large sites: 500,000 rows — 2026-09-17

## the reference app pilot against a production copy — 2026-09-16

In-process (no transport), `g9bench_pilot` = template copy of the local `app_production` restore, the pilot's server model over
`AppDbContext` and the app's shadow model, SQLitePCLRaw 3.0.5. Warm unless stated.

| Measurement | Result |
|---|---|
| Server start: EF model → sync model, capture installed on 6 tables, EF scope probes | 3.9–4.0 s (first start) |
| Initial sync: reference tables + largest farm (3,277 values) | 1,580 ms cold · 528 ms warm |
| Add a second farm (864 values) | 771–1,069 ms |
| Delta after an office supersede (2 rows) | 57 ms |
| Push of a tablet supersede through `AppDbContext` (2 rows, canonical rows back) | 402–417 ms |
| Reconciliation after revoking one business unit (864 rows removed) | 354 ms |
| No-op sync | 61 ms |

## Scope benchmark (v2 visibility) — 2026-09-16

`dotnet run -c Release --project benchmarks/G9SyncData.Benchmarks -- --scopes` with `G9SYNC_BENCH_SCOPES_PG` pointing at a
`g9bench*` copy of the reference server's Field → Block → Ridge → Pot (1,277,728 pots; recipe in `testing.md`). One subscription —
the pots of one farm — declared twice: as a SQL template (`EXISTS` over Ridge/Block/Field) and as an EF Core join query. Measured
at the store (no transport), page 2,000 rows, PostgreSQL 18.6 in Docker on the same machine, warm run. Report:
`benchmarks/results/scopes-latest.md`.

| Farm | Scope | Snapshot part: build / read | Reconcile, empty device | Reconcile, device in step |
|---|---|---|---|---|
| largest (144,316 pots) | SQL template, v1 path (before) | 104 ms / 608 ms | 2,043 ms | 433 ms |
| largest | EF Core query, first key-set design: join, then limit (before) | 286 ms / 545 ms (**9,015 ms read when cold**) | **14,933 ms** | 707 ms |
| largest | SQL template, key set (now) | 290 ms / 545 ms (cold: 1,444 ms build) | 1,199 ms | 336 ms |
| largest | EF Core query, key set (now) | 320 ms / 503 ms (cold: 341 / 526 ms) | 1,427 ms | 630 ms |
| smallest (560 pots) | SQL template, v1 path (before) | 80 ms / 190 ms | 1,229 ms | 145 ms |
| smallest | SQL template, key set (now) | 3 ms / 4 ms | 9 ms | 3 ms |
| smallest | EF Core query, key set (now) | 4 ms / 4 ms | 9 ms | 4 ms |

**With the digest cache** (Field, Block, Ridge synced as well — the cache can only prove a view unchanged when every table its
scope reads is tracked; device in step):

| Farm | Scope | Derived (no cache) | Cached, nothing changed | Cached, 100 rows changed since (keys listed) |
|---|---|---|---|---|
| largest (144,316) | SQL template | 364 ms | 4 ms | 100 ms (44,587) |
| largest | EF Core query | 596 ms | 4 ms | 83 ms (44,587) |
| smallest (560) | SQL template | 3 ms | 3 ms | 6 ms (259) |
| smallest | EF Core query | 4 ms | 4 ms | 6 ms (259) |

With only Pot synced, the same benchmark showed no gain at all — correctly: the scope joins untracked tables, so the view is never
cached.

"Before" rows are from the first run of the same benchmark on the same copy; every "now" row is from one later run (warm unless
stated). The first build of a run is slower (1.4 s cold for the template) — cold buffers and plan caches, paid once.

Per-page times stay flat across the part (first / median / last = 7.4 / 6.4 / 2.0 ms for the large farm, EF), which is the property the
design is for: cost grows with the farm's rows, not with rows × pages. Before key sets, the provider `EXISTS` shapes cost 2.4 s per
page (inside `coalesce`) or grew to 724 ms by the middle page (bare) — see ADR-0030 and LES-0021/0022.

## Large sites: 500,000 rows — 2026-09-17

The reference app sites reach 200,000–500,000 rows; the Dotmim fork took 2–5 minutes per device for them. Same machine as above, PostgreSQL 18.4
on the disposable test server (`localhost:15433`, default `shared_buffers`), `--rows 500000`.

**End to end** (`dotnet run -c Release --project benchmarks/G9SyncData.Benchmarks -- --rows 500000`):

| Measurement | Before | After ADR-0034 + ADR-0035 |
|---|---|---|
| S2 snapshot pull, server engine only | 14,304 ms · 34,956 rows/s | **7,290 ms** · 68,583 rows/s |
| S3 initial sync end to end | 23,492 ms | **9,830 ms** |
| S3 phases | Planning 1,002 · Downloading 13,941 · Applying 8,454 | Planning 979 · Downloading 5,830 · **Applying 2,925** |
| S3 SQLite file after the initial sync (with WAL) | 392.3 MB | **266.7 MB** |
| S3 1% delta (5,000 rows) | 951 ms | 856 ms |
| S5 forced reconciliation of 500,000 matching rows | 1,873 ms | 1,786 ms |

Before, time per server page grew with the part (LES-0037): 144,316 rows streamed at 127 k rows/s but 500,000 at 35 k. After, the
remaining gap to the 144 k rate is buffer-cache misses on this small test server (≈300 MB of table and tracking data against 128 MB
of shared buffers), not plan shape: 6 of 250 pages took over 40 ms, against 334 before.

**The device-side apply, one factor at a time** (`-- --sqlite-apply [--rows N] [--variants A,B,…]`, report
`benchmarks/results/sqlite-apply-latest.md`): the same 500,000 Pot-shaped rows (12 columns, GUID key, two secondary indexes, the store's
capture triggers and membership table) loaded into SQLite every candidate way; WAL, `synchronous=NORMAL`, one transaction, the faster
of two runs. The WAL is checkpointed automatically at commit, so "Load" includes the copy into the database.

| Variant | Load | Rows/s | File |
|---|---|---|---|
| A. upsert, live triggers, per-row membership, **random order** | 24,032 ms | 20,806 | 188 MB |
| B. A in **key order** (how the server pages) | 12,226 ms | 40,897 | 189 MB |
| C. B with plain INSERT | 11,926 ms | 41,927 | 189 MB |
| D. C with the capture triggers **dropped** | 4,547 ms | 109,964 | 189 MB |
| E. D with secondary indexes **built after** the load | 2,423 ms | 206,371 | 186 MB |
| F. E with membership rows set-based | 2,447 ms | 204,357 | 186 MB |
| G. F with 64 rows per statement | 2,666 ms | 187,526 | 186 MB |
| H. G with a 64 MB page cache | 2,476 ms | 201,977 | 186 MB |
| I. G with 16-byte **BLOB GUID keys** | 2,211 ms | 226,138 | **143 MB** |
| J. G as `WITHOUT ROWID` | 2,744 ms | 182,221 | 200 MB |
| K. a **server-built SQLite file**, attached and copied | 1,813 ms | 275,716 | 186 MB |
| L. A with triggers dropped (random order) | 14,634 ms | 34,167 | 188 MB |
| M. B with triggers **off for the connection** (no DDL) | 4,502 ms | 111,066 | 189 MB |
| N. M with indexes built after the load — **what the store does** | 2,473 ms | 202,171 | 186 MB |

What it says: order (2×), idle triggers (2.6×) and index maintenance (1.8×) were the costs; statement batching, set-based membership
and cache size were not. A per-connection trigger switch is exactly as fast as dropping the triggers. BLOB keys would add 12% and save
23% of the file but require the app's ORM to store GUIDs as blobs; a server-built file would add 25% but needs a new protocol (both
ADR-0034, alternatives). A desktop is several times faster than a mid-range tablet: expect the device's apply of 500,000 rows in
roughly 8–15 s instead of minutes — to be confirmed on the reference fleet's oldest phone model.
