# Performance: method and what the numbers say

What has been measured, how, and what it does and does not prove. Update this chapter whenever a benchmark is re-run or a
performance-relevant change lands; keep old numbers only when the comparison matters.

## Contents
- Scope
- Fleet load — 2026-10-22 (1.5.7)
- How to run
- Results — 2026-09-16
- Scope benchmark (v2 visibility) — 2026-09-16
- What the numbers say
- Not yet comparable
- The scope benchmark on a copy of production data

## Scope

`benchmarks/G9SyncData.Benchmarks` runs the plan §12 spikes that a development machine can answer:

| Spike | Question | Here |
|---|---|---|
| S1 | What does capture cost writers on the server? | bulk and single-row statements with and without capture |
| S2 | How fast does the server produce snapshots and deltas? | server engine only, no transport |
| S3 | How fast does a device seed and stay current? | **desktop proxy**: real client engine, SQLite store and JSON round trip on the same machine |
| S4 | What travels on the wire? | frame bytes, base64 overhead, decode speed |
| S5 | What does a reconciliation cost? | forced reconcile of a fully matching subscription |

It does **not** measure a device (the field-phone baseline of the design, plan §12.1) or real networks (latency, WebSocket framing); those remain open
(`limitations.md`). Concurrency - a whole fleet and office writers at once - is measured by the fleet test below.

## Fleet load — 2026-10-22 (1.5.7)

`Load/FleetLoadTests` with `G9SYNC_LOAD_DEVICES=1000`, same machine as below, PostgreSQL 18.6 in Docker, server with its production
admission limits (48 / 32 / 16). Every device is a real engine with its own SQLite file; each first-syncs a 1,001-pot site, edits its
own pot, inserts one, and edits the one pot EVERYBODY edits, while an office writer updates other pots without pause; all push at
once, then all pull. Checked: exact convergence, no lost edit, one winner on the shared pot, every loser kept as a refusal.

| Run | Devices | First syncs (all at once) | Pushes (all at once) | Final pulls | End to end |
|---|---|---|---|---|---|
| in memory (JSON round trips) | 1000 | 3.7 s | 23.7 s, 2,490 office writes meanwhile | 6.1 s | 78 s (16 s of it creating 1000 SQLite files) |
| real SignalR, MessagePack, loopback | 500 | 2.5 s | 10.6 s | 2.2 s | 35 s |

The pushes are the long phase because every one of them edits the same pot: they serialize on that row's lock (ADR-0075), ~24 ms
each. Pushes of disjoint rows do not wait for each other. Before 1.5.7 the same test found lost updates on that row (LES-0073).

## How to run

```powershell
dotnet run -c Release --project benchmarks/G9SyncData.Benchmarks            # 144,316 rows (the reference app's largest site)
dotnet run -c Release --project benchmarks/G9SyncData.Benchmarks -- --rows 20000
```
Needs a disposable PostgreSQL (`G9SYNC_BENCH_PG`, default `localhost:15433`); it creates and drops `g9bench_*`. Results go
to the console and `benchmarks/results/latest.md`. The data set is one site with every row in scope: a 12-column pot table
(GUID key, text, integers, numeric, doubles, timestamp, nullable note).

A large reconciliation (ADR-0083): `-- --reconcile --label <name>` (.NET, `benchmarks/results/reconcile-<name>.md`) and
`G9SYNC_RECONCILE_BENCH=1 npx vitest run --config vitest.interop.config.ts test/interop/reconcileBench.test.ts` (TS). Before/after:
a `git worktree` of the old commit with the two benchmark files copied in; ⛔ its `node_modules` junctions point INTO this
checkout - `rmdir` them (removes the link only) before deleting the worktree. Vacuum after a bulk version change, or the
server's first read pays 300k dead tuples; on a shared machine run each side more than once (2-3× spread seen).

## Results — 2026-09-16

Environment: Intel Core (family 6 model 183), 24 logical cores, Windows 11 26200, .NET 10.0.12, PostgreSQL 18.4 on the same
machine over loopback. 144,316 rows.

| Spike | Measurement | Result |
|---|---|---|
| S1 | Bulk `INSERT … SELECT` of 144,316 rows | 812 ms plain → 2,004 ms captured (**+147%**) |
| S1 | Bulk `UPDATE` of every row | 1,045 ms → 2,782 ms (**+166%**) |
| S1 | 2,000 single-row `UPDATE` transactions | 345 ms → 490 ms (+42%, **0.072 ms per statement**) |
| S1 | Tracking table size vs base table | 34.0 MB vs 47.7 MB |
| S2 | `PlanPull` with exact counts | 69 ms |
| S2 | Snapshot pull, server engine | 1,939 ms · **74,447 rows/s** · 73 chunks |
| S2 | 1% delta (1,443 rows): plan + pull | 219 ms (pull 74 ms) |
| S4 | Frame bytes, Brotli | 6.5 MB · **47 B/row** |
| S4 | Same frames on the JSON hub protocol | 8.6 MB (+33%, base64) |
| S4 | Frame decode, every value boxed | 125 ms · 1.15 M rows/s |
| S3 | Initial sync end to end | **4.8 s** · 30,084 rows/s — Connecting 49 · Planning 143 · Downloading 1,901 · Applying 2,667 ms |
| S3 | SQLite file after the initial sync | 115.6 MB |
| S3 | 1% delta sync | 402 ms — Planning 140 · Downloading 84 · Applying 159 |
| S3 | Push of 1,443 local edits, then pull | 574 ms — Pushing 312 · Planning 32 · Downloading 95 · Applying 115 |
| S3 | No-op sync | 176 ms — Planning 129 · Downloading 41 |
| S5 | Forced reconciliation of 144,316 matching rows | 712 ms — Reconciling 536 |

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

## What the numbers say

1. **Capture is paid by writers, mostly on bulk statements.** Every affected row writes a tracking row (xid, version,
   mask) in the same statement, so large server-side batch statements on synced tables take about 2.5× as long.
   Interactive single-row edits pay a fixed ~0.07 ms. Server batch jobs (imports, mass status changes) should expect this;
   a logical-decoding provider would move the cost out of the write path (ADR-0007 consequence).
2. **Tracking storage is substantial for narrow tables** (~70% of this 12-column table): key, `xid8`, version, flags,
   origin, timestamp and mask per row, plus two indexes. Tombstone cleanup bounds deleted rows only.
3. **The server is not the bottleneck.** A 144k-row snapshot streams at ~74k rows/s at 47 bytes/row; decoding is an order
   of magnitude faster than production.
4. **On the client, SQLite apply dominates** the initial sync (2.7 s of 4.8 s here; 4.1 s of 10.3 s on the emulator). On a low-end
   device this share grows; the device suite measures apply and download separately. MessagePack and layout 2 frames cut the bytes of
   a 500,000-row download from 30.7 MB (JSON) to 20.6 MB (ADR-0039, ADR-0040).
5. **Steady state is cheap**: a 1% delta in 0.4 s, 1,443 pushed rows in 0.3 s, a no-op sync in 0.18 s.
6. **Planning is the first optimisation candidate**: ~130 ms of every no-op or small sync is planning (exact counts per
   part, token, staging). Options: skip counts for delta parts, or skip planning when Hello reports no change.
7. **Reconciliation is affordable as a safety net**: half a second for 144k matching rows, both digests included.

## Not yet comparable

There is no Dotmim baseline on the same data and machine yet (plan §12.1 B1–B4). The meaningful comparison is on the
device, where the Dotmim fork's `GC.Collect` and per-row object graphs were measured to freeze a field phone.

## The scope benchmark on a copy of production data

The scope benchmark (`--scopes`, `performance.md`) needs real data shapes, and the engine installs triggers, so it runs
on a **copy**, never on `app_production` itself. Only the columns the benchmark reads are copied; the source is only read:

```bash
P="psql -h localhost -U <user>"        # PGPASSWORD from the environment, never written to a file
$P -d postgres -c "create database g9bench_scope"
$P -d g9bench_scope -c 'create schema farm;
  create table farm."Field" ("Id" uuid primary key, "FarmId" uuid not null);
  create table farm."Block" ("Id" uuid primary key, "FieldId" uuid not null);
  create table farm."Ridge" ("Id" uuid primary key, "BlockId" uuid not null);
  create table farm."Pot" ("Id" uuid primary key, "RidgeId" uuid not null, "Index" integer not null, "VarietyId" uuid null,
    "Gender" integer not null, "SerialNumber" varchar null, "CreatedTime" timestamp not null, "UpdatedTime" timestamp null);'
$P -d app_production -c 'COPY (SELECT "Id","FarmId" FROM "Operation"."Field") TO STDOUT' | $P -d g9bench_scope -c 'COPY farm."Field" FROM STDIN'
# … the same for Block ("Id","FieldId"), Ridge ("Id","BlockId") and Pot (the eight columns above)
$P -d g9bench_scope -c 'create index on farm."Pot" ("RidgeId")' -c 'create index on farm."Ridge" ("BlockId")' \
   -c 'create index on farm."Block" ("FieldId")' -c 'create index on farm."Field" ("FarmId")' -c 'analyze'
```
1.28 M pots copy in about 4 seconds. `pg_dump -t` does not work for this (LES-0025). The benchmark refuses any database whose
name does not start with `g9bench`. Drop the copy when done.
