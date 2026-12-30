# Server: push apply, reconciliation, notifications

## Contents
- Push apply (ADR-0017, D-10)
- Reconciliation (D-07)
- Notifications

## Push apply (ADR-0017, D-10)

One `READ COMMITTED` transaction per push:

1. Upsert the client row and lock it `FOR UPDATE`; `BatchId <= last_push_batch` → roll back and replay the stored result.
2. `set_config('g9sync.origin', clientId, true)` so capture records the origin; the same statement turns the JIT compiler off for this
   transaction (ADR-0116).
3. Staging, for EVERY table before anything is written: binary `COPY` into temp staging tables — one for the table's
   deletes, one for its upserts (`g9_seq, g9_op, g9_key, g9_base_ver, g9_dirty_mask, g9_hlc` + values) → write
   authorisation against the client's subscription scopes and `WriteRule`. Every row is judged by the state BEFORE the
   push, so a tree deleted with its placement is still in the farm when its delete is authorised (LES-0063).
   Then the staged sets apply in turn: **deletes child-first (reverse model order), then upserts parent-first (model
   order)** — Dotmim's order; it also lets a replaced row leave a partial unique index before its successor arrives. Each
   set: declared merges (ADR-0082, `server-merge.md`) → validators → transformers → conflict policy against tracking
   versions/column versions → delete handlers → apply.
   A table can therefore report two `Accepted` entries in one result; both clients iterate them.
   With many subscriptions the likely ones are asked first and only accept; the refusal is always the one statement's (ADR-0116).
4. Apply is set-based (delete → update of only dirty columns → insert), or row-by-row in device order for tables with extra
   unique indexes or `OrderedApply(true)`. When a statement fails, the staged set is **bisected under savepoints** until the
   failing rows are isolated; they become rejections with their real SQLSTATE, constraint and column, and the rest applies.
   Rows likely to fail are written ALONE first, in their place (ADR-0094, `FindUniqueSuspectsAsync`): an upsert claiming a value
   of a plain-column unique index that a row the push does not touch holds (the holder's partial predicate checked), or a row an
   earlier attempt of the push isolated; the runs between them are one set each. A hint only - the database still judges every row.
5. Accepted keys with their new versions; canonical frames for conflicted or transformed rows.
6. Post-write authorisation, ONCE every table is applied (LES-0062): every staged upsert must end inside a writable scope.
   A row's scope may run through a row of a later table (a new tree is in the farm through the placement planted with it),
   so a per-table check would refuse it. The table loop runs under a push savepoint; rows that still end outside are
   remembered, the savepoint is rolled back, the result lists are truncated and the tables are applied again with those rows
   pre-rejected (`G9S-REJ-LEAVES-SCOPE`; `G9S-REJ-PERMISSION` before 1.5.9) — their dependants then fail as usual (FK → `G9S-REJ-CONSTRAINT`). At most four
   attempts, then `G9S-SERVER-ERROR`.
7. Store `last_push_batch` and the serialised result; commit.

More than `MaxRejectionsPerPush` rejections roll the whole push back with `G9S-REJ-TOO-MANY`. Since 1.5.22 that is answered as a
RESULT (ADR-0078): `Error` plus `Rejections` = every refusal found so far, including the rows bisection had isolated
(`AddIsolatedFailuresAsync`); no accepted rows, no batch id recorded; event 22013. Only the cap (`RejectionCapExceededException`)
answers this way - a push too large for `MaxPushRows` / the byte limits still throws.

**Missing parents (ADR-0081, 1.5.22)**: before step 4, one `UPDATE` per foreign key (`RejectMissingParentsAsync`, keys read at
startup by `ReadForeignKeysAsync`) refuses every staged upsert whose parent is absent - 23503 with the constraint's name, event 22014 -
so the commonest refusal never reaches a failed statement. DEFERRABLE and self-referencing keys are left to the database.

⛔ **Nothing here is per row except bisection**, and bisection runs only when a statement FAILS: staging (COPY), authorisation,
conflicts, held values, the apply of an unordered table and the post-write check are statements over the whole staged set. A push
costs about the same at 50 rows and at 1,000; an upload that is slow is too many pushes or a fixed cost per push - read the engine's
push line (21003: auth, slot, receive, apply, after commit).

**Held values (1.5.14, LES-0086, `DropHeldValuesAsync`).** Between the conflict masks and the conflict policy, every staged upsert that
is in conflict (an existing row, not deleted on the server) has its changed columns compared with the stored row - `(write
expression of the staged value) IS NOT DISTINCT FROM t.col`, `json` via `jsonb`, geometric types via text - in one join by key. A
held column leaves the row's dirty and conflict masks: ColumnMerge per column (unless the mask is -1, no column versions), every
other policy only when ALL changed columns are held. A conflict left with no overlap is no conflict; a row left with nothing to write
is `g9_noop`: accepted at its current version, sent back as a canonical row, never applied or handed to a writer, and in no effect.
The statement runs under savepoint `g9_held`; a row-level failure (a malformed literal the apply would refuse) skips the step with
event 22012 and the rows are judged as before - it can never fail a push. Event 22011 counts the rows accepted unchanged.

**Row locks before the conflict check (ADR-0075, 1.5.7).** After every table is staged and write-authorised, the push locks the
existing rows of all of them - tables in model order, each table's deletes and upserts together in key order - with
`FOR NO KEY UPDATE`, in BOTH capture modes, and only then checks conflicts and applies. Until 1.5.7 trigger mode read tracking first
(lost updates, LES-0073) and rows were locked as they were applied (deadlocks between pushes, LES-0077).

**The change listener** (`ListenForChangesAsync`) holds one connection for `LISTEN`; after `ListenerHeartbeat` (30 s) without a
notification it runs `SELECT 1` with `ListenerHeartbeatTimeout` (15 s), so a half-open connection fails and is replaced instead of
silencing every poke (LES-0076). `TimeSpan.Zero` turns the check off. `GetClockAsync` is the database's `clock_timestamp()` (ADR-0076).

**Conflict rules** (ADR-0031, `G9CPostgresSyncStore.ConflictRules.cs`): when the table has rules, step 3's policy is replaced by
`EvaluateConflictRulesAsync` — conflicting staged rows (`g9_conflict_mask IS NOT NULL`) are read with their masks, clock values and the
server's current values (`ReadExpression`, so geometry arrives as text), rules are evaluated in C#, and the decisions are written back
per action: rejections through `RejectRowsAsync`, `TakeClient` clears the conflict mask, `MergeColumns` runs the ColumnMerge statements
for its keys, `ApplyColumns` sets `g9_apply_mask = g9_dirty_mask & mask` per distinct column set, `TakeServer` excludes with
`G9S-CON-SERVER-WINS`/`G9S-CON-DELETED`.

**Row writers** (ADR-0025): when an `IG9RowWriter` applies to the table, step 4's statements are replaced by a call to the writer with
the batch's staged rows (`WriteThroughWriterAsync`: key, op, exists, and only the columns in `coalesce(g9_apply_mask, g9_dirty_mask)`
for updates). Isolation catches `RowFailure` — a row-level `PostgresException` or `G9CRowRejectedException` anywhere in the exception
chain — and bisects exactly as for SQL. Written rows are returned as canonical rows.
⛔ **An ordered table stays ordered through a writer** (`G9CRowWriteContext.Ordered`, LES-0069): the rows arrive in `g9_seq` order. One
`SaveChanges` for the whole batch let EF sort the statements itself (a table's updates by primary key), and a partial unique index is
invisible to that sort. Since 1.5.22 (ADR-0079) the writer gets the indexes (`UniqueIndexes`: columns, predicate columns, NULLS NOT
DISTINCT - read at startup by `ReadUniqueIndexesAsync`) and writes RUNS (`G9COrderedSegments`): rows claiming distinct values in one
`SaveChanges`, a second claim of a value in the next run, an update writing an indexed or predicate column (a release it cannot name)
alone in its place. `UniqueIndexes` is null - strictly one `SaveChanges` per row, as until 1.5.21 - when `OrderedApply(true)` was set
explicitly or an index has an expression.
⛔ **One SaveChanges tracks only its own run** (ADR-0095, 1.5.38): the EF writer cuts the rows into runs first, loads each run's
existing rows with a TRACKING query just before the run is written, and clears the tracker after it. DetectChanges and the app's save
logic (stamps, an audit trail's scan) run over everything tracked, so a tracker holding the whole call made rows written alone O(n²): a
replant of 2,000 placements took 20-40 ms a row (1,726 rows in 11.4 s after the fix). ⛔ Never load untracked and attach later: items of
an owned JSON collection (`OwnsMany(...).ToJson()`) are keyed by a SHADOW ordinal only a tracking query sets - 1.5.36/1.5.37 did that and
every update or delete of such a row failed its push (LES-0109). Tests: `EfCoreRowWriterTests.Rows_written_alone_save_only_themselves_*`,
`EfCoreJsonAndComplexWriteTests.Rows_with_an_owned_json_collection_*`. A row written alone costs one load query plus its SaveChanges.

**Commands** (ADR-0025, `G9CPostgresSyncStore.Commands.cs`) run between step 2 and step 3: outcomes already in
`g9sync.commands (client_id, command_id, …, status, code, message, result, executed_at)` are returned as stored; every other command
runs under savepoint `g9_cmd_<n>` and its outcome is inserted into the log in the same transaction. Then the keys changed by the
commands (`tracking.xid = pg_current_xact_id()`, read before any pushed row is applied) and the keys the device touched are written as
canonical frames per held table by `BuildVisibleCanonicalFrameAsync`: upsert when `OR(scope AND when)` over the device's subscriptions
holds, tombstone otherwise. The log is purged after `CommandLogRetention` (90 days) by maintenance.

## Reconciliation (D-07)

One `REPEATABLE READ` transaction, so digests, listings and the returned snapshot describe the same state:

1. `pg_current_snapshot()` becomes the cursor returned in the summary.
2. Per table: `SELECT bucket, count(*), bit_xor(row_hash) … WHERE scope AND when GROUP BY bucket` (hash SQL in
   `protocol.md`; when the device sent a sample, `GROUP BY bucket, cell` for the sampled buckets in the same query), compared with
   the client's 256 counts and digests. ALL tables are digested before any key is listed. For scopes that use key tables the predicate is
   emitted bare (no `coalesce`), so an `EXISTS` can become a join.
2b. **With the digest cache** (`UseDigestCache`, ADR-0024 amendment, `G9CPostgresSyncStore.DigestCache.cs`): before step 2 the
   store checks the view's entry OUT and proves it exact at this snapshot — same epoch; `max_removed_xid` of the view's tables
   visible in the entry's snapshot; the relations of `EXPLAIN (VERBOSE, FORMAT JSON) SELECT 1 FROM base t WHERE (scope) AND
   (when)` all synced and, apart from the view's table, without tracking changes since; at most `MaxIncrementalKeys` changed
   keys of the view's table, each probed for current membership and version (`LATERAL … LIMIT 1`) and applied by XOR. On success
   the buckets are compared in memory and mismatched keys are listed from the entry; otherwise the entry is derived with one
   `SELECT key, version … WHERE scope AND when`. Entries are checked in only after the transaction commits.
3. For mismatched buckets, `KeyVersions` pages (key, version, row hash) are streamed. For scopes that use key tables, and
   only when some bucket differs, the scope's keys are first materialised into `g9_rk_<n>` (a temp table, `ON COMMIT DROP`, in
   the same REPEATABLE READ transaction, so exactly its snapshot); pages then choose their keys from it first
   (`bucket = ANY(@buckets) AND key > @after ORDER BY key LIMIT @page`) and join, as key-set pages do.
   **Hand-over (ADR-0083):** between the digests and step 3 the engine's `HandOver` callback gets every table's digest;
   `G9CReconcileEstimate` estimates the differing rows (per-row probability p from Σ(1-(1-p)^n) = mismatched observations over
   buckets and sampled cells, by bisection; never fewer than the mismatched buckets) and answers true when they reach
   `ReconcileHandOverMinRows` and `ReconcileHandOverRatio` × rows or `ReconcileHandOverRows`, or the cursor needs a resync (epoch,
   unreadable, ahead, past the horizon). Then no key is listed and the final item has `HandedOver` (event 21030). A request
   without `HandOver = true` (an older client, an ephemeral subscription) is never handed over.
4. The final item carries the snapshot and the mismatched buckets; the summary also carries `Differences` (per table: rows,
   estimated differing, mismatched buckets).
   Since 1.5.31 (ADR-0089) it also says where the time went: `StartMs` (arrival to store start: authorisation, subscription,
   pull slot), `DigestMs` (until every digest is known), `ListingMs` (the rest) and `CachedTables` (digests the cache brought
   forward, not derived); event 21004 logs the same.
5. **Heartbeats:** Reconcile and FetchRows are wrapped in `G9CStreamHeartbeats`: while the next item is not ready, a chunk
   with sequence -1 and no payload leaves every `StreamHeartbeatInterval` (15 s), so the device's idle watchdog fires only when
   the server is gone. Every client since 0.1 skips a chunk without a payload.
6. **FetchRows** (`G9CPostgresSyncStore.Read.cs`): ONE query per request - `key = ANY(@keys)` with the scope as a plain
   `(scope) AND (when)` predicate for key-table scopes (ADR-0030 shape) - and each page leaves as soon as it is full.

## Notifications

`ListenForChangesAsync` holds one connection with `LISTEN g9sync`, coalesces bursts for 250 ms and yields table ids; the
hosted service maps them to logical names and publishes through `G9CSyncChangeNotifier` (pokes, `transport-signalr.md`).
It completes or throws when the connection drops; the hosted service reconnects with backoff.
