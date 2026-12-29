# Designing the contract: tables, columns, subscriptions, write order

What a consuming app and its server must agree on, and the field-proven rules for writable tables. Each rule here cost a
real fleet parked uploads or silent drift once. The library side of each mechanism: `.agents/skills/g9-syncdata/SKILL.md`.

## Contents
- Columns: declared types, NOT NULL, ids, dates, indexes
- Server-owned columns
- Subscriptions and parameters
- Scopes that run through another row
- The order of writes
- The batch-boundary review

## Columns: declared types, NOT NULL, ids, dates, indexes

- **Declare the DATABASE type**, not the shape of the value: a GUID kept in a `varchar` column is a String column. A
  table mismatch warns; a COLUMN mismatch silently stops that column syncing in both directions. Debug builds:
  `FailOnTypeMismatch = true` (`G9S-MODEL-TYPE-MISMATCH`); Release: log `ModelProblems` with table, column and both types.
- **Every NOT NULL column without a default is declared** on the device: the store's upsert writes only declared columns,
  so a device whose tables were created by an older engine (with the server's NOT NULLs) fails every new-row insert and
  rolls back the whole pull. Before shipping to upgraded devices: list `pragma_table_info` columns with
  `notnull = 1 AND dflt_value IS NULL` on an old-era database and check each against the entity.
- **Keys are canonical**: lower-case `D` GUID text. An empty key or an empty GUID in a GUID column is a writer bug: the
  device refuses that row alone (`G9S-REJ-MALFORMED`) — fix the writer, do not catch it.
- **One stored DateTime form**: give the store the app ORM's own format (`DateTimeFormat`), or the ORM rewrites untouched
  dates and capture sends them with every save.
- **Indexes the app queries by are declared** (`[G9AttrSyncIndex]`, or the ORM's `[Indexed]` / `[Unique]`); the store
  provisions them, after a large first load when the table started empty.
- A **When filter reads synced columns only**: changes are captured per synced column, so a filter on an unsynced one never
  moves a row out (the store refuses such a model at start).

## Server-owned columns

- Audit columns both sides stamp (`UpdatedTime`, `UpdatedBy…`) are **read-only** for devices: uploading them made every
  office edit plus any device edit of the same row a conflict, even of different columns. Read-only flags are not in the
  definition hash: changing one re-downloads nothing.
- A **device record time** (when the field work happened) is uploaded but made insert-only by a transformer: a row the
  server holds keeps its stored value (a resend is "already held", never a conflict); an implausible clock (unset, or far
  ahead) gets the receive time.
- Server-computed values the ORM does not map travel as a computed column (read on every pull, never uploaded, in the
  reconcile hash) — e.g. a junction table with a composite key flattened into one id-list column.
- Text the server reads as JSON gets the server's empty form (NULL), never `""`.
- A JSON list or array both the office and devices edit (a checklist, assignees, per-user views) declares a merge
  (`.Property("CheckList", G9CSyncMerge.ListByKey("Id", "Title"))`, `Set()`, `MapByKey(...)`, `Object()`; 1.5.24): give list items a
  stable id - an item's key must never change. Library side: `g9-syncdata` `server-merge.md`.

## Subscriptions and parameters

- A **client parameter is part of the subscription key** (`site?SiteId=…`): another value is another subscription with
  its own cursor — several sites can be held at once and a changed parameter never shares a stale cursor.
- A **server parameter** comes from the auth provider and feeds the auth hash. A permission that is read ONLY inside a
  scope query tells no device to look again: surface it as a server parameter (a permission stamp is enough).
  ⛔ An empty permission list from a cache miss IS a revocation: rebuild, retry, and answer `G9S-SRV-BUSY` (retryable)
  rather than an empty list.
- Per-item, on-demand subscriptions (one per document opened) are **ephemeral** with a TTL. A device may hold any number of persistent
  ones (more than 63 since 1.9.0), but each costs: a change in a table makes the server look for keys once per subscription holding it,
  whichever farm changed, and every one is compared alone. Sync what the user has open often, all of them rarely.
- Uploads to a table need a HELD subscription that authorises it: keep the subscription that authorises a kind of upload
  held for as long as such uploads can be pending (an always-held list for app-wide records; a detail subscription held
  for days after its document was last opened).

## Scopes that run through another row

A row is often in scope only through another one (a tree through its current placement, an area through its task). The
server authorises the FINAL state of the whole push, so both may travel in one push in any order — but a push is a
PREFIX of the queue (default 2,000 rows), and a field action can be thousands of rows. Rules:

- Write the scope-giver right beside the row it scopes, in ONE local transaction (tree then its placement, per pot).
- A write the caller makes must not move the row out of their own writable scope (handing a task to someone else,
  unassigning, moving to another site): an include must still cover it, or it is `G9S-REJ-LEAVES-SCOPE` for good.
- **Write scope may be wider than delivery**: a row recorded offline on something the office removed meanwhile (a graft on
  a tree since removed) should still be accepted. Authorise uploads by scope, deliver by scope AND When.
- An update of an existing row is authorised against the scope it had BEFORE the push: a row that re-enters scope (placed
  again) is refused `G9S-REJ-OUTSIDE-SCOPE` once; re-arm exactly those and push again.

## The order of writes

- **The server applies tables in registration order** (parents first for upserts, reverse for deletes), not in the order
  the device sent them: register every parent before its children. Keep a test that builds the model the way the host does
  and fails on every foreign key between two writable tables whose parent is registered later. Changing the order is safe
  for installed devices (table ids are kept by name; affected subscriptions reconcile once).
- **Never two claims on one partial-unique value in one push**: when a value is already claimed by a row that cannot move
  elsewhere, repoint that row instead of retiring it and inserting a new claimer.
- **A swap is a cycle no order can apply**: write a move as retire + insert; a retired row never claims again.
- **Insert a row in its final state**: an UPDATE after insert gives it a new `local_seq` and moves it BEHIND its children.
- A validator or transformer reads the staging table once, set-based. "Its parent is not here yet" is never an app
  refusal code (app codes are not retried): leave it to the scope or the foreign key, which the run's second push round
  cures (library ADR-0080).
- A server effect that changes a row after commit makes the device's next push of that column a conflict: give the table a
  conflict rule for it.
- Local writes of one user action are ONE local transaction, never a commit per row.

## The batch-boundary review

Before a writable table, a new write path or a bulk action ships, answer each question and pin it with an end-to-end
scenario at block size with a small `PushBatchRows` (`app-e2e.md`):

1. Does the row get its scope through another row? Is that row written first or beside it?
2. Is every row inserted in its final state?
3. Can the caller's own write move the row out of their scope?
4. Do validators and transformers read staging once, and never refuse "parent not here yet"?
5. Does a server effect change the row between pushes? Is there a conflict rule for that column?
6. Is JSON-read text written in the server's empty form?
7. Is the user action one local transaction?
8. What happens when the queue was written in the order an OLDER build wrote it, and when more rows are refused than
   the rejection cap?
