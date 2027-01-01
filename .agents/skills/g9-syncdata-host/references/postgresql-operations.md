# PostgreSQL for G9SyncData: WAL at runtime, monitoring, risks, runbook

## Contents
- 2c. How WAL mode behaves at runtime (what the code actually does)
- 5. Monitoring (what to put on a dashboard before this ships)
- 6. Operational risks, honestly stated
- 8. What the production/Ops team must prepare (send this section as-is)
- 9. Runbook

## 2c. How WAL mode behaves at runtime (what the code actually does)

Selected with `UsePostgreSql(dataSource, o => o.CaptureMode = G9EPostgresCaptureMode.WriteAheadLog)`. Trigger mode stays the
library default because it needs nothing from the server. Design and evidence: ADR-0028 and its amendment.

**At startup, in this order (ADR-0117) — whatever records a change, something always does:**

1. Before anything is changed: `wal_level=logical`, and the slot name is free or this installation's own. ⛔ Slot names are unique in the
   whole CLUSTER: give every database its own `Wal.SlotName`. A slot of another database, another plugin or another G9SyncData schema
   refuses the start and names its owner.
2. A table new to WAL mode, or whose columns changed, first gets **transitional** triggers: they record every writer.
3. The publication is made to match the model, then the slot. What this start cannot vouch for (slot missing, lost, renamed; a table that
   was not published) is written down as a **gap** before the slot is created, so a process killed anywhere hides nothing.
4. **Seed**: a baseline at version 0 for rows never tracked (never sent to devices), column hashes for the others. One full read per table
   while its writers go on: 43,000 rows/s measured on small rows. The sync service answers only afterwards — plan the first start.
5. The triggers are **guarded**: other writers are left to the slot. Each table is locked for a moment. While a long transaction holds it, or
   another process (the old build of a rolling deployment) reads the slot, it stays transitional (event 7317: complete, only dearer); the
   node that reads the slot next finishes it by itself (event 7323).

Two nodes may start together: one does the work, the other waits. A rolling deployment that adds tables or columns is safe: the new build leaves
them to the slot only once it reads the slot itself (ADR-0118). ⛔ Run all nodes with the same capture settings, and do not start the OLD build
again beside the new one after that: it drops changes of tables it does not know. After a full rollback the next new start rescans them.

**With `AutoInstall = false`** entering WAL mode takes two scripts: apply `GenerateInstallScriptAsync`, start, then generate and apply again
(event 7317 asks for it). In between capture is complete. An install made before 1.10.0 needs the script applied once more.

**While running:**

- **Application writes** (EF Core, SQL, tools): the three per-table triggers are present but guarded by
  `WHEN (current_setting('g9sync.origin', true) <> '')`, so they do not fire — measured cost **+1.2%** on a bulk insert. The
  WAL consumer records the change a few milliseconds after commit, including which columns changed (per-column hashes).
  Updates that touch no synced column are skipped.
- **Device pushes**: set `g9sync.origin`, so the guarded triggers track them synchronously as in trigger mode. Before its
  conflict check a push locks its rows and records their current state itself, so **a push never waits for, or depends on,
  the consumer** — a stopped consumer delays deliveries to devices but never blocks or corrupts a write.
- **Capture gap** (slot lost, dropped, or gone after a restore/failover): the slot is re-created and a **rescan** records the
  current state of every key beside the live stream. Unchanged rows are skipped by their hashes, so only rows that actually
  changed during the gap reach devices, as ordinary deltas.
- **Restores, copies, point-in-time recovery and failovers** are detected by the library (ADR-0036): a database with a different OID
  rotates the epoch at startup (event 7350), and a device cursor newer than the database is not trusted. Devices reconcile once; nothing
  needs to be done by hand, but expect one reconciliation per device after such an event.
- **Key-table statistics:** the service role must own the `g9sync` key tables (it creates them) or hold `MAINTAIN`, because a large
  key-set build runs `ANALYZE` on its table (ADR-0035). Without it, event 7336 is logged and large first downloads are slower.
- **`G9CPostgresSyncStore.WaitForCaptureAsync(timeout)`** waits until every committed transaction has been recorded — for a
  server-side write that must be visible on the next pull — and until no rescan is pending. Pushes never need it.
- **Readiness: `G9CPostgresSyncStore.GetCaptureStatusAsync()`** for the host's health check. `IsReady` = started, slot present and read by some
  node, its WAL complete, every table seeded, no rescan pending; the other members say why not (`RetainedWalBytes`, `SafeWalBytes`,
  `SlotsToDrop`, `LastConsumerError`). Same answer on every node. Not ready means late deliveries, never an unsafe push: report it as
  degraded, do not take the node out of rotation. A failed rescan is tried again with back-off (event 7322).
- **Switching back to trigger mode**: the full triggers are installed, the slot is read to its end (or, when it is lost, busy or unreachable,
  every table is compared), then it is dropped. ⚠️ Keep the `Wal` settings for that start: without them only the comparison is possible. A slot
  another process still reads is kept in `g9sync.install.wal_drop_slots` and dropped when it is free (event 7316 until then).

**Metrics** (meter `G9SyncData.Server`): `g9sync.wal.transactions`, `g9sync.wal.rows`, `g9sync.wal.push_transactions_skipped`,
`g9sync.wal.consumer_restarts` (alert on a sustained rate), `g9sync.wal.rescans` (alert on any), `g9sync.wal.capture_wait`
(consumer lag as experienced by callers).

## 5. Monitoring (what to put on a dashboard before this ships)

```sql
-- 1. Slot health and how much WAL each slot is holding. THE metric to alert on.
SELECT slot_name,
       active,
       wal_status,                         -- reserved | extended | unreserved | lost
       pg_size_pretty(pg_wal_lsn_diff(pg_current_wal_lsn(), restart_lsn)) AS retained_wal,
       pg_size_pretty(safe_wal_size)       AS headroom_before_invalidation
FROM pg_replication_slots;

-- 2. Total WAL on disk (the thing that actually fills the volume).
SELECT pg_size_pretty(sum(size)) FROM pg_ls_waldir();

-- 3. Is a consumer connected right now, and how far behind is it?
SELECT application_name, state, sent_lsn, write_lsn, flush_lsn, replay_lsn, reply_time
FROM pg_stat_replication;
```
**Alert thresholds to agree with Ops:**

| Signal | Warning | Critical |
|---|---|---|
| `retained_wal` for any slot | > 25% of `max_slot_wal_keep_size` | > 60% |
| `wal_status` | `extended` | **`unreserved` or `lost`** — a lost slot means a re-seed is required |
| slot `active = false` | longer than 15 minutes during business hours | longer than 2 hours |
| WAL directory size | > 50% of its volume | > 75% |

---

**Digest cache (ADR-0024) — application metrics, no database objects:** `g9sync.digest_cache.bytes` against the configured
`MaxBytes` (memory of the sync service), `hits` vs `misses`, `derivations{reason}` (a steady `dependency` or `too_many_changes`
rate is normal on busy tables; `untracked_dependency` names views that can never be cached), `evictions` (raise `MaxBytes` if
steady). Nothing to do for Ops beyond sizing the service's memory. Why ONE slow reconcile was not served: the `digest sources:` end of
its event 21004 line (1.5.40). Keep `MaxAge` above the longest `ReconcileEvery`; a scope joining a busy shared table is re-derived
after any change to that table (`dependency:<table>`) whatever the cache's size.

**Key sets (ADR-0030) — what to watch:**

```sql
-- How many visibility key sets exist, how big, how old. Expect a handful during syncs and zero when idle.
SELECT count(*) AS sets, sum(row_count) AS keys, max(build_ms) AS slowest_build_ms,
       max(now() - last_used_at) AS oldest_idle
FROM g9sync.key_sets;

-- Space held by the key tables (UNLOGGED), including dead tuples awaiting autovacuum.
SELECT c.relname, pg_size_pretty(pg_total_relation_size(c.oid)) AS size, s.n_dead_tup
FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace LEFT JOIN pg_stat_user_tables s ON s.relid = c.oid
WHERE n.nspname = 'g9sync' AND (c.relname LIKE '%\_keys' OR c.relname = 'key_sets');
```
Application metrics: `g9sync.keyset.rebuilds` should stay near zero (a steady rate means `KeySets.IdleTimeout` is shorter than
real downloads); `g9sync.keyset.build_duration` shows the cost of the scopes themselves; log event 7331 names a scope whose set
exceeded `KeySets.WarnRows`.

## 6. Operational risks, honestly stated

1. **A stalled consumer retains WAL, and unbounded retention can fill the disk and take the database
   down.** This is *the* risk of logical replication and the reason `max_slot_wal_keep_size` is set.
   With the cap, the failure mode degrades from "the database stops" to "one slot is invalidated and
   that sync deployment re-seeds" — recoverable, and visible in monitoring long before it happens.
2. **An invalidated (`lost`) slot cannot be resumed.** The service detects it (and a slot that simply
   disappeared), re-creates the slot and **rescans**: every key's current state is recorded, unchanged
   rows are skipped by their hashes, and only rows that changed during the gap reach devices. Tested, not
   assumed: `Changes_made_while_the_slot_was_gone_reach_devices_through_a_rescan` drops the slot, makes an
   update, a delete and an insert with nothing recording, and asserts a three-row delta. The cost of a
   rescan is one read of every synced table — which is why a lost slot still deserves an incident note.
3. **Slots do not survive a `pg_upgrade`, and are not replicated to a physical standby (before PG 17)
   / need explicit handling after failover.** After any failover or major-version upgrade, the sync
   deployment must expect "slot missing" and re-create it. Same recovery path as (2).
4. **A restored backup has stale or missing slots.** Restoring the database into a new instance means
   re-creating the publication and the slot; the sync service must not assume they exist.
5. **Long-running transactions delay decoding.** A transaction open for an hour holds the decoder at
   its start position; the effect looks exactly like a stalled consumer. Existing long-transaction
   monitoring covers this — make sure it is actually enabled.
6. **`wal_level=logical` costs a little more WAL volume** than `replica` for update-heavy workloads
   (roughly single-digit percent in typical workloads; measure on the real instance before quoting a
   number). It also slightly increases the cost of a full backup, since backups include WAL.
7. **The change requires a restart**, so it needs a maintenance window in production.
8. **Key sets are UNLOGGED tables** (`g9sync.key_sets`, `g9sync."*_keys"`). They are not written to the WAL, so they are not
   replicated, cannot be read on a hot standby, and are truncated after a crash. All three are safe by design — a missing set
   is rebuilt on the next page — but the sync server must connect to the **primary**. Space: roughly 50–60 bytes per key
   including the index; a 144 k-key set is about 8 MB while its part downloads, then deleted (dead tuples until autovacuum).
9. **Reconciliation creates short-lived temp tables** for scopes that use key tables, only when a device's digests differ.
   Each is one `pg_class` entry created and dropped at commit, the same pattern the push staging tables already use; heavy
   reconciliation traffic adds catalog churn that autovacuum on `pg_class`/`pg_attribute` absorbs.

## 8. What the production/Ops team must prepare (send this section as-is)

**Before the first deployment of G9SyncData with WAL capture:**

1. **Set `wal_level = logical`** on the primary. *This requires a database restart* — schedule a
   maintenance window.
2. **Confirm `max_replication_slots` and `max_wal_senders`** are at least (current usage + 2). Both
   also require a restart, so set them in the same window.
3. **Set `max_slot_wal_keep_size`** to a value the WAL volume can absorb (we suggest starting at a size
   equal to ~2 hours of peak WAL generation, measured on the instance). This one is a reload, not a
   restart. **Do not leave it unlimited.**
4. **Create the role** `g9sync_replicator` (LOGIN + REPLICATION, CONNECT on the database, nothing else), and put the password in the existing secret store. The application's existing role
   needs **no** new privilege (measured, §4).
4b. **Decide who owns the publication.** Either the sync service's role owns the synced tables, or Ops runs
   `CREATE PUBLICATION g9sync FOR TABLE <the synced tables>;` once and we deploy with `AutoInstall = false`.
5. **Add the `pg_hba.conf` entry** for the sync service's address against the *database name* (not the
   `replication` keyword) and reload.
6. **Add the monitoring in §5** — slot retained WAL, `wal_status`, slot inactivity, WAL directory size
   — with the thresholds in §5 agreed and alerting to the on-call rotation.
7. **Confirm the runbook in §9** is accepted, in particular who may drop an invalidated slot.
8. **Tell us the WAL volume size and the current peak WAL rate** so (3) can be sized with evidence
   rather than a guess.

**Command log (ADR-0025):** `g9sync.commands` holds one row per executed device command for `CommandLogRetention` (90 days), the
window in which a resent command is recognised. Size it like an audit table: rows × ~200 bytes plus the handler's result JSON.

**New objects in the `g9sync` schema only (no action needed, for awareness):** UNLOGGED visibility key-set tables (see §6
item 8). Point the sync service at the primary, never at a read replica.

**What does change on the application tables, stated precisely:** each synced table carries three
statement-level triggers, guarded so they fire only inside G9SyncData's own push transactions. For every
other writer they cost **+1.2%** on a 200,000-row bulk insert (measured; an unguarded tracking trigger costs
+102%). There are **no new columns, no `REPLICA IDENTITY` change and no schema migration** on application
tables; all tracking lives in the `g9sync` schema. The first start in WAL mode reads every synced table once
(seeding) — schedule that start, like the restart in (1).

## 9. Runbook

**A slot is holding too much WAL (`retained_wal` rising, `wal_status = extended`)**
1. Is the consumer running? `pg_stat_replication` shows a connected walsender if it is.
2. If the service is down and will stay down: **drop the slot deliberately** rather than letting it
   hold WAL — `SELECT pg_drop_replication_slot('<slot>');`. On restart the service recognises the gap,
   re-creates the slot and rescans; only rows changed meanwhile move to devices.
3. If the service is running but not confirming, capture its logs before restarting it; a consumer that
   reads but never confirms is a bug and the logs are the evidence.

**A slot is `lost` / `unreserved`**
No manual step is required: the service drops and re-creates it and rescans (`g9sync.wal.rescans` increments; log event
7311/7313). Watch `g9sync.install.wal_rescan_pending` return to `false`. Record the incident — repeated occurrences mean
`max_slot_wal_keep_size` is too small for the real outage profile.

**A copy of the database beside its original (production restored onto a development cluster)**
Give the copy its own `Wal.SlotName`; with the original's name the start is refused. The copy then makes its own slot and rescans. It never
touches the original's slot, although it remembers its name. Devices of the copy reconcile once (new epoch).

**The publication was dropped** — make it again (with `AutoInstall` a restart does). The service gives up the slot (event 7325) and rescans.

**After a failover, restore, or major-version upgrade**
Assume the slot is gone. Start the service: with `AutoInstall` it re-creates the publication and the slot and
rescans the gap; without it, re-create the publication first. Verify decoding with the probe in §10. A **restored**
database also carries `g9sync.install.wal_slot` from its source, which is exactly what makes the rescan happen.

**Rolling back the whole thing**
FIRST start the service with `CaptureMode.Triggers` and the old `Wal` settings, so that it reads and drops the slot; check
`GetCaptureStatusAsync().SlotsToDrop` is empty. Then drop the publication, set `wal_level=replica`, restart (PostgreSQL does not start with a
logical slot left over). No application data is affected in either direction.

---
