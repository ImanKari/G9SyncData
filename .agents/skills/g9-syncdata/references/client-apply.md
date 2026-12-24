# Client store: apply rules, schema evolution, storage

## Contents
- Apply rules (`G9CSqliteSyncStore.Apply.cs`)
- Schema evolution
- Storage mapping
- Apply diagnostics and options

## Apply rules (`G9CSqliteSyncStore.Apply.cs`)

Every apply is one write transaction with `applying = 1`:

- TypeScript applies a frame's rows set-based (`upsertChunk.ts`, ADR-0108); a change to the row path's upsert or metadata statement goes into
  both, and `test/setBasedApply.test.ts` compares them.
- **Dirty rows are protected**: an incoming upsert, backfill or tombstone for a row with a pending local change is
  skipped (`SkippedDirty`) — the push decides that row. Membership is still recorded.
- Upserts use `INSERT … ON CONFLICT(key) DO UPDATE`; metadata gets the server version and the subscription's bit.
- Tombstones delete the row and clear its membership.
- Move-outs clear the subscription's bit; with policy `Delete` the row is deleted only when no subscription holds it and
  it is not dirty.
- Staged pulls apply every chunk, store cursors and record which subscriptions a backfill covered in the same transaction (ADR-0103).
- The local clock advances once per applied row, so the change feed sees downloads too.
- `ReadChangeFeedAsync(table, after, limit, G9CChangeFeedKeyFilter)` narrows the feed to the keys a query of the app's own
  tables selects (`pk IN (<KeySql>)`) plus every deletion, so a projection of one site never reads another site's entries: an
  app that kept a map of one farm walked 460,000 entries of a farm opened in between to learn nothing had changed. A read that
  returns fewer than `limit` entries is complete up to the clock read before it, so the projection may move its watermark
  there. The filter is validated (one `SELECT`, named parameters, `$g9t`/`$g9a`/`$g9l` reserved).

### Large downloads (ADR-0034)

Measured on 500,000 rows: 8.45 s → 2.9 s for the apply, 392 MB → 267 MB on disk (`performance.md`).

- **Triggers skipped, not dropped.** `BeginApply` reads `sqlite_master` for triggers; if every one is a library trigger
  (`g9_{table}_{ai|au|ad|ci|cu|cd|mb}` of a model table; the kinds are ONE list, `SqliteSql.TriggerKinds` / `TRIGGER_KINDS`,
  that names, drops and recognises them, LES-0096) it switches trigger execution off for the apply's connection. `applying = 1` is
  still set: correctness never depends on the switch. `ApplyContext.Dispose` switches it back on — also after a failure.
- **App triggers win.** One foreign trigger anywhere keeps execution on for every apply (event 20110, logged once per store): the app's
  FTS or audit triggers fire for downloaded rows exactly as before. Retire Dotmim's triggers when a table moves to G9SyncData, or the
  fast path stays off (`migrate-from-dotmim.md`).
- **Indexes after the load.** For a staged pull, `SnapshotRowsByTable(plan)` sums snapshot rows per table. A table with at least
  `RebuildIndexesAfterRows` of them that has no row when the apply starts has its plain indexes dropped (event 20111, Debug);
  `EndApply` re-runs their `sqlite_master` statements before commit. Partial, descending and expression indexes come back exactly;
  UNIQUE and primary-key indexes are never dropped. A failed apply rolls the drops back with the rows.
- **Durability.** `DownloadDurability` sets `synchronous=NORMAL` around `StageChunkAsync`, `ApplyStagedPullAsync` and
  `ApplyReconcileAsync` when the journal mode is WAL and the handle is stricter, and restores the previous value.
- **Rows arrive in key order** (server pages by key). Keep it that way: random order doubled the load.

### Allocation-free apply

Upserts bind straight from the frame: `SqliteRowStatement` (`Native/G9SqliteNative.cs`) is a prepared statement with positional typed
binds (`BindInt64`, `BindDouble`, `BindText(ReadOnlySpan<byte>)`, `BindBlob`, …) that the apply loop feeds with UTF-8 spans of the
frame; GUID, date and decimal values are formatted into stack buffers (`TryFormat`), keys likewise. One upsert statement and one
row-metadata statement per table are cached in the `ApplyContext`; the dirty-row check runs only for tables that have dirty rows.
500,000 rows on the emulator: 69 MB allocated for the whole initial sync (was 508 MB), 4 GCs of each generation; reconciliation of
500,000 matching rows 0 MB (was 227 MB). `SqliteApplyValueTests` pins the stored forms. Reconciliation digests stream through a
`SqliteRowStatement` and the managed `G9CMd5` (LES-0040) and materialise only rows of mismatched buckets.

### Marking rows dirty

`MarkDirtyAsync(table, keys)` and the Dotmim import mark rows set-based: the keys go into a temporary table numbered with
`row_number()`, and each row gets `local_seq = first + n` — its own push sequence, as a captured edit would (LES-0039).

## Schema evolution

- New model columns: `ALTER TABLE … ADD COLUMN` (NOT NULL columns get a type default).
- Model hash change: triggers are recreated and pending dirty masks widened to all columns (bit positions may have moved),
  except a column added just then in a row the server sent (`subs <> 0`): it is empty only because its value has not come (ADR-0103).
- A column the server newly negotiates for a table that already has rows is **backfilled**: requested by the pulls whose
  subscriptions still lack it, and added to `synced_columns` when every subscription holding the table was covered (ADR-0103).
- Tables that exist before capture is installed have their rows **adopted** automatically (metadata only).

## Storage mapping

| Portable type | SQLite |
|---|---|
| Boolean, Int32, Int64, TimeSpan (ticks) | INTEGER |
| Double | REAL |
| Decimal | REAL (default) or TEXT |
| String, DateTimeOffset (`o`-like text) | TEXT |
| Guid | TEXT, lower-case `D` format (key column `COLLATE NOCASE`) — see below |
| DateTime | TEXT (format above) or INTEGER ticks |
| Bytes | BLOB |

### Why GUIDs stay TEXT

A GUID is 128 bits: it cannot be an SQLite INTEGER (64 bits). The compact form is a 16-byte BLOB; measured on 500,000 rows it loads
12% faster and makes the file 23% smaller than 36-character text (ADR-0034, variant I). The store keeps TEXT because the tables belong
to the app, and both sqlite-net and EF Core map `Guid` to TEXT: switching would change every entity key, every query literal and every
index of the app. The larger costs were elsewhere (key order 2×, idle triggers 2.6×, index maintenance 1.8×). BLOB keys remain an
option for a table the app declares that way; the store has no BLOB-GUID mapping today (`limitations.md`).

## Apply diagnostics and options

`G9CApplyReport.Diagnostics` (`G9CApplyDiagnostics`, ADR-0058) says how an apply ran; the engine copies it to
`G9CSyncRunResult.Changes.Diagnostics` and the store logs it as event 20112.

| Member | Meaning |
|---|---|
| `Transactions`, `TransactionsWithTriggersSkipped`, `TriggersSkipped` | whether the trigger switch engaged. `false` = the fast path was OFF for the whole apply |
| `ForeignTriggers` | the triggers the library does not own that kept it off, by name (capped) |
| `DeferredIndexes`, `LiveIndexReasons` | what was dropped and rebuilt, and per table why not (`table-not-empty` = below the growth ratio) |
| `RowsByTable`, `MsByTable`, `IndexRebuildMs`, `ElapsedMs` | where the time went |

`G9CSqliteSyncStoreOptions` added in 1.1.0:

| Option | Default | Meaning |
|---|---|---|
| `RebuildIndexesMinimumGrowth` | 1.0 | defer a table's indexes when incoming rows >= this x existing rows (ADR-0058) |
| `ApplySliceRowsMax` | 32,000 | slices double from `ApplySliceRows` up to this |
| `MaintenanceAfterRows` | 10,000 | `PRAGMA optimize` + a non-blocking WAL checkpoint after an apply this large; 0 = never |
| `MaxDecodedFrameBytes` | 64 MiB | a frame that decodes larger than this is refused rather than allocated |
| `IncarnationMarkerPath` | null (off) | restore/copy detection (ADR-0067). MUST be a path the platform does not back up or transfer |

**Guarded upsert.** An incoming row identical to the stored one writes nothing: no row, no index, no `g9_rows` update, no feed
entry, no `RowsApplied` entry. `G9CApplyReport.UnchangedRows` counts them. Consumers of the change feed see only real changes.

**Change-feed floor (ADR-0059).** `GetChangeFeedFloorAsync()` = the highest sequence the tombstone purge ever removed. A consumer
whose watermark is below it has missed deletions and must rebuild from the rows.

**Staged pulls (ADR-0060).** One stage per generation (subscription set + model); `from_cursors_json` records the cursors the plan
started from and the final slice only advances a cursor that still holds that value. `PruneStagedPullsAsync` bounds them by age and
bytes; `DiscardAllStagedPullsAsync` is the operator's reset.

**Recovery (ADR-0068).** `CheckIntegrityAsync()` (`quick_check(50)`, returns problems, never throws on a damaged file) and
`ExportPendingChangesAsync(path)` (JSON lines of every unsent row, best effort, changes nothing). `G9CSqliteException` implements
`IG9SyncLocalStoreFailure`: result codes 11/26 -> Corrupt, 13 -> DiskFull, 5/6 -> Busy.

**Events.** 20105/20106 incarnation adopted/replaced, 20107 integrity problems, 20108 pending exported, 20112 apply diagnostics,
20113 the checkpoint after an apply was blocked by a reader (skipped, not waited for), 20114 maintenance failed and was skipped,
20121 a snapshot-file table applied (mode), 20122 a staged snapshot file could not be deleted (retried at the next start).
