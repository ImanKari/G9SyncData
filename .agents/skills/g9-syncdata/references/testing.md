# Testing

The suites, the database they need, the harness, fault injection, and the rules. Android: `testing-android.md`; what the integration suite proves: `testing-proofs.md`.

## Contents
- Suites
- PostgreSQL for integration tests
- Coverage
- Load and concurrency (`Load/`)
- Running the suite in both capture modes
- Harness (`tests/G9SyncData.IntegrationTests/Infrastructure`)
- Fault injection (`G9CTransportFaults`)
- Rules

## Suites

| Project | Needs | Covers |
|---|---|---|
| `tests/G9SyncData.Tests` | nothing | G9RowBatch codec round trips; C#↔SQL digest parity (golden values); parameters and subscription keys; JSON contexts; SQLite store capture, push batching, acknowledgement, apply protection; generated model and indexes |
| `tests/G9SyncData.IntegrationTests` | disposable PostgreSQL 13+ | end-to-end sync between real PostgreSQL and real SQLite, over the in-memory transport and over real SignalR (JSON and MessagePack) |
| `tests/G9SyncData.DeviceTests.Android` + `IntegrationTests/Android` | an Android device or emulator, opt-in (`G9SYNC_ANDROID`) | the client library and large-site syncs on a real Android runtime, with device measurements (below) |
| `js/packages/syncdata` (`npm test`, `npm run test:interop`) | nothing; the interop suite needs the disposable PostgreSQL | the TypeScript twin: golden vectors written by `Protocol/JsGoldenVectorsTests.cs`, the engine and store against the real sample server over both hub protocols, the database it writes compared with the .NET client's, and the bulk release path compared with the row-by-row one (`revocation.test.ts`) (`typescript-lynx.md`) |
| `js/packages/syncdata/test/linkSimulation.test.ts` | nothing | snapshot-file downloads over simulated links in virtual time; `G9SYNC_SIM=1500` random links (a minute), `G9SYNC_SIM_SEED` replays from a seed. Its twin on a real server: `SnapshotFileSyncTests.Random_breaks_*`, `G9SYNC_CHAOS=60` devices a seed |
| `js/packages/lynx` (`npm test`, `npm run test:lynxsim`, native suites) | the lynxsim suite needs the disposable PostgreSQL | the Lynx package: the Brotli native module's cores, the Android parameter types (`android-bridge-types.mjs`, `LynxBridgeSignatureTest`), and the whole sync in a Lynx-shaped runtime |
| `js/apps/lynx-ios-host` (`scripts/build-and-run.sh --device <udid> --server <url>` on a Mac) | Xcode 26, a device, a signing team, a server URL the phone reaches | the same scenario in a real iOS Lynx host |
| `js/apps/lynx-android-host` (`node scripts/device-test.mjs --install --protocol both [--files both] [--serial <physical device>]`) | an Android emulator, the disposable PostgreSQL, the sample server built Debug | the whole sync on a real Lynx runtime (PrimJS) with the real native modules; see its README |

```powershell
dotnet test tests/G9SyncData.Tests
dotnet test tests/G9SyncData.IntegrationTests
```
## PostgreSQL for integration tests

- Connection: `G9SYNC_TEST_PG` (a superuser-capable connection string to the `postgres` database), default
  `Host=localhost;Port=15433;Username=postgres;Database=postgres`.

> **Use a server with `wal_level=logical`** (a local container: `.agents/skills/g9-syncdata-host/references/postgresql-environment.md`),
> or the WAL capture tests skip. Tests create and drop their own `g9t_*` / `g9wal_*` databases and never touch any other
> database on the server — still, never point them at a server that holds data you care about.
>
> **The capture tests skip rather than fail** when the server is not configured for logical replication:
> `[PostgresLogicalFact]` probes `current_setting('wal_level')` and reports why it skipped. A skipped capture test on
> CI means the CI database is not set up, not that the feature is broken - see
> `postgresql-setup.md`.
>
> ⛔ **Every capture test must drop its replication slot**, in a `finally`/`DisposeAsync` that runs even when the test
> fails. A leaked slot silently retains WAL forever - the one test-hygiene failure in this suite that can degrade the
> whole machine rather than just the next test run. Verify after a run:
> `select count(*) from pg_replication_slots` must be 0.
- Each test creates `g9t_<random>` from `template0` and drops it `WITH (FORCE)` — also when the harness fails to start.
  **Never** point this at a shared server.
- No server answering → tests are **skipped** (`[PostgresFact]`), not failed.
  ⛔ So is a server that refuses the login: the run then ends green in 2 s with everything skipped (1.5.42: another project's
  password-protected container held 15433). Read the Passed count, and start your own: `docker run -d -p 127.0.0.1:15499:5432
  -e POSTGRES_HOST_AUTH_METHOD=trust <postgres 18 image> postgres -c wal_level=logical -c max_connections=400` with `G9SYNC_TEST_PG` set.
- ⛔ A hundred tests failing at one moment with `Only one usage of each socket address` (10048) is this machine out of TCP ports, not a
  defect: suites run back to back leave over 15,000 sockets in TIME_WAIT. Wait until `netstat -an` shows under ~2,500 (2 minutes), run again.
- Leaked databases starve the server of connections and make unrelated tests time out (see the log). Check with
  `SELECT datname FROM pg_database WHERE datname LIKE 'g9t_%'`.

Creating a local disposable server (Windows, PostgreSQL binaries at `D:\Apps\pgsql\bin`):

```powershell
& D:\Apps\pgsql\bin\initdb.exe -D $env:LOCALAPPDATA\g9sync-pg -U postgres -A trust -E UTF8 --locale=C
Start-Process D:\Apps\pgsql\bin\pg_ctl.exe -ArgumentList "-D $env:LOCALAPPDATA\g9sync-pg -o `"-p 15433`" -l $env:LOCALAPPDATA\g9sync-pg.log start" -WindowStyle Hidden
& D:\Apps\pgsql\bin\pg_isready.exe -h localhost -p 15433
```
Two traps: Windows reserves port ranges (check `netsh interface ipv4 show excludedportrange protocol=tcp`; 55433 was inside
one), and `pg_ctl -w start` from a tool that waits for the child's output pipe hangs even though the server started —
launch it detached with a log file. Without `-E UTF8` Windows makes a WIN1252 cluster and the Persian keys of
`KeyTypesEndToEndTests` fail with `22P05`; and `pg_isready` on a port proves nothing about WHOSE server it is (15433 can be a
password-protected Docker one: the suite then skips everything - `Get-NetTCPConnection -LocalPort` names the owner).
⛔ On a Windows workstation the full suite against a local cluster gives a few random database timeouts (`Timeout during reading
attempt`, a different 4-12 tests each run) - the released 1.5.35 failed 9 the same way on 2026-12-09. Before blaming a change, re-run
the failed tests alone and run the previous tag's suite on the same server; drop the `g9t_%` databases the failures leave (psql on
Windows ends `-At` lines with `\r`: `tr -d '\r'` before reusing a name).

## Coverage

Both test projects reference `coverlet.collector`. Measure, then summarise with ReportGenerator (`dotnet tool install -g
dotnet-reportgenerator-globaltool`):

```powershell
dotnet test tests/G9SyncData.Tests --collect:"XPlat Code Coverage" --results-directory artifacts/coverage/unit
dotnet test tests/G9SyncData.IntegrationTests --collect:"XPlat Code Coverage" --results-directory artifacts/coverage/int
reportgenerator "-reports:artifacts/coverage/**/coverage.cobertura.xml" "-targetdir:artifacts/coverage/report" "-reporttypes:TextSummary;Html"
```
Before the 1.5.7 review (2026-10-22): 87.9 % lines, 71 % branches. The gaps it closed: the subscription resolver (36 %), the SignalR
transport's error paths (client 53.8 %, hub 67.5 %), the change listener's recovery. A covered line is not a proven behaviour: every
1.5.7 fix was checked by removing it and watching its test fail.

## Load and concurrency (`Load/`)

| Test | Proves |
|---|---|
| `FleetLoadTests` (in memory and over real SignalR) | a whole fleet's first syncs, pushes and pulls at once - own edits, inserts, one row everybody edits, an office writer meanwhile - converge exactly: no edit lost, exactly one winner on the shared row, every loser KEPT as a refusal. Size `G9SYNC_LOAD_DEVICES` (default 40; acceptance 1000, half of it over SignalR) |
| `ConcurrencyTests` | a push waits for an uncommitted office edit and reports the conflict (LES-0073); office writers committing out of order never hide a change from devices syncing meanwhile; one batch sent twice at once is applied once; opposite-order pushes do not deadlock (LES-0077). The out-of-order writers test can fail on a saturated machine (2026-12-04, beside `npm run verify` and an antivirus scan): rerun it alone before suspecting a change |
| `AdmissionTests` | a storm past a tiny pool is refused as busy, never fails waiting for a connection (LES-0074); the startup warning. The storm can time out creating its database beside `npm run verify` (1.5.46): rerun it alone |
| `Resilience/ChangeListenerTests` | pokes resume after the listener's connection is killed, and after it goes half-open (`FreezingTcpProxy`, LES-0076) |
| `Resilience/SignalRErrorPathTests` | a missing server is a retryable network failure, a refused credential is unauthorized and asked once, an internal failure is retryable and carries none of its internals, a throwing change handler does not break the connection |
| `Conflicts/ClockTests` | Hello reports the store's (database's) clock; the device's offset matches it (LES-0075); timing-sensitive like the one above |
| `Conflicts/KeptConflictTests` | `KeepLostConflicts` (LES-0072); same values are not kept (LES-0085) |
| `Conflicts/ReplayedAnswerWidthTests` | a device on an older model loses a push answer, is updated (a column added) keeping its database and client id, and its next sync succeeds: the replayed answer's old-width rows are fetched by key (one FetchRows), nothing left pending (ADR-0092) |
| `Writes/MalformedLocalValueTests` | a value its column type cannot carry (an empty GUID text) refuses that row on the device with `G9S-REJ-MALFORMED` and the column, the rest of the push lands, and a corrected row goes like any other (LES-0088) |
| `Conflicts/HeldValueTests` | a row inserted again with the server's values is accepted with no conflict and not rewritten (xmin unchanged), on a client that keeps nothing too; a column merge reports only the differing overlap; a read-only column is never lost; a timestamp equal to the microsecond is not lost (LES-0086) |
| `SignalRTransportTests.After_the_connection_reconnects_by_itself_…` | pokes resume after every socket of the server is cut (`WireCounter.AbortAll`) and the client reconnects by itself (LES-0087) |
| `G9SyncData.Tests/Server/SubscriptionResolverTests` | every way a device's subscription reference can be wrong, and server parameters of every shape (LES-0078) |

```powershell
$env:G9SYNC_LOAD_DEVICES = 1000; dotnet test tests/G9SyncData.IntegrationTests --filter "FullyQualifiedName~Load"; $env:G9SYNC_LOAD_DEVICES = $null
```
## Running the suite in both capture modes

The integration suite is run **twice**: once as is (trigger capture) and once with the WAL consumer:

```powershell
$env:G9SYNC_TEST_CAPTURE = "wal"; dotnet test tests/G9SyncData.IntegrationTests -- xUnit.MaxParallelThreads=3; $env:G9SYNC_TEST_CAPTURE = $null
```
⛔ **Limit the parallelism in WAL mode.** Every test database needs a replication slot, and a server with `max_replication_slots = 10`
runs out when the whole suite starts at once: ~120 tests then fail on timeouts that have nothing to do with what they test.

In WAL mode every test database gets its own publication and slot (named after the database), the harness starts the
consumer, and **every harness server write waits until it has been captured** (`SyncHarness.WaitForCaptureAsync`), so tests
keep reading "committed means tracked" in both modes. A test that writes through its own connection must call it too.

`Capture/WalCaptureModeTests` forces WAL mode regardless of the variable and covers what only WAL mode has: a push with the
consumer stopped, column merge against an unrecorded server edit, a push recorded once, a no-op update, seeding of rows that
predate WAL mode, and a capture gap repaired by a rescan. `Capture/LogicalReplicationChangeSourceTests` covers pgoutput
decoding itself, including that an unconfirmed batch is redelivered (LES-0015).

`Capture/WalTransitionTests` covers entering and leaving WAL mode (ADR-0117): kills, foreign and busy slots, new columns, roles, scripts, and
writers that never stop through every change. `Capture/WalGapTests` (ADR-0118): two builds beside each other (`Two_builds_that_take_the_slot_…` in random order:
`G9SYNC_WAL_SEED` replays, `G9SYNC_WAL_ROUNDS` lengthens; run 50 seeds after any change here), a gap pending when the mode changes, a dropped
publication, a first install beside a reader. A slot that is `unreserved` but read needs a server of its own
(`-c max_slot_wal_keep_size=48MB`), so no test covers it: hold the slot, write 100 MB, start a second server. No test is expected to fail in WAL mode. `CursorBatchTests` and `LinkStateTests` (a stalled stream) may fail once beside others: rerun them alone.
On Windows `snapshotFiles.test.ts` (Lynx) may find `E.SQLITE.tmp` right after a delete, also on a released version: no code of ours makes it; rerun.

**After every run, `select count(*) from pg_replication_slots` must be 0.** The harness drops each slot before its database;
a leaked slot retains WAL on the machine indefinitely.

## Harness (`tests/G9SyncData.IntegrationTests/Infrastructure`)

`SyncHarness.CreateAsync(output, configure, transport, model, server, seedBeforeCapture)`:

| Parameter | Use |
|---|---|
| `configure` | server options (e.g. `MaxRejectionsPerPush`) |
| `transport` | `InMemory` (plain provider, no hosted services) or `SignalR` (Kestrel on `127.0.0.1:0`, listener and pokes running) |
| `model` | server model variant — `TestSchema.ConfigureServer(m, new ServerModelOptions(PotConflicts, IncludePotNote, SiteDirection))` |
| `server` | extra registrations: `UseAuthContextProvider<MutableAuthProvider>()`, `AddValidator<…>()`, `AddConnectGate<…>()`, singletons |
| `seedBeforeCapture` | rows written before capture is installed (no tracking history — how existing production data looks) |

- `TestSchema`: a farm domain with a partial unique index, a row-state filter, a parameterised dependent subscription, a
  permission-scoped subscription (`allowed-pots`, server parameter `AllowedSites`), decimals, timestamps and ColumnMerge.
- `harness.CreateClientAsync(configure, caller, prepareDatabase)` — a device; `prepareDatabase` writes the SQLite file
  first (data from an earlier sync system). `harness.CreateSubscribedClientAsync(site)` — subscribed and synced.
- `harness.CreateAdditionalServerAsync(model)` — a second engine on the same database (the next deployment); assign it to
  `client.InMemory.Engine` to simulate a server upgrade between runs.
- `client.ExecAsync(sql)` writes like the app (its own connection, so capture triggers fire); `client.SyncOkAsync()`
  asserts success and prints error code, problems and counts otherwise.
- `TestHooks.cs`: `MutableAuthProvider`, `HookRecorder`, `NegativeStatusValidator`, `UpperCaseCodeTransformer`,
  recording delete/post-commit handlers, `NoteDrivenConflictResolver`, `MinimumVersionGate`, `RecordingProgress`, `Wait`.

## Fault injection (`G9CTransportFaults`)

| Call | Simulates |
|---|---|
| `FailBefore(op, times)` | the call never reached the server |
| `FailAfter(op, times)` | the server completed the call, the response was lost (push applied, ack lost) |
| `BreakStreamAfter(op, chunks, times)` | a pull/reconcile/fetch stream dies mid-way |
| `StallStreamAfter(op, chunks, duration, times)` | a stream goes silent, then goes on (a weak link; 1.5.27) |
| `TimeOut(op, times)` | a call fails as a time limit that ran out (`TimedOut`; 1.5.27) |
| `Latency` | delay per call and per chunk (keeps a run busy for queue tests) |

## Rules

- A bug fix starts with a failing test when the harness can express it.
- Test names state the behaviour, in sentence case with underscores.
- Never assert on log text or exception messages — assert codes, counts and data.
- Metric assertions use `>=`: listeners are process-wide and tests run in parallel.
