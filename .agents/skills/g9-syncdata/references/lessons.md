# Lessons LES-0013 … LES-0045 and the early ones

What cost time once, as a rule with its reason, so the next agent does not pay twice. Code and tests cite these ids. The
rest: `lessons-2.md` (LES-0046 … 0070), `lessons-3.md` (LES-0071 … 0116), `lessons-4.md` (LES-0117 …). A new surprise gets the next free id in the newest
file: the rule, the cause in one or two sentences, the test that now holds it. Full stories stay in Git history.

## Early (2026-09-15/16, no id)

- **The tombstone horizon is exact**, never `pg_snapshot_xmin(cursor) <= max_removed_xid`: xids are cluster-wide, so any long
  transaction elsewhere kept every device reconciling (`An_unrelated_long_transaction_does_not_keep_clients_beyond_the_tombstone_horizon`).
- **Every excluded row with a non-conflict code is a rejection**, not only `G9S-REJ%`: an app validator's own code left the row
  dirty and stalled every later push.
- **A ColumnMerge row whose every dirty column conflicted is a `G9S-CON-COLUMNS` conflict** with its canonical row, never a silent skip.
- **Subscription failures are keyed by the full key the client sent** (`name?params`), not the bare name.
- **Publish progress samples serialised; drop older ones** — a creep timer and the run thread delivered them out of order.
- **`x?.Invoke(Build(...))` never evaluates its arguments when `x` is null**; a harness that fails to start drops its database.
- **Control characters in source are written as escapes or `(char)0x1F`**; tools turned them into raw bytes.
- **No `--` inside an XML comment** (`MSB4025`); keep command lines out of project comments.
- **NativeAOT on Windows needs `vswhere.exe` on PATH** (the Visual Studio Installer folder), or the link fails with `MSB3073`.
- **Database drops run in `finally`**; dispose is idempotent (an `Interlocked` flag) — a double dispose threw and leaked databases.
- **DI extensions live in `Microsoft.Extensions.DependencyInjection`** — `UseSignalR` in its own namespace was invisible to apps.
- **Generator messages are single sentences without abbreviations** (RS1032 counts `e.g.` as two sentences).
- **Negotiated tables carry the store's table id** — unit tests that build Hello results by hand cannot see a wrong id.
- **Row kinds per op**: value rows `BeginRow`, key-only `AddKey`, listings `AddKeyVersion`, pushes `BeginPushRow`.
- **Windows reserves port ranges** (55426–55525 on one machine): the test PostgreSQL defaults to 15433; start `pg_ctl` detached.

## LES-0013 … LES-0045

| LES | Rule | Cause |
|---|---|---|
| 0013 | Create a logical replication slot in its own statement, never in a batch that has written | `psql -c "a; b; c"` is one transaction; the slot refuses it |
| 0014 | PostgreSQL 18 images keep data under `/var/lib/postgresql/<major>/docker`: mount the parent, and check a known database's SIZE after any recreate | the old mapping starts an empty cluster that looks like data loss |
| 0015 | Only the component that durably processed a batch advances the replication position (`ConfirmAsync`) | acknowledging on read would lose a crash window's changes silently (`A_confirmed_position_is_not_redelivered_but_an_unconfirmed_one_is`) |
| 0016 | A new implementation of a mechanism runs the EXISTING suite first, unchanged | the v1 suite in WAL mode found the column-mask gap the new tests missed |
| 0017 | Take a page's last key with `ORDER BY key DESC LIMIT 1` | PostgreSQL has no `max(uuid)` |
| 0018 | `ScalarAsync<T>` rejects NULL on purpose; nullable reads use their own helper | a first start reads NULL columns |
| 0019 | Never stand a fixed delay in for "X has happened" — wait for the event | a slot created later under load misses the changes before it |
| 0020 | Measure the cost before designing around it | a guarded statement trigger costs 1.2%; the tracking INSERT is the 100% |
| 0021 | Emit a WHERE-positive predicate bare; `coalesce((EXISTS …), false)` hides it from the planner | a hashed SubPlan rebuilt 144 k keys per page (2.4 s vs 32 ms) |
| 0022 | Bound the driving keys in a subquery; the resume point is the last KEY read | "join, then LIMIT" hash-joined the whole set per page |
| 0023 | Probe an ORM scope with typed values AND with nulls | EF folds a null comparison to FALSE and drops the table you meant to check |
| 0024 | grep tool-written files for raw control bytes (`[\x00-\x08\x1f]`) | "Binary file matches" was the only tell |
| 0025 | Copy production tables for a benchmark with `COPY (SELECT cols) TO STDOUT` into lean tables, not `pg_dump -t` | defaults call functions the empty database lacks (`performance.md`) |
| 0026 | `EXPLAIN (VERBOSE, FORMAT JSON)` to find relations with schemas; an analysis that finds nothing has FAILED | the digest cache served a stale scope |
| 0027 | A cache test asserts the cache was used | a first sync snapshots and never reconciles, so the test proved nothing |
| 0028 | In SQLite, read values first, then write — a correlated subquery in `UPDATE … SET` sees rows already updated | a swap left both rows equal |
| 0029 | A horizon test asserts the property (reconciliation stops), not an exact count | retention zero races every transaction in the cluster |
| 0030 | Never clear every SQLite pool while any store is open; a store clears its own | `ClearAllPools()` disposed other stores' connections |
| 0031 | A test edit must change the value | a no-op update is not captured |
| 0032 | Protect a dirty row by its DISPOSITION (quarantine), not by skipping it in reconciliation | a revoked, edited row stayed visible forever |
| 0033 | Replacing a provider means writing down the contract it kept (`SqliteNativeTests`): lazy statement compile, pool clear catches in-use handles | both were relied on and nowhere written |
| 0034 | The EF extractor walks EVERY member that owns a column (owned JSON, complex types, converters); NOT NULL checks run after row writers are known; new entities are added with `db.Add` | `AttachmentCount`-style JSON columns vanished from the model |
| 0035 | Canonical rows go back in the columns the device HOLDS (`HeldTables`) | a read-only column broke every push |
| 0036 | Never cancel a token, raise an event or invoke a callback while holding a lock | `Cancel()` ran a callback that took another lock: an 8-hour hang |
| 0037 | Benchmark at the LARGEST size the product must handle; read the plan of a mid-part page; repeat inequality bounds on joined tables; `ANALYZE` fresh key tables | fast at 144 k, quadratic at 500 k (`PagingCostTests`) |
| 0038 | Measure the whole write path one factor at a time | a do-nothing SQLite trigger cost more than the insert (~14 µs/row) |
| 0039 | A bulk path reproduces every per-row invariant (distinct `local_seq` per row) | rows marked dirty together shared one push sequence (23505) |
| 0040 | Measure a small hot hash on the device: use the managed `G9CMd5` | the platform MD5 is a JNI call per hash on Android (3.3× slower) |
| 0041 | Alternate A/B runs and separate one-time costs (JIT, cold connect) from per-sync costs | MessagePack looked slower because it ran first |
| 0042 | Two handlers of one SignalR method must agree on parameter types | the generated client bound acknowledgements to the server DTO |
| 0043 | An optimisation proven on an empty table says nothing about a full one | rebuilding indexes of a full table was up to 2× slower (`RebuildIndexesMinimumGrowth`) |
| 0044 | Put in a resume or cache key only what must be equal for reuse to be correct; validate the rest at use | cursors in the stage key meant no stage ever matched |
| 0045 | An optimisation with a precondition reports when it fails | one foreign trigger silently cost 5× (event 20112) |
