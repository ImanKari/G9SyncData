# Client engine

`G9CSyncEngine` (`src/G9SyncData.Client`) is one per local database. It owns a priority run queue, executes runs against
an `IG9SyncClientStore` and an `IG9SyncTransport`, and publishes progress, events and persisted run reports.

## Contents
- API
- Commands (ADR-0025)
- Revocation policy (ADR-0026)
- Requests, priorities, coalescing
- Run steps (`G9CSyncEngine.Execution.cs`)
- Retry and resume
- Reconciliation (`G9CSyncEngine.Reconcile.cs`, D-07)
- Subscriptions on the device
- Pokes
- Options (`G9CSyncEngineOptions`)
- Host integration
- Further engine behaviour

## API

| Member | Purpose |
|---|---|
| `InitializeAsync()` | provision local tables, capture and metadata; start the worker. Idempotent |
| `SubscribeAsync(name, parameters?, options?)` | ensure a local subscription; returns its record (key = `name?param=value&…`) |
| `UnsubscribeAsync(name, parameters?)` | remove it; rows no other subscription holds follow the move-out policy |
| `Run(request)` → `G9CSyncRun` | queue a run; `ReadProgressAsync()` streams progress, `Completion` gives the result, `Cancel()`. The result's `Pushed` = sent (refused included), `Accepted` = what the server took, `Rejected` = refused by the server or on the device (too large), plus conflicts kept on the device (`KeepLostConflicts`, LES-0072) — an app says "sent" with `Accepted`, never `Pushed - Rejected` (LES-0071) |
| `SyncAsync(request)` | `Run(request).Completion` |
| `SuppressBackground()` | disposable scope during which background runs are skipped |
| `StartAutomaticSync(interval)` / `StopAutomaticSync()` | periodic background runs |
| `GetPendingSummaryAsync()`, `GetRejectionsAsync()`, `RetryRejectedAsync()` | instant status reads — never wait for a running sync (P-20) |
| `RevertRejectedAsync(localTable?, key?)` | give a refused change up for the server's copy: a row the server never had (version 0, no subscription) is removed; any other gets version -1 and the next run that PULLS fetches it by key - any selection, even `Subscriptions = []`, push off - without reconciling its subscriptions (1.5.32, ADR-0090; LES-0070) |
| `RefetchRowsAsync(table, keys?)` | the next sync fetches these rows again and overwrites their values: every CLEAN held row gets `server_ver = -1` and its subscriptions `NeedsReconcile`. For a server whose read of a column changed while the rows did not — a reconciliation compares (key, version), never values (1.5.19). Above the server's hand-over thresholds it re-downloads the whole subscription, every table (LES-0101; .NET only - TypeScript fetches by key, `client-pull-first.md`); on a database created after the change it is not needed (LES-0100) |
| `ReleaseUnclaimedRowsAsync(table, keys?, includePending)` | dispose rows NO subscription holds and the server never claimed (`server_ver = 0`: adopted, never confirmed), reason `Unclaimed`, capture off — nothing is uploaded. Left alone: confirmed rows, revoked/quarantined rows, ephemeral members, rows of a pending command, and pending OR refused changes unless `includePending` (then the policy decides — by default quarantined, the refusal with it: a refused row nobody holds can never be accepted). ⛔ A row the device created and has not uploaded yet looks like an adopted row with a pending change: pass `includePending` only with keys the app chose. Raises `RowsApplied` (1.5.19) |
| `ReadChangeFeedAsync(table, afterSequence)` | local change feed (downloaded and local edits) for UI/cache refresh |
| `AdoptExistingRowsAsync()`, `MarkDirtyAsync(table, keys)` | migration helpers (`migrate-from-dotmim.md`) |
| `GetHealthAsync()` | connection, queue, epoch, pending, subscriptions, recent runs |
| events `RowsApplied`, `RunCompleted` | table + keys changed; final result. With `ApplySliceRows` set, `RowsApplied` fires once per COMMITTED slice of a staged pull and carries `Slice` — the rows it names are readable now, and `Slice.IsFinal` says whether the pull is done (ADR-0053) |

## Commands (ADR-0025)

```csharp
var command = await engine.ExecuteCommandAsync("replant", new Replant(potId, treeId), AppJson.Default.Replant,
    applyLocally: async (local, ct) =>
    {
        await local.ExecuteAsync("UPDATE Placement SET IsCurrent = 0 WHERE PotId = $p0 AND IsCurrent = 1", potId.ToString());
        await local.ExecuteAsync("INSERT INTO Placement (Id, PotId, TreeId, IsCurrent) VALUES ($p0, $p1, $p2, 1)", newId, potId, treeId);
    });
var outcomes = await engine.GetCommandsAsync(G9ELocalCommandState.Rejected);
```
- `applyLocally` runs in the same SQLite transaction that records the command; if it throws, nothing is recorded. Its rows are NOT
  uploaded as row changes; they are protected from pulls until the command's result arrives and are then replaced by the server's
  canonical state — also when the command is rejected (the device reverts) or creates a row the device may not see (it is removed).
- A run pushes when rows OR commands are pending (`G9CPendingSummary.PendingCommands`). Commands travel in device order, up to
  `PushBatchRows` per batch, with the rows each touched and the device's held-table columns.
- Outcomes (`Ok`, `Rejected` + code, `Superseded`) are kept for 30 days in `g9_commands`; `G9CApplyReport.CommandsCompleted` counts them per run.

## Revocation policy (ADR-0026)

```csharp
new G9CSqliteSyncStoreOptions
{
    DatabasePath = path,
    Revocation = G9CRevocationPolicy.Create(rules => rules
        .ForTable("samples-until-sent", "SamplingItem").RetainWhile(row => !IsReportSent(row))
        .ForTable("keep-marked", "Tree", row => !row.HasPendingChanges).MarkRevoked()
        .When("redact-notes", row => row.Values.ContainsKey("Note")).Custom((row, editor) => { editor.Set("Note", null); return G9ERevocationDisposition.MarkRevoked; }))
    // rows no rule matches: deleted, or quarantined when they have pending changes
};

var held = await engine.GetQuarantinedAsync();          // the user's unsynced work on rows they lost access to
await engine.RestoreQuarantinedAsync("Tree", key);       // e.g. after access returns: back as a pending change
var kept = await engine.GetRetainedAsync();              // marked / retained rows, with rule and reason
```
A run's `G9CApplyReport` counts `RevokedDeleted`, `RevokedQuarantined` and `RevokedRetained`. Rules run inside the apply transaction:
keep them quick and pure.

## Requests, priorities, coalescing

- `G9CSyncRequest`: `Subscriptions` (keys or names; null = all, background skips `Heavy`), `Push`, `Pull`,
  `ForceReconcile`, `Priority`, `PostSteps`, `Progress`, `CancellationToken`.
- Priorities `UserInteractive > Foreground > Background`. A higher-priority request **pre-empts** a running background
  run at the next safe point (applies are atomic); it ends `Canceled` and is **queued again** behind the new run (ADR-0020),
  a staged pull it left is resumed by the next run that plans. ⛔ **Never inside a push batch** (1.5.39, ADR-0097): send →
  applied answer it waits (≤ 2 min), else the next run uploads the batch again. An explicit cancel stops at once.
- Every run is a `G9Sync.Run` activity and feeds the `G9SyncData.Client` meter (`observability.md`).
- **Locking rule (LES-0036):** nothing that runs other code — `CancellationTokenSource.Cancel()`, events, progress callbacks — is
  invoked while the queue lock is held. `Run` decides the pre-emption under the lock and cancels after releasing it; `QueuedRuns` is a
  count kept under the lock and read without it (the progress tracker samples it under its own lock).
- Identical plain requests (no post steps, no progress callback, no cancellation token) **coalesce**: both awaiters get
  the same result.
- Dependencies of selected subscriptions are added automatically and synced in the same plan.

## Run steps (`G9CSyncEngine.Execution.cs`)

1. **Connect + Hello.** Sends the client model and subscriptions with cursors; stores negotiated tables and definitions;
   the server returns a decision per subscription: `Ok`, `Initial`, `Reconcile`, `ResyncRequired`, or a problem
   (`Unknown`, `InvalidParameters`, `Forbidden` — reported in `Problems`, subscription marked failed).
2. **Push** (when rows are pending): batches in local change order until nothing is pending, each at most
   `min(PushBatchRows, MaxPushRows)` rows and 90% of the server's `MaxPushBytes` (announced in Hello). A row that alone exceeds the byte
   limit is rejected locally (`G9S-REJ-TOO-LARGE`) and counted in the run's rejections (ADR-0037).
3. **Select** subscriptions and dependencies.
4. **Reconcile** those that need it: server said so, definition/auth hash changed, `ForceReconcile`, adopted rows, or
   `ReconcileEvery` elapsed (TypeScript: `client-pull-first.md`). Then **reverted rows** (ADR-0090): clean rows at version -1 held by a persistent subscription not
   reconciled now (nor NeedsReconcile/Failed) are fetched by key (FetchRows) and applied - one Reconciling slot, events 20034/20035.
5. **Plan** the pull (or resume a staged pull younger than `StagedPullMaxAge`, then pull once more: ADR-0109). The plan has exact row counts per part.
6. **Download** chunks into staging; each chunk carries a resume point.
7. **Apply** the staged pull atomically and store the new cursors in the same transaction.
8. **Post steps** (app-owned, with their own progress slice), then persist the run report and phase statistics.

### Upload-only tables

Pushed like any table; never planned, reconciled, fetched or poked. Space is reclaimed by the app:
`await engine.ForgetUploadedRowsAsync("OutboxPhoto", keys)` removes uploaded rows (no pending change) without uploading deletes; it
throws for any other direction.

## Retry and resume

- Transient failures (`G9S-NET-FAILURE`, `G9S-SRV-ERROR`) retry up to `MaxRetries` with exponential backoff from
  `RetryBaseDelay`, inside the same run.
- **Push**: a lost acknowledgement is safe — the batch keeps its id until acknowledged, and the server replays the stored
  result for a repeated id. Rows edited after the batch was built stay dirty.
- **Pull**: a broken stream resumes from the last staged chunk's continuation with the same signed token; an app restart
  resumes the staged run. Only chunks carrying a continuation are resume points.
- **Reconcile** (1.5.29, ADR-0087): a lost connection while a subscription is reconciled (listing or fetching) is retried like a
  call - backoff, `retrying`, reconnect - and the subscription is reconciled again: its committed groups made their buckets equal,
  so it lists and fetches only what is left; subscriptions done earlier in the run are not repeated; one report counts every
  attempt's rows. Every server call of a run is now inside a retry: Hello, PlanPull, Push (`WithRetry`), Pull (`Download`), Reconcile.
- Non-retryable errors end the run with `Outcome = Failed` and the code in `Error`.

## Reconciliation (`G9CSyncEngine.Reconcile.cs`, D-07)

1. The client computes 256 bucket digests per table from its member rows (`protocol.md` for the hash), plus 256 cells of
   the sampled buckets 0 and 128 for a table of 1,000+ rows (`G9CSyncDigest.SampleBuckets`, ADR-0083).
2. The server compares with its own and **decides** (ADR-0083): when the estimated differing rows reach
   `ReconcileHandOverMinRows` and a share (`ReconcileHandOverRatio`, 30 %) or a count (`ReconcileHandOverRows`), or the cursor
   needs a resync, the summary says `HandOver` and no key is listed. Otherwise it streams key/version/hash listings only for
   mismatched buckets and ends with a summary carrying the new cursor. Both streams send heartbeats (sequence -1, no payload).
3. **Hand-over:** `MarkForSnapshotAsync` marks every member row `unconfirmed` and clears the cursor in one transaction; the
   staged pull of the same run downloads the subscription (snapshot files when large) and confirms each row it delivers; after its
   last slice the rows still unconfirmed are moved out under the subscription's policy, set-based (one membership UPDATE,
   `DisposeReleasedRows` per table; event 20123 with the count and ms; 20027 on the engine). The Applying span keeps a 10 % tail
   for it and the sweep reports `ApplyStep.MovingOut` with done/total rows (`progress.md`).
   **A new epoch hands over at once** (1.5.26, `ReconcileHandOverOnNewEpoch`, default true): when the server's epoch differs
   from the one the device stored and the subscription needs a resync, the device's data came from another environment, so the
   engine marks it for the snapshot without computing or sending a digest (event 20028).
   Ephemeral subscriptions and a store without `SupportsSnapshotHandOver` are never handed over.
4. **Repair:** per mismatched bucket the client compares: rows missing or different locally are **fetched**; rows present and
   equal gain **membership**; member rows the server no longer lists are **moved out**. Work is grouped by WHOLE buckets in bucket
   order (`ReconcileApplyRows`), one FetchRows per `FetchKeysPerRequest` keys (capped at Hello's `MaxFetchKeys`); each group
   applies in its own transaction (Applying reports every 1,000 rows inside it), so a cut run keeps the repaired buckets. **The client
   decides too** after comparing EVERY table (ADR-0091): at `ReconcileSnapshotThreshold` total rows, or from 2,000 when they cost more by
   `ReconcileFetchPerKRow` than the whole subscription by fixed + rate of download and apply (ADR-0093, `progress.md`), it hands over (20036).
5. Progress reports `ReconcileStep` (Digesting, Listing, Fetching, Applying, HandedOver) with real row counts (`progress.md`).

## Subscriptions on the device

- **Persistent** subscriptions own one membership bit each (at most 63).
- **Ephemeral** subscriptions (server `Ephemeral(ttl)`, or `G9CSubscriptionOptions.Ephemeral`) share one bit and a
  membership table; unused ones are collected after their TTL at the start of a run (ADR-0013).
- `G9CSubscriptionOptions.AdoptExistingRows` marks a new subscription for reconciliation instead of a snapshot download.

## Pokes

With `PullOnChangesAvailable`, a server `OnChangesAvailable(tables)` queues a background pull of the subscriptions that
include those tables, debounced by `ChangesDebounce`. A poke is only a hint; cursors guarantee correctness.

## Options (`G9CSyncEngineOptions`)

| Option | Default |
|---|---|
| `AppVersion` | null (sent at Hello; connect gates may refuse) |
| `PushBatchRows` | 2000 |
| `MaxRetries` / `RetryBaseDelay` | 5 / 1 s |
| `PullOnChangesAvailable` / `ChangesDebounce` / `ProgressMaxHz` | true / 2 s / 10 |
| `FetchKeysPerRequest` | 10,000, capped at the server's Hello `MaxFetchKeys` (2,000 for a server older than 1.5.25) |
| `MaxFrameVersion` | 2 — the G9RowBatch layout asked for (ADR-0040); 1 = row-wise frames |
| `StagedPullMaxAge` | 90 min (tokens live 2 h) |
| `KeepDeletedFeedEntries` / `KeepRunReports` | 50 000 / 50 |
| `AcceptSnapshotFiles` | true — offer the server snapshot files for large first downloads when the store can take them (ADR-0072); the store has its own switch |

## Host integration

`IG9SyncHostHooks.BeginRunAsync(run)` returns a scope held for the run — the place for an Android foreground service or
keep-screen-on, held **only during a run** (plan D-11). `IsNetworkAvailable = false` skips automatic runs.

## Further engine behaviour

| Option (`G9CSyncEngineOptions`) | Default | Meaning |
|---|---|---|
| `FailOnTypeMismatch` | false | fail the run with `G9S-MODEL-TYPE-MISMATCH` when the server dropped a column for its type (ADR-0061). Turn on in Debug builds |
| `ReconcileApplyRows` | 20,000 | a reconcile fetches and applies in groups of this size (ADR-0066); memberships and move-outs fetch nothing and ride one group up to 200,000 (ADR-0086) |
| `ReconcileSnapshotThreshold` | 100,000 | the subscription's total rows to fetch that always hand over to a snapshot pull, and the switch of the measured-cost decision (step 4); 0 = never (ADR-0066, ADR-0091). The server decides first (ADR-0083) |
| `StagedPullsMaxBytes` | 64 MiB | total size of kept stages before the oldest are pruned (ADR-0060) |
| `MaxDecodedFrameBytes` | 64 MiB | decode budget per frame, on the pull and the reconcile path |

- `G9CSyncRunResult.ModelProblems` - the columns the server dropped at hello, logged once per engine (event 20022).
- `G9CSyncRunResult.Changes.Diagnostics` / `.UnchangedRows` - see `client-sqlite.md`.
- `GetChangeFeedFloorAsync()` - ADR-0059.
- ⛔ **A push is one set-based server transaction; its cost is per PUSH, not per row** (ADR-0017). An upload that is slow is too many
  round trips (or a fixed overhead per push - read the server's 21003 split), never "the server goes row by row". Every rule below
  exists to cut the number of pushes.
- **Rejection cap (ADR-0078, 1.5.22).** A `G9S-REJ-TOO-MANY` RESULT that names its refusals: they are parked
  (`ApplyPushResultAsync`, event 20031) and the rest of the batch is sent again at once. **Push splitting (ADR-0063)** remains only
  for a server that names none (a hub error or an empty list): halve the batch, down to one row, grow back after a success (event
  20023) - the slow path, one full rolled-back push per halving.
- **Push rounds (ADR-0080, 1.5.22).** `PushAllAsync` = `PushRoundAsync` once, then - when refusals a later row may cure
  (leaves/outside scope, 23503) were followed by another batch - `RetryRejectedRowsAsync` for all of them and a second round whose
  batch holds them all (`max(PushBatchRows, re-armed)`, the server's limit wins). Once per run; refused again = parked (event 20032).
- **Local store failures (ADR-0068)** are normalised from `IG9SyncLocalStoreFailure`: `G9S-LOCAL-CORRUPT` and
  `G9S-LOCAL-DISK-FULL` end the run; `G9S-LOCAL-BUSY` and `G9S-SRV-BUSY` are transient.
- Event ids: 20019 push failure (was sharing 20013 with transient retry), 20021 stages pruned, 20022 model problems, 20023 push
  split, 20024 reconcile handed over to snapshot (client threshold), 20027 the server handed a reconcile over (ADR-0083), the progress's link (slow / retrying, `LinkSlowAfter`, ADR-0085), 20028 handed over at once on a new epoch (ADR-0084), 20025 a pull carries snapshot files, 20026 a snapshot file failed and the pull
  is replanned as rows (ADR-0072), 20037 a refused pull token (`TOKEN-INVALID`/`-EXPIRED`) replanned once (ADR-0099), 20030 the split of the Connecting phase (TypeScript engine; transport, ephemeral sweep,
  subscriptions, hello, save — a field report). 20017 is retired. 20020 (TypeScript, 1.5.28) ends each reconciled table with
  `local read / compare / fetch / apply` ms and adds one line per subscription with every step's ms (digest, listing, local read,
  compare, fetch, apply); the store's 20124 (debug) says how many stale row hashes a digest filled and in how long (ADR-0086).
  Since 1.5.31 it ends with the server's part and "network and waiting" (.NET: 20033); a long `slow (no-answer)` while Listing is
  the wait for the first page, not a lost request (ADR-0089, LES-0099).
