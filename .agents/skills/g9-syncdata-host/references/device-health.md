# Device health: identity, storage, damaged databases, slow applies

What a device app switches on from its first build so a copied, full, damaged or slow database never costs field work.

## A copied database gets a new identity

The client id and push batch counter live inside the SQLite file; the server de-duplicates pushes by (client id, batch
id). A file restored from a backup, moved by a phone migration or copied by a tester would otherwise receive another
history's stored result: an edit marked sent that never arrived. Set `IncarnationMarkerPath` to a file the platform never
backs up or transfers — Android `Context.NoBackupFilesDir`, iOS / Mac Catalyst a folder flagged
`NSURLIsExcludedFromBackupKey`. When marker and database disagree the store mints a new client id, keeps every pending row
and pushes again (`ReplicaIdentityWasReplaced` tells the app). Replacing a database by hand (a restore, a customer's file
for a test) relies on it.

## The apply shares the file with the app

- The app's own connections and the store's must agree on busy timeouts: set `busy_timeout` generously (30 s) on the app's
  connections — one apply slice on a slow tablet can hold the write lock longer than 5 s, and a UI write that times out
  loses what was typed.
- A trigger the library did not create anywhere in the database turns the large-download fast path off for EVERY table
  (5× slower first downloads). The apply names it: `G9CApplyReport.Diagnostics.ForeignTriggers` (event 20112). Read that
  first for a slow first sync; show it in an admin screen.
- Indexes the app needs on large tables are declared on the model and built after a first load into an empty table.

## Storage full and damaged databases

| Engine code | App response |
|---|---|
| `G9S-LOCAL-DISK-FULL` (final) | "free some space"; refuse a FIRST download up front below a floor (e.g. 512 MB) |
| `G9S-LOCAL-CORRUPT` (final) | `CheckIntegrityAsync()` (`quick_check`), then `ExportPendingChangesAsync(path)` writes every unsent row as JSON lines beside the database; "contact support" |
| `G9S-LOCAL-BUSY` (retryable) | the normal retry |

Classify engine codes BEFORE any transport heuristic (SQLite constraint wordings are apply errors, not "check your
connection"). ⛔ The library never deletes, truncates or rebuilds a database, and neither should the app on its own: a
damaged file may hold the only copy of a day of field work.

## Values the device cannot send

A value the column cannot carry (an empty text in a GUID column) is refused for that row alone on the device
(`G9S-REJ-MALFORMED`, with the column and value). Treat it as an app defect: find the writer.

## Queues written in an old order

An older build may have queued parents before the rows that scope them (all new trees, then all placements). Call
`ResequencePendingAsync` at engine start: it re-orders the queue in one transaction, rows of a batch in flight included.

## Rows nobody claims and values that changed meaning

- Does a subscription still hold something unsent or refused, or this very row? `GetSubscriptionPendingAsync` / `getSubscriptionPending`,
  `GetHeldKeysAsync` / `getHeldKeys` (1.9.0). ⛔ Never `g9_rows.subs >> slot`: past slot 62 the answer is wrong.
- After adopting existing tables, rows no subscription claims keep `subs = 0` forever: `ReleaseUnclaimedRowsAsync` disposes
  them through the revocation policy (pending rows only when the app names the keys).
- When the server starts serving a column differently (blanked personal data) no version changes: `RefetchRowsAsync`
  re-fetches the held rows at the next reconcile. Call it once per device that held rows BEFORE the change, never on a
  database created after it (its rows were read after the change). Exception: a snapshot file built before the change is
  reused for up to `MaxAge` (24 h, kept across restarts) unless the change altered the subscription definition, so clear the
  server's snapshot-file directory when deploying such a change. The TypeScript client (1.6.0) fetches them by key in small commits after
  each pull and goes on after a cut; on the .NET client, above 2,000 rows and 30 % of a subscription, the refetch
  downloads the whole subscription again, every table of it (LES-0101).
