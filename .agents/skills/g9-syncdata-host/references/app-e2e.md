# The consumer's end-to-end suite

The library's suites prove the engine; they cannot prove YOUR model, scopes, validators and write order. A consuming app
keeps its own end-to-end suite: the real server project, a real disposable PostgreSQL with the app's schema, and devices
built from the app's own mirror model. Every sync incident a field app had was a one-line change somewhere in that
contract — a table registered one line too early, a column one side stamped, a date in another form, an empty GUID.

## Contents
- The rule
- What counts as a sync change
- Scenarios every writable table needs
- Contract tests
- Running it
- Coverage
- Writing a scenario

## The rule

A change that can change what a device uploads or downloads, or how the server judges it, is done only when the suite
covers it with scenarios and the whole suite passes. A field bug gets a scenario that FAILED before the fix, named after
the case. Coverage of the sync code does not go down.

## What counts as a sync change

The sync model (a table, a column option, a subscription, a scope query, a `whenSql`), validators, transformers, delete and
effect handlers, the auth provider, host settings; the EF model of a synced table (an entity, a configuration, the
`DbContext`'s save logic, a migration that changes a column, index or foreign key); the device's mirror entities, the
engine's options, any data service that WRITES a synced table (insert, update, delete, the order of writes in one action);
a G9SyncData version bump.

## Scenarios every writable table needs

Write the sequence the APP actually issues (link the app's own write class into the tests when you can):

- offline, then online; the office editing the same row — same column, other column, same value, deleted;
- two devices at once; a resend (a restored backup, a lost acknowledgement);
- parent + children in one push AND parted across two pushes; child-first deletes;
- a row of a site the user may not open; a permission revoked with work pending; the same write repeated;
- the action at BLOCK size, with a small `PushBatchRows` so it crosses batch boundaries, more refusals than the cap, and
  the queue in the order an older build wrote it (`contract-design.md` "The batch-boundary review").

**Nothing lost silently** in every refusal scenario: the row is on the device's rejection list (or in quarantine) with its
reason, and the server is consistent.

## Contract tests

- **Model contract:** every required server column is carried by the mirror entity, every declared type equals the
  server's, every writable table is authorised by some subscription.
- **Upload order:** build the model the way the host does and fail on every foreign key between two writable tables whose
  parent is registered later.
- **Device capture:** rows written the way the app writes them (its ORM, its date form) produce exactly the pending
  changes expected.

## Running it

- A DISPOSABLE PostgreSQL (with PostGIS if the schema needs it) — never a shared server: the suite creates and drops its
  databases. A default container is too small for a parallel suite (`53300 too many clients`, `53200 out of shared
  memory`); size it:
  `docker run -d -p 127.0.0.1:15434:5432 --shm-size=1g -e POSTGRES_PASSWORD=<pw> postgis/postgis:18-3.6 -c max_connections=400 -c max_locks_per_transaction=512 -c shared_buffers=256MB -c fsync=off -c synchronous_commit=off`.
  A burst of failures in the same second is the server, not the code; on a smaller server lower the test parallelism.
- Build the schema once into a template database and create each test's database from it; two runs on one server must
  use different database prefixes, or each sweeps the other's template.
- Without a database every scenario SKIPS: a green run without one proves nothing — say so.
- Before a library release, run the suite against the library's source (a source-mode switch in the consumer), then
  again in package mode on the released version.

## Coverage

Collect coverage for the server project only (`--collect "XPlat Code Coverage"` with an `Include=[<ServerAssembly>]*`
filter): without the filter the collector instruments everything and can spin for half an hour writing nothing. Sum the
sync classes; name the lowest files as the next scenarios.

## Writing a scenario

A scenario reads like the field: the device does X offline, the office does Y, the device syncs, then asserts the server
rows, the device rows, the pending count, the rejection list (with code, SQLSTATE and constraint) and that no row is
missing anywhere. Assert the property, not an exact number that depends on timing; when a cache or a fast path is the
point, assert it was used.
