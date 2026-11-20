# PostgreSQL for G9SyncData: preparing an existing server, its image and a copy of production

What it takes to turn an existing PostgreSQL (a developer's container, a QA server holding a copy of production) into one
G9SyncData can run on, in WAL mode included, and the traps a real migration of such a server met. Settings and roles:
`postgresql-setup.md`; running WAL mode: `postgresql-operations.md`.

## Contents
- Settings belong in the declaration, not in the volume
- Prove decoding end to end
- The image: PostGIS and the data directory
- A restore that "succeeded" without its core tables
- A restore script worth trusting
- Taking a copy of production safely

## Settings belong in the declaration, not in the volume

Pin the server settings where the deployment is declared (a compose file's `command:`, a configuration file under
version control), not with `ALTER SYSTEM`, which writes `postgresql.auto.conf` inside the data volume — invisible to anyone
reading the declaration and lost when the volume is recreated. Keep the previous declaration beside the new one.

```yaml
    command:
      - "postgres"
      - "-c"
      - "wal_level=logical"            # REQUIRED for WAL capture; the only setting that needs a restart
      - "-c"
      - "max_replication_slots=32"     # one per sync deployment plus headroom (a WAL-mode test suite takes one per test database)
      - "-c"
      - "max_wal_senders=32"
      - "-c"
      - "max_slot_wal_keep_size=2GB"   # the safety valve: a stalled slot cannot fill the disk
```

Recreate the container (the named volume keeps the data), then verify the setting AND a known database's size — an image
change that maps the volume wrong starts an empty cluster that looks like data loss (LES-0014):

```sql
select current_setting('wal_level'), current_setting('max_slot_wal_keep_size');   -- logical | 2GB
select pg_size_pretty(pg_database_size('<a database you know>'));
```

## Prove decoding end to end

Do not assume the setting works: in a scratch database create a publication, a `test_decoding` slot (readable) and a
`pgoutput` slot (what the store uses), insert, update and delete a row, read both slots, then DROP the slots and the
database — an abandoned slot retains WAL until the disk fills. Create a slot in its own statement, never in a batch that
has written (LES-0013).

## The image: PostGIS and the data directory

- A plain `postgres:<major>` image ships no PostGIS. A schema with geometry columns (NetTopologySuite maps
  `Point`/`Polygon` to `geometry`) fails its migrations with `0A000: extension "postgis" is not available`. Use the
  official `postgis/postgis:<major>-<version>` image of the SAME major: the data directory is reused unchanged (a minor
  version move is safe).
- The extension is created per database (the image does it only for a freshly initialised one):
  `CREATE EXTENSION IF NOT EXISTS postgis;`.
- PostgreSQL 18 images keep data under `/var/lib/postgresql/<major>/docker`: mount the PARENT folder.

## A restore that "succeeded" without its core tables

A dump restored onto a server without the extensions its schema needs skips every dependent object SILENTLY — and every
table that depends on them. One such copy looked healthy (its full size, most of its tables) while 27 core tables — every
table with a geometry column, and one that referenced them — were missing: the applications could not run against it, and
the next EF migration stopped at `42P01 relation … does not exist`.

- **A restore is verified by its table list, not by its exit code or its size**: script the model
  (`dotnet ef dbcontext script -o model.sql`), extract the `CREATE TABLE` names and compare them with
  `information_schema.tables`. It takes a minute.
- **Install the extensions BEFORE restoring**, always: they are a prerequisite of the schema.
- `pg_restore: warning: errors ignored on restore: N` is a failure, not a warning.

## A restore script worth trusting

| Guard | Why |
|---|---|
| Read the dump's TOC first and refuse when the target lacks a required extension (`pgcrypto`, `postgis`, …) — before anything is dropped | would have stopped the incomplete copy above |
| Any ignored restore error fails the run, first errors printed; an explicit switch opts out | hundreds of ignored errors were reported as "OK with warnings" |
| After the restore, every TABLE of the dump must exist in the target, missing ones listed | a restore can come up short with no error left in the log |
| The default target is the local instance; shared and production hosts are refused unless an explicit switch names them | restore, rename and clone paths run `DROP DATABASE`, terminate sessions and alter databases |

Test each guard against real artefacts (a real dump's TOC, a real failed log, a server missing an extension).

## Taking a copy of production safely

`pg_dump --format=directory --no-owner --no-privileges` is read-only: ACCESS SHARE locks only, so it never blocks reads or
writes; it makes DDL on the source wait until it finishes, and `--jobs N` adds N connections of read load. Never restore
onto, rename or drop anything on the production host. A restored copy gets a new identity the first time a sync server
starts on it (`hosting.md` "Restored and copied databases").
