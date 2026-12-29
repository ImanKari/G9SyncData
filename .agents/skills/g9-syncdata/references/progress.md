# Progress model

Source: `src/G9SyncData.Client/Progress`. The goal (plan D-12, P-03): a bar that never goes backwards, reaches 100% only
when the run is really done, and moves in proportion to real work.

## What the app receives

`G9DtSyncProgress(RunId, Phase, Overall, PhaseFraction, RowsDone, RowsTotal, BytesDone, BytesTotal, SubscriptionKey,
Table, RowsPerSecond, Eta, QueuedBehind, PostStepName, CancelPending)` and the init property `ReconcileStep`
(`G9EReconcileStep`; TS `reconcileStep`, ADR-0083) and `ApplyStep` (`G9EApplyStep` Rows / MovingOut; TS `applyStep`, ADR-0084), and `Link` (`G9DtSyncLink`; TS `link`, ADR-0085).

- `Overall` 0..1, **monotonic within a run**, 1.0 only on completion.
- Numbers and phases only — localisation is the app's job.
- Delivered through `G9CSyncRequest.Progress` (callback) and `G9CSyncRun.ReadProgressAsync()` (bounded channel of 64,
  drop-oldest, so a slow UI never slows the sync). Throttled to `ProgressMaxHz` (10 Hz).

Phases in order: `Queued, Connecting, Pushing, Reconciling, Planning, Downloading, Applying, PostStep, Completed`
(terminal alternatives `Canceled`, `Failed`).

## How the bar is computed

1. The run is **planned** as a list of phases with **expected durations**: learned per device from past runs
   (`g9_stats`, EWMA), or defaults for a new device.
2. Entering a phase allocates it a span of the **remaining** bar proportional to its expected share of the remaining
   work. The bar already covered is frozen — monotonic by construction, even when expectations change mid-run (the pull
   plan reveals exact row counts after `Planning`).
3. A plan's row counts are upper bounds (they include rows a When filter leaves out). While downloading, each part that ends puts what it
   carried in the place of its estimate (`G9CDownloadTotal`, ADR-0115), so `RowsTotal` moves and the last sample has `RowsDone = RowsTotal`.
   Inside a phase, real counts drive the fraction (rows pushed, bytes downloaded, rows applied). In `Reconciling`,
   `ReportReconcile(step, done, total, fraction, table, subscription)`: `Digesting` tables digested / tables, `Listing` keys listed
   (no total), `Fetching` / `Applying` rows of `Table` / rows to fetch, `HandedOver` estimated differing / rows (the pull follows).
   `Applying` moves inside a group's one transaction (every 1,000 rows, 1.5.33). The fraction is (subscription index + its share) /
   subscriptions to reconcile. `ReconcileStep` is `None` outside the phase.
   In `Applying` after a hand-over, `ReserveApplyTail(0.1)` keeps the last 10 % of the span for moving out: rows fill 0-90 %,
   `ReportApplyStep(MovingOut, done, total, table)` fills the rest with its own counts (also a large MoveOut section, 1,000+
   keys); a rows report afterwards restores the phase's row total. The exact sweep count is known only when it starts.
4. A phase with no signal yet (connect, plan) **creeps** toward 90% of its span on an exponential curve scaled by its
   expected duration, so the bar never freezes.
5. A phase never reports its span complete until the next phase starts.
6. Samples are published under one lock and a sample older than the last published one (lower `Overall` or an earlier
   phase) is dropped, so consumers never see the bar or the phase go back — even when the creep timer races the run thread
   (2026-09-16 log entry).

## The link (ADR-0085)

`Link(State, Reason, Attempt, MaxAttempts, RetryIn, Since)` is in every sample (TS `link: {state, reason, attempt, maxAttempts,
retryInMs, sinceMs}` with `'ok' | 'slow' | 'retrying'` and `'no-answer' | 'connection-lost' | 'timeout' | null`). The engine
marks a wait around every call (Hello, PlanPull, Push), every stream's next chunk (Pull, Reconcile, FetchRows) and a connect;
data (an answer, a chunk that is not a heartbeat) ends it. `Slow` after `LinkSlowAfter` (8 s) of one wait; `Retrying` from a
transient failure caught in `WithRetry`/`Download` (attempt n, reason from the failure: `TimedOut` -> Timeout, other
`NET-FAILURE` -> ConnectionLost, else NoAnswer) through the backoff (`RetryIn` counting down) and the next attempt until its
first data; a reconnect after the connection dropped between calls is `Retrying ConnectionLost 0`. A change of state or attempt
and each whole second of `RetryIn` is published through the throttle; samples carry an internal sequence so a stale one is
never published after a newer one (.NET publishes outside its lock).

## Learned statistics (`g9_stats` keys)

| Key | Meaning |
|---|---|
| `Connecting`, `Planning` | milliseconds |
| `PushPerKRow` | milliseconds per 1000 rows |
| `DownloadFixedMs`, `ApplyFixedMs` | a phase's fixed part, ms: learned from pulls under 20,000 rows (time beyond rows × rate, never < 0) |
| `DownloadRatePerKRow`, `ApplyRatePerKRow` | ms per 1000 rows: learned only from pulls of 20,000+ rows (time beyond the fixed part, ≥ a tenth) |
| `ReconcileFetchPerKRow` | ms per 1000 rows a repair or a by-key fetch of 2,000+ rows took (fetch + apply) |
| `ReconcilePerSubscription` | milliseconds |
| `PostStep:{name}` | milliseconds per post step |

A phase is expected to take fixed + rows / 1000 × rate (ADR-0093; `G9CSyncEngine.Cost.cs`, TS `js/packages/syncdata/src/client/phaseCost.ts`). The pre-1.5.35
`DownloadPerKRow` / `ApplyPerKRow` mixed both - mostly the fixed part of small runs - and are left in `g9_stats` unread.

## Post steps

`G9CSyncPostStep(name, weightHint, action)` gets its own slice: `weightHint` (0..0.9 of the run) until the device has
measured history, then the learned duration. The step reports 0..1 through `context.Progress`.

## UI guidance

- Show `Phase` as the label and `Overall` as the bar; show `RowsDone/RowsTotal` in `Downloading`/`Applying`, and in
  `Reconciling` with `ReconcileStep` as the sub-label ("Checking 3/9 tables", "Fetching 12,000 / 40,000"), and in `Applying` with
  `ApplyStep == MovingOut` ("Removing 15,000 / 30,000").
- `QueuedBehind > 0` → "queued" badge; `CancelPending` → "finishing…" (an apply is atomic and completes first).
