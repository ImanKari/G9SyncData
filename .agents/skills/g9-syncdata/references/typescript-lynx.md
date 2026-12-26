# The TypeScript / Lynx twin

G9SyncData has a second client implementation: a TypeScript twin of the .NET client packages for **Lynx** apps (the
The reference app port), Node and browsers. It lives in this repository (`js/`), releases with the same version, and is held to the
.NET client by tests that compare bytes, not intentions (ADR-0070, ADR-0071).

## Contents
- The rule
- Packages
- Lynx constraints the code obeys
- Native modules on Android: parameter types
- How it matches .NET
- The tests that hold the two sides together
- Adding something
- Releasing

## The rule

**One change lands on both sides.** A feature, fix, option, error code, DTO field, frame byte or SQL object added to the
.NET client is added to the TypeScript client in the same change — and the other way round — or the change is not done.
The version is one value: `G9SyncDataVersion` in `Directory.Build.props`; `js/scripts/check-versions.mjs` fails the
build when an npm package, a `VERSION` constant or a native module disagrees.

## Packages

| Package | What |
|---|---|
| `@g9tm/syncdata` (`js/packages/syncdata`) | engine, model, protocol, store, transport — subpaths `/sqlite`, `/signalr`, `/node`, `/testing`, `/brotli-js` |
| `@g9tm/syncdata-lynx` (`js/packages/lynx`) | the native module `G9SyncDataLynxModule` (Brotli: Android `org.brotli:dec`, iOS Compression, Lynxtron zlib; snapshot-file sink, ADR-0072), `createLynxSyncTransport`, `useLynxBrotli`, `lynxSnapshotFileSink` |

The transport is built on `@g9tm/signalr-supernetcore-client` (and on Lynx `@g9tm/signalr-supernetcore-lynx`, whose
native WebSocket is the only one a Lynx release build has) — the npm twins of G9SignalRSuperNetCore, installed from
npm (since 1.2.2; 1.2.0–1.2.1 vendored their tarballs before they were published).

**Versions.** Every npm package here carries exactly `G9SyncDataVersion` — never a version of its own — and releases
together with the NuGet packages (`js/scripts/check-versions.mjs`). The packages live in the npm organization
`g9tm` (scope `@g9tm`), like every G9 package. The device host installs G9LynxControls' `@g9tm/lynxcontrols-*`.

**SignalR peers.** `@microsoft/signalr*` 10 and 11 (1.8.1); the dev dependencies stay on 10 while supernetcore's peers do. ⛔ `@msgpack/msgpack`
stays 2.x: 3.x takes `new Encoder(options)`, Microsoft's protocol (11.0.0 too) still calls `new Encoder(extensionCodec, …)`, so a GUID goes out
as a map and is read wrongly with no error. ⛔ To test another major: `npm install --no-save --no-package-lock --legacy-peer-deps <packages>` in
`js/` leaves the OLD major in `packages/*/node_modules/@microsoft`, and the tests use that one: delete it, check what resolves, `npm ci` after.

**CI.** None: the Azure pipeline is switched off and releases are made by hand (`release.md`). GitHub is a read-only copy; nothing
runs there. Run `test:ios-core` on a Mac, against Apple's real Compression framework, when the iOS native code changes.

`js/packages/syncdata/PARITY.md` maps every .NET type to its twin and lists every deliberate difference. Read it before
changing either side.

## Lynx constraints the code obeys

Shipped code is ES2019 and uses nothing the background thread (PrimJS) lacks: no BigInt (`G9Long` keeps int64 exact as
two 32-bit halves), no `TextEncoder`/`TextDecoder` (own UTF-8 fallback), no `URL`, no `btoa`/`atob`, no `crypto` (GUIDs
fall back to `Math.random`), timers only as bare identifiers, never through `globalThis`. `npm run check:lynx` scans the
sources and parses `dist` as ES2019; `npm run test:lynxsim` runs the whole sync in a sandbox that removes those APIs.
(Lynx 4.1 / PrimJS 4.1.1 on Android does expose `BigInt`, `URL` and `AbortController` on the background thread — seen on
the emulator — but iOS and other versions are not checked, so the code still relies on none of them.)

## Native modules on Android: parameter types

Lynx's Android bridge (`LynxMethodWrapper`) accepts only `Callback`, `ReadableMap`, `ReadableArray`, `byte[]`, `String`,
primitives (and `Promise`, `Dynamic`) as `@LynxMethod` parameters. One `Object` / `Any?` parameter and the WHOLE module
reaches JS without methods (logcat: `Got unknown param class: Object`; LES-0050). `@lynx-js/autolink-codegen` 0.6.0
writes `Object` for every function, object, array and ArrayBuffer, so:

- `npm run codegen` (in `js/packages/lynx`) runs `scripts/android-bridge-types.mjs --fix` after the generator: the spec
  is rewritten from `types/*.d.ts` (function → `Callback`, ArrayBuffer → `byte[]`, array → `ReadableArray`, object →
  `ReadableMap`). Never hand-edit those types; never run the bare generator.
- The Kotlin overrides take `Callback?`, `ByteArray?`, `ReadableArray?`, `ReadableMap?`. `npm test` runs the same script
  as a check (spec and module against the declaration, and `compileOnly` androidx.annotation in the library's Gradle
  file — kapt fails in a host without it, because Lynx's POMs declare it at runtime scope only).
- `npm run check:android-module` runs `LynxBridgeSignatureTest`: every `@LynxMethod` through Lynx's own signature builder.
- iOS is not affected: the iOS bridge converts any `id` parameter (a block included).
- The script is identical in G9SignalRSuperNetCore's `js/packages/lynx/scripts` and in G9LynxControls'
  `packages/native/scripts` (`@g9lynx/native`, the SQLite driver, had the same bug and the same fix); the device host
  builds all of them as packed.

**A new Lynx line on iOS:** both podspecs (here and in G9SignalRSuperNetCore) cap Lynx, so `pod install` refuses it until both
release. Diff `LynxModule.h`, their only Lynx header, between the two `Lynx-<v>.zip` of the lynx releases; same file: raise the cap.

## How it matches .NET

| Concern | .NET | TypeScript |
|---|---|---|
| Exact 64-bit values (digests, row hashes, masks, ticks) | `long` | `G9Long`; JSON writes it through a sentinel (`stringifyJson`), reads long literals losslessly (`parseJson`); MessagePack through the protocol's encoder/decoder int64 paths |
| GUIDs on the MessagePack wire | Nerdbank's converter: extension type 2, 16 big-endian bytes | `G9WireGuid` + an extension codec |
| DTO names on the wire | JSON camelCase (G9SyncJsonContext), MessagePack PascalCase (Nerdbank) | camelCase DTOs; `toMessagePackNames` / `fromMessagePackNames` (a `Parameters` dictionary keeps its keys) |
| Brotli | `BrotliDecoder` | `G9FrameDecompressor`: native (Lynx), node:zlib, or Google's JS decoder |
| Apply | one prepared statement per row, decisions from results | statements batched per driver call; decisions in SQL (`changes()`), same database state |
| Triggers off during an apply | `SQLITE_DBCONFIG_ENABLE_TRIGGER` | library triggers dropped and re-created inside the transaction (large staged pulls only) |
| Values to push | `GetString` / `GetDecimal` on the cell | `CAST(… AS TEXT)` for Decimal and String columns — the same text |
| Staging a downloaded chunk | begin, insert, commit; journal mode + synchronous read per chunk | one atomic call; the two PRAGMAs read once per connection — 3 calls per chunk (`staging.test.ts`) |
| Per-run bookkeeping (`saveHello`, the rows an apply protects) | per table: an UPDATE (+ trigger DDL), a query | one batch / one `UNION ALL` read — same database (`hello.test.ts`) |
| What a run derives from an unchanged model (plan tables, stage generation, backfills, parsed definitions) | derived on every run | derived once, kept by the identity of the engine's arrays or the stored text (ADR-0100) - same bytes, same generation (`repeatedRunCost.test.ts`); cost: `node --jitless scripts/bench-empty-run.mjs` after a build |
| Provisioning the model's tables (`initialize`) | per table: read g9_tables, the table, its columns and triggers, then DDL (~6 statements) | one bulk read, one batch in the same statement order, explicit tids for new tables — same database (`provision.test.ts`); 14 calls per start for the reference app's 47 tables instead of 296 |
| Releasing many rows (unsubscribe, access revoked, expired ephemeral) | per row: read, decide, write, `++sequence` | `disposeReleasedRows`: everything read in bulk, the policy decides in the same order, writes batched with each row's explicit `local_seq` — same state (`revocation.test.ts`, interop parity); row by row while a foreign trigger exists. Under the DEFAULT policy (no rules) a clean row's fate does not depend on its values, so `disposeReleasedRowsBySet` neither reads them nor writes per row: a temp table holds each row's place in the walk, and a few set statements per table delete the app rows and write the tombstones with the walk's `local_seq` (LES-0089); rows with a pending change or command still go through the policy one by one. A duplicate key keeps the walk |
| A run of move-outs (a MoveOut section of a pull, a reconciliation's move-out keys) | per row: clear the bit, dispose, `++sequence` | `moveOutMany`: membership updates in one batch, then `disposeReleasedRows` — same state (`moveout.test.ts`); row by row for ephemeral / Keep / duplicate keys / a foreign trigger |
| Number text in hashes | `double.ToString()` (shortest round trip, scientific from exponent 17 or below -4) | `formatDouble`, pinned by the golden vectors |

The Node driver yields on lock contention at begin, on standalone statements and on atomic batches, which it replays whole (ADR-0101). Only
statements inside a caller's `tx` keep the native, blocking timeout.

## The tests that hold the two sides together

| Suite | Command | Proves |
|---|---|---|
| Golden vectors (.NET → TS) | `dotnet test tests/G9SyncData.Tests --filter JsGoldenVectors`, then `npm test` in `js/` | frames, digests, keys, parameters, schema SQL, model hashes, storage forms and hub messages are identical |
| Golden vectors (TS → .NET) | `npm test` writes `js-vectors.json`; the .NET test parses it with the server's hub protocols | every request the TypeScript client sends deserializes to the .NET sample |
| Interop | `npm run test:interop` (in `js/packages/syncdata`) | the TypeScript client against the real sample server: 50,000 rows, push, pokes, reconcile, unsubscribe, JSON and MessagePack; and the database it writes equals the .NET client's |
| Lynx sandbox | `npm run test:lynxsim` (in `js/packages/lynx`) | the same scenario in a Lynx-shaped runtime with the native modules behind a copying bridge |
| Native | `npm run test:android-jvm`, `check:android-module`, `test:ios-core` (in `js/packages/lynx`) | the Brotli module's cores, Autolink registration, and every `@LynxMethod` signature through Lynx's own builder; `test:ios-core` on macOS decodes with the module's own Apple decoder (`ios/src/core/G9SyncDataAppleBrotli.h`), on Linux/WSL with libbrotlidec standing in |
| Device (iOS) | `js/apps/lynx-ios-host` (`js/apps/lynx-ios-host/README.md`) | the same bundle and scenario on a real iPhone/iPad (Lynx 4.0.3, the iOS modules), built and run on a Mac by `scripts/build-and-run.sh` |
| Device | `js/apps/lynx-android-host` (`js/apps/lynx-android-host/README.md`) | the whole scenario on PrimJS (Lynx 4.1.0) on an Android 16 emulator with the real native modules — Brotli, the binary WebSocket, G9LynxControls' SQLite: both protocols PASS, ~40 s each (2026-10-05) |

`G9_UPDATE_GOLDEN=1` regenerates either golden file after an intended change — then make the other side pass in the same
change. The interop and lynxsim suites need the disposable PostgreSQL (`G9SYNC_TEST_PG`, default `localhost:15433`) and
are skipped, not failed, without it; they create `g9t_js_<random>` databases and drop them.

## Adding something

1. Change the .NET side and its tests as usual.
2. If the wire, a hash, a storage form or the schema changed: extend `JsGoldenVectorsTests` (and `JsGoldenSamples`),
   regenerate with `G9_UPDATE_GOLDEN=1`.
3. Make the TypeScript twin do the same; extend `test/*.test.ts` and, for behaviour, the interop scenario.
   ⛔ A new DTO member also needs a line in `src/protocol/wire.ts` (`read*` maps members one by one and drops the rest) and a
   value in the shared sample (`JsGoldenSamples` / `test/golden/samples.ts`); otherwise only the interop database-parity test
   notices (1.5.24: `mergeColumns` missing from the stored `tables_json`).
4. Update `PARITY.md`, this chapter if a concern changed, and run `npm run verify` and `npm run test:interop` in `js/`.

## Releasing

By hand (`release.md`): `npm run verify` and the interop suite, `npm run pack:all`, then both packages to npm (scope `@g9tm`, key
`NpmToken`) after the NuGet packages.
