# Performance: device measurements

Dated measurements on emulators and phones. The method: `performance.md`.

## Contents
- Client store A/B: Microsoft.Data.Sqlite (0.1.0) vs SQLitePCL.raw (v2) — 2026-09-16
- Android emulator — 2026-09-17
- Snapshot files on the emulator — 2026-10-12 (ADR-0072)
- Snapshot files on real devices — 2026-10-12 (ADR-0072)
- SQLite apply experiments — 2026-09-20
- Large reconciliation — 2026-12-03 (ADR-0083)
- Moving out after a hand-over — 2026-12-04 (ADR-0084)
- Orphans on an interpreter — 2026-12-04 (ADR-0086)

## Client store A/B: Microsoft.Data.Sqlite (0.1.0) vs SQLitePCL.raw (v2) — 2026-09-16

Same benchmark, same machine, same PostgreSQL (18.1 in Docker, loopback), same session: the 0.1.0 commit (`git archive HEAD`)
and the working tree, interleaved A-B-A-B, 144,316 rows. Only the client store's data layer differs on the device side
(ADR-0032); the server side also differs (v2 key sets), so compare the **Applying** and **Reconciling** phases, not the totals.

| Measurement | 0.1.0, Microsoft.Data.Sqlite | v2, first raw layer | v2, bindings cached per statement |
|---|---|---|---|
| Initial sync — Applying | 2,507 / 2,518 ms | 2,563 / 2,560 ms (+2%) | **2,428 / 2,392 ms (−4%)** |
| 1% delta — Applying | 128 / 123 ms | 129 / 134 ms | 131 / 126 ms |
| Push 1% + pull — Applying | 92 / 84 ms | 86 / 84 ms | 89 / 82 ms |
| Forced reconciliation — Reconciling | 482 / 480 ms | 453 / 455 ms | 459 / 471 ms |
| SQLite file after initial sync | 115.7 MB | 115.7 MB | 115.7 MB |

The first raw layer resolved every parameter by NAME on every execution (a native call and a managed string per value, ~1.7 M
strings for this apply); resolving names once per compiled statement turned +2% into −4%. Delta and push applies are within noise.

Server-side differences visible in the same runs (not caused by the store): the snapshot pull is faster with key sets
(1,215–1,272 ms vs 1,719–1,765 ms), while initial-sync **planning** rose from 23 ms to ~210 ms because the key set is built during
planning (ADR-0030); delta planning is unchanged (7 ms).

NativeAOT: the sample client (`samples/G9SyncData.Samples.AotClient`, published `-r win-x64`) syncs 50,000 rows from the sample
server in 1,423 ms (~63 k rows/s end to end over SignalR on loopback) on the raw layer; a second run with nothing to do takes 11 ms.

## Android emulator — 2026-09-17

Measured with the opt-in Android suite (`testing-android.md`, ADR-0044): Google `sdk_gphone64_x86_64`, Android 16 (API 36), x86_64, 4 cores,
2,976 MB RAM, .NET 10.0.12 Release (profiled AOT, partial trimming — the reference app's settings), SQLite 3.53.4, SQLitePCLRaw 3.0.5. The emulator
runs on the development machine's CPU, next to the harness server: relative costs are meaningful, absolute times are optimistic, and the
server's CPU is contended by the emulator. A run on the reference fleet's oldest phone model is still owed. Result files: `benchmarks/results/android-*-latest.md`.

**A 500,000-pot site** (field-app-shaped Ridge + Pot, 1,000 pots per ridge, another 10,000-pot site on the server) over SignalR, MessagePack,
frame layout 2 — every step is a cold process, and after every step the device's pots equal the server's:

| Step | Sync | Rows down / up | Bytes down / up | Device CPU | Allocated | Peak RSS | UI max gap | Phases |
|---|---|---|---|---|---|---|---|---|
| initial | 10.3 s | 500,500 / 0 | 20.6 MB / 3 KB | 5.0 s | 37 MB | 207 MB | 17 ms | Connecting 646 · Planning 1,009 · Downloading 4,559 · Applying 4,123 |
| no-op | 587 ms | 0 / 0 | 36 KB / 29 KB | 596 ms | 0 MB | 185 MB | 17 ms | Connecting 432 · Planning 77 · Downloading 49 · Applying 20 |
| 1% delta | 918 ms | 5,000 / 0 | 189 KB / 3 KB | 803 ms | 0 MB | 191 MB | 17 ms | Downloading 75 · Applying 327 |
| 5,000 edited pots | 1.8 s | 5,000 / 5,000 | 405 KB / 227 KB | 1.0 s | 13 MB | 203 MB | 17 ms | Pushing 1,172 · Downloading 59 · Applying 99 |
| forced reconciliation | 2.0 s | 0 / 0 | 4 KB / 9 KB | 1.3 s | 0 MB | 187 MB | 17 ms | Reconciling 1,555 |

Device database 273 MB. A warm no-op sync in the same process: 22 ms (7 ms CPU). The UI thread never missed more than one frame
(17 ms). The same site at 200,000 pots syncs in 4.3 s (8.6 MB, 19 MB allocated).

**Before this session's device work** the 500,000-pot initial sync allocated 508 MB and reconciliation took 3.6 s with 227 MB
allocated (ADR-0045).

**Hub protocol** (500,000 pots, frame layout 1, alternating runs; ADR-0039):

| | JSON | MessagePack |
|---|---|---|
| Initial: bytes down | 30.7 MB | 23.1 MB |
| Initial: sync / device CPU / allocated | 7.6–8.2 s / 4.8–5.0 s / 69 MB | 8.0–8.3 s / 4.8–4.9 s / 37 MB |
| Cold `Connecting` | 280–470 ms | 350–650 ms |
| Warm no-op (median of 10) | 25 ms | 19 ms |

**Frame layout** (500,000 pots, MessagePack, alternating runs; ADR-0040):

| | Layout 1 | Layout 2 |
|---|---|---|
| Initial: bytes down | 23.1 MB | 20.6 MB |
| Initial: sync (2 runs) | 10.8 / 9.4 s | 10.1 / 10.3 s |
| Harness server CPU | 4.7–4.8 s | 5.2–5.3 s |
| 1% delta: bytes down | 209 KB | 189 KB |

**Frame codecs on the device** (500,000 field-app-shaped pots in 250 pages; the device pays decompression; ADR-0043, ADR-0041):

| Codec | Bytes | Device decompress | Server compress (desktop) |
|---|---|---|---|
| G9RowBatch layout 1, Brotli q4 | 18.25 MB | 78 ms | 794 ms (incl. frame build) |
| G9RowBatch layout 2, Brotli q4 | 15.46 MB | 263 ms | 773 ms |
| G9RowBatch layout 2, Brotli q5 | 14.71 MB | 260 ms | 1,225 ms |
| Brotli q5 / Zstandard 3 / Zstandard 9 (layout 1 bodies) | 17.41 / 18.68 / 18.39 MB | 93 / 82 / 68 ms | 798 / 279 / 822 ms |
| server-built SQLite file, Brotli q4 window 24 | 22.31 MB | 172 ms | 1,079 ms |

**SQLite apply on the device** (the `--sqlite-apply` variants, 500,000 rows): the store's path (N) loads in 3.0 s against 10.4 s for the
naive apply (A); a server-built file attached and copied (K) in 1.3 s (rejected in ADR-0041, built since as ADR-0072); BLOB GUID keys (I) in 2.4 s.

**Reconciliation hash** (1,000,000 rows, `md5(key)` + `md5(key:version)` each): platform MD5 3,013 ms, managed `G9CMd5` 902 ms (LES-0040).

## Snapshot files on the emulator — 2026-10-12 (ADR-0072)

The same rig as above (`A_large_first_download_as_a_snapshot_file…`, `testing.md`); one server with
`UseSnapshotFiles()`, the site's first download as rows (the device declines files) and as a file, alternating three
times, medians. Every run is a cold app start into a new database; every database equals the server.
Files: `benchmarks/results/android-snapshot-file-{200000,500000}-latest.md`.

| First download | Rows | File, reused | File while the server builds it |
|---|---|---|---|
| 200,000 pots: sync / device CPU | 6.4 s / 3.2 s | 3.6 s / 2.3 s | 5.5 s / 2.2 s |
| 500,000 pots: sync / device CPU | 16.9 s / 7.1 s | 11.4 s / 4.2 s | 15.2 s / 5.4 s |
| 500,000 pots: bytes down | 20.6 MB | 30.1 MB | 30.1 MB |
| 500,000 pots: apply (copy · rest of the transaction) | 0 · 6.5-13.0 s | 0.9-1.3 · 7.4-8.0 s | 0.9 · 3.7 s |

- **Noise.** Single emulator runs differed by up to 6× (one row run: 39.5 s of CPU; the next: 6.7 s) - compare medians.
- **Where a file's apply goes.** The page copy of 500,000 pots takes ~1 s; most of the rest is the commit writing
  ~250 MB into the WAL and folding it into the database. A partition file (T2) would avoid that write; it is not built.
- **Bytes.** The file holds the device's storage form (GUIDs as text) and its index pages: ×1.5 of the frames here,
  ×2.3 on the synthetic field-app shape (`benchmarks/results/snapshot-file-codec-latest.md`, which also measures the layouts and codecs).
- **On Lynx** (the real Lynx 4.1 / PrimJS runtime on the same emulator, the TypeScript store over G9LynxControls'
  SQLite module, the snapshot-file methods of `G9SyncDataLynxModule` as packed; `js/apps/lynx-android-host`):

  | Interop scenario step (MessagePack) | Rows: download · apply | Snapshot file: download · apply |
  |---|---|---|
  | client a, first download of 2 × 25,000 pots | 0.5 s · 13.6 s | 0.9 s · 0.6 s |
  | client b, first download of 25,000 pots | 0.5 s · 6.4 s | 0.3 s · 0.4 s |
  | the whole scenario (push, poke, reconcile, unsubscribe included) | 38.3 s | 20.3 s |

  The row path's apply runs at ~3,700 rows/s there - ~2 minutes for a 450,000-row farm on this emulator, more on a
  phone; the file path's at ~80,000 rows/s.
- **The server** builds a 500,000-pot file in ~6.5 s on the development machine (11 s of CPU across cores; the first
  device waits for it in `Downloading`: 8.6 s against ~2.1 s for a reused file); a reuse costs the server ~0.4 s of CPU.

## Snapshot files on real devices — 2026-10-12 (ADR-0072)

The first measurements on phones and tablets rather than the emulator. Results:
`benchmarks/results/devices/samsung-sm-x115/` (the whole .NET device suite, 8/8 PASS, 84 on-device unit tests) and
`benchmarks/results/devices/lynx-real-devices-2026-10-12.md` (the Lynx hosts) and `benchmarks/results/devices/doogee-s96pro/`
(a real farm on the field phone).

| Real devices, 2026-10-12 | Rows | Snapshot file |
|---|---|---|
| Samsung Galaxy Tab A9 (MT8781), .NET client, 500,000 pots: sync / device CPU (medians of 3) | 21.8 s / 22.1 s | 8.9 s / 11.2 s |
| the same, 200,000 pots | 9.4 s / 9.8 s | 4.7 s / 5.7 s |
| the same tablet, Lynx (TypeScript client), apply of 50,000 pots | 28.4 s | 1.3 s |
| iPhone 12 Pro Max, Lynx 4.0.3 (JavaScriptCore), apply of 50,000 pots | 6.9 s | 0.3 s |
| DOOGEE S96Pro, .NET client, a production farm's farm-site download (449,758 rows): sync / device CPU (medians of 3) | 19.2 s / 17.5 s | 9.6 s / 7.9 s |
| the same phone and farm, Lynx 4.1 (PrimJS): whole run / apply | 351 s / 349 s | 12.2 s / 7.4 s |

- **Samsung Galaxy Tab A9** (SM-X115: MediaTek MT8781, 8 cores, 3.6 GB, Android 16). The .NET file path at 500,000
  pots: apply 5.1 s (copy 3.5 s) against 16.0 s for rows; the three runs of each path within 4 %. The UI thread
  never stalled longer than 50 ms on either path.
- **On Lynx** the tablet pays 28.4 s for 50,000 pots as rows - a 450,000-row farm would be ~4 minutes of apply - and
  1.3 s as a file.
- **iPhone 12 Pro Max**, iOS 26.6.1, Lynx 4.0.3 on JavaScriptCore: 6.9 s as rows, 0.3 s as a file; the server was
  reached over the internet, so its download times include that round trip.
- **DOOGEE S96Pro** (Android 10 / API 29, arm64, 8 cores, 7.7 GB) with a **real farm**, not synthetic pots:
  `AndroidFarmReplayTests` loads a production farm's farm-site rows from a device database of the farm (`G9SYNC_FARM_DB`; the
  data never enters the repository) - Ridge 4,465, Pot 142,214, current Placement 141,626, Tree 141,626, Graft 19,827,
  with the reference app's mirror-entity columns. The live server held 449,511 rows for the same farm that day, and the
  subscription's other three tables (CorruptTag and the attribute values) hold none for it: this IS the farm's scale.

  | DOOGEE S96Pro, a production farm (449,758 rows) | Rows | Snapshot file, reused | File while the server builds it |
  |---|---|---|---|
  | .NET: sync (median of 3) | 19.2 s | 9.6 s | 16.8 s |
  | .NET: device CPU | 17.5 s | 7.9 s | 9.8 s |
  | .NET: apply (file: copy · rest of the transaction) | 15.1-15.8 s | 5.0-5.8 s (2.2-2.3 · 2.6-3.5) | 6.0 s |
  | .NET: peak RSS · UI thread's longest gap | 234-237 MB · 17 ms | 225-248 MB · 33 ms | 252 MB · 33 ms |
  | Lynx 4.1 (PrimJS): download · apply · the page's whole run | 2.0 · 348.7 · 351.3 s | 4.3 · 7.1-7.7 · 11.9-12.5 s | 10.4 · 7.6 · 18.6 s |
  | Bytes down · database on the device | 18.2 MB · 214 MB | 29.0 MB (149 segments) · 192 MB | the same |

  The battery stayed within 33.3-34.7 °C over both suites. Every database equalled the server, table by table.
  On Lynx the row path is the known per-statement bridge cost at farm scale - almost six minutes on this phone -
  and the file removes it. The file is ×1.6 the rows on the wire: on a link slower than ~9 Mbit/s the .NET client's
  row path would finish first (the file still costs half the CPU); for Lynx the file wins on any link.
- Still owed: the reference fleet's oldest phone model.

## SQLite apply experiments — 2026-09-20

Rig: `benchmarks/experiments/SqliteApplyExperiment` (raw SQLitePCL, no library code - it measures what SQLite can do, so the store's
design can be judged against it). Full tables: `benchmarks/results/sqlite-apply-experiments-2026-09.md`. Desktop, SQLite 3.53.4,
500,000 rows, best of 2.

| Finding | Numbers | What was done with it |
|---|---|---|
| The fast path is worth 5.3x | 2.3 s with triggers off and indexes deferred; 12.5 s with neither; triggers alone 1.36x, live indexes alone 2.06x | made VISIBLE: `G9CApplyDiagnostics`, event 20112 (ADR-0058) |
| `g9_rows` metadata is 37% of a first load | 1.47 s data only, 0.90 s metadata only, 2.34 s both | kept: a set-based metadata write saved 16% and cost the per-row version that conflict detection reads |
| Deferral on a NON-empty table loses below 1:1 growth | up to 2x slower at a 10-30% growth ratio | `RebuildIndexesMinimumGrowth = 1.0` (ADR-0058, LES-0043) |
| Integer surrogate keys for `g9_rows` | 1.27x SLOWER | rejected |
| `WITHOUT ROWID` for `g9_rows` (current) against rowid + index | current is 5% faster | kept |
| Identical rows re-sent in a delta | a guarded upsert skips the row write, the index writes and the feed entry | shipped (ADR-0058) |

## Large reconciliation — 2026-12-03 (ADR-0083)

300k rows, versions changed on the server with the values unchanged, forced reconcile. Full tables:
`benchmarks/results/reconcile-before.md` and `benchmarks/results/reconcile-after.md` (.NET, `--reconcile`),
`benchmarks/results/reconcile-typescript.md` (Node, interop).

- **TypeScript, every version changed:** 1.5.24 repaired three 99k-row subscriptions key by key, 27-34 s, 752 driver calls,
  741,259 statements; 1.5.25 hands over, 5.6-18.6 s on a shared machine, 298 calls, 347 statements. On a device the statements
  are the cost: a 449,758-row farm applied in 348.7 s as rows on Lynx against 7.1-7.7 s as a snapshot file (the farm replay above).
- **.NET in process, every version changed:** 8.4 s before, 8.9 s after - no bridge, so a row path and a download cost the same
  there; the hand-over is for devices.
- **1 % changed:** the same path before and after (1 % scattered mismatches every bucket, so every key is listed); the TS
  digest itself is one aggregate (0.24 s per 300k rows once cached; the first digest after the upgrade fills the cache, ~2.5 s).

## Moving out after a hand-over — 2026-12-04 (ADR-0084)

`benchmarks/results/moveout-merge.md` (Node, `test/moveOutBench.test.ts`): 30,000 rows with a merge-column table in the model.
1.5.25 swept 30,000 rows in 462.7 s with 210,024 driver calls (~8 min of bridge calls at 2.3 ms on a phone - the field's "99 %");
1.5.26 in 0.5 s with 48 calls. 30,000 reconciliation move-outs: 464.9 s / 210,012 calls before, 0.4 s / 38 calls after.
A device from **another environment** (`benchmarks/results/reconcile-typescript.md`, interop, 297k rows, new epoch, 10 % gone): no digest or key
listing any more and 30,037 statements → 400; wall time 15-40 s before and 13-29 s after on a loaded shared machine (alternating
runs; the time there is noise, the statements are what a bridge pays).

## Orphans on an interpreter — 2026-12-04 (ADR-0086)

`benchmarks/results/orphan-reconcile.md` (Node without JIT, 150k rows, 30k removed on the server without a trace; medians of 3
alternating runs, 1.5.27 → 1.5.28). First digest after a file download 5.8 → 0.7 s (the file carries the hashes); 30k orphans with no
cached hash 8.6 → 6.5 s (fill 9 µs a row, was 17); with the cache warm 3.5 → 3.2 s, 152 → 128 driver calls, 241k → 156k rows read;
first download 3.4 → 4.2 s (the server hashes every row, ~10 B a row more). Left: listing 1.1 s (server, 25 ms a 5,000-key page), local
read 0.5 s, apply 1.1-2.1 s, mostly the commit of pages the random keys spread over.

