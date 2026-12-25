# Snapshot files: protocol, server, engine (ADR-0072)

A large first download travels as a ready SQLite file instead of rows. This reference is the wire, the server package and the engine; the device store and Lynx are `snapshot-files-device.md`.

## The server package (G9SyncData.Server.SnapshotFiles)

```csharp
builder.Services.AddG9SyncDataServer(ConfigureModel)
    .UsePostgreSql(dataSource)
    .UseSignalR()
    .UseSnapshotFiles(o => o.Directory = "/var/lib/g9sync/files");   // a volume, not the container's temp
```
A device that offers files (the .NET client by default, the TypeScript client when it has a `G9SnapshotFileSink`) receives a non-ephemeral subscription's first download of at least
`MinRows` rows as ONE SQLite file built with the device's own DDL, and copies it in SQL. Everything else is unchanged:
deltas, pushes, reconcile, devices that offer nothing. A subscription whose rows differ for nearly every caller should
opt out - its files would rarely be reused:

```csharp
.Subscription("tasks", s => s /* tables, scope … */ .SnapshotFiles(G9ESnapshotFilePolicy.Never))   // not part of the definition hash
```
**Cache.** A file is identified by the visibility function and the device's shape: format, epoch, subscription key,
definition hash, auth hash, storage forms, and per table the frame columns and the local DDL. Two devices with the same
identity share it; it is reused while the rows changed since its snapshot are ≤ `MaxDeltaRatio` of its rows, it is
younger than `MaxAge` and above the tombstone horizon - the device then also receives the delta from the file's snapshot.
Otherwise a new one is built at the plan's snapshot (the planning device waits for it while its stream starts). Built
files, their segment containers and JSON records live in `Directory` and are found again after a restart (event 21200).

| Option (`G9CSnapshotFileOptions`) | Default | Meaning |
|---|---|---|
| `Directory` | `<temp>/g9sync-snapshot-files` | where files are built and kept; give a deployment a persistent volume |
| `MinRows` | 20,000 | the smallest subscription sent as a file (the device may ask for more) |
| `MaxDeltaRatio` / `MaxAge` | 5 % / 24 h | when a built file is still served (with a delta) |
| `BuildAfterRequests` | 1 | plans that must ask for an identity before its file is built; 2 = the first asker gets rows |
| `SupersededGrace` | 30 min | a replaced file stays for downloads already streaming it |
| `MaxCacheBytes` / `MinFreeBytes` | 20 GiB / 2 GiB | LRU limit; no build below the free-space floor (event 21202) |
| `MaxConcurrentBuilds` | 2 | |
| `SegmentBytes` (the messages of a slow device are smaller: below) / `CompressionQuality` / `CompressionWindow` | 1 MiB / 5 / 22 | segments are Brotli-compressed independently, in parallel (`CompressionParallelism`, half the cores) |
| `VerifyBuiltFiles` | true | `quick_check` before a file is offered |
| `CleanupInterval` | 10 min | expiry, superseded files, LRU |

Behind several instances, every instance needs the same `TokenSigningKey` (a resume may land anywhere) and should share
`Directory`; an instance that has not built the file a resume asks for builds it - or, when it has another build, the
device restarts the file. A server without `UseSnapshotFiles()` never plans files and answers a pull planned with one
with `G9S-FILE-UNAVAILABLE` (the device falls back to rows). Events: 21027 file reused, 21028 file planned, 21200-21208
the service (built, skipped, removed, cleanup). Metrics: `g9sync.server.snapshot_files.planned` (tag `source`: reused,
building, built), `g9sync.server.snapshot_files.bytes`.

## In the engine

When the store describes its tables (`IG9SyncClientStore.DescribeSnapshotFiles`, null = no files) and both switches are
on, the pull request carries `SnapshotFiles`: the device's DDL per table, its storage forms, `MinRows`, `MaxBytes` and
`MaxFiles` (8, SQLite's attach limit minus headroom). The plan may answer a subscription with ONE `SnapshotFile` part
(all its tables) and, when the server reuses an older file, `Delta` parts from that file's snapshot. Segments arrive on
the ordinary Pull stream (`G9DtSyncChunk.File`) and are staged by the store; the apply copies the file inside the
normal apply transaction (event 20025 says how many files and rows a pull carries).

**Messages follow the link** (1.7.0, ADR-0111). A segment is one message unless the device asks for less with its Pull
(`G9DtPullContinuation.FileMessageBytes`): then its compressed bytes come in `File.Parts` chunks (`File.Part` from 0), the first with the
manifest, only the last with rows and a resume point. The engine joins them (`FileSegmentParts`) before the store sees the segment, which
makes it durable at once. The engine starts with whole segments, asks for less after a break and for more when twice as much fits
(`FileMessageSize`; events 20041, 20040; `AdaptFileMessages` = false turns it off).

**A stream that breaks inside a segment** (1.8.0, ADR-0112) costs only the message on its way: the next Pull names what is held
(`FileHeld`), the server goes on there (`File.At`) when it is the same file, segment and a smaller number of bytes, else it starts the
segment. The parts live in the engine, across runs, not across a restart of the app; the learned size survives a restart. A new rule here
is first tried in `test/linkSimulation.test.ts` (`testing.md`).

**Fallback, once per run.** `G9S-FILE-UNAVAILABLE` (the server cannot produce the file) or `G9S-FILE-CORRUPT` (a check
failed on the device) ends the attempt: the engine discards the staged run, replans WITHOUT files and pulls the same
data as rows in the same run (event 20026). A second file failure in that run is a normal failure. A broken stream
resumes inside the file (`AfterKey = seg:<manifest sha256>:<next segment>`); a resume that reaches an instance with
another build of the file starts the file over.
