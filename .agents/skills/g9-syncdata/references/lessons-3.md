# Lessons LES-0071 … LES-0095

Load, concurrency, conflicts, the Dotmim cut-over, copies and the push's fixed cost. How lessons are written: `lessons.md`.

| LES | Rule | Cause |
|---|---|---|
| 0071 | When two counters cover different sets, expose the measured one (`Accepted`), never derive a third by arithmetic | `Pushed − Rejected` hid accepted rows next to device-refused ones |
| 0072 | A change the server's policy did not take still needs a visible end on the device: `KeepLostConflicts` parks exactly what was lost | a tree move lost to an office edit vanished without a word |
| 0073 | A check-then-act under READ COMMITTED needs the lock BEFORE the check (ADR-0075) | two pushes of one row both found no conflict; the second overwrote the first |
| 0074 | An admission scheme is only as good as its least-bounded door: Hello and PlanPull take `MaxConcurrentPlans` slots; the store warns when limits exceed the pool (event 22030) | a reconnect storm waited inside Npgsql's pool until `G9S-SRV-ERROR` |
| 0075 | Compare edit times on the clock that stamped the change (the database's), taking the Hello round trip's midpoint | Hello reported the app server's clock |
| 0076 | A listener that only reads proves its connection (`ListenerHeartbeat` 30 s, `SELECT 1`) | a half-open connection would have stopped every poke until restart |
| 0077 | Lock every row a push touches in one global order before applying | pushes deadlocked 24 times in 25 |
| 0078 | Every wrong shape of a server parameter is "unsupported value for X", never a bare server error; cover the resolver | `Guid.Parse` and `checked()` threw past the resolver |
| 0079 | A retirement cleans what the OLD system put there (`RetireTablesOutsideModel`), keeping tables with unsent work | Dotmim triggers on unsynced tables kept the fast path off forever |
| 0080 | "No base version" is not "no conflict": an imported change marks every server-changed column; the app must say where a row came from before "send again" | an office column came back as a kept conflict |
| 0081 | Two situations that need different actions need two codes (`G9S-REJ-PERMISSION`, `-OUTSIDE-SCOPE`, `-LEAVES-SCOPE`) | a consumer re-armed every permission refusal and looped |
| 0082 | A task shared by several waiters observes its own fault | an abandoned shared connect surfaced as an unobserved task exception (a crash page) |
| 0083 | An xid means something only in the cluster that issued it: a new identity freezes every captured xid to 3 | a restored dump hid its newest rows behind a lower xid counter |
| 0084 | A watermark belongs to the scope that advanced it: the Dotmim import takes, per table, the newest sync of the scopes listing it | a device-wide minimum re-sent a month of uploaded work |
| 0085 | Nothing reported lost that was not: a kept conflict drops columns the canonical row already holds (`ConflictsSameValue`) | the same value saved on two devices showed as refused |
| 0086 | Decide "is this a change" on the server (`DropHeldValuesAsync`, ADR-0077), compare at the server's precision (timestamps to the microsecond), count only pushed columns | a resent identical row was a conflict on every client version |
| 0087 | State a server keeps per connection (groups) is rebuilt by whatever re-creates the connection: the transport resends Hello on `Reconnected` | no poke arrived after an automatic reconnect |
| 0088 | A failure that depends on one row's data ends at that row: `G9S-REJ-MALFORMED` on the device; a check that mirrors a writer feeds it exactly what the writer gets | an empty text in a GUID column failed every push forever |
| 0089 | When a bulk path's per-row decision is a constant for most rows, make it once for the set (`disposeReleasedRowsBySet`) | releasing a site cost four statements per row (15.2 s → 4.1 s) |
| 0090 | Adoption needs an end (`ReleaseUnclaimedRowsAsync`); a reconcile compares versions, so served-value changes need `RefetchRowsAsync`; a When filter may read only synced columns (`UntrackedWhenColumns`); never join two table-valued functions | adopted rows stayed forever; a When column outside the allow-list never moved rows |
| 0091 | An engine method is not released until its TypeScript twin is; a release checks `js/packages/syncdata/PARITY.md` for what it adds | 1.5.19 shipped two .NET-only methods |
| 0092 | Measure a no-change run with many subscriptions: quiet deltas are not planned (`HasChangesAsync`), cursor checks are one query, Hello sends the model once per connection | a no-change sync cost ~22 ms per held subscription |
| 0093 | Before calling sync slow per row, compare a big and a small push: a constant time is round trips and fixed overhead; a path that works per row is a defect (ADR-0078 … 0081); test a repair against the state a device is in mid-upgrade | 1,243 parents written before their children crawled for half an hour per sync |
| 0094 | Time a SQL function inside a per-row statement, not alone: a nested set-returning SQL function given a non-constant argument is not inlined (~5 ms a call), and a CTE that re-reads two others for one boolean cost 12 ms a row; one materialized expansion and one aggregate made `merge_list` 4× faster. Profile with `auto_explain.log_nested_statements` | the first merge cost 17 ms a row at 1,000 elements and 24 s for a 2,000-row push |
| 0095 | A mismatched-bucket share says nothing about the size of a difference: a 300k-row table has ~1,170 rows a bucket, so 1 % scattered changes mismatch all 256. Estimate from smaller cells (sampled), and measure a reconciliation on the device's path - per-row statements across a bridge, not bytes, dominate; a seeded benchmark must write AFTER capture is installed or no tracking row moves | the 1.5.24 client handed over only past 100k fetched rows, so a 99k-row site went key by key for 33 s on Node and minutes on a device |
