# Hosting the sync server in production

Settings, limits and operations of a deployed G9SyncData server. Where the hub sits (IIS, nginx, a load balancer, TLS on
phones) is the transport's topic: the G9SignalRSuperNetCore repository's `g9-signalr` skill, reference `hosting.md`.
PostgreSQL itself: `postgresql-setup.md`, `postgresql-operations.md`.

## Contents
- Settings that must be set
- Admission and the connection pool
- Hosts without WebSockets, slow links, time limits
- Snapshot files on a server
- Start-up checks and capture rebuilds
- Restored and copied databases
- What to watch

## Settings that must be set

| Setting | Why |
|---|---|
| `TokenSigningKey` (≥ 32 bytes), shared by every instance; `RequireTokenSigningKey = true` | without it each process signs pull tokens with its own random key: every restart and deploy discards pulls in flight, and instances refuse each other's tokens |
| `PreviousTokenSigningKeys` during a rotation | verify old tokens, sign with the new one: rotation discards nothing |
| `CloseOnAuthenticationExpiration` on the hub | an expired token ends the connection; the device refreshes (`scheduling.md`) |
| `EnablePokes` | devices learn about office edits in seconds instead of at the next timer |
| The data source with every Npgsql plugin the application's `DbContext` uses | row writers run the application's EF Core on the store's connection |

Keep secrets (the signing key, connection strings) in the host's secret store, never in a repository.

## Admission and the connection pool

`MaxConcurrentPulls` (48), `MaxConcurrentPushes` (32) and `MaxConcurrentPlans` (16), plus the host's own needs, must fit
the database pool (Npgsql's default is 100); the store warns at start when they can exceed it (event 22030). A request that
waits longer than `AdmissionWait` gets `G9S-SRV-BUSY` (retryable). On a shared database set them well below your share of
`max_connections`: a fleet reconnecting after an outage otherwise exhausts everyone's pool.

## Hosts without WebSockets, slow links, time limits

- An IIS site without the WebSocket feature serves LongPolling: one message per poll, and the server drops a connection
  after its disconnect timeout without a poll. Pages are bounded by bytes (`MaxPageBytes`, 1 MiB) so a wide table (an avatar
  per row) never sends a 17 MB message; never "fix" drops by raising the disconnect timeout.
- Client limits: Hello 60 s, PlanPull 5 min (a large site's first plan can take tens of seconds), push 10 min, 120 s of
  silence on a stream — each a retryable `G9S-NET-FAILURE` that drops the connection and resumes from the staged point.
- A proxy or tunnel in front of the hub must pass binary bodies untouched: one that rewrote a binary Hello it took for form
  text left devices waiting with no error (LES-0066).
- Stateful reconnect needs WebSockets end to end and costs a buffer per connection: off unless measured useful.

## Snapshot files on a server

`UseSnapshotFiles()` needs a native SQLite bundle on the server (linux-x64 is in the bundle) and a directory with an LRU
size cap and a free-space floor. In a container keep that directory on a volume, or every deploy rebuilds every file.
Leave `SegmentBytes` at 1 MiB once the devices are on 1.8.0: they ask for smaller messages on a slow link themselves; for older ones
it is the message size, and 512 KiB is a fair middle. Opt chatty or per-user subscriptions out (`G9ESnapshotFilePolicy.Never`); ephemeral subscriptions never get files.

## Start-up checks and capture rebuilds

- At start the store checks every declared table and column against the live database: a missing column stops the start
  (behind IIS: 500.30). Additive migrations run BEFORE the new server starts.
- Capture is rebuilt only by a server start: the store hashes its generated trigger SQL and reinstalls on a difference (log
  "Installed change capture for …"); without install rights it refuses to start. ⛔ A migration that drops or renames a
  column of a synced table breaks every UPDATE on that table (`42703` inside the capture trigger, from every writer) until
  the sync server restarts — PostgreSQL does not track a PL/pgSQL body's columns. Restart it right after such a migration.
- A developer's host installs capture only on the database it names; deployed hosts on every database they serve.

## Restored and copied databases

A restored, copied or failed-over database gets a new identity at the next start: the epoch rotates, every captured xid
is frozen (a dump's xids mean nothing in the restoring cluster), devices reconcile once and lose nothing. A copy rotated by
an old library version may keep unusable xids: on THAT copy only (never a shared database) set
`g9sync.install.database_oid = 1` and restart the server, so it re-runs the identity change.

## What to watch

| Signal | Meaning |
|---|---|
| Event 21003, the push line | a push's time split: authorisation, waiting for a slot, receiving, applying, after commit |
| Event 22010 (Warning) | a refused upload row: table, key, code, SQLSTATE |
| Events 21007 / 21008 at start | token signing key ephemeral / configured |
| `g9sync.server.refused` | admission refusals (busy) |
| `g9sync.server.effects.pending` / `.failed`, `AddG9SyncEffects()` health check | durable effects; alert on failed, never use it as a readiness probe |
| Replication slot lag (WAL mode) | `postgresql-operations.md` |
