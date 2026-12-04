# Snapshot files on the device: SQLite store and Lynx

How the device stages, checks and copies a snapshot file (ADR-0072). The wire and the server: `snapshot-files.md`.

## The SQLite store (G9CSqliteSyncStore.SnapshotFiles.cs)

A large first download can arrive as a SQLite file the server built with THIS store's DDL (the store describes its tables
in the pull request: columns, key, storage forms, its own indexes). The store stages it and copies it table by table in
SQL, inside the ordinary apply transaction.

**The file.** `PRAGMA application_id` = `0x47395346` ("G9SF"), `user_version` = the format (1). Per table: the device's
table exactly (same columns, declared types, collations, NOT NULL, defaults; rows in the server's key order) with the
device's own indexes, and `g9snap_ver_<server table id> (rid INTEGER PRIMARY KEY, ver INTEGER NOT NULL, bkt INTEGER NOT NULL, rh INTEGER NOT NULL)`: the server
version of each row by its rowid in the data table, and since 1.5.28 its reconciliation bucket × 256 + cell and row hash (ADR-0086;
a file without them is read as before). No triggers, no foreign keys, no `g9_*` tables.

**Staging** (`StageFileSegment`). A segment is decompressed, checked (length, SHA-256) and only then written at its offset
(`RandomAccess`; on Lynx the sink does it natively). Durable at checkpoints only - every `SnapshotFileCheckpointBytes`
(8 MiB) and at the last segment: the file is flushed first, then one transaction records the `g9_stage` resume row and
`g9_stage_files.segments_done`. Files live in `SnapshotFileDirectory` (default `<database>.g9files`) as
`<run id>-<file id>.sqlite`; the start-up sweep deletes only such names (and their `-journal`/`-wal`/`-shm`) that no
stage refers to, so the directory may be shared with anything, the database included.

**Verification before ATTACH.** Every segment arrived, the size is the manifest's, the header is SQLite's and the
application id is "G9SF". Anything else is `G9S-FILE-CORRUPT` and the engine falls back to rows for that run.

**The apply, per table** (event 20121 says which mode):

| Mode | When | What |
|---|---|---|
| `copy` | the local table is empty, nothing protected, and its columns are the file's in the same order | `INSERT INTO main.T SELECT * FROM g9snapN.T` - SQLite's transfer optimisation copies the table and every index b-tree page by page. Local indexes the file cannot supply (another column list, collation, uniqueness, a partial index) are dropped first and rebuilt at the end of the apply, like deferred indexes |
| `columns` | empty and unprotected, but the column lists differ (a column the server does not send) | the same copy with an explicit column list |
| `append` | the table holds rows, none of them shares a key with the file and none is protected - a second site's first load into the table the first one filled | `INSERT INTO main.T (cols) SELECT cols FROM g9snapN.T ORDER BY key` and the same numbering as `copy`: every row is new, so no per-row diff. 232,005 rows took 12.4 s as a merge on an emulator (the reference app, 2026-10-16) - the diff, not the write, was the cost |
| `merge` | the table holds some of the file's rows, or has protected rows | set-based per-row rules: protected rows (dirty, command rows, changed after the stage began) are not written but gain membership; identical rows keep their feed position (ADR-0058); everything else is upserted and numbered |

`g9_rows` follows in ONE statement per table from the version table, each written row numbered on the clock in rowid
(= arrival) order - the numbering the row path gives the same rows. The TypeScript store copies `bkt`/`rh` into its hash cache
(`rh_ver` = the version) when the file has them, in both modes, so the first digest after a file hashes nothing (ADR-0086). `last_reconcile_utc` of the subscription is the
file's snapshot time. `G9CApplyDiagnostics.SnapshotFiles`, `FileRows`, `FileCopyMs` and `FileTables` ("Pot":
"copy", or "copy+append" across two files) say what happened.

| Option (`G9CSqliteSyncStoreOptions`) | Default | Meaning |
|---|---|---|
| `AcceptSnapshotFiles` | true | offer files; a server without them ignores the offer |
| `SnapshotFileMinRows` | 0 (the server's threshold, 20,000 by default) | the smallest subscription this device wants as a file |
| `SnapshotFileMaxBytes` | 2 GiB | the largest file (uncompressed) this device accepts |
| `SnapshotFileDirectory` | `<database>.g9files` | where segments are staged until the apply copies them |
| `SnapshotFileCheckpointBytes` | 8 MiB | durability interval while a file downloads |

## Snapshot files on Lynx (ADR-0072)

A site's first download can arrive as a SQLite file (`G9DtSyncChunk.file` segments on the ordinary Pull stream). The
store never holds the file: each segment goes from the transport to the app's `G9SnapshotFileSink` - on Lynx
`lynxSnapshotFileSink(databasePath)` of `@g9tm/syncdata-lynx` - and the native module decompresses it, checks its SHA-256
and writes it at its offset, off the JS thread. Only the compressed segment (≤ ~1 MiB) crosses the bridge, once; the
20-40 MB file never exists in PrimJS memory (LES-0050's failure mode). The store then copies the file's tables in SQL
through the app's driver: `ATTACH`, one `INSERT … SELECT` per table, one set-based `g9_rows` statement, `DETACH` - a
handful of bridge calls instead of one per 1,500 statements.

- `lynxSnapshotFileSink()` answers **null** when the platform cannot take files (no module, a module older than 1.2.2,
  no Brotli decoder): pass it straight to `snapshotFiles`, and the device asks for rows as before.
- Staging directory: `<the platform's cache directory>/g9sync-files/<database name>-<hash of its path>`, one per database
  (`capabilities().cacheDirectory`: Android `Context.cacheDir`, iOS Caches, the user's cache folder on Lynxtron). The
  store's sweep deletes only names it writes (`<32 hex>-<file id>.sqlite` and SQLite's companions of them).
- Native: Android `G9SnapshotFileCore.kt` on its own daemon thread; iOS `G9SyncDataSnapshotFileCore.m` (POSIX I/O,
  `F_FULLFSYNC` at checkpoints, CommonCrypto SHA-256) on its own serial queue; Lynxtron `node:fs/promises`. The proof
  status of each is in `js/packages/lynx/Native-Validation-Pending.md` (N-SD-07: proven on a Samsung tablet and an iPhone).
- Measured in the real Lynx runtime (`js/apps/lynx-android-host`, `js/apps/lynx-ios-host`, `--files both`): a client's
  first download of 2 × 25,000 pots applied as files against rows in 0.6 s vs 13.6 s (emulator), 1.3 s vs 28.4 s
  (Samsung Galaxy Tab A9) and 0.3 s vs 6.9 s (iPhone 12 Pro Max).
- The driver must allow `ATTACH` outside a transaction (G9LynxControls' native driver does; the staged file is attached
  by its path before the apply transaction and detached after it) and SQLite ≥ 3.25 for `row_number()` (androidx
  bundled 3.53, every iOS ≥ 15).
