# Migrating from Dotmim.Sync

The library was built to replace a Dotmim.Sync fork, and its first production consumer did exactly that: a fleet moved in
one release, devices upgraded in place with their offline work, nothing re-downloaded. This is that path, generic. The
problems it removes: `.agents/skills/g9-syncdata/references/design-ids.md` (P-xx).

## Contents
- Concept mapping
- The cut-over, in order
- Traps the cut-over met
- Rules while both engines exist
- Retiring Dotmim.Sync on a device (G9CSqliteSyncStore.Dotmim.cs, ADR-0038)

## Concept mapping

| Dotmim fork | G9SyncData |
|---|---|
| Scope (`SITE_V3`, …) on the sync server | server `Subscription` with parameters and SQL or EF Core scope / When |
| Setup filters + custom parameters | `Parameter` (client, part of the key) and `ServerParameter` (auth context, in the auth hash) |
| `*_tracking` tables, `now()` watermark | per-table tracking in `g9sync` with xid8 + a snapshot cursor |
| Reinitialise after a permission change | automatic reconcile through the auth hash; only the difference moves |
| A batch fails on its first bad row (25P02) | set-based checks, bisection only for database-only failures, per-row rejection with SQLSTATE |
| A new scope name for every column change | the client declares its columns; the server sends the intersection |
| Custom progress mapping | `G9DtSyncProgress`, planned and monotonic |
| Entities + hand-kept scope lists | `[G9AttrSyncTable]` on the same entities, a generated model |

## The cut-over, in order

1. **Server, beside the old engine.** Model the tables from the scopes (EF Core: `FromEfCore`), subscriptions mirroring
   each scope's filters, the hub's JWT read from `?access_token=` for `/g9sync`, an auth context provider for the
   permission parameters. Production installs capture through a reviewed script (`GenerateInstallScriptAsync`,
   `AutoInstall = false`) or at start on a database the host names. Clean the old engine's server remnants at start
   (idempotent, matched by shape) once no device version uses them.
2. **Client model.** `[G9AttrSyncTable]` on the synced entities (the ORM's names are honoured); `string` GUID keys get
   `[G9AttrSyncColumn(Type = G9ESyncColumnType.Guid)]`. More than 62 columns: split or ignore some (G9SG003 at build time).
   Declare every NOT NULL column the old engine provisioned (`contract-design.md`).
3. **Native SQLite.** Keep the app's SQLitePCLRaw pins; `G9SyncData.Client.Sqlite` depends only on `SQLitePCLRaw.core` and
   runs on either generation (ADR-0032). Initialise the provider before the store's first call.
4. **On the device's first start of the new build** (in this order, before the first Hello):
   read the old engine's site scopes and subscribe them, so the first push is authorised;
   `RetireDotmimCaptureAsync(new() { RetireTablesOutsideModel = true })` — imports unsent work, drops the old capture,
   keeps tables that still hold unsent work outside the model and reports them;
   subscribe with `AdoptExistingRows = true` so reconciliation moves only differences;
   remember which rows the import produced (the app needs it in step 6).
5. **Check the result:** `RemainingForeignTriggers` empty (else downloads never take the fast path), the import's counts
   logged.
6. **Refusals of imported rows.** An imported row has no base version and every column marked changed: a column the office
   changed meanwhile comes back as a kept conflict. The app says the row came from before the update and asks before "send
   again" would overwrite the office's value with the device's old one (LES-0080).
7. **Upgrade test on real phones** with an old build holding offline work of every kind, the old server stopped, the
   migration, the new server, the in-place update — before the release, not after.

## Traps the cut-over met

- **Re-sending what was uploaded long ago.** Dotmim's "last sync" is per scope; taking the device-wide oldest re-sent a
  month of uploaded work. The import takes, per table, the newest last sync of the scopes listing it (LES-0084). On a first
  production deploy (capture installed after the old server stops) such a resend would win silently.
- **A table the new model makes download-only** received imported pending rows that could never push; Hello now clears them
  (LES-0061).
- **Tables outside the model** kept the old triggers and the fast path stayed off (LES-0079):
  `RetireTablesOutsideModel`.
- **Undeclared NOT NULL columns** from the old provisioning failed every new-row insert (`contract-design.md`).
- **Watermarks in the old engine's units** (a `yyyyMMddHHmmssfff` timestamp) held by app projections are far above any
  change-feed sequence: compare with `GetChangeSequenceAsync()` and rebuild once (ADR-0055).
- **Adopted rows no subscription claims** stay forever: `ReleaseUnclaimedRowsAsync` (LES-0090).

## Rules while both engines exist

- Never let both engines UPLOAD the same table from one device: one owner per table per app version.
- Both capture mechanisms can coexist on the server, each with its own write cost; remove the old one from a table as soon as
  the table is retired.
- Keep writing canonical lower-case GUID keys; GUIDs stay TEXT (BLOB keys would change every entity and query).
- A shadow pilot first (ADR-0033): a separate file per partition, compared with the old engine's rows, nothing visible.
- Keep the old engine's device retirement code while ANY device can still run an old build.

## Retiring Dotmim.Sync on a device (G9CSqliteSyncStore.Dotmim.cs, ADR-0038)

`RetireDotmimCaptureAsync(options?)` removes Dotmim's capture from the tables this store syncs, in one transaction:

1. **Unsent work is imported first** (`ImportPendingChanges`, default on): tracking rows with `update_scope_id IS NULL` (local changes)
   whose `timestamp` is newer than **the newest last sync of the scopes that hold that table** become pending upserts (row exists) or
   deletes (tombstone, row gone). A scope holds a table when its `scope_info.sync_scope_setup` lists it (`"tn":"<table>"`, Dotmim
   1.3's serialised setup); Dotmim uploads a table's local changes on the sync of ANY scope holding it, so only those scopes count.
   Holding scopes that never synced are ignored; if none of them ever synced, every local change of the table is pending. A table no
   scope can be matched to keeps the old, conservative rule — newer than the oldest scope's last sync, or everything when any scope
   never synced. ⛔ 1.5.11 and earlier used that device-wide oldest stamp for every table (LES-0084): one stale scope (a site opened a
   month ago) made a month of uploaded work pending again, re-sent with every column and no base version.
2. **Dotmim's triggers are dropped** — only a trigger named `{TriggersPrefix}{table}…_{insert|update|delete}_trigger` whose body writes
   the table's tracking table (`update_scope_id`, `sync_row_is_tombstone`). An app trigger with a similar name survives.
3. **Tracking tables** with Dotmim's column shape are dropped (`DropTrackingTables`), and **`scope_info` / `scope_info_client`** once no
   tracking table is left (`DropScopeTablesWhenUnused`).
4. **Tables outside the model** (`RetireTablesOutsideModel`, opt-in, only when `Tables` is null; LES-0079). A Dotmim device also
   captured tables this store does not sync (reference data such as regions and villages). Their triggers kept the trigger fast path off for good
   (ADR-0034), and their tracking tables kept `scope_info*` alive. With the option, the triggers and tracking table of every such
   table (honouring `TrackingTablePrefix`/`Suffix`) are dropped too, unless the table has unsent Dotmim work: nothing outside the
   model can import it, so that table keeps its capture and is reported in `KeptOutsideModel` (rows per table).
   `RetiredOutsideModel` lists the rest. A named `Tables` list never touches anything outside the model, even with the option.

The result lists what was dropped and imported, and `RemainingForeignTriggers` — anything left there keeps the apply fast path off
(ADR-0034). Running it again is a no-op. `GetForeignTriggersAsync()` answers the same question without changing anything.
Stop syncing the tables through Dotmim FIRST: a Dotmim scope that still lists a table re-creates its triggers on its next sync.

`ForgetUploadedRowsAsync(table, keys?)` (upload-only tables only) deletes uploaded rows with `applying = 1` — no delete is captured — and
keeps any row with a pending change.
