# Server: the PostgreSQL store, capture and reads

`G9CPostgresSyncStore` (`src/G9SyncData.Server.PostgreSql`) implements `IG9SyncServerStore`. Requires PostgreSQL 13+.

## Contents
- Setup
- Capture objects (ADR-0007)
- Capture modes: triggers or the write-ahead log (ADR-0021, ADR-0028)
- Snapshot cursor and reads (ADR-0005)

| File | Owns |
|---|---|
| `G9CPostgresSyncStore.cs` | initialisation, introspection, model validation against the live schema, table ids, helpers |
| `.Read.cs` | pull part estimates, snapshot/delta/backfill pages, fetch by keys |
| `.Push.cs` | the upload apply |
| `.Reconcile.cs` | digests and key listings |
| `.Maintenance.cs` | LISTEN, tombstone cleanup, install script |
| `Internal/PgCaptureSql.cs` | all capture DDL |
| `Internal/PgModel.cs` | bound tables/columns, identifier quoting, type mapping |

## Setup

```csharp
builder.Services.AddG9SyncDataServer(model).UsePostgreSql(dataSource, o =>
{
    o.Schema = "g9sync";               // every library object lives here
    o.AutoInstall = true;              // false in production: apply the reviewed script, startup only verifies
    o.NotificationChannel = "g9sync";
    o.CommandTimeoutSeconds = 300;
    o.WireCompressionRatio = 0.35;     // byte estimates in pull plans
});
```
For NativeAOT hosts build the data source with `NpgsqlSlimDataSourceBuilder` and `EnableArrays()`.

Production install: `await store.GenerateInstallScriptAsync()` returns the complete idempotent script (base objects,
capture for every table, registrations) to review and apply in one transaction; then run with `AutoInstall = false`.
Privileges needed for install: create schema/functions/tables, and `TRIGGER` on the synced tables. Runtime needs read on
synced tables and write for uploadable ones, plus the `g9sync` objects.

## Capture objects (ADR-0007)

Base (`PgCaptureSql.Base`):

| Object | Purpose |
|---|---|
| `g9sync.install(epoch, schema_version, library_version, database_oid, epoch_changed_at, epoch_change_reason, …)` | one row; the epoch identifies this installation IN THIS DATABASE: a different `database_oid` at startup (restored backup, template copy) rotates it, deletes key sets (ADR-0036) and sets every captured `xid` and `max_removed_xid` to the frozen `3` — a dump restored on another cluster carries the source's xids, which the copy's lower counter would treat as not committed yet and skip (1.5.11, LES-0083) |
| `g9sync.tables(table_id, schema_name, table_name, columns[], capture_hash, max_removed_xid)` | table ids; captured column list (reset of column versions when it changes); tombstone horizon |
| `g9sync.clients(client_id, user_id, app_version, last_push_batch, last_push_result, first_seen, last_seen)` | push idempotency and client registry |
| `g9sync.ver_seq` | global monotonic row version |
| `g9sync.merge_col_vers(...)`, `g9sync.changed_mask(...)` | per-column versions for ColumnMerge |

Per synced table (`PgCaptureSql.Capture`):

- Tracking table `g9sync."{schema}__{table}"` (name shortened for the 63-byte limit): `key PK, xid xid8, ver bigint,
  deleted, origin_client uuid, changed_at, last_mask bigint, col_vers bigint[]`, indexes on `xid` and on `changed_at`
  for deleted rows.
- Three statement-level `AFTER` triggers named `{Schema}_ins`, `{Schema}_upd`, `{Schema}_del` with transition tables
  (`g9_new`, `g9_old`). Each upserts one tracking row per changed row with `pg_current_xact_id()`, `nextval(ver_seq)`,
  the origin from `current_setting('g9sync.origin', true)`, and `pg_notify(channel, logical name)` when rows were
  affected.
- Updates compute a change mask over the physical columns (`IS DISTINCT FROM`, text comparison for types without
  equality) and **skip no-op updates** (mask 0).
- Column versions are maintained only for tables that need them (ColumnMerge).

Removing capture: drop the three triggers per table and the `g9sync` schema.

## Capture modes: triggers or the write-ahead log (ADR-0021, ADR-0028)

`G9CPostgresSyncOptions.CaptureMode` selects who writes the tracking rows described above. **Everything else in this
chapter - cursors, reads, push apply, reconciliation, the change feed - is identical in both modes**, because both modes
write the same tracking rows. The whole integration suite runs in both modes to keep it that way.

| | `Triggers` (default) | `WriteAheadLog` |
|---|---|---|
| Application writers | tracked by the triggers in their own transaction (+~100% on bulk writes) | triggers guarded out (+1.2%); the WAL consumer records the change milliseconds after commit |
| Device pushes | tracked by the triggers | tracked by the (guarded) triggers; plus a pre-check that records the current state of the pushed rows before the conflict check |
| Changed-column masks | OLD vs NEW in the trigger | per-column hashes, computed by the same SQL in every writer |
| Server prerequisites | none | `wal_level=logical`, a slot, a publication - see `postgresql-setup.md` |
| After an outage | nothing to recover | a capture gap is repaired by a rescan (only changed rows move) |

Code: `G9CPostgresSyncStore.Wal.cs` (startup, seeding, rescans, the push pre-check, `WaitForCaptureAsync`),
`Capture/G9CWalCaptureService.cs` (the consumer), `Capture/G9CLogicalReplicationChangeSource.cs` (pgoutput decoding) and
`PgCaptureSql.WalRecordCurrentState` (the one statement every WAL-mode writer uses).

## Snapshot cursor and reads (ADR-0005)

A pull plan takes `pg_current_snapshot()` as the new snapshot. Parts per included table:

- **Snapshot / initial** — through a **key set** (below) for provider scopes and, by default, for SQL template scopes; directly
  for scopes that are literally `true` (and for templates when `KeySets.Scopes = ProviderScopes`):
  `WHERE scope AND when AND key > @after ORDER BY key LIMIT @page`, joined to tracking for the version (0 if never changed).
- **Delta** — tracking rows changed between the client's snapshot and the new one:

  ```sql
  FROM tracking k LEFT JOIN base t ON t.key = k.key
  WHERE k.xid >= pg_snapshot_xmin(@prev)
    AND NOT pg_visible_in_snapshot(k.xid, @prev)
    AND pg_visible_in_snapshot(k.xid, @new)
    AND (k.deleted OR t.key IS NULL OR scope)
  ```
  Row kind: deleted or missing base row → `Tombstone`; passes When → `Upsert`; otherwise → `MoveOut`. A transaction open
  at `@prev` and committed before `@new` is included — the case timestamp cursors lose.
- **Backfill** — only the requested new columns for rows the client already holds.

Each page becomes one frame and one chunk; its last key is the continuation. A page is also closed once its rows reach `MaxPageBytes` (1 MiB, ADR-0073),
checked after each row; such a page is never the part's last, and the next page's `LIMIT` is lowered to what the bound holds at the
average row size seen so far. A fetch splits one key chunk into as many frames as the bound asks for.

**Every page must cost O(page) wherever it falls in the part** (ADR-0035, LES-0037). A page resumes with `key > @after` on its driving
table, and PostgreSQL does not carry that inequality across the join: snapshot and reconciliation pages repeat it on the joined tracking
table (`… ON k.key = t.key AND k.key > @after`), delta pages on the joined base table. Key-set and fetch pages probe by key in nested
loops and are left as they are. `PagingCostTests` EXPLAIN ANALYZE these statements deep in a 20,000-row part; keep them green when
changing any paged SQL. Estimates count rows exactly and multiply by
the table's average row bytes and `WireCompressionRatio` — except key-set parts, whose estimate is the set's key count (an upper
bound: the row-state filter and deletions apply per page).
