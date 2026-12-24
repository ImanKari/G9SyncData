# When syncs run: the gate, schedulers, pokes, progressive apply, the change feed

The library runs one sync at a time per engine, pushes before it pulls, and queues by priority; WHEN to run is the app's
policy. These are the patterns a field app settled on, and the traps behind them.

## Contents
- One gate for silent syncs
- Two schedulers: refresh and upload
- Comparisons at a moment you choose
- Exclusive sessions
- Pokes
- Progressive apply and a map
- Server-side and app-side change-feed consumers
- Tokens and connections

## One gate for silent syncs

Answer "may a silent sync start now, and if not why" in one place, first closed gate reported: not signed in, main UI not
ready, session expired, device clock untrusted, a sync already running, an exclusive session, a sync-sensitive screen,
server unreachable. Log the reason whenever it changes. Connectivity: probe the server on a timer AND re-read the
platform's network state on every probe — a platform may never raise "connectivity changed" for an app started offline.
The engine's own suppression is `engine.SuppressBackground()` (a disposable).

## Two schedulers: refresh and upload

- A **refresh** every few minutes (pull and push) that stays away from sync-sensitive screens.
- An **upload** scheduler for while the operator works (on a map, in a form): read the pending count every ~30 s
  (`GetPendingSummaryAsync` never waits for a running sync), upload when the count has been stable for a while or changes
  have waited long enough, PUSH-ONLY — no large pull under the operator's hands. A local write that the scheduler would not
  otherwise notice requests a recount at once, or a silent refresh uploads it before the pending indicator ever shows.
- Pending work is tracked per ROW, not per subscription: never derive a per-scope pending count.
- A heavy subscription (every user with an avatar) yields to any user-started sync and resumes behind it, a bounded number
  of times. A pre-empted background run is queued again by the engine (ADR-0020). Since 1.5.39 the engine never pre-empts a
  run inside a push batch (ADR-0097): an app need not defer its own pre-emption for that.

## Comparisons at a moment you choose

TypeScript client, 1.6.0. With `ReconcileEvery` a run that finds the interval passed compares the subscription before it pulls. With
`deferDueReconciles: true` it pulls, ends, and names what is owed:

```ts
const result = await engine.sync();
owed = result.dueReconciles;                             // also in the run report; keep the newest list
// later: on Wi-Fi, no map open
const compared = await engine.reconcileSubscriptions([owed[0]]).completion;   // Background, no push, pulls first
```
- ⛔ With the option on, nothing compares unless you call it. A row that left the scope stays on the device until then.
- One key per call yields sooner. A user's sync cancels it; it is not queued again, its key stays in `dueReconciles`, its progress stays.
- A changed permission or definition still compares inside the normal run.

## Exclusive sessions

A session no background sync may interrupt (a modal work flow, a tag walk) is exclusive; it then needs its own upload
path — on close and on demand — that syncs the subscription it works in (its run pushes every pending row).

## Pokes

The server pokes the tables' groups after a commit (`EnablePokes`); a poke is a HINT, the cursor is the authority. Debounce
pokes (a few seconds), keep a burst floor that grows (5 → 10 → 20 → 30 s), use the same gate as the upload, foreground
only. A closed hub counts as a missed hint: one silent refresh reconnects it. Measured: an office edit reaches the device's
map in ~6–9 s. After an automatic reconnect the transport resends Hello so the connection rejoins its groups (LES-0087).

## Progressive apply and a map

- `ApplySliceRows` commits a staged pull in slices; each slice announces its changed keys after its commit (`RowsApplied`).
  Coalesce them on a timer (~400 ms) before telling the UI; cursors move only with the last slice.
- A FIRST (snapshot) pull does not slice: index deferral wins and `RowsApplied` fires once with `IsFinal`. Nothing may
  assume a slice per N rows. An unchanged row raises no `RowsApplied` entry: "the server sent it" is not "it changed".
- A map built from synced rows: bulk-build a site once on its first open, then stream; on a full load one feature's rows
  land in different slices and each rewrite costs more than one build (~5×).

## Server-side and app-side change-feed consumers

A projection (a map's spatial file, a search index, a cache) follows the change feed with a watermark, never the tracking
tables directly:

- device side: `ReadChangeFeedAsync` with ONE watermark across the tables it reads (the sequence is shared);
  `GetChangeSequenceAsync()` — a watermark above it belongs to a store that is gone: rebuild; `GetChangeFeedFloorAsync()` — a
  watermark below the floor has missed deletions: rebuild from the rows.
- A feed read capped per table stops at the SHORTEST-reaching truncated list; never take the watermark from the furthest.
- A slice is a signal to read the feed, never the data itself; keep an end-of-sync check (feature count against row count)
  that rebuilds on a mismatch.
- Server side: `IG9SyncServerChangeFeed` with a stored cursor per consumer and table; `G9S-RSY-HORIZON` / `-EPOCH` = rebuild
  (`.agents/skills/g9-syncdata/references/observability.md`).

## Tokens and connections

- The hub runs with `CloseOnAuthenticationExpiration`: refresh an access token that is due within a couple of minutes in
  the transport's token provider; a rejected refresh is the app's session-expiry prompt. Log why the hub closed.
- Prewarm the connection at app start; register always-held subscriptions when the engine is created (no pull) so their
  uploads are authorised from the first push.
