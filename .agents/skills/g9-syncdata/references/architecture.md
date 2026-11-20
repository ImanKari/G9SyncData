# Architecture

The packages, the three contracts that keep databases and transports out of the engines, one run end to end, where state lives, and the source map.

## Contents
- Packages and dependencies
- The three contracts
- A run, end to end
- Where state lives
- Adding another database
- Source map

## Packages and dependencies

```mermaid
graph TD
    ABS[G9SyncData.Abstractions] --> PROTO[G9SyncData.Protocol]
    PROTO --> SRV[G9SyncData.Server]
    SRV --> PG[G9SyncData.Server.PostgreSql]
    SRV --> SRVSR[G9SyncData.Server.SignalR]
    PROTO --> CLI[G9SyncData.Client]
    CLI --> SQL[G9SyncData.Client.Sqlite]
    CLI --> CLISR[G9SyncData.Client.SignalR]
    SRV --> TEST[G9SyncData.Testing]
    CLI --> TEST
    GEN[G9SyncData.SourceGenerators] -. analyzer .-> APP[App]
    PG --> NPG[(Npgsql)]
    SQL --> MDS[(SQLitePCLRaw.core)]
    SRVSR --> G9S[(G9SignalRSuperNetCore.Server)]
    CLISR --> G9C[(G9SignalRSuperNetCore.Client)]
```
| Project | TFM | AOT | Depends on |
|---|---|---|---|
| Abstractions | net10.0 | yes | — |
| Protocol | net10.0 | yes | Abstractions |
| Server | net10.0 | yes | Protocol, M.E.DI/Logging/Options/Hosting abstractions |
| Server.PostgreSql | net10.0 | yes | Server, Npgsql |
| Server.SignalR | net10.0 | yes (hub ctor `RequiresDynamicCode`) | Server, ASP.NET Core, G9SignalRSuperNetCore.Server |
| Client | net10.0 | yes | Protocol |
| Client.Sqlite | net10.0 | yes | Client, SQLitePCLRaw.core (ADR-0032) |
| Client.SignalR | net10.0 | yes | Client, SignalR.Client, G9SignalRSuperNetCore.Client |
| SourceGenerators | netstandard2.0 | n/a (compiler) | Roslyn |
| Testing | net10.0 | yes | Server, Client |

The plan's netstandard2.1 targets for Abstractions/Protocol were dropped (ADR-0004).

## The three contracts

Everything database- or network-specific sits behind one interface, which is what lets another database or transport
be added without touching the engines:

| Contract | Implementations | Owns |
|---|---|---|
| `IG9SyncServerStore` (`src/G9SyncData.Server/Storage`) | `G9CPostgresSyncStore` | capture install, snapshots, reads, push apply, reconcile digests, notifications, tombstone cleanup |
| `IG9SyncClientStore` (`src/G9SyncData.Client/Storage`) | `G9CSqliteSyncStore` | local tables and capture, subscriptions and membership, push batches, staging, apply, digests, reports |
| `IG9SyncTransport` (`src/G9SyncData.Client/Transport`) | `G9CSignalRSyncTransport`, `G9CInMemorySyncTransport` | connect, Hello, Push, PlanPull, Pull, Reconcile, FetchRows, pokes |

The engines (`G9CSyncServerEngine`, `G9CSyncEngine`) hold every protocol rule and never see SQL or sockets.

## A run, end to end

```mermaid
sequenceDiagram
    participant App
    participant Engine as G9CSyncEngine
    participant Store as SQLite store
    participant Hub as G9SyncHub → G9CSyncServerEngine
    participant PG as PostgreSQL store
    App->>Engine: Run(request)
    Engine->>Hub: Hello (client tables, subscriptions + cursors)
    Hub->>PG: negotiate columns, decide per subscription (Ok / Initial / Reconcile / Resync)
    Engine->>Store: BuildPushBatch (dirty rows, local order)
    Engine->>Hub: Push(batch id, frames)
    Hub->>PG: one transaction: stage → authorise → validate → apply (bisect on error) → store result
    Engine->>Store: ApplyPushResult (accepted, rejections, canonical rows)
    Engine->>Hub: Reconcile (digests) for subscriptions that need it
    Engine->>Hub: PlanPull (exact counts, signed token, new cursors)
    loop per page
        Hub->>PG: read part page
        Engine->>Store: StageChunk (resume point)
    end
    Engine->>Store: ApplyStagedPull (atomic, stores cursors)
    Engine->>App: RowsApplied, post steps, RunCompleted
```
Order matters: push runs **before** pull so the pull sees the device's own accepted edits and never overwrites a
pending one (dirty rows are also protected at apply time).

## Where state lives

| Side | State | Location |
|---|---|---|
| Server | install epoch, table ids, column lists, tombstone horizon | `g9sync.install`, `g9sync.tables` |
| Server | per-row change xid, version, deleted flag, change mask, column versions | one tracking table per synced table in `g9sync` |
| Server | per-client last push batch and its stored result | `g9sync.clients` |
| Server | nothing per session | the server is stateless between calls; pulls resume with a signed token |
| Client | everything else | `g9_*` tables inside the app's SQLite file (`client-sqlite.md`) |

## Adding another database

- **Server:** implement `IG9SyncServerStore`. The hard requirements are an exact, stateless cursor (PostgreSQL uses
  `pg_snapshot`), an atomic push with per-row rejection, and SQL-reproducible digests (or computing them in C#). Put it in
  `G9SyncData.Server.<Provider>` with a `Use<Provider>()` builder extension, and run the integration suite against it
  by making the harness provider-selectable.
- **Client:** implement `IG9SyncClientStore`. Capture must record a monotonic local sequence and a dirty column mask
  without library writes being captured.
- Record the decision in `decisions.md`.

## Source map

| Path | What |
|---|---|
| `src/G9SyncData.Abstractions` | `G9ESyncColumnType` and other enums, `G9SyncErrorCodes`, `G9CSyncException`, `G9CSyncKey`, `G9CSyncDigest`, `G9CSyncParameters`, entity attributes |
| `src/G9SyncData.Protocol` | `Dtos/` wire DTOs, `G9SyncJsonContext`, `G9SyncProtocol` (version, route, hub names, table groups), `G9SyncHubContract.cs` (hub interfaces, error envelope), `RowBatch/` codec |
| `src/G9SyncData.Server` | `Model/` builder and template binding, `Auth/`, `Pipeline/`, `Engine/` resolver and tokens, `Diagnostics/` telemetry, `G9CSyncServerEngine`, `G9CSyncServerChangeFeed`, `G9CSyncChangeNotifier`, `Hosting/`, `Storage/IG9SyncServerStore` |
| `src/G9SyncData.Server.PostgreSql` | `G9CPostgresSyncStore` (`.cs` core, `.Read`, `.Push`, `.Reconcile`, `.ChangeFeed`, `.Maintenance`), `Internal/PgCaptureSql`, `Internal/PgModel` |
| `src/G9SyncData.Server.SignalR` | `G9SyncHub`, `G9CSyncPokeService`, options, `UseSignalR` / `MapG9SyncHub` |
| `src/G9SyncData.Client` | `G9CSyncEngine` (`.cs`, `.Execution`, `.Reconcile`), `Model/`, `Runs/`, `Progress/`, `Diagnostics/` telemetry, `Storage/IG9SyncClientStore`, `Transport/IG9SyncTransport` |
| `src/G9SyncData.Client.Sqlite` | `G9CSqliteSyncStore` (`.cs`, `.Apply`, `.Push`, `.Query`), `Internal/SqliteSql`, options, `UseSqlite` |
| `src/G9SyncData.Client.SignalR` | `G9CSignalRSyncTransport`, options, `UseSignalR` |
| `src/G9SyncData.SourceGenerators` | `G9SyncModelGenerator`, extractor, diagnostics (netstandard2.0 analyzer) |
| `src/G9SyncData.Testing` | `G9CInMemorySyncTransport` (swappable server engine), `G9CTransportFaults` |
| `samples/` | `G9SyncData.Samples.Server` (PostgreSQL + SignalR), `G9SyncData.Samples.AotClient` (NativeAOT console) |
| `benchmarks/G9SyncData.Benchmarks` | plan §12 spikes measurable on a development machine; `results/latest.md` |
| `benchmarks/experiments/SqliteApplyExperiment` | a raw-SQLite rig with NO library code: what SQLite itself can do, so the store's design can be judged against it (`performance.md`, ADR-0058). Outside the solution and the repository's build props on purpose |
| `tests/G9SyncData.Tests` | codec, digest parity, parameters, JSON, SQLite store, generated model |
| `tests/G9SyncData.IntegrationTests` | end-to-end over real PostgreSQL + SQLite, in-memory and real SignalR |
| `js/packages/syncdata` | `@g9tm/syncdata`: the TypeScript twin of the client packages (`src/client`, `src/sqlite`, `src/signalr`, `src/protocol`, `src/abstractions`), `PARITY.md`, `test/golden` (vectors from `Protocol/JsGoldenVectorsTests.cs`), `test/interop` (against the sample server) |
| `js/packages/lynx` | `@g9tm/syncdata-lynx`: the Brotli native module (Android, iOS, Lynxtron) and the Lynx transport wiring |
| `js/apps/lynx-android-host` | the device test host: the interop scenario on PrimJS on an Android emulator |
| `build/G9SyncData.Library.props` | imported by every redistributable library: AOT/trim analyzers |
| `Directory.Build.props`, `Directory.Packages.props`, `global.json`, `nuget.config` | the self-contained build seam (ADR-0002) |
