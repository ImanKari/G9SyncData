# Design ids: P-xx, D-xx, Q-xx, A-xx

The library was designed from a written study of the sync engine it replaced. Code, tests, ADRs and references cite that
study's ids; this is their dictionary. The study itself is history (Git, before the skills): where it and a reference
disagree, the reference and the code are right. `P` = a problem the old engine had, `D` = a v1 design decision, `Q` = a
question the owner answered, `A` = a v2 design answer.

## Problems the library exists to remove (P)

| Id | The problem in the engine it replaced | Answered by |
|---|---|---|
| P-01 | Server watermark from transaction START time: a transaction that commits after a sync is never delivered | D-01/02, ADR-0005 |
| P-02 | Device watermark from the wall clock: a clock moved back strands local rows | D-03, ADR-0022 |
| P-03 | Unordered apply against partial unique indexes: one 23505 turned every later statement into 25P02 | D-10, ADR-0017 |
| P-04 | One poison row blocked the whole scope forever, both ways | D-10, ADR-0017 |
| P-05 | Scope schemas frozen at first provisioning: every column change re-downloaded everything | D-08 |
| P-06 | Client tables never altered: drift and crashes | D-08 |
| P-07 | Provisioning traps: DDL inside a device's first sync, a bad filter failing on a device instead of at boot | the model validated at server start |
| P-08 | Filters only selected; nothing ever left a device | D-04, D-07, ADR-0026 |
| P-09 | Reinitialise wiped shared tables unfiltered | D-07 |
| P-10 | Scope identity was name + case-sensitive parameter hash; a null parameter meant no filter | canonical keys (ADR-0006), parameter validation |
| P-11 | Several scopes owning one table, each with full reset authority | D-04 (membership bits) |
| P-12 | One session and several round trips per scope | D-11 (one connection, one Hello) |
| P-13 | Server session in process memory: single instance, a restart killed syncs | signed stateless pull tokens |
| P-14 | Bulk apply toggled triggers with DDL inside the transaction | ADR-0034 (per-connection switch) |
| P-15 | JSON batch files, reflection, interpreted on iOS | D-11, D-14, ADR-0003 |
| P-16 | A forced blocking GC per scope (an ANR) | D-14: never `GC.Collect` |
| P-17 | No secondary indexes on client tables | the store creates declared indexes |
| P-18 | No totals up front; progress guessed and stuck at 100% | D-12 (`progress.md`) |
| P-19 | Errors as string markers inside exception messages | codes (`error-codes.md`), ADR-0015 |
| P-20 | Pending counts waited behind a running sync | D-13: status reads are plain indexed reads |
| P-21 | Row-level conflicts, whole-row uploads | D-09, ADR-0031 |
| P-22 | Uploads not idempotent | D-05 (batch id in the same transaction) |
| P-23 | Uploads not authorised per row | write authorisation before and after the apply |
| P-24 | No tombstone horizon, no "too far behind" | the horizon + `ResyncRequired` |
| P-25 | Type friction (`jsonb` casts, unsupported types) | D-08 type map |
| P-26 | One huge device transaction per run | D-06 staging, ADR-0053 slices |
| P-27 | Server code reading the engine's internals | D-15, ADR-0018 |
| P-28 | Scope explosion for on-demand lists | ephemeral subscriptions (ADR-0013) |

## v1 decisions (D)

| Id | Decision |
|---|---|
| D-01/02 | Statement-level triggers + `xid8`; the cursor is a PostgreSQL snapshot (ADR-0005, ADR-0007) |
| D-03 | Client capture into one metadata table with a monotonic local sequence and a dirty-column mask |
| D-04 | Tables defined once; subscriptions are row sets; rows carry membership |
| D-05 | One global, ordered, idempotent push |
| D-06 | Stage-then-commit pull (resumable staging, atomic apply) |
| D-07 | Hash-bucket reconciliation replaces reinitialise (ADR-0012) |
| D-08 | No scope versions: the client declares its columns, the server sends the intersection, the library owns client DDL |
| D-09 | Optimistic concurrency with a base version; column merge and HLC last-writer-wins as policies |
| D-10 | Rejected rows are quarantined, not fatal; bisection finds the real error; ordered apply for partial unique indexes |
| D-11 | One SignalR hub: typed control messages, compressed binary chunks, pokes from `LISTEN/NOTIFY` |
| D-12 | A deterministic progress model |
| D-13 | One engine per database with a priority queue; status reads never wait; cadence is data |
| D-14 | No per-row object graphs, pooled buffers, no `GC.Collect`, AOT-clean |
| D-15 | A server-side change feed for in-process consumers (ADR-0018) |
| D-16 | Observability built in (ADR-0019) |

## Owner answers (Q) and v2 answers (A)

`Q` ids exist in both studies: the v1 question comes first; "also:" is what the same id means in the v2 study, which is
what an ADR's status line ("v2 A-06 / Q-01") cites.

| Id | Question → answer |
|---|---|
| Q-01 | Own repository and pipeline → yes; also: capture modes (ADR-0021) |
| Q-02 | G9 naming conventions → yes (`working.md`); also: EF Core as an adapter (ADR-0023) |
| Q-03 | Push failure policy → isolate rejections; also: the digest cache (ADR-0024) |
| Q-04 | Default conflict policies → server wins, column merge where needed; also: commands (ADR-0025) |
| Q-05 | Partial unique indexes → ordered apply (ADR-0079); revocation (ADR-0026) |
| Q-06 | AOT-safe MessagePack → done (ADR-0039); revocation retention (ADR-0026) |
| Q-07 | Server-built snapshot files → first rejected (ADR-0041), then built (ADR-0072); the shadow pilot (ADR-0033) |
| Q-08 | Revoked data → configurable, delete by default (ADR-0026); ordering authority (ADR-0022) |
| Q-09 | Tombstone horizon → 30 days |
| A-01 | The server model comes from the application's EF Core model (ADR-0023) |
| A-02 | Visibility as an EF `IQueryable` per caller (ADR-0029) |
| A-03 | Three delivery tiers, no reinitialise; the digest as core protocol (ADR-0024, ADR-0026) |
| A-04 | Writes as intents executed by server code (ADR-0025) |
| A-05 | Conflict resolution as a rule pipeline (ADR-0031) |
| A-06 | WAL capture, triggers as the fallback (ADR-0021, ADR-0027, ADR-0028) |
| A-11 | The client store on the app's own SQLite stack (ADR-0032) |
