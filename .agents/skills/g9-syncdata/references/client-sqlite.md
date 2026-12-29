# Client store: SQLite setup, objects, capture

`G9CSqliteSyncStore` (`src/G9SyncData.Client.Sqlite`) implements `IG9SyncClientStore` inside the app's own SQLite file.
The app keeps reading and writing its tables normally; triggers capture its edits, and the library's own writes are
never captured.

## Contents
- Setup
- Objects it creates
- Capture triggers
- Command outbox (`G9CSqliteSyncStore.Commands.cs`, ADR-0025)
- Revocation (`G9CSqliteSyncStore.Revocation.cs`, ADR-0026)
- Retiring tables and subscriptions outside the model (ADR-0088)

## Setup

```csharp
services.AddG9SyncDataClient(model).UseSqlite(o => o.DatabasePath = path);
```
The package references **`SQLitePCLRaw.core` only** (≥ 2.1.13; 2.x and 3.x both work, ADR-0032) — no Microsoft.Data.Sqlite. The app
references the native SQLite it wants (e.g. `SQLitePCLRaw.bundle_e_sqlite3`, or what sqlite-net already brings) and **initialises the
provider once before the store's first connection**: `SQLitePCL.Batteries_V2.Init()`. Without it the first store call throws an
`InvalidOperationException` that says so. SQL errors surface as `G9CSqliteException` (`SqliteErrorCode`, `SqliteExtendedErrorCode`).

### Data access (`Native/G9SqliteNative.cs`)

Internal types named like the Microsoft.Data.Sqlite members the store used (`SqliteConnection`, `SqliteCommand`, …), over
`SQLitePCL.raw`. Their contract is pinned by `tests/G9SyncData.Tests/Client/SqliteNativeTests.cs`:

| Behaviour | Why the store needs it |
|---|---|
| Each statement of a multi-statement command compiles when execution reaches it | schema scripts create a table and then use it (LES-0033) |
| A disposed reader runs the command's remaining statements | side effects never depend on whether rows were read |
| Statements are prepared once per command and rebound per execution | the apply loop runs one command per row |
| Values bind by runtime type: GUID → `D` text, decimal → text, DateTime → `yyyy-MM-dd HH:mm:ss.FFFFFFF`, bool → 0/1 | the formats the v1 store wrote |
| A missing parameter throws | a typo is never a silent NULL |
| Pools per connection string; `ClearPool` closes idle handles and handles in use when returned; no clear-all | LES-0030, LES-0033 |
| A pooled handle is rolled back before reuse; `BeginNestedTransaction` = SAVEPOINT inside an owner's transaction | commands on the app's connection |
| Keywords: `Data Source`/`Filename`, `Mode`, `Cache`, `Pooling`, `Default Timeout`, `Foreign Keys`; `Password` and `:memory:` refused | |
| `TrySetTriggersEnabled` switches trigger execution for ONE handle (`SQLITE_DBCONFIG_ENABLE_TRIGGER`), recompiling its statements; never on a borrowed handle; the pool closes a handle returned with triggers off | the apply fast path (ADR-0034) |

### Commands on the app's own connection

```csharp
// sqlite-net: the command and the app's own writes commit (or roll back) together
await db.RunInTransactionAsync(conn =>
    store.EnqueueCommand(conn.Handle, new G9CCommandRequest { Name = "move-tree", Payload = json }, () =>
    {
        conn.Update(tree);              // the command's local effect: not uploaded as a row change, protected until settled
        conn.Insert(historyEntry);
    }));
```
- Inside a transaction the command is a SAVEPOINT of it; outside one it is its own `BEGIN IMMEDIATE`. Writes on the connection
  outside `applyLocally` are ordinary captured changes.
- The handle must be open on the store's database file (refused otherwise). The store's write lock is not taken.
- The **app connection's** busy timeout applies while a sync is writing: set it (sqlite-net `BusyTimeout`) to at least a few
  seconds, or expect `G9CSqliteException` with `SqliteErrorCode` 5 and nothing recorded.
- Resolve the store as `G9CSqliteSyncStore` from DI (`UseSqlite` registers it) after `engine.InitializeAsync()`.

| Option | Default | Notes |
|---|---|---|
| `DatabasePath` / `ConnectionString` | — | one of them |
| `DateTimeStorage` / `DateTimeFormat` | `Text` / `yyyy-MM-dd'T'HH:mm:ss.fffffff` | or `Ticks` (INTEGER) |
| `DecimalStorage` | `Real` | or `Text` (exact) |
| `BusyTimeoutMilliseconds` | 30 000 | app writes on other connections wait, not fail |
| `UseWriteAheadLog` | true | |
| `MaxChangedKeysPerTable` | 5 000 | cap of keys reported in `RowsApplied` per table |
| `SkipTriggersDuringApply` | true | trigger execution off on the store's connection during applies, unless the database has app triggers (ADR-0034) |
| `KeepLostConflicts` | false | a push conflict the device lost is kept on it as a rejection (its values for exactly what was lost, the rest the server's) instead of being overwritten by the canonical row (LES-0072) |
| `RebuildIndexesAfterRows` | 20 000 | a download filling an empty table with at least this many rows rebuilds its plain indexes after the load; 0 = never |
| `SynchronousNormalForDownloads` | true | WAL mode: staging and applying commit with `synchronous=NORMAL` (server data only) |
| `WalSizeLimitBytes` | 64 MiB | `journal_size_limit` of the store's connections; negative = unlimited |

## Objects it creates

| Object | Purpose |
|---|---|
| `g9_meta(key, value)` | `client_id`, `next_batch_id`, `inflight_batch_id`, `inflight_max_seq`, `epoch`, `last_hello_utc`, `server_offset_ms`, `definitions_json`, `tables_json` |
| `g9_clock(seq)` | monotonic local change sequence |
| `g9_ctx(applying)` | 1 while the library writes; every capture trigger checks it (D-03). Reset to 0 at startup |
| `g9_tables` | local name → server name, model hash, negotiated columns, `synced_columns` |
| `g9_rows(tid, pk, …)` | one row per known row: `server_ver` (-1 = waits for the server's copy, the version it had is in `base_ver`; ADR-0107), `local_seq`, `dirty` (0 clean, 1 upsert, 2 delete), `dirty_mask`, `hlc_ms`, `subs` (membership bits), `rejected`, `deleted`, `unconfirmed` (bits of subscriptions handed over to a snapshot, cleared by each delivered row, partial index `g9_rows_unconfirmed`; ADR-0083), `server_ver = -1` (reverted or refetched, partial index `g9_rows_reverted`; ADR-0090), `bkt`/`rh`/`rh_ver` (cached bucket×256+cell, row hash and the version it hashed - filled by the TypeScript store only; .NET streams native MD5) |
| `g9_subscriptions` | key, name, params, slot, ephemeral, TTL, cursor, definition/auth hash, state, error, timestamps |
| `g9_ephemeral_rows(sub_key, tid, pk)` | membership of ephemeral subscriptions (slot 63); digests and reconcile reads find their rows FROM it (`pk IN (…)`, `SqliteSql.EphemeralMember`, ADR-0089), never by a per-row `EXISTS` over the table |
| `g9_members(slot, tid, pk, unconfirmed, waiting)` | membership of persistent subscriptions beyond the 63 bits, slots from 64 up (1.9.0, ADR-0113; `SqliteSql.Members.cs`, TS `members.ts`). Bit 63 of `subs` = this list or the ephemeral one has the row |
| `g9_stage_runs`, `g9_stage` | staged pull plan, backfills, chunks with continuations |
| `g9_rejections` | last rejection per row (code, message, SQLSTATE, constraint, column, details) |
| `g9_merge_base(tid, pk, col, value, pushed, pushed_batch)`, `g9_{table}_mb` | the server value of a merge column at its first local edit, and the trigger that keeps it (ADR-0082, `server-merge.md`) |
| `g9_runs`, `g9_stats` | run reports; phase statistics (EWMA 0.7 old / 0.3 new) |
| `g9_{table}_ai/_au/_ad` | capture triggers per synced table (every library kind, `mb` included, is in `TriggerKinds`) |
| model indexes | declared with `.Index(...)` / `[G9AttrSyncIndex]` |

Local names may not start with `g9_`. The app must never write `g9_*` tables.

## Capture triggers

- Insert: row becomes dirty (1) with every column bit set.
- Update: only when a synced column really changed (`IS NOT`), OR-ing the changed bits into `dirty_mask`; a pending
  delete stays a delete.
- Delete: row becomes a pending delete (2) — unless the server never saw it (`server_ver = 0`, no membership, dirty
  insert), in which case its metadata is simply removed.
- Keys are stored canonically: GUID keys `lower(...)`, integers as text (ADR-0006).
- Triggers use `INSERT OR IGNORE` + `UPDATE`, never UPSERT (UPSERT inside triggers has parser ambiguities).
- `DownloadOnly` tables get no triggers, and a Hello that negotiates a table download-only clears its pending rows
  (`dirty = 0`, rejections deleted, event 20109 with the count): such a row could never be sent and would hold the
  server's updates off for ever. Only rows written outside the capture can be pending there - the Dotmim retirement
  imports unsent rows before the first Hello says which tables may upload (LES-0061).

## Command outbox (`G9CSqliteSyncStore.Commands.cs`, ADR-0025)

- `g9_commands (command_id, seq, name, version, payload, created_utc, state, batch_id, code, message, result, completed_utc)` and
  `g9_command_rows (command_id, tid, pk)`; `g9_ctx.command_id` (added by `ALTER TABLE` to stores created earlier).
- `applying = 2` is command mode: the capture triggers (`WHEN applying = 0`) stay silent; command triggers `g9_<table>_ci/_cu/_cd`
  (created on EVERY table, whatever its direction) insert the touched keys into `g9_command_rows`.
- `BuildPushBatchAsync` adds pending commands (a retried batch: exactly its own, by `batch_id`; a new batch: all pending) and returns a
  batch even without dirty rows. `ApplyPushResultAsync` completes commands BEFORE `BeginApply`, so their rows are no longer protected
  when the canonical frames are applied. `BeginApply` adds rows of still-pending commands to the skip set.

## Revocation (`G9CSqliteSyncStore.Revocation.cs`, ADR-0026)

- `g9_quarantine (tid, pk, reason, rule, row_json, had_pending, dirty_mask, at_utc)` — values as JSON (blobs as `{"$b64": …}`);
  `g9_revoked (tid, pk, disposition, reason, rule, at_utc)` for marked and retained rows.
- `MoveOut` (policy `Delete`) and `RemoveSubscriptionAsync` call `DisposeReleasedRow` for rows with `subs = 0` — pending changes included.
- **Many rows at once: `DisposeReleasedRows`** (`G9CSqliteSyncStore.Release.cs`, 1.5.19 — the TypeScript store's
  `disposeReleasedRowsBySet`). Under the default policy (no rules) a CLEAN row (no subscription, no pending change, no pending
  command) is deleted whatever its values, so those rows go through `temp.g9_dispose` (tid, pk, walk position, kind) in a few set
  statements per table; every other row is decided by `DisposeReleasedRow` at its place in the walk. Each row of a known table
  takes the next sequence number, so the database is the row-by-row one, tombstones' `local_seq` included. Used by
  `RemoveSubscriptionAsync` and `ReleaseUnclaimedRowsAsync`. ⛔ The rows go in as ONE JSON array of `"tid,ord,key"` strings (key
  last): two arrays joined on their position is a join without an index — 20,000 rows took 10 s.
- **`ReleaseUnclaimedRowsAsync`** selects `subs = 0 AND deleted = 0 AND server_ver = 0` (and `dirty = 0 AND rejected = 0` unless
  `includePending` — a refused row is a pending change the server said no to), not in `g9_revoked`, `g9_quarantine` or `g9_ephemeral_rows`, no pending command; `applying = 1` for the
  whole transaction (a release is never captured as a delete). Idempotent.
- Upserts clear a row's revoked mark only when `g9_revoked` is non-empty (checked once per apply), so large pulls pay nothing.
- **What a subscription holds** (1.9.0), whatever its slot: `GetSubscriptionPendingAsync(key)` / `getSubscriptionPending` = rows edited, deleted, refused
  (null = no such subscription; read from the pending rows only), `GetHeldKeysAsync(key, table, keys)` / `getHeldKeys` = which of these keys it holds.
- `ReevaluateRetainedAsync` (end of every run): clears marks of rows held again, deletes `Retain` rows whose condition released them.

## Retiring tables and subscriptions outside the model (ADR-0088)

`RetireOutsideModelAsync(G9CSqliteRetirementOptions)` / TS `store.retireOutsideModel({...})` (`retirement.ts`), dry run by
default, `Describe()` / `describeRetirement(result)` for a log. A `g9_tables` row whose `local_name` the model lacks is
retired in one transaction (immediate when applying, so a write through a leftover trigger cannot slip between count and
delete): its `g9_{table}_{kind}` triggers (all `TriggerKinds`), its rows in every `TidTables` / `TID_TABLES` table (a test
compares the list with every `g9_` table holding a `tid` column), its `g9_tables` row; the local table only with
`DropLocalTables`. Any dirty, rejected, queued-command or quarantined row keeps the whole table (`KeptPendingChanges`,
event 20126). Why it matters: `IsLibraryTrigger` knows only model tables, so leftover triggers are FOREIGN and every
download takes the slow path; after the retirement `ForeignTriggersAfter` is empty. Subscriptions whose name the last Hello
did not define AND whose last error is `G9S-SUB-UNKNOWN` go through `RemoveSubscriptionAsync(key, Keep)` (a forbidden one
is the revocation path's, ADR-0048). A table the model gains again gets a new `tid` and adopts its rows (event 20103).
Events 20125 retired, 20126 kept, 20127 subscription removed, 20128 dry run.
