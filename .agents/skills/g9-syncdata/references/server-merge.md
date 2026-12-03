# Declared merges of JSON and array columns (ADR-0082)

## Contents
- What it solves, and the choice
- Declaring a merge
- The kinds
- The wire
- The server: step 2b of the push
- The device: the base shadow
- Safety
- Cost
- Limits
- Tests

## What it solves, and the choice

A JSON list is ONE column under ColumnMerge: the office ticks item A of a checklist while a tablet ticks item D, and the row is a
`G9S-CON-COLUMNS` conflict. A declared merge makes it a three-way merge per ELEMENT - result = server + (device − base) − (base −
device) - with an element both sides changed going to the newer edit (the device's HLC against the row's server `changed_at`; a tie
keeps the server's). The owner's example: the server ticked A and B, the device ticked D and unticked B → A and D ticked, B not.

The server keeps per-column VERSIONS, never past values, so the base must come from somewhere. Chosen (1.5.24): **the device sends
it** - copied on the first local edit of the column into `g9_merge_base`, uploaded only for merge columns it changed, used only for rows
the server ALSO changed. The alternative, server-side value history, would write every web edit of a merged column twice (a history
row per change, kept until every device has acknowledged it) to serve the rare overlap; this costs nothing on the web path and nothing
on a push where nothing overlaps (`Cost`).

## Declaring a merge

```csharp
.Column("CheckList", G9ESyncColumnType.String, configure: c => c.Merge(G9CSyncMerge.ListByKey("Id", fallbackKey: "Title")))
// EF Core:
ef.Entity<Task>(e => e.Property("CheckList", G9CSyncMerge.ListByKey("Id", "Title"))
                     .Property("Assignees", G9CSyncMerge.Set())                               // uuid[] travels as text, cast back
                     .Property("Views", G9CSyncMerge.MapByKey("UserId", ["ViewTime"], ["LastViewTime"]))
                     .Property("Feature", G9CSyncMerge.Object()));
```

Only a writable, physical String column of a table that is not DownloadOnly (the builder refuses the rest); at start the store
requires `json`/`jsonb`/`text`/`varchar` - or a PostgreSQL array with `Set`. An EF array property the column map cannot carry becomes
String with `ReadAs("{row}.\"c\"::text")` / `WriteAs("{value}::<type>")` when it declares a merge. A merge tracks column versions
(`TracksColumnVersions`) under any policy; the capture triggers are rebuilt at start, so versions fill from the next change. A
declaration is in NO definition hash (devices hold the same rows): nothing re-downloads; devices take it at the next Hello.

## The kinds

| Kind | Element key | Both sides changed one element |
|---|---|---|
| `Set()` | the element's JSON text; duplicates collapse | (cannot: same key = same value) |
| `ListByKey(key, fallbackKey)` | dotted path `key`, else `fallbackKey` + occurrence, else the element's text + occurrence | newer edit |
| `MapByKey(key, min, max)` | dotted path `key` | newer edit's fields over older, then least of `min`, greatest of `max` fields |
| `Object()` / `Object(wholeValue: true)` | each top-level property / the whole value | newer edit |

Order: the device's order when the server's key sequence equals the base's, else the server's; elements only one side added are
appended. An empty result is `[]`, or NULL when the side that changed set NULL. SQL: `merge_list` / `merge_object` / `merge_entry` in
`PgCaptureSql.Base`, IMMUTABLE, installed with the store.

## The wire

- Hello: `G9DtNegotiatedTable.MergeColumns` - the writable merge columns. An older server sends none: the device keeps and sends nothing.
- Push: in the SAME frame as the table's `Push` section, an `Upsert` section (an existing op, no format change): key, presence mask in
  the version field (bit i = merge column i), one String per merge column. `G9DtTableColumns.MergeColumns` names them in order. An
  older client sends none: today's behaviour. A server ignores bases whose names or types do not match (`ResolveShapes`, `AcceptsMergeBases`).
- Hello's `MaxPushBytes` is at most `MaxDecodedFrameBytes` (bases double a merged column's bytes; a frame over the decode limit could
  never be read). Both clients count base bytes in the batch budget.

## The server: step 2b of the push

After staging, authorisation and row locks, BEFORE validators and transformers (`MergeStagedAsync`, `G9CPostgresSyncStore.Merge.cs`):

1. One query finds the overlapping rows: staged upserts of existing, undeleted rows whose merge column is dirty AND changed on the
   server since the row's base version (`changed_mask` over `col_vers`). None → done: no base is staged.
2. Only those rows' bases are copied (binary COPY) into a temp table `g9_mb_<tid>_<rand>`, one per key, indexed.
3. One `UPDATE` per merge column: a `MATERIALIZED` CTE computes the merge once per row (device value through the column's write
   expression, server value as stored, base), the staged value is replaced and `g9_merged_mask` gets the column's bit.
4. The conflict mask is `changed_mask & ~g9_merged_mask`; a row whose only overlap was merged is no conflict under any policy. Merged
   rows are returned as canonical rows, so the device holds the merged value.

## The device: the base shadow

`g9_merge_base(tid, pk, col, value, pushed, pushed_batch)` and trigger `g9_<t>_mb` (BEFORE UPDATE, from the negotiated merge
columns, created at provisioning and at `SaveHello`): `INSERT OR REPLACE` of `OLD.col` when the row has a server version, is not
deleted locally and the column's dirty bit is still clear - once per key and column, in the edit's own transaction, so it survives a
restart. The push reads the table once, uploads the bases of the dirty merge columns and stores what it sent (`pushed`). On the answer
(`SettleMergeBases` / `settleMergeBases`, one statement each): an accepted row edited again meanwhile takes `value = pushed`; every
base whose column is no longer dirty goes.

## Safety

- ⛔ Never fails a push: each column's statement runs under savepoint `g9_merge`; a row-level failure (a value that is not JSON or
  not an array of the type) runs it again under `g9_merge_checked` with `merge_castable` checks, so only the bad rows are not merged;
  any other failure skips the column (event 22015, warning) and its rows are judged as conflicts, as without a merge. 22016 (debug)
  counts merged rows.
- Malformed JSON anywhere, or a type that is not the kind's (an object for a list): no merge, today's conflict.
- Identities, pinned over random lists (`MergeFunctionTests`): merge(b, x, x) = x, merge(b, b, y) = y, merge(b, x, b) = x, and a resend
  after a lost answer (the server now holds m) gives m again; a resent BatchId replays the stored result anyway.

## Cost

Measured by `dotnet run -c Release --project benchmarks/G9SyncData.Benchmarks -- --merge` (`benchmarks/results/merge-latest.md`).
2026-12-03, PG 18.6 loopback, 24 cores; server time for 2,000 rows (p50; ColumnMerge without a merge → with it):

| List | 0 % overlap | 1 % | 100 % (today: conflicts; merge: merged) |
|---|---|---|---|
| 10 elements | 132 → 135 ms | 123 → 139 ms | 122 → 413 ms |
| 100 | 321 → 321 ms | 331 → 354 ms | 294 → 1,562 ms |
| 1,000 (2 → 3 pushes, byte budget) | 2,678 → 2,789 ms | 2,597 → 2,800 ms | 1,898 → 13,052 ms |

No overlap costs nothing measurable (one key query, no base staged). A merged row costs ~0.15 / 0.6 / 5.6 ms at 10 / 100 / 1,000
elements. Device (.NET store, 100-element lists): the trigger adds nothing measurable to a 2,000-row edit (446 → 476 ms, noise);
a sync pushing 2,000 changed rows 1,147 → 1,745 ms - the bases' bytes (frame 57 → 96 KB). Before the push marked bases instead of
copying every sent value it was 2,958 ms. Budget: overlap-free pushes within noise of today; a fully overlapping push of
100-element lists under 2 s.

## Limits

- An element's key must not change: an Id added to old items server-side reads as remove + add.
- `Set` collapses duplicates; `ListByKey` without a key keys by content + occurrence (an edited unkeyed item is remove + add).
- "Newer" is per row (the device row's HLC against the server row's `changed_at`), not per element.
- A row whose tracking has no column versions (it predates them) is not merged: today's conflict.
- 1,000-element lists merge at ~4 ms a row on the server; budget overlapping pushes of such lists accordingly.

## Tests

`MergeColumnTests` (end to end, a 2,000-row push included), `MergeFunctionTests` (each kind, identities), `SyncMergeModelTests`,
`EfCoreModelExtractorTests` (array default), TS `mergeBase.test.ts` (shadow once, base uploaded, settle, restart), golden trigger text.
