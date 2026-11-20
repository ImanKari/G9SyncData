# Testing on Android (opt-in)

## Android device tests (opt-in)

The client library on a real Android runtime — AOT-compiled, trimmed, on Android's SQLite and network stack — is a permanent
validation scenario: device behaviour and device performance are what the reference app users get, and desktop numbers do not predict them
(the platform MD5 alone was 3.3× slower on Android, LES-0040). The tests run on whatever device or emulator adb sees; they skip
everywhere else.

```powershell
$env:G9SYNC_ANDROID = "auto"            # or a serial from `adb devices`; unset = the Android tests skip
dotnet test tests/G9SyncData.IntegrationTests --filter "FullyQualifiedName~Android"
```
| Variable | Default | Effect |
|---|---|---|
| `G9SYNC_ANDROID` | unset (skip) | `auto` = the only device adb lists; otherwise a serial |
| `G9SYNC_ANDROID_BUILD` | build | `skip` reuses the last build of the device app (the first test builds and installs it once per test process) |
| `G9SYNC_ANDROID_CONFIGURATION` | `Release` | Release mirrors the reference app's Android Release: profiled AOT, `TrimMode=partial` |
| `G9SYNC_ANDROID_ROWS` | `200000,500000` | site sizes of the large-site sync theory |
| `G9SYNC_ANDROID_PROTOCOLS` | `MessagePack` | hub protocols of that theory (`Json,MessagePack` to compare) |
| `G9SYNC_ANDROID_FILE_ROWS` | `200000` | site sizes of the snapshot-file comparison (ADR-0072) |
| `G9SYNC_ANDROID_FRAME_VERSION` | 2 | G9RowBatch layout the device asks for (1 to compare, ADR-0040) |
| `G9SYNC_ANDROID_APPLY_ROWS` / `G9SYNC_ANDROID_COMPRESSION_ROWS` | 500000 | sizes of the apply and codec benchmarks |
| `G9SYNC_FARM_DB` | unset (the farm replay skips) | a device database of a real farm (an the reference app `app.db`); read-only, never copied into the repository |
| `G9SYNC_FARM_ID` | required | the farm whose farm-site rows the replay loads |
| `G9SYNC_ANDROID_FILE_REPEATS` | 3 | file runs of the farm replay (the .NET test alternates them with rows runs) |

The large-site sync needs the disposable PostgreSQL as well (`G9SYNC_TEST_PG`); the other tests need only the device.

| Test (`Android/AndroidDeviceTests`) | Proves / measures | Result file (`benchmarks/results/`) |
|---|---|---|
| `The_client_library_tests_pass_on_the_device` | the client unit tests (store, native SQLite, bulk apply, Dotmim retirement, value storage, revocation, abstractions, G9RowBatch codec and layout 2) run on the device through a reflection runner: 77 on 2026-09-17 | `benchmarks/results/android-unit-latest.md` |
| `The_SQLite_apply_variants_run_on_the_device_and_the_store_path_beats_the_naive_one` | the `--sqlite-apply` variants on device flash and CPU | `benchmarks/results/android-apply-latest.md` |
| `Frame_codecs_are_measured_on_the_device` | Brotli / Zstandard / frame layouts / snapshot file: size and decompression cost | `benchmarks/results/android-compression-latest.md` |
| `The_reconciliation_hash_is_computed_without_the_platform_md5_and_faster_than_it_on_the_device` | the managed MD5 (LES-0040) | `benchmarks/results/android-digest-latest.md` |
| `A_large_site_syncs_on_the_device_over_SignalR_and_matches_the_server_after_every_step(pots, protocol)` | initial → no-op (+10 warm runs) → 1% delta → 5,000-row push → forced reconciliation; after every step the device's pots equal the server's | `android-sync-{pots}-{protocol}-latest.md` |
| `A_large_first_download_as_a_snapshot_file_costs_the_device_less_than_rows_and_matches_the_server(pots)` | one server with `UseSnapshotFiles`: the site's first download as rows (files declined), as a file the server builds, as the same file reused by a second device; then the file database takes a 1% delta and a forced reconcile. Every step equals the server; no staged file is left; the file path must cost less device CPU than rows | `android-snapshot-file-{pots}-latest.md` |
| `AndroidFarmReplayTests.A_real_farm_first_download_as_rows_and_as_a_snapshot_file_on_the_device` | a REAL farm: the reference app's farm-site tables (Ridge, Pot, current Placement, Tree, Graft; `tests/Shared/FarmReplaySchema.*.cs`, the app's mirror columns) of `G9SYNC_FARM_ID`, loaded from `G9SYNC_FARM_DB` into the server, downloaded as rows and as a snapshot file, alternating; every table equals the server after every run; battery temperature before and after | `benchmarks/results/android-farm-replay-latest.md` |
| `AndroidFarmReplayTests.A_real_farm_first_download_on_Lynx_as_rows_and_as_a_snapshot_file_on_the_device` | the same farm on Lynx: `js/apps/lynx-android-host` in mode `farm` (`src/farmTest.ts`, build its debug APK first), one cold start per run, the counts read back from the device database | `benchmarks/results/android-farm-replay-lynx-latest.md` |

Each sync step reports: duration and phases, rows and **wire bytes** both ways (a Kestrel connection middleware on the harness server),
device CPU, managed allocations, GC counts, PSS and peak RSS (`/proc/self/status`, sampled), UI-thread frame gaps (a Choreographer
callback: max gap and gaps over 50/100/700 ms), server CPU, database and WAL size, store initialisation time.

**How it works.** `tests/G9SyncData.DeviceTests.Android` (package `com.g9tm.g9syncdata.devicetests`, a plain `net10.0-android` app, no
MAUI) links the client test classes and the benchmarks. The host (`Android/AndroidDevice.cs`) builds it, installs it with `adb install -r`,
starts a scenario with `am start -S -W … --es scenario <name> --es run <id> …`, and polls
`/sdcard/Android/data/<package>/files/runs/<id>/status` until it says `passed` or `failed`; `report.json` and `log.txt` sit beside it
(logcat tag `G9DEVICE`). App-specific external storage needs no debuggable build and no `run-as`. The sync scenario reaches the
harness's Kestrel server at `127.0.0.1` through `adb reverse`; every step is a new process (`am start -S`), so each step is also a cold
app start, as in the field. Tests run one at a time (`[Collection("Android device")]`).

Rules and traps:
- **Never drive any app but the test package** from these tests: only `com.g9tm.g9syncdata.devicetests` is installed,
  started and read (adb `install`, `am start`, logcat, `dumpsys`); a consumer app on the same device keeps its data and session.
- Git Bash rewrites `/sdcard/...` arguments into Windows paths: set `MSYS_NO_PATHCONV=1` (or run from PowerShell).
- `System.GC.GetTotalPauseDuration` is 0 on Mono; the report's pause column is informational only.
- **Numbers are only numbers on an idle emulator.** On 2026-09-17 another app working in the background on a swapping emulator made
  the same steps cost ~5× the device CPU (a no-op sync 5.7 s instead of 0.6 s) while every assertion still passed. Before quoting a
  result, check `adb shell top` and `/proc/meminfo`; the report's `cpuMs` for a no-op step (~0.5 s) is a quick sanity check.
- An `am start failed: … daemon not running … cannot connect to daemon` failure is the adb server being restarted underneath the
  run (a Visual Studio session can do it); rerun the test.
- The emulator is x86_64 on a desktop CPU: it validates correctness on the Android runtime and shows relative costs, but absolute
  times are optimistic. Real devices so far: a Samsung Galaxy Tab A9 and a DOOGEE S96Pro (the farm replay, 2026-10-12; results in
  `benchmarks/results/devices/`). **A run on the slowest phone the fleet uses remains the final validation** before a consumer adopts a release.
- A physical device reaches the harness through `adb reverse` as well; the test apps need nothing debuggable. The farm replay's
  database cannot be pulled from an installed Release the reference app (`run-as` needs a debuggable app): use a copy the owner provides.
