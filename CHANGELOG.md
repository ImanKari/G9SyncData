# Changelog

Every release of the G9SyncData family (NuGet and npm, one version). Newest first. Earlier history is in Git.

## 1.10.0

WAL capture, reviewed twice before the reference app uses it (ADR-0117, ADR-0118; server only, wire and device store unchanged). Trigger mode keeps its
behaviour; the first start adds three columns to `g9sync` tables. With `AutoInstall = false` in WAL mode apply the install script once more.

- **No change is lost on the way into WAL mode, out of it, or when a start fails or is killed.** Triggers record every writer until the slot
  provably does; a gap is written down before a new slot is created; going back to triggers first records what the slot still holds; an old
  slot is remembered until it is dropped. Two nodes may start at the same time.
- **A rolling deployment that adds a synced table or column loses nothing** in WAL mode, as long as both builds are 1.10.0 or later: triggers record
  those tables until the new build reads the slot itself, and what the old build reads past is compared afterwards. Device edits through either node
  are no conflicts. A table a long transaction held is finished by the running service, not by the next restart.
- **A publication that was dropped and made again no longer stops capture** (PostgreSQL 13 to 17): the slot is replaced and a rescan repairs the gap.
  A publication `FOR ALL TABLES` works for a role that may not use every schema. A second node starts beside one that is catching up.
- **A slot name that another database, program or installation uses refuses the start** and names the owner. `wal_level` is checked before any
  object changes.
- **The consumer never puts an older image over a newer push** (an old value's hash, or a live row over a delete).
- **A deployment that adds a synced column or changes how one is read no longer makes every device edit a conflict** in WAL mode.
- **`GetCaptureStatusAsync()`**: is capture complete, and if not, why - for a health check. A failed rescan is tried again without waiting for a
  reconnect; `WaitForCaptureAsync` also waits for a pending rescan, and no longer times out beside a consumer that is merely behind.
- PostgreSQL 13.21, 14.18, 15.13, 16.9 and 17.5 decode concurrent pushes very slowly, or end the reader with `invalid memory alloc request size` (their
  own defect, fixed one minor release later): a warning at the start (7324).
- The slot is dropped through the replication connection: only its role needs `REPLICATION`.
- A rescan of a large table takes seconds instead of minutes, and locks only rows that differ. Installing capture beside running writers no longer
  fails on a deadlock.

## 1.9.1

- **The push of a device that holds many subscriptions is fast again** (ADR-0116; server only, clients unchanged). Checking the pushed rows
  against every held subscription cost a fixed price per push - about 10 s at 215 of them, whatever the rows. Most of it was PostgreSQL's
  JIT compiler, now off for the push's own transaction; and the subscriptions the rows are likely in are asked first. What is accepted
  or refused, and with which code, does not change.

## 1.9.0

- **Any number of persistent subscriptions on a device** (ADR-0113; both clients). The limit was 63. The first 63 stay as they are, bit for
  bit and as fast; the rows of every further one are kept as a list of its own. An existing database goes on in place: one empty table is
  added, nothing is rewritten or downloaded again. The server and the wire do not change. ⛔ An older build must not open a database that
  has more than 63: it would read all the later ones as one.
- New on the store, for every subscription: `GetSubscriptionPendingAsync` / `getSubscriptionPending` (rows edited, deleted, refused) and
  `GetHeldKeysAsync` / `getHeldKeys` (which of these keys it holds). A host that read `g9_rows.subs` itself uses these.
- **A connect gate reads the connection's headers and query values** in `G9CSyncCaller.Items` (ADR-0114), credentials left out. Clients name
  their own with `Headers` / `Query` (`headers` / `query`), sent with every reconnect too.
- **The total of a download ends at the real number** (ADR-0115): as each part ends, what it carried takes the place of the plan's estimate,
  and the phase's last sample has as many rows done as in total.
- Fixed: the purge of old deletions left rows of ephemeral subscriptions in their list.

## 1.8.1

- **npm: `@microsoft/signalr` and `@microsoft/signalr-protocol-msgpack` 11 are allowed** beside 10 (peers `^10.0.0 || ^11.0.0`). Nothing else
  changed; the NuGet packages carry the same code as 1.8.0. `@msgpack/msgpack` stays `^2.8.0`: with 3.x Microsoft's protocol writes GUIDs
  wrongly, without an error.

## 1.8.0

- **Snapshot files on links that change, break and swing** (ADR-0112; server and both clients). The message size of 1.7.0 was tried on
  thousands of simulated links and against the real server with random breaks; what stalled or was noticed late is fixed:
  - A link that gets better in the middle of a file is noticed after a few messages, however long it was slow before (the rate is that of the
    last four messages, not of the whole stream), and twice as much is enough for larger messages (1.7.0: four times).
  - A connection that dies inside a segment costs only the message on its way. The next one goes on behind the bytes the device holds, so a
    link whose connections never live as long as a segment takes still brings the file.
  - After a break every segment is kept on disk at once: a fast link that is cut every few seconds moves on.
  - A link that swings does not swing the size: a growth it breaks makes the next one need eight times the proof.
  - A busy server says nothing about the link and no longer makes the messages smaller.
  - The learned size is kept in the device database, so an app that is closed on a bad link does not start from zero.
- Old and new work together in both directions. Wire: `G9DtPullContinuation.FileHeld`, `G9DtFileSegment.At`. Stores of your own: optional
  `GetFileMessageBytesAsync` / `SetFileMessageBytesAsync` (`getFileMessageBytes` / `setFileMessageBytes`). Event 20042.

## 1.7.0

- **The messages of a snapshot file follow the link** (ADR-0111; server and both clients). A segment was one message: at 1 MiB it never got
  through a very slow link before the connection was given up, and small segments cost every phone time for each message. The file stays as
  it is; the device now says with each pull how large a message may be, and the server sends a longer segment in parts. The device asks
  for whole segments on a good link, for smaller parts after a stream broke (128, 32, 16 KiB, or by the rate it measured, about four seconds
  a message), and for larger ones again in the middle of a file when the link recovers. A segment that came in parts is kept on disk at once.
- Engine option `AdaptFileMessages` / `adaptFileMessages` (default true). `SegmentBytes` can go back to 1 MiB, the default, once the devices
  are on this version.
- Old and new work together: a server before 1.7.0 reads past the size and sends whole segments, a client before 1.7.0 never asks and gets
  them. Wire: `G9DtPullContinuation.FileMessageBytes`, `G9DtFileSegment.Part` / `.Parts`. Events 20040 and 20041.

## 1.6.3

- **A run a person waits for fetches no marked rows of subscriptions it did not select** (`@g9tm/syncdata`, ADR-0110). It took up to 500 of
  them along, 1.5-2 s a run on a slow phone with many rows marked by an older build. Foreground and Background runs still do.
- New engine option `otherWaitingRows` (default 500; 0 = they come only with their own subscription's runs). A run that selects nothing
  (`subscriptions: []`, how a host takes the server's copy of a row given up) works as before, whatever its priority and the option.

## 1.6.2

- **A run that resumes an earlier pull also brings what changed since that pull was planned** (ADR-0109, both clients). It ended with the old
  plan and reported `Succeeded`, up to `stagedPullMaxAgeMs` behind the server. It now pulls once more from the cursors that plan brought:
  once, only after a resumed pull, and the result's counts hold both. If the second pull fails, the first one stays with its cursors and
  the run fails with that error. Event 20039.

## 1.6.1

- **A token refused at negotiate is `G9S-AUTH-401` at once** (`@g9tm/syncdata`, `@g9tm/syncdata-lynx`; 1.5.x too): SignalR keeps the 401 or
  403 only in the text of its error and the client went on trying, so a refused token ended as a retryable "did not open in time" after
  every retry. The connect and reconnect loops now stop on a refusal, and the next connect asks the token factory again. The .NET client
  already did. On Lynx this needs `skipNegotiation: false`: without negotiate SignalR drops the status of a refused WebSocket upgrade.

## 1.6.0

The code of 1.6.0-rc.5; the entries of the release candidates below say each part in full. Deploy the server first or together with the
clients; 1.5.41 clients work with it unchanged. In short:

- New data before checking: `deferDueReconciles`, `reconcileSubscriptions`; `refetchRows` and `revertRejected` rows come by key and resume.
- A site's delta no longer pays for the changes of other sites (server), and a cut comparison keeps its digests.
- A row marked for a second fetch and then edited no longer stops every sync; a device that is stuck now recovers by itself.
- A newly served column is filled for every subscription; a pending row no longer uploads it empty after an app update.
- Downloaded rows are applied set-based, housekeeping waits until the run is reported, the first connect is retried
  (`@g9tm/syncdata`; the retry in both clients).

## 1.6.0-rc.5

TypeScript client only; the server and the .NET packages change only their version.

- **Downloaded rows are applied set-based** (ADR-0108): a frame's rows of one table travel to SQLite as one JSON text instead of three
  statements a row, up to a thousand rows a call. Over the Lynx bridge the statements were a third of a first start on a slow phone. The
  database is exactly what the row path leaves: values, storage classes, metadata, local sequences, clock and report.
- Store option `setBasedApplyRows`: from how many rows of a frame on (default 32); 0 = always row by row, as before.
- Still row by row: Bytes columns, a NUL character, reals too large or too small for an exact quotient, ephemeral subscriptions, a database
  with revoked rows or with triggers of its own, and tables whose columns would store a number differently.

## 1.6.0-rc.4

- **A row marked for a second fetch and then edited no longer stops every sync of the device** (ADR-0107, both clients; since 1.5.32).
  `refetchRows` and `revertRejected` erased the version the edit is based on, and writing the mark (-1) into the push threw, so every later
  run failed. The version is kept beside the mark (`g9_rows.base_ver`): the edit or delete goes up against it, conflicts are found per
  column as always, and the row goes on waiting for the server's copy of its other columns.
- **A device that is stuck now recovers by itself.** Its marks kept no version: the TypeScript client asks the server for those rows' versions
  before it pushes, so only the columns the user changed go up; the .NET client uses the highest version the device has seen of the table.
- **One row that cannot be written into a push is refused alone** (`G9S-REJ-MALFORMED`), whatever the reason; a key that is not of its type
  threw and stopped the others.
- A comparison that runs after the pull publishes its progress (`@g9tm/syncdata`): `Reconciling` may follow `Applying`; `overall` never
  goes back.

## 1.6.0-rc.3

Server only (PostgreSQL); the client packages change nothing but the version.

- **A site's delta no longer pays for the changes of other sites twice** (ADR-0106). A device with an old cursor waited 6-11 s for the plan
  and 6-8 s for the read of 0 rows, because 360,000 rows of other sites had changed. The scope is now a plain join, so PostgreSQL starts from
  the changes or from the site's rows, whichever is fewer; the keys are found once, by the plan, and the pages read them by key; a part with
  no rows of the site is not planned. The rows sent are the same, and so are the cursor, the hashes and the wire format.
- **Parts of a plan are counted at the same time**: `G9CSyncServerOptions.PlanParallelism` (default 4, 1 = one after another). Each extra one
  takes a free slot of `MaxConcurrentPlans`, only while more than half are free.
- A custom `IG9SyncServerStore` may return `G9CStorePartEstimate.DeltaKeys`; one that does not works as before.

## 1.6.0-rc.2

- **A newly served column is filled for every subscription** (ADR-0103, both clients). The server fills it only for the subscriptions of
  the run that asks, and the client marked it filled everywhere: after a first run without the table's subscription its rows stayed empty.
  The client now records which subscriptions brought it and asks until all are covered. Rows with unsent changes get the value too (not a
  column the user edited), and filled rows are in `changedKeys` and counted in `changes.upserts`. A device that already lost a column
  needs `refetchRows(table)` once.
- **A change left unsent by the old app no longer sends a new column empty** (both clients): after an update that adds a column, a pending
  row that came from the server was uploaded with that column too, before its value had arrived, and could clear it on the server.
- **The end of a run waits for nothing** (ADR-0104, `@g9tm/syncdata`): planner statistics and the WAL checkpoint run after the run is
  reported, table by table, stop when a run is waiting, and the statistics at most once a day. `maintenanceAfterRows` is unchanged.
- **The first connect** (ADR-0105): it has the retries of every later one (`maxRetries`, both clients), so a run without a network now ends
  after them, not after one attempt. In `@g9tm/syncdata` every caller has its own `connectTimeoutMs` (default 20000, also in
  `createLynxSyncTransport`), a run that joins an early connect no longer inherits its clock, and sleep is not counted.

## 1.6.0-rc.1

Pre-release: new data before checking (ADR-0102). Deploy the server first or together; older clients work with it unchanged.

- **A due comparison can wait** (`@g9tm/syncdata`): with `deferDueReconciles: true` (default false) a run no longer compares a subscription
  only because the server's `ReconcileEvery` passed. It pulls, ends, and lists the keys in `result.dueReconciles`. The host compares them
  with `engine.reconcileSubscriptions(keys)`: a Background run that pulls first. The engine never queues them itself. A changed definition,
  permission or epoch, `NeedsReconcile` and `forceReconcile` compare inside the run as before.
- The result, the run report and event 20020 say which subscriptions were compared and why (`reconciles`).
- `reconcileApplyBytes` (default 4 MiB, 0 = off): a repair also commits by size, at a bucket boundary.
- **`refetchRows` and `revertRejected` fetch by key after the pull**, in commits of about 1,000 rows or 1 MiB, and go on after a cut where they
  stopped. `refetchRows` no longer makes the subscription compare, so it no longer downloads a whole subscription again. Rows of a
  subscription without a cursor come with its download; of subscriptions a run did not select at most 500 rows come with it.
  `result.downloaded` counts these rows.
- **Server (PostgreSQL)**: each table's digest returns to the cache as soon as a comparison is finished with it, also when the device is
  gone. A device that was always cut derived the same digests again every time.
- **Both clients no longer cancel a finished stream** (LES-0114): a cancel after the last chunk of a pull or comparison could meet its
  completion, and the server's SignalR then closed the whole connection.
- SQLite: the partial index `g9_rows_waiting` replaces `g9_rows_reverted` (built once at the first start, both clients).

## 1.5.46

- **Node SQLite** (`@g9tm/syncdata/node`): an atomic batch (`run(session, statements, { atomic: true })`) that meets another
  connection's lock rolls back, yields and runs again as a whole, until the busy timeout has passed or its signal is aborted. It blocked
  the event loop for the whole timeout, so a writer on the same loop could never commit. Statements inside a caller's transaction are
  unchanged. No other package changes code.

## 1.5.45

- Reading PRAGMA busy_timeout on Node preserves the configured asynchronous wait, including after a timeout change.

## 1.5.44

- **Node SQLite** yields between lock attempts on transaction start and standalone statements so another session on the same event loop can commit. The configured busy timeout still bounds the wait.

## 1.5.43

- **`g9tm-syncdata-lynx.podspec` accepts Lynx `>= 4.2.0-dev, < 4.4`** (`@g9tm/syncdata-lynx`): `pod install` refused Lynx 4.3.0. The
  module's only Lynx header, `LynxModule.h`, is the same file in 4.2.0 and 4.3.0. An iOS host also needs
  `@g9tm/signalr-supernetcore-lynx` 2.13.1, whose pod had the same limit. No code change; every other package changes only its version.

## 1.5.42

- **A run of an unchanged model costs the TypeScript/Lynx client's JS thread about 70 % less** (ADR-0100, LES-0112; `@g9tm/syncdata`). A
  field report measured a run that moves nothing at 460-620 ms of the JS thread on a slow phone. Each run sent the plan's list of all
  tables and columns through the naming and MessagePack encoding again, hashed every column name into the stage generation, compared
  every column with the synced ones pairwise, and parsed the stored definitions; each change hint parsed the whole stored model. These
  are now derived once and kept until the server's answer, the subscriptions or the stored text change. A long ASCII string (the pull
  token) is encoded in one pass instead of two on a runtime without `TextEncoder`. `getServerState` is one database call instead of
  five. In `scripts/bench-empty-run.mjs` (55 tables, 591 columns, interpreter only) the library's own JS went from 7.6 ms to 2.1 ms per
  run. The bytes on the wire, the stage generations and the database are the same. No change in the .NET packages; no server update is needed.

## 1.5.41

- **A pull token the server refuses no longer fails the run: the engine plans the pull again once, in the same run** (ADR-0099,
  LES-0111; .NET and TypeScript). A server without `TokenSigningKey` signs pull tokens with a random key per process, so a restart in
  the middle of a long first download left the device holding a token nobody accepts (`G9S-TOKEN-INVALID`), and the run failed
  although the next one passed. Now a refused token (`G9S-TOKEN-INVALID` or `G9S-TOKEN-EXPIRED`) discards the staged download and
  plans again from the same cursors (Warning 20037); a second refusal in the run fails it as before. The rows already downloaded
  are downloaded again: nothing is applied before a download completes. Set `TokenSigningKey` on every server instance all the
  same. Client-side only; no wire or database change.

## 1.5.40

- **The server says why a reconciliation's digests were not served from the digest cache** (ADR-0098, LES-0110;
  `G9SyncData.Server`, `G9SyncData.Server.PostgreSql`). Event 21004 ("Reconciled …") now ends with `digest sources:`, one item per
  table: `cache`, `miss (cache started N min ago)`, `expired (idle N min)`, `evicted`, `in_use`, `dependency:<table>` (the table that
  changed), `too_many_changes`, `excluded`, `untracked_dependency (…)` and the rest. A field report saw `0 of 9 tables from its digest
  cache` and could not tell a restart from an expiry, an eviction or an invalidation. `G9CMemoryDigestCache.TryCheckOut(identity, out
  reason)` and `G9CStoreReconcileItem.DigestSources` are new (additive).
- **Event 21004 is written for every reconciliation.** It was logged after the final chunk, so a caller that stopped reading at the
  final chunk (the in-process transport) never got it. Server-side only; no wire or database change.

## 1.5.39

- **A higher-priority run no longer pre-empts a background run in the middle of a push batch** (ADR-0097, LES-0108; .NET and
  TypeScript). The engine cancelled the background run at once. If a push batch was in flight, the server had already committed it,
  but the device never applied the answer, so the next run uploaded the whole batch again to be answered «already applied». The
  reference app saw 2,000 rows applied in 35 s and then sent again. The pre-emption now waits from the batch's send to its applied
  answer (at most 2 minutes, so a dead link cannot hold a person's run for the push timeout), then cancels the run as before. Between
  batches is a safe point, so a long multi-batch push still yields after the batch in flight. An explicit cancel still stops at once.
  Client-side only.

## 1.5.38

- **Fix for a regression in 1.5.36 and 1.5.37: an update or delete of a row with an owned JSON collection failed its whole push**
  (ADR-0095 corrected, LES-0109; `G9SyncData.Server.EfCore`). Do not use 1.5.36 or 1.5.37 with `WriteThroughEfCore` on an entity that
  has an owned JSON collection (`OwnsMany(...).ToJson()`). To speed up rows written alone, the writer had loaded existing rows
  untracked and attached them later. EF keys owned-collection items by a shadow ordinal that only a tracking query sets, so
  SaveChanges threw «The value of shadow key property '…__synthesizedOrdinal' is unknown». The push failed as a server error and the
  device retried it for ever. Found by the reference app's end-to-end suite (a task's check list). The writer now cuts the rows into
  runs first, loads each run's existing rows with a tracking query just before writing it, and clears the tracker after it. Each
  SaveChanges still sees only its own rows, so a replant stays linear. A row written alone now costs one load query more than in
  1.5.36. Server-side only.

## 1.5.37

- **A Hello cut off by its device no longer throws after the quiet end** (ADR-0096, LES-0107; `G9SyncData.Server.SignalR`). 1.5.36
  ended an abandoned call with Warning 21103 and a null answer. Hello then read `result.Error` and threw a NullReferenceException,
  and SignalR logged «Failed to invoke hub method 'Hello'» at Error. Seen on a device killed mid-sync. Hello now checks for the null
  answer. A connection that closes while Hello joins its poke groups ends the same quiet way. Push and PlanPull were not affected.
  Server-side only.

## 1.5.36

- **Rows written alone through EF Core no longer rescan every row before them** (ADR-0095, LES-0106; `G9SyncData.Server.EfCore`).
  On an ordered table (ADR-0079) a row that writes an indexed column, such as a replant repointing a placement, is its own SaveChanges.
  The writer kept every existing row of the call (loaded up front) and every row already written in ONE change tracker. Each
  SaveChanges then ran DetectChanges and the application's save logic (stamps, an audit trail's scan) over all of them: O(n²), 20-40 ms
  a row in 2,000-row pushes. Existing rows are now loaded untracked and attached when written, and the tracker is cleared after every
  intermediate SaveChanges. Same writes, same order, same SaveChanges logic. 400 such rows with a trivial interceptor: 2.05 s → 0.70 s.
  Server-side only.
- **A push cut off by its device ends with a warning, not an error** (ADR-0096; `G9SyncData.Server.SignalR`). A unary hub call
  (Hello, Push, PlanPull) cancelled because its connection closed now logs Warning **21103** and returns quietly. Before, the
  rethrown cancellation made SignalR log «Failed to invoke hub method» at Error. Server-side only.

## 1.5.35

- **The repair-or-download rule learns real per-row rates** (ADR-0093, LES-0104; .NET and TypeScript). A device's download and apply
  cost was one number per phase, ms / rows of every pull from 500 rows - mostly the fixed part of small pulls: a field tablet learned
  an apply of 3,552 ms per 1,000 rows while its 477,512-row snapshot applied at about 185, so ADR-0091 predicted a download at
  ~1,165 s against ~114 s real and kept repairing large differences key by key. Each phase now learns a fixed part (from pulls under
  20,000 rows: `DownloadFixedMs`, `ApplyFixedMs`) and a rate (from pulls of 20,000+: `DownloadRatePerKRow`, `ApplyRatePerKRow`);
  progress and the rule expect fixed + rows × rate. The old `DownloadPerKRow` / `ApplyPerKRow` are no longer read: a device uses
  the defaults until its next pull of each size. The by-key fetch of reverted rows (ADR-0090) now records `ReconcileFetchPerKRow`
  like a repair does; both from 2,000 rows (was 500). Device-side only.
- **A push with a few rows claiming a taken unique value is no longer slow on the server** (ADR-0094, LES-0105; PostgreSQL store).
  1,063 rows with 4 violating a unique index took 42 s: bisection rewrote the good halves with 27 failed SaveChanges. Before the
  apply, the store now finds the upserts that claim a value of a unique index (plain columns; partial predicates honoured) already
  held by a row the push does not touch, plus any row an earlier attempt of the same push isolated, and writes each ALONE in its
  place; the rows between them go as one set each. Same writes, same order, same outcome: one failed statement per such row. Debug
  event **22017**. Server-side only.

## 1.5.34

- **An app update no longer sticks a device whose last push answer was lost** (ADR-0092, LES-0103; .NET and TypeScript). A device
  pushed a batch under an older model, the answer was lost, the app was updated (a synced column added) keeping its database and
  client id; the server replays the batch's stored answer, whose canonical rows are in the OLD width, and every sync failed with
  `<Table>: the frame has 9 columns, 10 were negotiated` - pending rows stuck for good. Now a replayed answer's section that does
  not match the current negotiation (column count or types) is not applied: its rows are marked for a by-key fetch (`server_ver = -1`,
  ADR-0090) that the same run performs, bringing the server's values in the current width. Warning event **20129** names the batch,
  the table, both widths and the row count. With `KeepLostConflicts`, a conflict the device lost on such a row is kept with every lost
  column and no server values (`details` null). A fresh answer in another width is still an error. Device-side only: no server
  upgrade is needed, and the server's stored answers are unchanged.

## 1.5.33

- **A large reconciliation downloads when this device repairs slowly** (ADR-0091; .NET and TypeScript). A field reconcile repaired
  145,542 rows key by key on a tablet in 11 minutes because no single table reached `ReconcileSnapshotThreshold` (100,000 per
  table). The reconcile now compares every table of the subscription first and decides for the subscription: it hands it over to the
  snapshot pull of the same run (every row marked unconfirmed, the snapshot confirms, the rest moved out - the server's hand-over
  path; event 20036 with both predictions) when the TOTAL to fetch reaches the threshold, or - from 2,000 rows - when its predicted
  repair (rows × this device's measured `ReconcileFetchPerKRow`, default 1,000 ms) costs more than downloading every row of the
  subscription (rows × measured `DownloadPerKRow` + `ApplyPerKRow`). The repair cost is learned after every repair of 500+ rows.
  `ReconcileSnapshotThreshold = 0` still means never (both rules off). A server can also hand over sooner on its own:
  `G9CSyncServerOptions.ReconcileHandOverRows` (estimated differing rows; 0 = off, the default).
- **The bar moves inside a reconcile group.** Applying reports rows applied every 1,000 inside the group's one transaction, not only
  between groups of ~20,000. New overload `IG9SyncClientStore.ApplyReconcileAsync(…, IProgress<long>? rowsApplied, …)` (default
  forwards to the old one); TypeScript `applyReconcile(…, signal, rowsApplied)`.

## 1.5.32

- **Taking the server's copy of one refused row costs that row** (ADR-0090, LES-0102; .NET and TypeScript). `RevertRejectedAsync` /
  `revertRejected` used to mark every subscription holding the row `NeedsReconcile`; a field report reverted one row of a large farm
  and the sync that followed reconciled five subscriptions: 145,542 rows applied in 663 s, `downloaded 0`, the bar flat at the end.
  The reconciliation runs before the pull, so it fetched key by key every row the server had changed since the device's cursor -
  it did not rewrite rows it already held, it did the pull's work slowly. Now the row stays at version -1 and the next run that
  pulls - whatever it selects, even `Subscriptions = []` with push off - fetches it BY KEY through one subscription holding it
  (FetchRows), applies it with its real version, and moves it out of that subscription when the server no longer returns it. No
  digest, no listing, no cursor change; the pull brings everything else as a delta. Progress: one Reconciling slot with
  `ReconcileStep` Fetching/Applying and row counts; log events 20034 (rows, subscriptions, ms) and 20035 (a failure, retried by the
  next run). A row held only by an ephemeral subscription keeps the old path. New on both stores: `ReadRevertedRowsAsync` /
  `readRevertedRows` (a default-empty interface member; a custom store keeps the reconcile path) and the partial index
  `g9_rows_reverted`. `RefetchRowsAsync` is unchanged.

## 1.5.31

- **A reconciliation says where its time went** (ADR-0089, LES-0099). A field report saw a reconcile listing take ~20 s with the
  link "slow (no-answer)" and the same call again 0.3 s, and could not tell a lost request from a slow server. A lost packet is
  re-sent by TCP and a dead connection is caught by the transport and the stream watchdog; what the device waits for is the first
  page, which the server sends only after it has digested every table. The reconcile summary now carries `StartMs` (arrival until
  the store started: authorisation, the subscription, the wait for a pull slot), `DigestMs` (until every table's digest was known),
  `ListingMs` (the key listing and its stream) and `CachedTables` (digests the server's digest cache brought forward). The server
  logs them in event 21004; the TypeScript engine appends them to its 20020 step line and the .NET engine logs event 20033, both
  with "network and waiting" = the device's listing minus the server's total. 0 from older servers; older clients ignore them. No
  per-request "no-answer" timeout was added: it would abort a server that is working (heartbeats every 15 s) and repeat its cost.
- **A per-site (ephemeral) subscription's digest no longer scans the whole table on the device** (.NET and TypeScript). Its rows
  are read from its membership list (`pk IN (SELECT pk FROM g9_ephemeral_rows ...)`) instead of an `EXISTS` probed for every row of
  the table: 1,700 site rows in a 120,000-row table, 18.6 → 1.8 ms a query on a desktop - the statements a mid-range Android phone
  logged at 700-830 ms, three of them per table per digest, and again in the reconcile's local read. No schema change.

## 1.5.30

- **Retiring a table or subscription that left the model** (ADR-0088, LES-0098; `upgrade.md` "Removing a table"). Removing a table
  from the model stopped syncing it but kept its capture: on the server its triggers kept firing for every write, with its functions,
  tracking table and registration; on a device its triggers - no longer the library's as far as the store could tell - counted as
  foreign and put every download on the slow path, and a subscription the server dropped failed each run with `G9S-SUB-UNKNOWN`.
  - **Server:** `G9CPostgresSyncStore.RetireTablesOutsideModelAsync(G9CPostgresRetirementOptions)`. A dry run by default (the
    outcome, the reason and the exact statements per table; `Describe()`); with `Apply`, one transaction per table under
    `LockTimeout` (2 s): the triggers whose function is its capture function, the four functions, the tracking and key-set tables,
    cached key sets and the registration, recorded in `g9sync.retired_tables`. The base table and its rows are never touched. Kept and
    reported instead: a table a server node with it in its model recorded within `QuietPeriod` (24 h; nodes now record their tables
    in `g9sync.tables.seen_at` at startup and on each cleanup - nodes of 1.5.29 and older do not: stop or upgrade them first),
    queued upload effects, a lock not granted, a missing permission, a name clash. Events 22040 retired, 22041 kept, 22042 dry run.
  - **A table registered again is a new table:** a new id, and a removal horizon (`max_removed_xid`) at its registration - at startup
    and in the install script - so every older cursor reconciles or resyncs, cached digests and snapshot files are rebuilt, and WAL
    mode seeds it. Without it a device on an old cursor missed the writes made while the table was retired.
  - **Devices (.NET and TypeScript):** `G9CSqliteSyncStore.RetireOutsideModelAsync(G9CSqliteRetirementOptions)` /
    `store.retireOutsideModel({...})`, dry run by default: the table's `g9_{table}_*` triggers, its rows in every metadata table and
    its registration go; the local table and its rows stay unless `DropLocalTables`. A table with pending, rejected, command or
    quarantined rows is kept whole. Subscriptions the last Hello did not define AND the server answered `G9S-SUB-UNKNOWN` are removed
    with their rows kept (`RemoveUnknownSubscriptions`, default on). The report lists the foreign triggers before and after. Events
    20125 retired, 20126 kept, 20127 subscription removed, 20128 dry run.
  - Schema: `g9sync.tables.seen_at` and `g9sync.retired_tables` (added at startup with AutoInstall; with AutoInstall off, re-apply the
    install script - until then retirement refuses and nodes record nothing). Never automatic; no wire or protocol change.

## 1.5.29

- **A connection lost during a reconciliation is retried** (ADR-0087, `client-engine.md`). The Reconcile and FetchRows streams were
  the only server calls of a run outside a retry: a socket that dropped while a subscription was reconciled failed the run at once
  (`G9S-NET-FAILURE`, "not connected"), with no `retrying` sample. Now, on both clients: backoff with the link `retrying`
  (connection-lost, attempt n of `MaxRetries`, the countdown), a reconnect, and the same subscription reconciled again - the groups
  it applied are not fetched again, the subscriptions before it are not repeated, and the run's counts and `RowsApplied` include
  every attempt. Past `MaxRetries` the run fails as before (`TimedOut` when a time limit was the cause). Hello, PlanPull, Push and
  Pull were already retried; there is no other call. Client packages only: no server change, no option.
- Tests: the 1.5.27 countdown tests used a 1.1 s backoff base, which the ±15 % jitter took under the 1 s tick about one run in five;
  now 2 s.

## 1.5.28

- **A large reconciliation spends no JavaScript per row it can avoid** (ADR-0086, LES-0097, `performance-device.md`).
  - **A snapshot file carries each row's reconciliation hash.** The version table gains `bkt` (bucket × 256 + cell) and `rh` (row
    hash) beside `ver`, computed by the server; the TypeScript store fills its `g9_rows` cache from them (copy, append and merge),
    so the first digest after a file download hashes nothing: 5.8 → 0.7 s for 150,000 rows on an interpreter. ~10 bytes a row more
    in the file. An older device reads `rid`/`ver` as before; an older server's file leaves the cache to the first digest. No option.
  - **The hash fill is cheaper** where it remains (rows that came as rows, or before 1.5.28): a cached bucket is kept, the hash
    goes to SQL as two 32-bit halves, MD5 is unrolled - 17 → 9 µs a row without JIT.
  - **Released rows are disposed in SQL** (TypeScript): held, clean-with-an-app-row and tombstone-only rows by set statements in a
    keyed temp table; only rows with local changes reach JavaScript. Same database, changed keys and quarantine as row by row.
  - **Memberships and move-outs ride one group** of up to 200,000 rows (both clients), not `ReconcileApplyRows`: each committed
    group rewrote most pages of the table.
  - 30,000 orphans among 150,000 rows, forced reconcile, Node without JIT (medians of 3): no cached hash 8.6 → 6.5 s; hashes
    cached (as after a 1.5.28 file download) 3.5 → 3.2 s, driver calls 152 → 128, rows read 241k → 156k. A first download by file
    3.4 → 4.2 s.
- TypeScript: event 20020 gives each step's ms (digest, listing, local read, compare, fetch, apply); the store's 20124 (debug)
  how many stale hashes a digest filled. `test/interop/orphanBench.test.ts` (`G9SYNC_ORPHAN_BENCH=1`).

## 1.5.27

- **The progress says how the link is doing** (ADR-0085, `progress.md`). `G9DtSyncProgress.Link` (TS `link`), in every sample:
  `state` ok / slow / retrying, `reason` no-answer / connection-lost / timeout, `attempt` of `maxAttempts`, `retryInMs` counting
  down the backoff, `sinceMs`. Slow after `LinkSlowAfter` / `linkSlowAfterMs` (8 s) without an answer or a chunk (heartbeats are
  not data); retrying from a transient failure through the backoff and the reconnect until the next attempt's first data. Every
  change of state or attempt and every second of the countdown is published at once, through the throttle. Retry counts and
  delays are unchanged.
- **`G9CSyncException.TimedOut` / `G9SyncException.timedOut`**: true when a call, a stream's idle limit or a connect ran out of
  time - a run that failed that way says so without reading the message.
- Testing: `StallStreamAfter` / `stallStreamAfter` (a stream goes silent, then on) and `TimeOut` / `timeOut` faults. Both clients.

## 1.5.26

- **No more minutes at 99 % after a hand-over** (ADR-0084, LES-0096, `client-engine.md`, `progress.md`).
  - **The merge-base trigger is the library's own.** `g9_{table}_mb` (ADR-0082) was missing from the library-trigger check on both
    clients, so a model with a merge column counted as having an app trigger: every apply kept triggers on (and .NET logged a false
    event 20110), and every bulk move-out and the sweep after a hand-over went row by row - on Lynx one bridge call each, ~10
    minutes for 30,000 rows. The trigger kinds are now ONE list (`SqliteSql.TriggerKinds` / `TRIGGER_KINDS`) that names, drops and
    recognises them.
  - **The sweep after a hand-over is set-based** on both clients: one membership UPDATE and `DisposeReleasedRows` per table in
    (table, key) order (row by row only with a real app trigger). Event 20123 now carries the count and the time; the TypeScript
    store logs through the engine's logger when its options name none, so 20123 reaches the app's log.
  - **Progress while moving out**: `G9DtSyncProgress.ApplyStep` (`G9EApplyStep` Rows / MovingOut; TS `applyStep`). After a
    hand-over the Applying span keeps its last 10 % for the sweep, which reports done/total rows per table; a reconciliation's
    or a pull's run of 1,000+ move-outs reports the same step on TypeScript.
  - **A device whose data came from another environment hands over at once**: when the server's epoch differs from the one the
    device stored and the subscription needs a resync, the engine marks it for the snapshot without computing or sending a digest
    (`ReconcileHandOverOnNewEpoch`, default true; event 20028). Both clients.
  - **TypeScript `moveOutMany`**: the keys are staged in a temp table with their order; the `json_each` join it replaced was
    quadratic (30,000 keys: 22 s → 0.4 s in Node).

## 1.5.25

- **A large reconciliation is fast, observable and resumable** (ADR-0083, `client-engine.md`, `server-push.md`).
  - **The server decides the hand-over.** The device adds 256 cells of two sampled buckets to its digest (tables of 1,000+
    rows); the server estimates the rows that really differ and, at `ReconcileHandOverRatio` (30 %) of the rows or
    `ReconcileHandOverRows`, or when the cursor needs a resync - and at least `ReconcileHandOverMinRows` (2,000) - lists no key and
    answers `HandOver` (event 21030). The device marks its member rows `unconfirmed` (new `g9_rows` column), clears the cursor and the
    run's staged pull downloads the subscription (snapshot files when large); every delivered row is confirmed, the rest moved out
    under the subscription's policy after the last slice (events 20027, 20123). Pending changes are pushed first, refusals stay parked.
    The client's `ReconcileSnapshotThreshold` (100,000) stays as the fallback for an older server.
  - **Heartbeats**: Reconcile and FetchRows send a chunk with sequence -1 and no payload every `StreamHeartbeatInterval` (15 s)
    while the next is not ready, so a long server query no longer trips the device's idle watchdog. Every client version skips them.
  - **Progress**: `G9DtSyncProgress.ReconcileStep` (`G9EReconcileStep`: Digesting, Listing, Fetching, Applying, HandedOver; TS
    `reconcileStep`) with real counts and a fraction that moves per subscription.
  - **Resumable**: a repair goes by whole buckets in bucket order, each group in its own transaction; a run cut short keeps the
    buckets it repaired and the next digest skips them.
  - **FetchRows**: one query per request with the scope as a plain predicate (ADR-0030 shape), each page sent as soon as it is full;
    Hello announces `MaxFetchKeys` and `FetchKeysPerRequest` defaults to 10,000 (capped at it; 2,000 against an older server).
  - **TypeScript store**: each row's bucket/cell, hash and hashed version are cached in `g9_rows` (`bkt`, `rh`, `rh_ver`), so a
    digest is ONE SQL aggregate instead of every member row crossing the bridge and being hashed again. The first digest after
    the upgrade fills the cache.
  - New wire members, optional both ways: `G9DtTableDigest.SampleBuckets/SampleDigests/SampleCounts`, `G9DtReconcileRequest.HandOver`,
    `G9DtReconcileSummary.HandOver/Differences` (`G9DtTableDifference`), `G9DtHelloResult.MaxFetchKeys`. A device store adds the
    `g9_rows` columns on open. Both clients.

## 1.5.24

- **Declared merges of JSON and array columns** (ADR-0082, `server-merge.md`). A column declares `G9CSyncMerge.Set()`,
  `ListByKey(key, fallbackKey)`, `MapByKey(key, min, max)` or `Object()`; when the office and a device change the same column of the
  same row in one interval, the server merges per element (three-way: the device keeps and uploads the value it last had from the
  server) instead of reporting `G9S-CON-COLUMNS`. Only overlapping rows pay; a failing merge falls back to today's conflict, never a
  failed push. New wire members (optional both ways): `G9DtNegotiatedTable.MergeColumns`, `G9DtTableColumns.MergeColumns`, a base
  `Upsert` section in push frames; device table `g9_merge_base` and trigger `g9_<table>_mb`; events 22015/22016. Both clients.
- **Hello announces `MaxPushBytes` no larger than `MaxDecodedFrameBytes`** (bug): with the defaults (128 MiB / 64 MiB) a device
  could fill one table's frame past what the server decodes, and that push could never be read.
- **Long reconcile and apply loops give the event loop a turn** (JS client; bug, a field report from the reference app: opening a large farm — 377,674
  trees with their pots, placements and grafts — held the Lynx JS thread ~19 s while every member row was hashed for the
  reconcile digest; no tap, no orb, the sync sheet opened that late and every SQLite read looked 6 s slow because its
  answer waited for the thread). `computeDigest`, `readLocalEntries` / `readEntries`, the reconcile's server-row and
  compare loops and the row apply now yield (`yieldToEventLoop`) once a slice has run past 8 ms, checked every 256 rows
  (`createSlicer`, exported from `internal/abort`). The work and its results are unchanged.

## 1.5.23

- **`ResequencePendingAsync` moves the rows of a batch in flight too.** 1.5.22 skipped them, so a device upgraded in the middle of
  a push kept those rows in front and crawled on. A moved row leaves that batch's retry; if the server had applied it, the
  resend is a no-op (an identical row, ADR-0077).
- **An emptied in-flight batch is followed by the next batch in the same run**: the store forgot it and returned "nothing to
  send", so the rows waited for the next run. Both clients.

## 1.5.22

- **Parents and the rows that put them in scope land together, even when a batch boundary parts them** (ADR-0080). A push is a
  prefix of the queue: a new row whose scope runs through a LATER row (a tree in a farm through its placement) went alone, was
  refused (leaves scope), and its child then lacked its parent (23503) - both parked for good. Such refusals now get one more push in
  the same run, all of them in one batch. Both clients.
- **The rejection cap names the rows it refused** (ADR-0078). The push is still rolled back whole, but the answer carries the
  refusals; the device parks them and sends the rest at once instead of halving its batch - a full rolled-back push per halving.
  Older clients see the same error as before.
- **Ordered tables are written in runs through EF Core** (ADR-0079): rows that claim distinct values of the table's unique indexes
  go in one `SaveChanges`; a release and its claim keep their order. A bulk insert of 300 rows: one save instead of 300 round trips.
- **A missing parent is refused for the whole set at once** (ADR-0081): one statement per foreign key before the write, so no
  statement fails and nothing is bisected row by row.
- `ResequencePendingAsync` (both clients): put pending rows back in a given order - a parent next to its child - in one transaction.
- **The server's push log line says where the time went**: authorisation, push slot, receive, apply, after commit.
- `G9CInMemorySyncTransport.PushResultFilter` answers as an older server would, for tests.

## 1.5.21

- **A sync that changes nothing costs almost nothing on the server** (a field report). A pull plan no longer estimates and reads a
  delta part of a table that recorded no change since the part's cursor (one query for all of them, `HasChangesAsync`), and Hello
  and the plan check every cursor in one query (`CheckCursorsAsync`) instead of two per subscription. the reference app's server, a no-change
  sync: 63 subscriptions 1,423 ms → 50 ms; 3 subscriptions 129 ms → 44 ms.
- **Hello sends the model once per connection** and answers "unchanged" for what the device holds: a later Hello names the model by
  the id the server gave it, and the negotiated tables and definitions are not sent, decoded or saved again when they did not
  change. A new connection (a reconnect) starts with the full model; a server that lost it asks for it inside the same call. Six
  optional wire fields; older clients and servers are answered exactly as before. Both clients, both hub protocols.

## 1.5.20

- **The TypeScript engine has `refetchRows` and `releaseUnclaimedRows`** (LES-0091): the twins of the two 1.5.19 methods below,
  which shipped in .NET only. Same rows, same SQL, the same report and RowsApplied event; `G9ERevocationReason.Unclaimed` (4).
  A Lynx app can now fetch again the rows a server started serving with empty columns. No .NET change: the NuGet packages move to
  1.5.20 only because the family releases together.

## 1.5.19

- **Releasing rows no subscription ever claimed** (`G9CSyncEngine.ReleaseUnclaimedRowsAsync(table, keys?, includePending)`, LES-0090).
  A device that synced another way before adopts its own rows on the first sync; the ones no subscription claims (another site's,
  deletes it never heard of) stayed for ever with `subs = 0, server_ver = 0`, and an app that treats "present" as "allowed"
  showed them. The release disposes exactly those rows through the revocation policy (`G9ERevocationReason.Unclaimed`),
  locally only - capture is off, nothing is uploaded. A row the server confirmed, a pending or refused change (unless asked
  for: then quarantined, the refusal with it), a revoked or quarantined row, an ephemeral member and a row a pending command touches are left alone.
- **A released subscription's clean rows are disposed as sets in .NET too** (the 1.5.16 TypeScript change): 20,000 rows 1.3 s →
  0.4 s, 200,000 rows in 6 s; the database it leaves is the row-by-row one (`UnclaimedRowsTests`).
- **`RefetchRowsAsync(table, keys?)`**: the next sync fetches the rows again and overwrites their values with the server's - for a
  server whose READ of a column changed while the rows did not (a column now served empty). A reconciliation compares (key,
  version), never values, so nothing else replaces what a device already holds.
- **`OnlyColumns(...)` on the EF entity builder**: an allow-list - a column not listed, and any the entity gains later, is not synced.
- **A When filter may read only synced columns** - the store refuses the model at startup otherwise. Changes are captured per
  synced column, so a filter on an unsynced column never saw its row change and the row never moved out (an allow-list that
  dropped the filter's column).

## 1.5.18

- **Conflict rules on an EF Core table** (`G9CEfCoreEntityBuilder.OnConflict`). `FromEfCore` set only the conflict POLICY, so an
  application could not say "this one column is merged, not reported" for a table it maps through EF. `ef.Entity<T>(e =>
  e.OnConflict(r => r.When(name, condition).TakeClient()))` adds the same ordered rules as `G9CSyncTableBuilder.OnConflict`
  (ADR-0031); unmatched conflicts keep the entity's policy. Made for a list both sides append to (a «seen by» column): an upload
  transformer merges the stored list into the staged one, and the rule takes the merged row when that column is the only overlap.
  Server only; the clients and the TypeScript packages are unchanged.

## 1.5.17

- **A computed column on an EF Core table** (`G9CEfCoreEntityBuilder.Computed`). `FromEfCore` read only what the EF model maps,
  so a value that lives in ANOTHER table could not travel with a row - for example the role list of a task type, kept in a
  junction with a composite key that G9SyncData cannot carry itself (ADR-0006). `ef.Entity<T>(e => e.Computed(name, type, readSql))`
  adds it, exactly like `G9CSyncTableBuilder.Computed`: read on every pull, never uploaded, folded into the reconciliation hash (a
  change in the other table reaches devices with the subscription's reconcile). A name the table already has is refused at start.
  Server only; the clients and the TypeScript packages are unchanged (version bump of the family).

## 1.5.16

- **A released subscription's clean rows are disposed as sets (TypeScript store, LES-0089).** Releasing a subscription (an
  unsubscribe, or `Forbidden` when the user loses access to a site) read every app row's values and ran four statements
  per row. Under the default revocation policy a row with no pending change and no pending command is deleted whatever its
  values, so those rows now go in a few set statements per table; only the others are decided one by one. Measured on
  Android: a 449,856-row site 466 s → 73 s (a DOOGEE tablet) and 150 s → 39 s (an emulator). The database it leaves is the
  row-by-row one (`revocation.test.ts`). The .NET store is unchanged.

## 1.5.15

- **One unreadable value no longer stops every upload of a device** (LES-0088). A value stored in a form its column type cannot
  carry - the reference app wrote an EMPTY text into a GUID column when no variety was chosen - threw while the push frame was written, so the
  device's every push failed and nothing it recorded after that reached the server. Before a row is written into a batch its values
  are checked with the same conversions the writer makes; a row that fails is refused ON THE DEVICE (`G9S-REJ-MALFORMED`, the column
  named, listed with the other refusals) and the batch goes on with the rest. .NET and TypeScript.

## 1.5.14

- **A value the server already holds is no change - judged on the server** (LES-0086). A row that arrives a second time with its own
  values (a backup restored on a second tablet, which uploaded it; the original tablet sending it again; two devices saving the same
  record) used to "conflict" with the server's copy of itself, and the device was told its change was refused. The push now drops
  every changed column whose value the server already holds BEFORE the conflict policy runs (`IS NOT DISTINCT FROM` of the value as
  the apply would write it, so at the server's own precision), and a row with nothing left is accepted at the server's version with
  its canonical row, not rewritten and recorded in no effect. Server-only: it helps every client version already in the field.
- **Only what a push carried can be lost** (LES-0086). `KeepLostConflicts` counted every locally changed column of a conflicted row
  as lost, including columns the device never sends (read-only on the server, or not negotiated). A timestamp that differs only
  below the microsecond (the device keeps 100 ns, PostgreSQL microseconds) is now the same instant, in either text form.
- **Pokes resume after the connection reconnects by itself** (LES-0087). The server joins a connection to its tables' poke groups in
  Hello only, and a reconnected connection is a new id, so every poke between an automatic reconnect - a dropped link, the hourly
  token-expiry close - and the next run went to nobody. The SignalR transports (.NET and TypeScript) send the last accepted Hello
  again on `Reconnected`. Client-only: it works against every server already deployed.

## 1.5.13

- **A conflict on a value the server already holds is not a refused change** (LES-0085). With `KeepLostConflicts`, a conflict the
  device lost was parked as a rejection even when the server's canonical row held exactly the device's values — nothing was lost, but
  the app showed «2 changes refused». Only the lost columns whose values differ are kept now; when none does, the row stays in sync
  at the server's version with no rejection, counted in `G9CApplyReport.ConflictsSameValue` (TS: `conflictsSameValue`). Found when
  two devices of one user saved the same observations in the same second (the reference app's night lab).

## 1.5.12

- **Retiring Dotmim re-sends only what Dotmim had not uploaded** (LES-0084). The import used the OLDEST last sync of all of
  Dotmim's scope clients, so one stale scope (a site opened weeks ago) made every change since then pending again — work the phone
  had long uploaded, re-sent with every column and no base version. On a server whose capture is installed after the old server
  stops, that resend overwrote office edits the phone had not downloaded yet; with capture already in place it came back as
  conflicts. Each table now takes the newest last sync of the scopes whose setup lists it (`"tn":"<table>"`); a table no scope can
  be matched to keeps the old rule. Found by the reference app's upgrade test from an old to a new release on real phones.

## 1.5.11

- **A restored copy serves every row it holds** (LES-0083). A dump restored on another cluster keeps the source's captured xids
  while its own xid counter starts lower, so every change the source had captured looked "not committed yet" to the copy: builds,
  snapshot files, deltas and the change feed skipped those rows until the counter caught up. A device's first download of a site
  from a dev copy lacked every tree and graft written on the day of the dump. When the store detects a copy (the database identity
  changed, which already rotates the epoch) it now makes every captured xid visible to every snapshot — everything a dump holds was
  committed, and the order of changes lives in `ver`, never in the xid.

## 1.5.10

- **A canceled connect can no longer leave an unobserved fault** (LES-0082). `G9CSignalRSyncTransport.ConnectAsync` shares one
  connect among every caller that arrives while it runs, and each caller waits under its own token. When every waiter was canceled
  (an app switching what it syncs cancels the run that was connecting) and the connect then failed, nobody observed it and the
  fault reached `TaskScheduler.UnobservedTaskException` — which an app may treat as a crash. The shared connect now observes its own
  fault; callers that are still waiting see it exactly as before. The TypeScript twin already attached a handler on every path.

## 1.5.9

- **The three permission refusals have three codes** (LES-0081). `G9S-REJ-PERMISSION` now means only "no subscription you hold
  authorises uploads to this table" - the one refusal that can pass by itself once the device holds the missing subscription. A row
  that is no longer the caller's on the server is `G9S-REJ-OUTSIDE-SCOPE`; a row that would end outside every writable scope after
  the push (an insert or a move into something the caller cannot write) is `G9S-REJ-LEAVES-SCOPE`. A consumer that re-sent every
  `G9S-REJ-PERMISSION` after each run was looping on rows that could never pass.

## 1.5.8

- **Retiring Dotmim cleans the whole device, not only the model's tables** (LES-0079). `G9CDotmimRetirementOptions.RetireTablesOutsideModel`
  (opt-in) drops the capture Dotmim left on tables this store does not sync. Those triggers kept the trigger fast path off for good
  (ADR-0034), and their tracking tables kept `scope_info*` alive. A table that still has unsent Dotmim work keeps its capture and is
  reported (`KeptOutsideModel`), because nothing outside the model can import it.
- **A Dotmim-era edit meeting an office edit is pinned by a test** (LES-0080): the server keeps the office's column and takes the device's
  edit; the office's column comes back as a kept conflict, never overwritten in silence.

## 1.5.7

A review for heavy, concurrent use - load and concurrency tests up to 1000 devices at once, coverage measured (LES-0073 – 0078):

- **No lost updates under concurrency** (ADR-0075). In trigger mode two pushes of the same row could both pass the conflict check
  and the second silently overwrote the first (an office edit too). A push now locks every row it will touch before it checks or
  applies anything, in one global order - which also ends deadlocks between pushes (24 of 25 rounds of one pattern deadlocked).
- **Hello and pull planning are admitted too** (`MaxConcurrentPlans`, 16). Defaults now fit the default pool (48 + 32 + 16); the
  PostgreSQL store warns at startup when the limits can exceed the pool.
- **Last-writer-wins on one clock** (ADR-0076): Hello reports the database's clock, and both clients take the midpoint of the round trip.
- **The change listener survives a half-open connection** (`ListenerHeartbeat`): pokes no longer stop for good after a network blip.
- **The subscription resolver** fails cleanly on server parameters of the wrong shape.
- **TypeScript:** `keepLostConflicts` (the 1.5.6 behaviour) and the round-trip midpoint.

## 1.5.6

- **A conflict the device loses is no longer overwritten in silence** (LES-0072). `G9CSqliteSyncStoreOptions.KeepLostConflicts`
  (default off): when the server's conflict policy keeps its own values for something the device changed — the whole change, or the
  overlapping columns of a column merge — the device keeps its values for exactly that, takes the server's for everything else, and
  lists the row as a rejection with the conflict's code, the lost columns and the server's values for them. `RetryRejectedAsync` sends
  it on top of the server's version (the device wins, by a person's choice); `RevertRejectedAsync` takes the server's. The run counts
  it as rejected. Off, a conflict applies the canonical row as before. TypeScript: from 1.5.7 (`keepLostConflicts`).

## 1.5.5

- **`Accepted` on every run result** (LES-0071): the rows and commands the server TOOK, from its acknowledgement. `Pushed` counts
  everything sent, refused rows included, and `Rejected` also counts rows refused on the device before sending (too large) — so
  `Pushed - Rejected`, the obvious way to say "sent", undercounts whenever a row was refused locally. Say "sent" with `Accepted`.
  TypeScript: `result.accepted`.

## 1.5.4

- **A reverted change really gets the server's copy back** (LES-0070, second entry). 1.5.3 "forgot" a reverted row's version by
  setting it to 0 — but a server reports version 0 for every row unchanged since its tracking began, so the reconcile hash stayed
  equal and the device kept the refused values for good, while the app said the server's version was back. Now a reverted row
  gets version -1 (no server issues it) and the subscriptions holding it become `NeedsReconcile`: their next sync of any kind
  fetches the server's copy, so a revert made offline is not lost either. A row is removed locally only when the server never had
  it (`server_ver = 0` AND held by no subscription — the store's own rule), not merely because its version is 0.

## 1.5.3

- **A refused change can be given up for the server's copy** (LES-0070). `RevertRejectedAsync(localTable?, key?)` (TypeScript
  `revertRejected`) drops the local change of every matching refused row: a row the server never had is removed, any other row
  forgets its server version so the next reconcile (`ForceReconcile`) brings the server's copy back. Nothing is uploaded. With
  `RetryRejectedAsync` this gives an app both ways out of a refusal, so none has to stay silent.
- The server logs every refused upload row at **Warning** (event 22010, was Debug): a refusal is a change a user made that did not
  land, and it belongs in the log a support person reads.

## 1.5.2

- **An ordered table stays ordered through a row writer** (LES-0069). A table with unique indexes beyond its key is applied in device
  order, but with `WriteThroughEfCore` the whole batch went into one `SaveChanges`, which EF Core orders by its own rules (a table's
  updates by primary key). A partial unique index is invisible to that sort, so a claim could run before the release it depended
  on: 23505, rescued only by bisection, and an error line in the server log for a push that then succeeded. `G9CRowWriteContext.Ordered`
  tells a writer to keep the order; the EF writer saves after each row of such a table.

## 1.5.1

- **A plan has a limit of its own.** `PlanTimeout` (TypeScript `planTimeoutMs`), 5 minutes, instead of the 60 s Hello limit 1.5.0 gave
  PlanPull: a site's first plan builds key sets and plans its snapshot file (16 s for 450,000 rows on a desktop server), and a slower
  server must not have it abandoned and asked again (ADR-0074 amendment, LES-0068).

## 1.5.0

- **A page is bounded by bytes as well as rows** (ADR-0073). `G9CSyncServerOptions.MaxPageBytes` (1 MiB; 0 = rows only) closes a
  pull or fetch page once its rows reach it; such a page resumes after its last row, and the next page's limit follows the row size
  seen. A page is one message and a message cannot be split: a table with an image per row made 17.8 MB messages, and over
  LongPolling on a slow link one of them outlived the server's 15 s disconnect timeout and cost the connection, page after page.
- **No call or stream waits for ever** (ADR-0074, both clients). `CallTimeout` (Hello, PlanPull: 60 s), `PushTimeout` (10 min) and
  `StreamIdleTimeout` (between chunks: 120 s) end a wait that a live connection does not answer - a proxy had corrupted a Hello and a
  device sat at 89 % of its first sync for half an hour - as a retryable `G9S-NET-FAILURE`, and the transport drops the connection
  so the engine's retry runs on a fresh one. TypeScript: `callTimeoutMs`, `pushTimeoutMs`, `streamIdleTimeoutMs`.

## 1.4.0

- **A change-feed read narrowed to one site.** `ReadChangeFeedAsync(table, after, limit, G9CChangeFeedKeyFilter)` (TypeScript:
  `readChangeFeedFiltered`) takes a `SELECT` of the app's own tables - "the keys of the farm I am projecting" - and returns only
  those entries plus every deletion, dropping the rest inside SQLite. A projection of one site no longer walks the feed of every
  other one: the reference app's map of one farm read 460,000 entries of a farm opened in between, in passes of 100,000, to learn nothing had
  changed (~5 s of CPU and a GC every 50 ms on an emulator). A read shorter than its limit is complete up to the clock, so the
  projection may move its watermark there.
- **A second site's snapshot file is appended, not merged.** When the table already holds OTHER rows but none of the file's and
  none protected, the file is inserted as it is and numbered like a copy (`G9CApplyDiagnostics.FileModeAppend`, "append"): the
  per-row diff of a merge proved nothing there and was the whole cost - 232,005 rows took 12.4 s as a merge. The database it
  leaves is the row path's (end-to-end and TypeScript/.NET interop tests).

## 1.3.1

- **On G9SignalRSuperNetCore 2.11.0** (NuGet and npm). For Lynx apps: the Android host can hand its own `OkHttpClient`
  (TLS policy, proxy) to the WebSocket (`G9SignalRLynxModule.useHttpClient`), and a SignalR handshake failure the client
  already handled no longer surfaces as a Lynx runtime error.
- **Security:** `Microsoft.AspNetCore.SignalR.Client` 10.0.12 → 10.0.13 and G9SignalRSuperNetCore 2.11.0 (SignalR.Client
  10.0.13 / 8.0.32) leave `Microsoft.AspNetCore.SignalR.Common` behind the high-severity advisory CVE-2026-70159
  (GHSA-334f-vvp4-7g6p) — consumers no longer get NuGet audit warning NU1903 from this family. The samples' and tests'
  `Microsoft.Extensions.Logging.Console` / `DependencyInjection` / `Hosting` move to 10.0.13 with it (10.0.12 would be a
  package downgrade against SignalR.Client 10.0.13); the libraries keep their 10.0.0 floor.
- **A test pins a guarantee apps rely on:** when a permission change re-scopes a subscription while the device holds unsent
  edits, the run uploads them first and the reconcile keeps them (`SubscriptionLifecycleTests`). An app needs no
  "upload before re-pull" step of its own.

## 1.3.0

- **Snapshot files (ADR-0072):** a large first download can arrive as one SQLite file instead of row frames (proven on real
  devices; `UseSnapshotFiles` on the server, `lynxSnapshotFileSink` on Lynx).
- **Push apply:** cross-table write authorisation, deletes applied child-first; pending rows of a download-only table take
  the server's copy.
- **Download retries** count drops without durable progress and reconnect inside the retry (LES-0064, LES-0065).
- **SQLite store:** the pending-row push walks the partial dirty index; apply and connection fixes (LES-0057).

## 1.2.2

- **On G9SignalRSuperNetCore 2.10.1** — the .NET transports (NuGet) and the TypeScript transport (npm) both depend on
  2.10.1 now (2.10.0 plus the iOS Lynx pod's header fix); the TypeScript workspace installs
  `@g9tm/signalr-supernetcore-client` / `-lynx` from npm instead of vendored tarballs.
- **One version, everywhere:** every npm package of this repository carries exactly the .NET packages' version
  (`G9SyncDataVersion`); `js/scripts/check-versions.mjs` fails the build otherwise (AGENTS.md, AiGuides/21).
- **CI is Azure Pipelines only.** GitHub is a read-only mirror the pipeline pushes after the tests and the publish.
- **The iOS Brotli decode is proven on Apple's own decoder** (N-SD-02, N-SD-04): the core suite runs on macOS with the
  module's real `compression_decode_buffer` decoder over the test vectors and broken streams, and a macOS CI job gates the
  publish. A stream missing its last byte is rejected on iOS like everywhere else.
- **The iOS pod builds in a host app**: `g9tm-syncdata-lynx` keeps its header folders (`header_mappings_dir`), so a host
  importing `G9SyncDataLynxModule.h` finds `generated/G9SyncDataLynxModuleSpec.h`. Proven by building the module into a
  real iOS host against Lynx 4.0.3 on macOS (it registers on the host's `LynxConfig`).

## 1.2.1

- **Subscriptions created in the same millisecond are pulled in creation order** — on both clients. A tie in
  `CreatedUtc` used to fall back to key order, and the key carries a GUID parameter, so two devices doing the same thing
  could apply the same rows in a different order and number them differently (`local_seq`). Order is now
  `CreatedUtc`, then the subscription's slot (creation order), then the key, ordinal (LES-0052).
- **The npm packages are published from this version on** (`@g9tm/syncdata`, `@g9tm/syncdata-lynx`): 1.2.0 reached
  nuget.org without this fix, and its npm publication was skipped by a pipeline check, so npm starts at 1.2.1 and both
  clients share one version and one behaviour.
- CI found two test races (a telemetry assertion read before the run recorded its metrics; nothing else changed).

## 1.2.0

- **A TypeScript and Lynx client.** `@g9tm/syncdata` (engine, SQLite store, SignalR transport, protocol) and
  `@g9tm/syncdata-lynx` (a Brotli native module for Android/iOS/Lynxtron, the transport over the G9 native WebSocket)
  live in [`js/`](js/) and release with this version. The local database is the same file for both clients — a device
  moving from the MAUI app to a Lynx app keeps its rows, its pending changes and its identity (ADR-0070, ADR-0071).
- **Proven, not reviewed:** golden vectors written by .NET and reproduced by TypeScript (frames, hashes, keys, schema
  SQL, storage forms, hub messages), requests written by TypeScript and parsed by the server's own hub protocols, the
  TypeScript client against the real sample server over JSON and MessagePack (50,000 rows, push, pokes, reconcile), and
  its database compared with the .NET client's after the same sync — identical; and the whole sync on a real Lynx runtime
  (PrimJS on an Android emulator, the native modules as packed: both protocols in ~40 s,
  [js/apps/lynx-android-host](js/apps/lynx-android-host/README.md)). [AiGuides/21](AiGuides/21-TypeScript-And-Lynx.md).
- **Rule from now on:** every change lands on both clients in the same change.
- The .NET packages are unchanged apart from the version.
