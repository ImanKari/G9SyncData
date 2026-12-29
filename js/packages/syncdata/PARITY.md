# @g9tm/syncdata — parity with the .NET G9SyncData client

This package is the TypeScript twin of the .NET client packages of G9SyncData. **One change lands on both sides**: a
feature, fix, error code or wire change made to the .NET client is made here in the same change (and the other way
round), with the same version (`G9SyncDataVersion` in `Directory.Build.props`; `js/scripts/check-versions.mjs` enforces
it). This file maps every .NET piece to its twin and lists every deliberate difference.

## How parity is proven

| Proof | Where |
|---|---|
| Golden vectors written by .NET, checked by TypeScript: varints, zig-zag, MD5, digest buckets and row hashes, canonical texts, key normalisation, subscription keys, G9RowBatch frames in both layouts (read in 4 encodings, re-written to the same bytes), the local schema SQL and model hashes, storage text forms, and the server's hub messages in JSON and MessagePack | `tests/G9SyncData.Tests/Protocol/JsGoldenVectorsTests.cs` → `test/golden/dotnet-vectors.json` → `test/protocol.test.ts`, `test/sql.test.ts`, `test/values.test.ts`, `test/hub.test.ts` |
| Requests written by TypeScript, parsed by the .NET server's own hub protocols (JSON and Nerdbank MessagePack) and compared with the .NET samples | `test/hub.test.ts` → `test/golden/js-vectors.json` → `JsGoldenVectorsTests.Requests_the_TypeScript_client_writes_deserialize_on_the_server` |
| The TypeScript engine + store + transport against the real .NET sample server (50,000 rows, push, pokes, reconcile, unsubscribe), over both hub protocols | `test/interop/server.test.ts` (`npm run test:interop`) |
| The database the TypeScript store writes equals the one the .NET store writes for the same sync: app rows and storage classes, every `g9_*` row, the schema, the stored JSON | `test/interop/server.test.ts` → database parity |
| A site's first download as a snapshot FILE (ADR-0072) copied by the TypeScript store leaves the database the .NET store leaves (both sites as files, the second appended to the first's table) | `test/interop/server.test.ts` → "a snapshot FILE copied by the TypeScript store" |
| A fresh store's first sync is one plan and one pull with no reconciliation or fetch; `adoptExistingRows` on it adds one reconciliation per subscription (rows still once); `refetchRows` after the download downloads the rows again (LES-0100) | `test/interop/freshDatabase.test.ts` (`npm run test:interop`) = `FreshDatabaseFirstSyncTests` |
| The same scenario in a Lynx-shaped runtime (no BigInt/TextEncoder/URL/WebSocket, native modules behind a copying bridge), with and without snapshot files through `lynxSnapshotFileSink`'s module methods | `@g9tm/syncdata-lynx` `npm run test:lynxsim` |

`G9_UPDATE_GOLDEN=1` rewrites the golden files after an intended change; commit them with the change that needs them.

## Map

| .NET | TypeScript | Notes |
|---|---|---|
| `G9ESyncColumnType`, `G9ESyncDirection`, `G9EConflictPolicy`, `G9EMoveOutPolicy` | same names (const objects) | wire numbers identical |
| `G9SyncErrorCodes`, `G9CSyncException` | `G9SyncErrorCodes`, `G9SyncException` (`code`, `retryable`, `details`) | |
| `long` (exact) | `G9Long` (hi/lo, no BigInt) | digests, row hashes, masks, ticks, int64 values; plain `number` for versions, ids, counts |
| `G9CSyncKey` | `G9SyncKey` | `Guid.Parse` forms D, N, B, P (not X) |
| `G9CSyncDigest`, `G9CMd5` | `G9SyncDigest`, `md5` | `canonicalText` takes the SQLite storage class (`typeof`) |
| `G9CSyncParameters` | `G9SyncParameters` (`setGuid`, `setInt64`, `setGuidList`, …) | `Uri.EscapeDataString` reproduced byte for byte |
| `G9Dt*` DTOs | same names, camelCase fields | `ServerTimeUtc` → `serverTimeUtcMs`; GUIDs as canonical strings |
| `G9SyncProtocol`, `G9SyncHubErrors` | same | |
| `G9CRowBatchWriter` / `G9CRowBatchReader` | `G9RowBatchWriter` / `openRowBatch` → `G9RowBatchReader` | async open (a Lynx decoder crosses the bridge) |
| Brotli (`System.IO.Compression`) | `G9FrameDecompressor`: `useNodeBrotli()`, `useLynxBrotli()` (native), `jsBrotliDecompressor()` | push frames are uncompressed unless a `G9FrameCompressor` is given (Node: `nodeBrotliCompressor()`); every server reads both |
| `G9CSyncClientModel(Builder)` | `G9SyncClientModel(Builder)` | no source generator: build the model in code, **tables in the order the .NET generator emits them** (entity type name, ordinal) for identical `tid`s |
| `G9CSyncEngine`, `G9CSyncEngineOptions` | `G9SyncEngine`, `G9SyncEngineOptions` (durations in ms) | events → `onRowsApplied` / `onRunCompleted`; `CancellationToken` → `AbortSignal`; `IProgress` → callbacks; `ILogger` → `G9SyncLogger` |
| `G9CSyncRun`, `G9CSyncRequest`, `G9CSyncRunResult`, `G9CSyncPostStep` | `G9SyncRun`, `G9SyncRequest`, `G9SyncRunResult`, `G9SyncPostStep` | `run.progress()` is the bounded progress channel |
| `G9CSyncProgressTracker`, `G9DtSyncProgress` | `G9SyncProgressTracker`, `G9DtSyncProgress` (`etaMs`) | same planning, creep and monotonicity |
| `IG9SyncClientStore` | `G9SyncClientStore` | |
| `ReadChangeFeedAsync(table, after, limit, G9CChangeFeedKeyFilter, ct)` | `readChangeFeedFiltered(table, after, limit, G9ChangeFeedKeyFilter, signal?)` | a named method instead of an overload; the same SQL and the same validation (`validateChangeFeedKeyFilter`) |
| `G9CSqliteSyncStore`, options | `G9SqliteSyncStore` (`@g9tm/syncdata/sqlite`) over a `G9SqliteDriver` | same tables, triggers, SQL, JSON blobs and storage forms |
| Snapshot files (`G9CSqliteSyncStore.SnapshotFiles.cs`): `AcceptSnapshotFiles`, `SnapshotFileDirectory`, checkpoints, staging, verification, the copy/columns/append/merge apply, the sweep | `snapshotFiles: G9SnapshotFileSink` (`nodeSnapshotFileSink(dir)` in `@g9tm/syncdata/node`, `lynxSnapshotFileSink(db)` in `@g9tm/syncdata-lynx`), `src/sqlite/snapshotFiles.ts` | the same SQL statement for statement; the bytes go through the sink (decompress + SHA-256 + positional write) instead of `RandomAccess` in process; `G9CSnapshotFileWriter` (the server's) has no twin |
| `EnqueueCommand(sqlite3 appConnection, …)` | `enqueueCommandOnSession({ driver, session, tx }, …)` | SAVEPOINT inside the app's transaction |
| `IncarnationMarkerPath` | `incarnationMarker` (`fileIncarnationMarker(fileSystem, path)`) | any `G9FileSystem` (Lynx: the SignalR native module's) |
| `ExportPendingChangesAsync(path)` | `exportPendingChanges(writeLine)` | the caller writes the lines where it wants |
| `CheckIntegrityAsync` | `checkIntegrity()` | |
| `KeepLostConflicts` (LES-0072) | `keepLostConflicts` | same SQL, same rejection row (code, lost columns, server values as JSON); `G9ApplyReport.conflictsKept`; `test/keepLostConflicts.test.ts` |
| A value its type cannot carry refuses only its row, on the device (LES-0088) | `findUnencodable` | `FindUnencodable`: the writer's conversions run before a row enters the batch; a failure is `G9S-REJ-MALFORMED` with the column, counted in `rejectedLocally`; `MalformedLocalValueTests` / `test/malformedLocalValue.test.ts` |
| Lost = pushed columns only; timestamps as instants (LES-0086) | `pushedMask`, `sameValue(…, type)` / `instant` | `PushedMask` / `SameValue(type, …)` / `Instant`: the dirty mask restricted to the batch's columns; DateTime/DateTimeOffset text in either form equal within one microsecond (TS: no BigInt - milliseconds plus 100 ns units); `HeldValueTests` / `test/heldValues.test.ts` |
| `SaveHelloAsync(hello, localMidpointUtc, ct)` (LES-0075) | `saveHello(hello, signal, localMidpointMs)` | the engine measures the Hello round trip in both clients and stores `serverTime - midpoint` |
| A replayed push answer in an older width (1.5.34, ADR-0092) | `applyFrame(…, replay)` → `refetchReplayedRows`; `keepLostConflicts(…, unread)` | the same check (count, then types in order) on `Upsert` sections of an `alreadyApplied` answer only; the same two statements per row (holders NeedsReconcile only without a persistent holder; `server_ver = -1` for `local_seq <= maxSequence`); event 20129 warning; a lost conflict on an unread row keeps every lost column, `details` null; `test/replayedAnswerWidth.test.ts` = `SqliteSyncStoreTests` (2) |
| The reconcile's repair-or-download decision and in-group progress (1.5.33, ADR-0091) | `decideHandOver` (`client/phaseCost.ts`), `applyReconcile(…, rowsApplied)` | compare every table first; hand over at the total threshold or by learned cost (`ReconcileFetchPerKRow` vs fixed + rate of download and apply, ADR-0093) via `markForSnapshot`, event 20036; Applying every 1,000 rows inside a group; `test/interop/reconcileCost.test.ts` = `ReconcileCostTests` |
| A phase's fixed part and rate learned apart; the by-key fetch teaches the repair cost (1.5.35, ADR-0093) | `client/phaseCost.ts` (`sampleCost`, `expectedMs`, `decideHandOver`) = `G9CSyncEngine.Cost.cs` | `DownloadFixedMs` / `ApplyFixedMs` (defaults 300 / 200) from pulls under 20,000 rows, `DownloadRatePerKRow` / `ApplyRatePerKRow` (350 / 250) from 20,000+; `ReconcileFetchPerKRow` (1,000) from a repair or by-key fetch of 2,000+ rows; old keys unread; `test/phaseCost.test.ts` = `PhaseCostTests`, `reconcileCost.test.ts` = `ReconcileCostTests` |
| A pre-emption waits for the push batch in flight: from its send to its applied answer, at most 2 minutes (1.5.39, ADR-0097) | `G9SyncRun.preempt` / `holdPreemption`, `_pushRound` = `G9CSyncRun.Preempt` / `HoldPreemption`, `PushRoundAsync` | an explicit `cancel()` still stops at once; `test/engine.test.ts` "pre-empts a background run only after its push batch is answered" = `EngineBehaviourTests.A_user_run_preempts_a_background_run_only_after_its_push_batch_is_answered_*` |
| A refused pull token (`TOKEN-INVALID` / `TOKEN-EXPIRED`) costs one replan in the run, not the run (1.5.41, ADR-0099) | the plan loop's `tokenReplanned` in `_executeRun` = the same in `ExecuteRunAsync` | event 20037; `test/engine.test.ts` "a pull token the server refuses costs one replan" = `MultiInstanceTests.A_signing_key_rotated_mid_pull_costs_one_replan_not_the_run` |
| `RevertRejectedAsync` / `ReadRevertedRowsAsync` + the engine's reverted-row fetch (1.5.32, ADR-0090) | `revertRejected` / `readWaitingGroups` / `readWaitingRows` + `_fetchWaitingRows` (since 1.6.0 AFTER the pull, resumable: ADR-0102, not ported to .NET) | the same rows (`server_ver = -1 AND dirty = 0 AND rejected = 0`, persistent holders in slot order), the same holder choice (not reconciled this run, not NeedsReconcile/Failed, not refused at Hello; TS also needs a cursor), FetchRows per (subscription, table) page, `ApplyReconcileAsync` with the unreturned keys moved out, events 20034/20035, one Reconciling slot; holders NeedsReconcile only for a row no persistent subscription holds; index `g9_rows_waiting` on `subs` (1.6.0, replaces `g9_rows_reverted`; TS creates it in the same exec as `g9_rows_unconfirmed`); `test/revertRejected.test.ts`, `test/interop/revertByKey.test.ts` = `RevertByKeyTests` |
| `RefetchRowsAsync(table, keys?)` (1.5.19, LES-0090) | `refetchRows(table, keys?)` | the same rows (clean, held: `dirty = 0 AND rejected = 0 AND deleted = 0 AND subs <> 0`) get `server_ver = -1`, their holders NeedsReconcile (TS since 1.6.0: only an ephemeral holder of a row no persistent subscription holds; the rest comes by key, ADR-0102); the holder bitmask of .NET is one `EXISTS … (subs >> slot) & 1` statement; keys canonicalised, pages of 5000; `test/refetchAndRelease.test.ts` |
| Backfill progress per subscription (1.6.0, ADR-0103) | `sqlite/backfill.ts` | `G9CSqliteSyncStore.Backfill.cs`: the same `g9_meta` key and JSON, the same guarded update of dirty rows; `test/backfillAndEnd.test.ts` = `SubscriptionLifecycleTests.A_newly_served_column_*` |
| The base of a waiting row (1.6.0, ADR-0107) | `MARK_WAITING`, `PUSH_BASE`, `discardRow` | `MarkWaiting`, `PushBase`, `DiscardRow`; only TypeScript asks the server for a base an older version lost (`_learnBases`); `EditedWhileWaitingTests` = `test/interop/pullFirst.test.ts` |
| Not in .NET (1.6.0, ADR-0108) | `sqlite/upsertChunk.ts`, `setBasedApplyRows` | the .NET store binds in process; both leave the same database (`test/setBasedApply.test.ts`, `test/interop/server.test.ts`) |
| Not in .NET (1.6.0, ADR-0104, ADR-0105) | `maintain` (`sqlite/maintenance.ts`), a connect limit per caller in awake time | `MaintainAfterApply` inside the apply; one shared `ConnectTimeout`. The first connect's retry is in both |
| Not in .NET (1.6.0, ADR-0102) | `deferDueReconciles`, `reconcileSubscriptions`, `reconcileApplyBytes`, result `reconciles` / `dueReconciles` | the .NET engine compares a due subscription inside the run, before the pull; `test/pullFirst.test.ts` |
| A stream is not cancelled after its final chunk (1.6.0, LES-0114) | `ended` in `_stream` | `TakeCompletionAsync`; `test/transportTimeouts.test.ts` |
| Snapshot-file messages that follow the link, parts held over a break, the size kept in `g9_meta` (1.7.0, 1.8.0; ADR-0111, ADR-0112) | `client/fileMessages.ts`, `adaptFileMessages` | `G9CFileMessages.cs`, `AdaptFileMessages`: the same sizes and steps; `test/fileMessages.test.ts` = `Client/FileMessagesTests`, `test/linkSimulation.test.ts`, `test/interop/slowLink.test.ts` = `SnapshotFileSyncTests.A_broken_link_makes_*`, `Random_breaks_*` |
| Persistent subscriptions beyond 63 as lists (1.9.0, ADR-0113) | `sqlite/members.ts`, option `maskSlots` (tests) | `SqliteSql.Members.cs`, internal `MaskSlots`: the same table, statements and marks; `test/manySubscriptions.test.ts` = `ManySubscriptionsTests` (the photo of a power cut only in TypeScript) |
| `GetSubscriptionPendingAsync`, `GetHeldKeysAsync` (1.9.0) | `getSubscriptionPending`, `getHeldKeys` | the same answers, on the store |
| `Headers`, `Query` of the transport options (1.9.0, ADR-0114) | `headers`, `query`; Lynx also `lynx.headers` | the .NET host has `ConfigureHttpConnection` besides |
| `G9CDownloadTotal`, `SetRowsTotal`, `FinishRows` (1.9.0, ADR-0115) | `client/downloadTotal.ts`, `setRowsTotal`, `finishRows` | the same arithmetic |
| `ReleaseUnclaimedRowsAsync(table, keys?, includePending)` (1.5.19) | `releaseUnclaimedRows(table, keys?, includePending)` | the same selection (`subs = 0 AND server_ver = 0`, not revoked / quarantined / ephemeral / in a pending command; pending and refused only with `includePending`), read whole before the disposal (`temp.g9_unclaimed`, key order), capture off, reason `G9ERevocationReason.Unclaimed` (4), `changedKeys` capped by `maxChangedKeysPerTable`, RowsApplied (PostStep) when anything left; `test/refetchAndRelease.test.ts`, `test/engine.test.ts`. Until 1.5.20 both were .NET only (1.5.19 shipped without the twins) |
| Push rounds (1.5.22, ADR-0078/0080): `PushAllAsync` → `PushRoundAsync`, `MayBeCuredByLaterRows`, events 20031/20032 | `_pushAll` → `_pushRound`, `mayBeCuredByLaterRows`, the same events | a rejection-cap result that NAMES its refusals parks them and sends the rest (no halving; halving stays for a server that names none); refusals for a scope or a missing parent (23503) get one more push in the run when another batch came after one of them, all in ONE batch (`max(pushBatchRows, re-armed)`, the server's limit wins). Store: `RetryRejectedRowsAsync((tableId, key)[])` = `retryRejectedRows`, `ResequencePendingAsync` = `resequencePending` (optional in TS, default 0 in .NET; in-flight rows move too since 1.5.23, and an emptied in-flight batch is followed by the next one - `buildPushBatch` / `BuildPushBatchAsync`). Tests: `CrossTableWriteScopeTests`, `ServerPipelineTests.Too_many_rejections_*` / `test/engine.test.ts` «push rounds» |
| Merge bases (1.5.24, ADR-0082): `SqliteSql.CreateMergeBaseTrigger`, `g9_merge_base`, `MergeIndexes` / `ReadMergeBases`, `SettleMergeBases` | `createMergeBaseTrigger`, the same table, `mergeIndexes` / `mergeBasesOf`, `settleMergeBases` | the same trigger text (golden), the same base `Upsert` section after the table's rows, the same settle SQL; the .NET store reads bases per row with a prepared statement, the TypeScript store reads the (small) table in one query; `test/mergeBase.test.ts` |
| `G9CSqliteException` (`IG9SyncLocalStoreFailure`) | `G9SqliteStoreError` (`localStoreFailure`) | classified from the driver's code |
| `G9CSignalRSyncTransport`, options | `G9SignalRSyncTransport` (`@g9tm/syncdata/signalr`) | over `G9Client` of `@g9tm/signalr-supernetcore-client`; Lynx: `createLynxSyncTransport`. Limits (ADR-0074): `CallTimeout` / `PlanTimeout` / `PushTimeout` / `StreamIdleTimeout` = `callTimeoutMs` / `planTimeoutMs` / `pushTimeoutMs` / `streamIdleTimeoutMs`, same defaults, same retryable `G9S-NET-FAILURE`, same connection drop (`SignalRTimeoutTests` / `test/transportTimeouts.test.ts`). After an automatic reconnect both resend the last accepted Hello so the new connection rejoins its poke groups (LES-0087: `OnReconnectedAsync` / `_rejoin`; `SignalRTransportTests.After_the_connection_reconnects_by_itself_…` / `test/transportRejoin.test.ts`) |
| `G9CInMemorySyncTransport`, `G9CTransportFaults` | `G9FaultInjectingTransport`, `G9TransportFaults` (`@g9tm/syncdata/testing`) | wraps a real transport (no in-process server engine in JavaScript) |

## Deliberate differences

- **Applying rows.** The .NET store runs one prepared statement per row and decides from each result. Through a driver
  every call is a bridge round trip on Lynx, so the TypeScript store queues the row statements and runs them in batches
  (`statementsPerBatch`, default 1,500); the per-row decisions move into SQL — the metadata upsert reads `changes()` of
  the row upsert, the clock moves with `UPDATE g9_clock … WHERE changes() > 0`. The resulting rows, metadata and clock
  are identical (database parity test).
- **Skipping triggers during an apply.** There is no `SQLITE_DBCONFIG_ENABLE_TRIGGER` through a driver. For a staged
  pull of at least `skipTriggersMinRows` (default 5,000) rows the store drops its own capture and command triggers inside
  the apply transaction and re-creates them from their stored SQL before commit — never while a foreign trigger exists.
  Smaller applies run with triggers on and report it (`diagnostics.triggersSkipped`).
- **Releasing many rows.** An unsubscribe, an access revocation or an expired ephemeral subscription disposes its
  released rows in bulk (`disposeReleasedRows`): metadata, pending commands and app rows read in three queries, the
  revocation policy deciding in the .NET store's order, writes batched with each row's explicit `local_seq`, the clock
  moved once. Same database (`test/revocation.test.ts` against the row-by-row path, interop parity against .NET); row
  by row while a foreign trigger exists. A run of move-outs (a MoveOut section of a pull, a reconciliation's move-out
  keys) goes the same way (`moveOutMany`): every membership update queued and flushed once, then the released rows
  disposed in bulk — same database as `moveOut` row by row (`test/moveout.test.ts`); row by row for an ephemeral
  subscription, a Keep policy, duplicate keys or a foreign trigger. The keys are staged in `temp.g9_moveout` (ordinal, key): a
  `json_each` join was quadratic (LES-0096). A run of 1,000+ keys reports `applyStep` MovingOut on TypeScript; the .NET store's
  MoveOut sections report no step (its per-row path is in-process, not a bridge). The TypeScript store logs through the
  engine's logger when its options name none (`useEngineLogger`), so store events (20123) reach the app's log.
- **Reconcile digest (ADR-0083).** The .NET store streams member rows through native MD5; the TypeScript store caches each
  row's bucket/cell (`bkt`), hash (`rh`) and hashed version (`rh_ver`) in `g9_rows`, fills the stale ones in batches of 10,000 (one
  upsert each), and computes the 256 digests and the sampled cells in ONE aggregate (XOR from bit sums, three lanes of 21 bits). Same
  digests (`test/reconcileHandOver.test.ts` against the uncached computation); a table with computed digest columns is hashed as before.
  1.5.28 (ADR-0086): a snapshot file's `bkt`/`rh` fill that cache (the .NET store has none and reads `rid`/`ver` only, as before);
  the fill keeps a cached bucket and sends the hash as 32-bit halves; MD5 is unrolled (`test/protocol.test.ts` against node:crypto).
  Released rows are disposed in SQL on TypeScript (`temp.g9_dispose`), row by row in-process on .NET - the same database
  (`test/libraryTriggers.test.ts` set vs walk). Both engines group memberships and move-outs up to 200,000 per transaction.
  The step-time lines of 20020 and the store's 20124 are TypeScript's (a phone's interpreter is where they matter).
  **Where a reconciliation's time went (1.5.31, ADR-0089).** Both read the summary's `startMs`/`digestMs`/`listingMs`/
  `cachedTables` (`hub.test.ts` = `JsGoldenSamples`); TypeScript appends them to its 20020 step line, .NET logs them as 20033 right
  after the listing. Both find an ephemeral subscription's rows from `g9_ephemeral_rows` (`EPHEMERAL_MEMBER_SQL` =
  `SqliteSql.EphemeralMember`; `test/ephemeralDigest.test.ts` = `EphemeralDigestTests`, digest, entries and the query plan).
  **Retiring outside the model (1.5.30, ADR-0088).** `store.retireOutsideModel({ apply, tables, dropLocalTables,
  removeUnknownSubscriptions })` = `RetireOutsideModelAsync(G9CSqliteRetirementOptions)`: the same checks, statements, order,
  outcomes (`G9ESqliteRetirementOutcome`) and events 20125-20128; `TID_TABLES` = `SqliteSql.TidTables`; `describeRetirement`
  = `Describe()`. TS counts a table's blockers in one statement (one bridge call), .NET in five. `test/retirement.test.ts` =
  `SqliteRetirementTests`; the fast path is read from `beginApply().hasForeignTriggers` (TS) and event 20110 (.NET).
  **Reconcile retry (1.5.29, ADR-0087).** Both engines retry a subscription's reconciliation on a transient failure (backoff,
  `retrying`, reconnect, the same subscription again, one report across attempts); `test/link.test.ts` and
  `test/interop/reconcileDrop.test.ts` = `LinkStateTests`.
  **The link (1.5.27, ADR-0085).** `G9DtSyncProgress.link` / `.Link` in every sample: TS strings ('ok' | 'slow' | 'retrying';
  'no-answer' | 'connection-lost' | 'timeout' | null; `retryInMs`, `sinceMs` in ms) are the .NET enums (`G9ESyncLinkState`,
  `G9ESyncLinkReason.None` = null) and TimeSpans; `linkSlowAfterMs` = `LinkSlowAfter`; `G9SyncException.timedOut` = `TimedOut`;
  the fault `stallStreamAfter` / `StallStreamAfter` and `timeOut` / `TimeOut` (`test/link.test.ts` = `LinkStateTests`).
  Hand-over (`markForSnapshot`, the set-based unconfirmed sweep after the last slice with `applyStep` MovingOut, event 20123 with
  count and ms; the hand-over at once on a new epoch, `reconcileHandOverOnNewEpoch`, event 20028), heartbeats skipped, `maxFetchKeys` cap and
  `reconcileStep` progress are the same on both.
- **Provisioning.** `initialize` reads everything its decisions need (g9_tables, the tables and their columns, the
  triggers, the AUTOINCREMENT counter) in ONE driver call and runs the resulting statements in ONE batch, in the order
  the .NET store's per-table `ProvisionTable` runs them; a new table gets its tid explicitly (the value AUTOINCREMENT
  would hand out, in model order) so its triggers are written in the same batch. Same objects, rows, tids and counter
  (`test/provision.test.ts` compares both paths on fresh, reopened, evolved and repaired databases). The reference app's 47 tables:
  14 driver calls on every start instead of 296, 17 instead of 534 on the first.
- **Hello sends the model once per connection (1.5.21).** `G9CSignalRSyncTransport.HelloAsync` / `G9SignalRSyncTransport.hello`
  strip the tables on a later Hello of the same connection (`_modelOnConnection`, keyed by the connection id and the engine's one
  model list/array) and resend them inside the call on `ModelRequired`; the engines keep the last answer in memory
  (`G9CSyncEngine.HelloCache` / `_lastAnswer`), send `KnownTablesHash` / `KnownDefinitionsHash` and put back what an "unchanged"
  answer left out (`RestoreUnchanged` / `restoreUnchanged`); both stores skip `definitions_json`, `tables_json` and the per-table
  updates of an unchanged answer. Tests: `HelloModelOnceTests` / `test/transportModelOnce.test.ts`; the golden Hello samples carry
  the six new fields.
- **Per-run bookkeeping.** `saveHello` writes the meta rows, the definitions' move-out policies and every negotiated
  table (with its capture triggers) in ONE batch, after one read for the only per-table question (does a table with
  newly negotiated columns hold rows?); the rows an apply protects (`readRowsChangedAfter`) are read with one
  `UNION ALL` statement instead of a query per table. Same database (`test/hello.test.ts`). The reference app: a no-change sync
  of a site went from 216 driver calls to ~40.
- **What an unchanged model costs per run (1.5.42, ADR-0100).** The engine keeps the plan's table list and the stage generation while
  the negotiated tables are the same array (`_negotiatedFacts`); the transport keeps their MessagePack bytes (`G9WireEncoded`); the
  store parses `definitions_json` / `tables_json` once per text (`ParsedOnce`) and lists backfills once per negotiated table. The .NET
  client derives them on every run: compiled code and a source-generated serializer make that negligible there. Same bytes, same
  generation, same state (`test/repeatedRunCost.test.ts`; measured by `scripts/bench-empty-run.mjs`).
- **Staging a chunk.** One atomic driver call (`runAtomic`) instead of begin + insert + commit, and the connection's
  journal mode and `synchronous` read once per connection rather than per chunk: 3 calls per chunk instead of ~7
  (`test/staging.test.ts`). Same rows, same durability window.
- **Snapshot-file bytes.** The .NET store decompresses and writes segments in process; the TypeScript store hands each
  compressed segment to its `G9SnapshotFileSink` and never sees the decoded bytes (on Lynx they never cross the bridge).
  The sink also answers the store's size/header checks. Without a sink (`snapshotFiles: null`, the default) the store
  offers no files and the server sends rows. Everything the store does in SQL - the checkpoints, the copy, `g9_rows`,
  the merge rules, the sweep - is the .NET store's.
- **Two sessions.** A writer session under the store's lock and a reader session, instead of a pool.
- **Reading values to push.** Decimal and String columns are selected as `CAST(… AS TEXT)`: exactly the text .NET's
  `GetString` / `GetDecimal` parse.
- **DateTime text format.** Only the default `yyyy-MM-dd'T'HH:mm:ss.fffffff` is supported.
- **Trigger text line endings.** A .NET build from a Windows checkout embeds CRLF in the trigger SQL it creates; the
  TypeScript store writes LF. SQLite ignores the difference.
- **Not ported:** the Dotmim.Sync retirement (`RetireDotmimCaptureAsync` — a MAUI-only migration), OpenTelemetry
  (`G9CSyncClientTelemetry`; log through `G9SyncLogger`), DI extensions.

Node SQLite yields between lock attempts on begin, standalone statements and atomic batches (replayed whole). Native .NET and mobile drivers keep their own waits. Statements inside a caller's transaction keep SQLite's native timeout.
