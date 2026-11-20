# Working in G9SyncData

G9SyncData is a library: every consumer inherits its dependencies, its warnings and its mistakes. Every public type,
option, hub method name, DTO member, error code, event id, frame byte and SQL object is public API. When a rule and a
shortcut disagree, the rule wins.

## Contents
- Done means
- Naming (G9 family convention)
- NativeAOT, logging, JSON
- Errors
- Async and threading
- SQL safety
- Packages
- Two clients, one change
- Tests
- Git, releases, consumers
- The boundary
- Keeping the knowledge true

## Done means

1. The code, on BOTH clients when the client side changed (`typescript-lynx.md`), with `js/packages/syncdata/PARITY.md`.
2. A test that fails without the change, on each side it touched (`testing.md`); the suites of what changed and its side
   effects are green — the full matrix only for releases and cross-cutting changes.
3. `dotnet build G9SyncData.slnx` clean (warnings are errors, AOT and trim analyzers included).
4. The knowledge: the reference that owns the topic, a decision row for a decision (`decisions-2.md`), a lesson for a
   surprise (`lessons-3.md`), `node scripts/skills.mjs` green.
5. Committed on `main` with a message another agent can follow; released when shipped code changed (`release.md`).

## Naming (G9 family convention)

| Prefix | Kind | Example |
|---|---|---|
| `G9C` | class | `G9CSyncEngine`, `G9CSqliteSyncStore` |
| `G9Dt` | data/DTO type | `G9DtPullPlan`, `G9DtSyncProgress` |
| `G9E` | enum | `G9ESyncPhase` |
| `G9Attr` | attribute (name ends in `Attribute`) | `G9AttrSyncTableAttribute` |
| `IG9` | interface | `IG9SyncTransport` |
| `G9A` | abstract base (from G9SignalRSuperNetCore) | `G9AHubBase<,>` |

Platform-convention exceptions: DI extension classes (`G9Sync…Extensions`, namespace
`Microsoft.Extensions.DependencyInjection` — an extension elsewhere is invisible to apps, a bug), the hub (`G9SyncHub`), static
helpers (`G9SyncProtocol`, `G9SyncErrorCodes`, `G9SyncHubErrors`), JSON contexts (`G9SyncJsonContext`). One public type per
file, file name = type name, partial classes as `Type.Concern.cs`; namespaces follow folders, file-scoped. SQL identifiers are
lower snake case (`g9_rows`, `local_seq`, `g9sync.clients`).

## NativeAOT, logging, JSON

The rules and how they are enforced: `aot.md` (ADR-0003). In short: every `src/` library imports
`build/G9SyncData.Library.props`; no reflection, `Activator`, `MakeGenericType`, `Expression.Compile`; JSON only through
`G9SyncJsonContext` / `G9SyncClientJsonContext` (a new serialised type is registered there, and a new hub DTO also gets a
`[GenerateShapeFor<T>]` line in `G9SyncWireShapes`, ADR-0039); regexes through `[GeneratedRegex]`.

Logging only through `[LoggerMessage]` with an explicit `EventId`. Ranges: `200xx` client engine, `201xx` SQLite store,
`202xx` client SignalR transport; `210xx` server engine, hosting and notifier, `211xx` server SignalR; `220xx` PostgreSQL
store. A new package takes the next free hundred on its side. Grep `EventId =` for the next free id; operators filter on
them, so never reuse one.

## Errors

- Expected failures throw `G9CSyncException` with a code from `G9SyncErrorCodes`; callers switch on `Code`, never on text.
  Codes are added, never renamed or repurposed (`error-codes.md`). Two situations that need different actions get two
  codes (LES-0081).
- A per-row problem in a push is a rejection in the result, never an exception for the batch (the cap `G9S-REJ-TOO-MANY`
  answers as a result too, ADR-0078). A failure that depends on one row's data ends at that row (LES-0088).
- Transports map infrastructure failures to `G9S-NET-FAILURE` (retryable), server failures to the server's code.

## Async and threading

- `ConfigureAwait(false)` on every await in library code; never block on async; never `GC.Collect()` (P-16).
- Store methods are safe to call concurrently; the SQLite store serialises its writes with an internal lock.
- `DisposeAsync` is idempotent everywhere (the harness double-disposes on purpose).
- Never cancel a token, raise an event or invoke a callback while holding a lock (LES-0036); a task shared by several
  waiters observes its own fault (LES-0082).

## SQL safety

- Values are always parameters. Identifiers only through the quoting helpers (`PgNames.Quote`, `SqliteSql.Quote`), only from
  the model, never from a request.
- Model SQL templates (`{row}`, `{value}`, `@Param`) are trusted server configuration, validated at server start: a bad
  model fails the SERVER at boot, never a device's sync (P-07).
- Read a query's plan on a full-size database before calling it fast (LES-0037, LES-0057).

## Packages

Versions only in `Directory.Packages.props` (central management, transitive pinning off); they are consumers' minimums —
keep them as low as security and API allow. A new package in a `src/` project needs a decision row. Never import a parent
`Directory.Build.props` / `Directory.Packages.props` (ADR-0002). Restore errors already met: `build.md`.

## Two clients, one change

The TypeScript/Lynx client in `js/` is the .NET client's twin (ADR-0070): a feature, fix, option, error code, DTO field,
frame byte, SQL object or engine method lands on BOTH in the same change, with tests on both sides and `PARITY.md`. A wire,
hash, storage or schema change regenerates the golden vectors (`G9_UPDATE_GOLDEN=1`) and makes the other side pass. Code
under `js/packages/*/src` runs on Lynx's background thread: ES2019, no BigInt, `TextEncoder`, `URL`, `btoa`, `crypto` or
`globalThis` timers (`npm run check:lynx`). An engine method is not released until its twin is (LES-0091).

## Tests

Behaviour changes and fixes come with a test in `tests/G9SyncData.Tests` (no database) or `tests/G9SyncData.IntegrationTests`
(real PostgreSQL + SQLite), and on the TypeScript side under `js/packages/*/test`. Integration tests run only against a
disposable PostgreSQL (`G9SYNC_TEST_PG`) and skip when none answers. Never point a test, sample or benchmark at a shared or
production database; never print or store a password. Details and the map by change: `testing.md`.

## Git, releases, consumers

- Work on `main`, no branch, no pull request; `git pull --rebase` before every push. Commit as soon as a change is
  verified. Push to `origin`; the pipeline (or the by-hand release) mirrors to GitHub — GitHub is a read-only copy with no
  workflows (`.github/workflows` must not exist).
- A change to shipped code ships in a release (`release.md`); knowledge, tests or tooling alone need none. The .NET and npm
  packages carry ONE version, `G9SyncDataVersion`, and release together — never mix versions across client and server.
- After a release is on nuget.org and npm, the consumers upgrade (`.agents/skills/g9-syncdata-host/references/upgrade.md`).

## The boundary

This repository names no product, company, customer, person, server, domain, private address, vault item, key or app id
of anyone who uses it. Write placeholders (`example.com`, `com.example.app`, `<token>`). A real consumer is "the reference
app" (an offline field app for farms and greenhouses, the first production consumer); its numbers may be quoted, its name
never. `scripts/skills.mjs` checks every tracked file (the words are stored as hashes); `G9_FORBIDDEN_WORDS` adds more for
one run. Before a commit, read the diff for domains, addresses and token shapes too.

## Keeping the knowledge true

After every task: correct what turned out wrong where it is written, add what the next agent needs next to the rule it
changes, delete what went stale, then `node scripts/skills.mjs`. A reference is one topic, ≤ 220 lines and 5,000 tokens:
split it, never raise a limit; history goes to `CHANGELOG.md`, never into a reference. Every report ends with
`Knowledge: changed <files>` or `Knowledge: nothing, because <reason>`.
