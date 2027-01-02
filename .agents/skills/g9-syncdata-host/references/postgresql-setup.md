# PostgreSQL for G9SyncData: requirements, settings, roles

> **Read this before changing anything about change capture, and BEFORE any deployment that turns WAL
> capture on in a new environment.** It is the record of what was changed, why, what must be
> configured, what must be monitored, and what can go wrong in production.
>
> **Status:** enabled and verified in the local development environment on **2026-09-16**. Not yet
> requested from, or approved by, the production/Ops team — see §8, which is written to be sent to
> them as-is.

## Contents
- 1. What G9SyncData needs from PostgreSQL, and why
- 3. Settings reference
- 4. Roles and authentication
- 7. Development versus production
- 10. Reproducing this from scratch (and the two traps)

---

## 1. What G9SyncData needs from PostgreSQL, and why

G9SyncData v2 captures committed row changes by **decoding the write-ahead log** (the `pgoutput`
plugin, over `Npgsql.Replication.LogicalReplicationConnection`) instead of installing capture triggers
on every synced table.

**Why the change, in one table** — each row is a measured or evidenced property, not a preference:

| | Trigger capture (v1, still supported) | WAL capture (v2 default) |
|---|---|---|
| Cost to the writer | **+147%** on a bulk insert, **+166%** on a bulk update, **+0.072 ms** per single-row statement (v1 benchmark, 144,316 rows) | none — the WAL is written anyway |
| Sees writes from | only statements that reach the triggered table | **every** writer: EF Core, raw SQL, admin tools, migrations, other services |
| Ordering | a timestamp column; the engine it replaced stamped it from `now()` = transaction START, so a transaction that commits after a device syncs is **never delivered, silently** | **commit LSN** — an ordering the database itself defines, with no clock involved |
| Schema footprint | 3 triggers + a tracking table per synced table | **nothing** on the synced tables |
| Failure mode | a broken trigger corrupts capture silently | a stalled consumer retains WAL (see §6 — the real risk, and it is manageable) |

The trigger backend is **kept**, behind the same `IG9ChangeSource` interface, for databases where
logical replication is not available. Choosing it is a configuration change, not a code change.

---

## 3. Settings reference

| Setting | Dev value | Production guidance | Restart? | What it does |
|---|---|---|---|---|
| `wal_level` | `logical` | `logical` | **yes** | Emits enough detail to reconstruct row changes. Without it, slot creation fails outright |
| `max_replication_slots` | `10` | ≥ (number of sync service instances) + existing slots + 2 spare | yes | Slots are a fixed-size shared-memory array |
| `max_wal_senders` | `10` | same as above | yes | One walsender process per active slot connection |
| `max_slot_wal_keep_size` | `2GB` | size against the disk and the tolerated consumer outage (see §6) | no (reload) | Caps WAL retained per slot. Past it, the SLOT is invalidated rather than the disk filling |
| `track_commit_timestamp` | off | leave **off** | yes | Not needed: the pgoutput COMMIT message already carries the commit timestamp |

⛔ **Not on 13.21, 14.18, 15.13, 16.9 or 17.5 (May 2025).** Their logical decoding multiplies invalidation messages between concurrent
transactions (fixed one minor release later: "exponential increase … memory allocation failure"). 40 devices pushing at once kept the WAL sender
busy for over ten seconds on 16.9, and a consumer's run ended the reader with `invalid memory alloc request size`; 16.16 had no delay. Event 7324 warns at the start. A minor update needs only new binaries and a restart.

**Replica identity — deliberately left at the default (primary key).** `REPLICA IDENTITY FULL` would
put the entire *old* row into the WAL for every update and delete, which is a permanent write
amplification on the busiest tables. G9SyncData does not need it: membership is evaluated against the
**new** row, and what the device previously held is known from the client's own digest (the
reconciliation model), not from the WAL. **Do not set `REPLICA IDENTITY FULL` to "make sync easier" —
it is a production write cost paid forever for information the protocol already has.**

**Publications.** One publication per sync deployment, naming exactly the synced tables
(`CREATE PUBLICATION g9sync_<deployment> FOR TABLE ...`). Never `FOR ALL TABLES`: it silently enrols
tables added later, including ones nobody intended to sync, and forces the decoder to filter them out
on every change.

---

## 4. Roles and authentication

- **Measured on 2026-09-16, not assumed:** the privileges split by connection.

  | Connection | Needs | Why |
  |---|---|---|
  | Replication connection (`G9CPostgresWalOptions.ReplicationConnectionString`) | `LOGIN REPLICATION`, `CONNECT` | creates, reads **and drops** the slot; pgoutput needs no right on the tables |
  | Application connection (the data source pushes use) | **nothing beyond what it has today** | an ordinary role can call `pg_logical_emit_message` (verified with a throwaway role that had no REPLICATION attribute and no grants) |
  | Whoever runs `CREATE/ALTER PUBLICATION` | **ownership of the published tables** (or superuser) | PostgreSQL rule for `FOR TABLE` publications |

  If the sync service must not own the tables, Ops creates the publication once and the service runs with `AutoInstall = false`
  (it then refuses to start, with the exact `CREATE PUBLICATION` statement, if the publication is missing).
- It does **not** need superuser.
- In development the container's superuser already qualifies.
- In production, create a dedicated role — it is the only way to tell sync traffic apart in
  `pg_stat_activity` and to revoke it independently:

  ```sql
  CREATE ROLE g9sync_replicator WITH LOGIN REPLICATION PASSWORD '<from the secret store>';
  GRANT CONNECT ON DATABASE app TO g9sync_replicator;
  ```
- **`pg_hba.conf`:** a *logical* replication connection (`replication=database`) is matched by the
  **database name**, not by the special `replication` keyword — that keyword is for physical
  replication. So the entry looks like an ordinary one:

  ```text
  # TYPE  DATABASE   USER                ADDRESS            METHOD
  host    app        g9sync_replicator   <sync service ip>/32   scram-sha-256
  ```
  A missing or wrong entry fails at connect time with a clear error, which is the good case.

---

## 7. Development versus production

| | Development (a local container) | Production |
|---|---|---|
| How settings are applied | `command:` in `docker-compose.yml` | the platform's own config management, with the same values |
| `max_slot_wal_keep_size` | `2GB` | sized against disk and the tolerated outage window; **must not be left unlimited** |
| Role | the container's superuser | dedicated `g9sync_replicator`, no superuser |
| Slots | created and dropped freely by tests | created once per deployment; dropping one forces a re-seed |
| Publication | per test | one per deployment, explicit table list |
| Data | a copy of production | the live database |
| Monitoring | none required | §5 is a prerequisite, not an afterthought |

---

## 10. Reproducing this from scratch (and the two traps)

```powershell
# 1. Settings (in the compose file: postgresql-environment.md)
docker compose up -d
docker exec <container> psql -U <superuser> -d postgres -At -c "select current_setting('wal_level')"   # logical

# 2. Probe: one statement per psql call - see TRAP 1
docker exec <container> psql -U <superuser> -d postgres -c "create database g9sync_wal_probe"
docker exec <container> psql -U <superuser> -d g9sync_wal_probe -c "create table pot(id uuid primary key, code text not null)"
docker exec <container> psql -U <superuser> -d g9sync_wal_probe -c "create publication g9_probe for table pot"
docker exec <container> psql -U <superuser> -d g9sync_wal_probe -c "select pg_create_logical_replication_slot('g9_probe_readable','test_decoding')"
docker exec <container> psql -U <superuser> -d g9sync_wal_probe -c "insert into pot values (gen_random_uuid(),'A-1')"
docker exec <container> psql -U <superuser> -d g9sync_wal_probe -At -c "select data from pg_logical_slot_peek_changes('g9_probe_readable', null, null)"

# 3. ALWAYS clean up - a forgotten slot retains WAL forever
docker exec <container> psql -U <superuser> -d g9sync_wal_probe -c "select pg_drop_replication_slot('g9_probe_readable')"
docker exec <container> psql -U <superuser> -d postgres -c "drop database g9sync_wal_probe"
```
**TRAP 1 — `cannot create logical replication slot in transaction that has performed writes`.**
`psql -c "stmt1; stmt2"` runs the statements in ONE implicit transaction. If anything in it wrote,
slot creation fails. One statement per `-c`, or `\;`-free scripts with autocommit. Cost: one confused
minute on 2026-09-16.

**TRAP 2 — the PostgreSQL 18 image moved `PGDATA`.** The compose file mounts
`postgres-data:/var/lib/postgresql` (the parent), not `/var/lib/postgresql/data`. Mounting the old
path against an 18.x image gives an empty database that looks like data loss. Leave the volume mapping
as it is.

---
