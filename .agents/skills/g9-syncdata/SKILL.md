---
name: g9-syncdata
description: Maintains G9SyncData - offline-first sync (PostgreSQL server, SQLite devices, SignalR, a TypeScript/Lynx twin; NuGet and npm, one version). Use for any change, test, measurement or release in this repository. Using it in an app is the g9-syncdata-host skill.
---

# G9SyncData (maintaining the library)

Read `AGENTS.md` first, then this router, then **only** the references your task names. References live in
`.agents/skills/g9-syncdata/references/`; paths are from the repository root. Adopting the library in an app or running
its server: `.agents/skills/g9-syncdata-host/SKILL.md`.

## Pick the job

| Job | Read |
|---|---|
| Any change at all: the rules, done means, the boundary | `working.md` |
| Understand the whole: packages, contracts, a run, the source map | `architecture.md` |
| Change DTOs, hub names, cursors, tokens, the frame format | `protocol.md`, `protocol-frames.md`, then `decisions-2.md`, `decisions-3.md`, `decisions-4.md` |
| Change the server model, subscriptions, authorisation, conflicts | `server-model.md`, `server-efcore.md`, `server-options.md`; JSON/array merges: `server-merge.md` |
| Change PostgreSQL capture, reads, scopes, push apply, reconcile | `server-postgresql.md`, `server-scopes.md`, `server-push.md` |
| Change the client engine (runs, retries, reconcile, subscriptions) | `client-engine.md`, `client-pull-first.md` (TypeScript), `progress.md` |
| Change the SQLite store (objects, triggers, apply, push batches) | `client-sqlite.md`, `client-apply.md`, `client-push.md` |
| Snapshot files (large first downloads as SQLite files) | `snapshot-files.md`, `snapshot-files-device.md` |
| The TypeScript / Lynx client, or anything both clients share | `typescript-lynx.md` |
| The transport, pokes, timeouts | `transport-signalr.md` |
| Run the right tests | `testing.md`, `testing-android.md`; what proves what: `testing-proofs.md`, `testing-proofs-2.md` |
| Measure, or quote a number | `performance.md`, `performance-server.md`, `performance-device.md` |
| Build, pack, verify a package locally | `build.md` |
| Release a version | `release.md` |
| Why something is the way it is | `decisions.md`, `decisions-2.md`, `decisions-3.md`, `decisions-4.md`; ids `P-xx`/`D-xx`/`Q-xx`/`A-xx`: `design-ids.md` |
| Something surprised you, or a code comment cites LES-xxxx | `lessons.md`, `lessons-2.md`, `lessons-3.md`, `lessons-4.md` |
| Before promising a feature | `limitations.md` |

## Pick the topic

| Topic | Reference |
|---|---|
| Naming, AOT rules, event-id ranges, errors, threading, SQL safety, packages, git, the boundary | `working.md` |
| Packages, the three contracts, a run end to end, where state lives, adding a database, source map | `architecture.md` |
| Metrics, traces, logs, run reports, the server-side change feed | `observability.md` |
| Operations, Hello's model-once, subscription decisions, chunks, commands, idempotency, cursor, pull token | `protocol.md` |
| G9RowBatch header, layouts 1 and 2, keys, values, the reconciliation hash | `protocol-frames.md` |
| Registration, tables, subscriptions, authorisation, conflict rules | `server-model.md` |
| Tables from EF Core, writes through the application, commands | `server-efcore.md` |
| Digest cache, upload hooks, server options | `server-options.md` |
| Store setup, capture objects, trigger and WAL modes, cursor and reads | `server-postgresql.md` |
| Scope templates, provider queries, key sets | `server-scopes.md` |
| Push apply and its order, locks, held values, reconciliation, notifications | `server-push.md` |
| Engine API, queue and priorities, run steps, retry, reconcile, pokes, options | `client-engine.md` |
| SQLite setup, `g9_*` objects, capture triggers, command outbox, revocation | `client-sqlite.md` |
| Apply rules, schema evolution, storage mapping, apply diagnostics | `client-apply.md` |
| Push batching, limits, resequencing | `client-push.md` |
| Snapshot files: wire, server package, engine / device store, Lynx | `snapshot-files.md` / `snapshot-files-device.md` |
| Phases, planned spans, learned weights | `progress.md` |
| Hub protocols, hub, auth, error envelope, pokes, client transport | `transport-signalr.md` |
| AOT and trimming rules and checks | `aot.md` |
| Attributes, inference, generator diagnostics | `source-generator.md` |
| Every error code, retryability, Lynx native codes | `error-codes.md` |
| The twin: packages, Lynx constraints, parity tests, adding something | `typescript-lynx.md` |
| Suites, PostgreSQL for tests, coverage, load, capture modes, harness, faults | `testing.md` |
| Hard limits and open work | `limitations.md` |

People-facing documentation: `README.md` (packed into every NuGet package), `README.fa.md`, `js/packages/*/README.md`,
`js/packages/syncdata/PARITY.md`. History: `CHANGELOG.md`. "The reference app" in these references is the first
production consumer, by role, never by name (`working.md` "The boundary").

## Keep it true

After every task: correct what turned out wrong, add what the next agent needs next to the rule it changes, delete what
went stale, then `node scripts/skills.mjs`. A decision is a row in `decisions-4.md`, a surprise a row in `lessons-4.md`.
Every report ends with a `Knowledge:` line (`working.md`).
