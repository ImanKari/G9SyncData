# Protocol: operations, decisions, cursors, tokens

Source: `src/G9SyncData.Protocol`. Protocol version `G9SyncProtocol.Version = 1`; a Hello from another version is
refused with `G9S-VER-PROTOCOL`. Control messages are JSON DTOs (source-generated `G9SyncJsonContext`, camelCase, nulls
omitted); row data travels as binary **G9RowBatch** frames inside `G9DtSyncChunk.Payload`.

## Contents
- Operations
- Cursor
- Pull token

> Changing a DTO shape, a hub name or a frame byte is a protocol change: keep it backward compatible, or bump the version
> with a reader that accepts both, and record an ADR.

## Operations

| Operation | Request → response | Notes |
|---|---|---|
| **Frame layout** | every frame-producing request carries `FrameVersion` (ADR-0040) | see "Body layouts" below |
| **Push: `HeldTables`** | the columns the device holds for each table, in its order: sent for every PUSHED table (and every table when the push carries commands). Canonical rows come back in exactly these columns — including read-only and computed ones a push never carries (LES-0035) |
| **Hello** | `G9DtHelloRequest { ClientId, AppVersion, ProtocolVersion, Tables (client model), Subscriptions (name, parameters, cursor, hashes) }` → `G9DtHelloResult { Epoch, ServerTimeUtc, Tables (negotiated), UnknownTables, Definitions, Subscriptions (decision per key), MaxPushRows, MaxPushBytes, MaxFetchKeys, Error }` — the device sizes push batches to the announced limits (0 = not announced; ADR-0037; `MaxPushBytes` ≤ `MaxDecodedFrameBytes` since 1.5.24); a negotiated table names its `MergeColumns` (ADR-0082) | column negotiation: server model order, filtered to columns the client has with the same type |
| **Push** | `G9DtPushRequest { ClientId, BatchId, Subscriptions, Tables (column order per table), Commands, HeldTables }` + stream of chunks with `Push` sections (and, after a table's rows, an `Upsert` section of merge bases named by `Tables[].MergeColumns`, ADR-0082) → `G9DtPushResult { BatchId, AlreadyApplied, Accepted, Rejections, Conflicts, CanonicalFrames, CommandResults, Error }` | idempotent by `BatchId` |
| **PlanPull** | `G9DtPullRequest { ClientId, Subscriptions, Tables, Backfills, FrameVersion, SnapshotFiles? }` → `G9DtPullPlan { Token, Parts (key, table, kind, rows, bytes, file?), TotalRows, EstimatedBytes, Cursors, Skipped, Error }` | exact row counts before any data moves; `SnapshotFiles` is the device's offer of files (ADR-0072, below) |
| **Pull** | `(token, continuation?)` → stream of `G9DtSyncChunk` | resumable anywhere with the same token |
| **Reconcile** | `G9DtReconcileRequest { ClientId, Subscription, Tables (256 digests + counts each; `SampleBuckets`, `SampleDigests`, `SampleCounts` for 1,000+ rows), HandOver }` → stream: `KeyVersions` chunks, then a final chunk with `G9DtReconcileSummary { Cursor, DefinitionHash, AuthHash, Mismatched, HandOver, Differences, StartMs, DigestMs, ListingMs, CachedTables }` | `HandOver` in the request = the device can take a hand-over; in the summary = no key listed, download the subscription (ADR-0083). The four last say where the server's time went (1.5.31, ADR-0089; 0 from older servers) |
| **FetchRows** | `G9DtFetchRowsRequest { ClientId, Subscription, TableId, Keys, Columns }` → stream of `Upsert` chunks, final chunk | rows filtered by the subscription's scope and When |
| **OnChangesAvailable** (server → client) | `G9DtChangesAvailable { Tables }` | a hint only |

### Hello sends the model once per connection (1.5.21, a field report)

A device sent its whole model (the reference app: 50 tables, 539 columns, ~30 KB) with EVERY Hello, the server negotiated it again, and the
answer carried every negotiated table and definition back, which the device decoded and saved again — on every sync, on a phone.

| Field | Side | Meaning |
|---|---|---|
| `ModelHash` (result) | server → client | the server's id of the client model it negotiated (SHA-256 of its JSON, 32 hex). Null from an older server |
| `ModelHash` (request) | client → server | sent INSTEAD of `Tables` (empty) on a later Hello of the SAME connection with the same model |
| `ModelRequired` | server → client | the server does not hold that model (it restarted): nothing else in the answer counts; the transport sends the Hello again WITH the tables, inside the same call |
| `TablesHash` / `DefinitionsHash` | server → client | ids of the negotiated tables (+ unknown tables) and of the definitions this caller is shown |
| `KnownTablesHash` / `KnownDefinitionsHash` | client → server | the ids of what the client holds (from the last answer, in memory) |
| `TablesUnchanged` / `DefinitionsUnchanged` | server → client | the known id is the server's: `Tables` + `UnknownTables` / `Definitions` are sent EMPTY; the engine puts its kept copy back before anything reads the answer, and the store does not write them again |

- **The transport decides**, not the engine (`G9CSignalRSyncTransport.HelloAsync` / `G9SignalRSyncTransport.hello`): it strips the
  tables only when this connection already sent this very list (the engine builds it once) and got an id back. ⛔ A NEW connection —
  a reconnect included — always starts with the full model; the rejoin after an automatic reconnect (LES-0087) sends the full Hello.
- ⛔ **The hub joins the poke groups from the negotiated tables, not from `result.Tables`**: an "unchanged" answer has none
  (`HelloAsync(caller, request, onNegotiated, ct)`). `HelloModelOnceTests` proves a poke still arrives after a reconnect.
- The server negotiates a model once per process (`G9CNegotiatedModel`, at most 64 kept); every device of one app build sends the
  same model. An older client (no ids) is answered exactly as before; an older server never gives an id, so it is never sent one.

### Cursor checks and quiet parts (1.5.21)

- Hello and PlanPull check every cursor of the request in ONE store call (`IG9SyncServerStore.CheckCursorsAsync`): "ahead of the
  database" then "beyond the tombstone horizon", the same predicates and order as the single checks, answered per cursor. Until
  1.5.21 that was two database round trips per subscription.
- PlanPull drops every DELTA part whose table recorded no change since the part's cursor (`HasChangesAsync`: the delta's own
  visibility predicate on the tracking rows, without the scope — so "no change" means the delta is empty for every scope). The
  subscription's cursor still advances (it is in `Cursors`, not in `Parts`), exactly as an empty delta advances it. A delta
  the count finds empty for its scope is dropped too (ADR-0106). Snapshots and backfills are never dropped. Measured on the reference app's server: a no-change sync of a device holding 63 subscriptions 1,423 ms → 50 ms,
  of one holding 3 129 ms → 44 ms (`QuietDeltaTests`, `CursorBatchTests`).

### Subscription decisions (`G9ESubscriptionAction`)

`Ok` (delta) · `Initial` (no cursor: snapshot) · `Reconcile` (definition or auth hash changed) · `ResyncRequired` (epoch
changed or tombstone horizon passed) · `Unknown` · `InvalidParameters` · `Forbidden`.

### Chunks

`G9DtSyncChunk { Sequence, Payload, RowCount, SubscriptionKey, IsFinal, Continuation, ReconcileSummary, File }`. A chunk that
carries `Continuation { PartIndex, AfterKey, NextSequence }` is a **safe resume point**: everything up to it is complete.
With a pull the client may add `FileMessageBytes` to it, the largest message of a snapshot file (ADR-0111), and `FileHeld`, what it holds
of the segment it resumes at (ADR-0112; answered with `File.At`).
Pages with no rows are never sent; the last chunk of a stream has `IsFinal = true`. A **heartbeat** is a chunk with
`Sequence = -1`, no payload and not final (Reconcile and FetchRows, ADR-0083): skip it, count it as life.

### Snapshot files (ADR-0072)

The device offers files with `G9DtPullRequest.SnapshotFiles = G9DtSnapshotFileRequest { FormatVersion (1), Storage
{ DateTimeAsTicks, DateTimeFormat, DecimalAsText }, Tables [{ TableId, LocalName, KeyColumn, KeyType, Columns, Indexes }],
MinRows, MaxBytes, MaxFiles }` - its own DDL, so the server can build a file the device copies as it is. A server that does
not know the field ignores it; a device that does not send it never sees a file.

- **Plan.** A `G9DtPlannedPart` of kind `SnapshotFile` (3) has `TableId = 0` and `File = G9DtPlannedFile { FileId,
  SnapshotUtc, Tables [{ TableId, Rows }] }`: one part for ALL tables of one subscription. When the server reuses an older
  file it adds ordinary `Delta` parts from the file's snapshot after it.
- **Stream.** The part's chunks carry `File = G9DtFileSegment { FileId, Index, Offset, Length, Sha256, Manifest? }` and
  the segment's Brotli bytes in `Payload` (each segment compressed on its own; `Length` and `Sha256` are of the RAW
  bytes). The first segment of every stream - a resumed one too - carries `Manifest = G9DtSnapshotFileManifest { FileId, FormatVersion, Bytes, SegmentBytes,
  Segments, Sha256 (whole file), Compression ("br"), BuiltUtc, Tables [{ TableId, Name, VersionTable, Rows }] }`.
  `RowCount` is the rows a segment stands for (progress only).
- **Resume.** Every segment is a resume point: `Continuation.AfterKey = "seg:<manifest sha256>:<next index>"`. A resume
  that reaches an instance whose build has another SHA-256 restarts the file from segment 0 (with its manifest).
- **Errors.** `G9S-FILE-UNAVAILABLE` (the server cannot produce the planned file) and `G9S-FILE-CORRUPT` (a device
  check failed); the engine replans the pull as rows, once per run.

### Commands (ADR-0025)

`G9DtPushRequest.Commands` carries `G9DtCommand { CommandId, Sequence, Name, Version, Payload (JSON), CreatedUtcMs, Touched
[{TableId, Key}] }`; with commands, `HeldTables` lists every table the device holds with its column order (the shape of canonical
rows for tables the push does not carry). `G9DtPushResult.CommandResults` has one `G9DtCommandResult { CommandId, Status (Ok 0,
Rejected 1, Superseded 2), Code, Message, Result }` per command, and `CanonicalFrames` also carry the upserts/tombstones that settle
the commands' rows. A push may carry commands and no row frames.

### Push idempotency

The server stores the last applied `BatchId` and its result per client in the same transaction as the apply. A request
with `BatchId <= last` is not applied again: for `== last` the stored result is replayed with `AlreadyApplied = true`. The replay is the bytes stored at the time, so its
canonical frames may be in an older width after an app update; the client fetches those rows by key instead (ADR-0092).
The client reuses a batch id until the batch is acknowledged (`client-sqlite.md`).

## Cursor

`v1:{epoch:N}:{pg_snapshot text}` (`G9CSyncCursor`). Opaque to clients. The epoch is the capture installation's id
(`g9sync.install.epoch`); a different epoch means the database was restored, copied or reinstalled → `ResyncRequired`. The server
rotates the epoch itself when the database's OID changed, and treats a cursor whose snapshot is newer than the database (point-in-time
restore, lagging failover) as `ResyncRequired` too (ADR-0036).

## Pull token

`base64url(json payload) "." base64url(HMAC-SHA256(key, json))`. The payload names every planned part and expires after
`TokenLifetime` (`G9S-TOKEN-EXPIRED`); a bad signature is `G9S-TOKEN-INVALID`. Any instance with the same
`TokenSigningKey` can serve it — no session store (P-13). A device that is refused its token (either code) mid-pull discards
the staged pull and plans again ONCE in the same run, from the same cursors, before it fails the run (ADR-0099).
