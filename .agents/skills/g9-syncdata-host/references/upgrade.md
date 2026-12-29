# Upgrading a consumer to a new G9SyncData version

A release is done for the library when it is on nuget.org and npm; it is done for a consumer when the app, its server and
its tests run it. The library's side of a release: `.agents/skills/g9-syncdata/references/release.md`.

## The steps

1. Read `CHANGELOG.md` from the consumer's version up: each entry says what changed on the wire, in the store, in options
   and in behaviour, and which side must move first.
2. Bump `G9SyncDataVersion` in the app, the server and the consumer's test project TOGETHER (one protocol). A .NET app also
   moves `G9SignalRSuperNetCore.Client` + `.Client.MessagePack` to the version G9SyncData was built on, both equal.
   TypeScript: `@g9tm/syncdata` and `@g9tm/syncdata-lynx` at the same version.
3. Restore. Right after a release a restore can fail `NU1102 … Nearest version: <previous>` although the feed lists the new
   one: `dotnet restore --no-http-cache` once. A private feed that proxies nuget.org may cache the version list for hours;
   push the packages to the private feed's hosted repository instead (the copies nuget.org serves, signed).
4. Run the consumer's end-to-end suite (`app-e2e.md`) in package mode; it is a sync change.
5. Bump the consumer's own version (an app build the testers and devices can tell apart).
6. Deploy the server first unless the changelog says otherwise: protocol changes are negotiated, and every behaviour that
   needs both sides falls back for an older peer (an older client keeps the old answer, an older server is never sent new
   fields).

## An app update that changes a synced table's columns

A device that lost the answer to its last push gets the server's STORED answer on its next sync, encoded under the model of the
batch. From 1.5.34 the device fetches those rows again by key when the width changed (event 20129, ADR-0092); before, every sync
failed with `the frame has N columns, M were negotiated` until the device was reset. Ship the app update on 1.5.34+ before (or
with) a model change, and keep the client id across it: a new client id makes the server judge the lost batch again.

## Removing a table or a subscription from the model (1.5.30, ADR-0088)

Taking a table out of the model stops syncing it; it does NOT remove its capture. The server keeps its triggers (every
write to the table still pays them), functions, tracking table and registration; a device keeps its triggers - which the
library then counts as foreign, so every download takes the slow path - and a subscription the server dropped fails each
run with `G9S-SUB-UNKNOWN`. Retire them explicitly, dry run first, and log the report:

```csharp
// Server, once every node runs the new model (nodes ≤ 1.5.29 are invisible to the check: stop or upgrade them first).
var plan = await pgStore.RetireTablesOutsideModelAsync();                        // dry run: WouldRetire + statements
logger.LogInformation("{Report}", plan.Describe());
var done = await pgStore.RetireTablesOutsideModelAsync(new() { Apply = true });  // QuietPeriod 24 h, LockTimeout 2 s, Tables
// Device (.NET; TypeScript: store.retireOutsideModel({ apply: true }) and describeRetirement(result)), e.g. at startup:
var report = await sqliteStore.RetireOutsideModelAsync(new() { Apply = true });  // DropLocalTables false, RemoveUnknownSubscriptions true
```

- Never automatic; the base table and its rows are never touched, the local table only with `DropLocalTables`.
- Kept and reported, never forced: a server table a node with it in its model touched within `QuietPeriod`, with queued
  effects, a lock not granted in `LockTimeout`, or no permission (the statements are the DBA's script); a device table
  with pending, rejected, command or quarantined rows (export or resolve them, then run again).
- A table added back later is a NEW table: new id, and every device's older cursor reconciles or resyncs it.
- Events: server 22040 retired, 22041 kept, 22042 dry run; device 20125 retired, 20126 kept, 20127 subscription removed,
  20128 dry run.

## Going back to an older app build

A device that has taken a 64th persistent subscription (1.9.0) must not open its database with an older build: that reads every later
subscription as one, and removing one would delete rows of the others. Remove them first, or start with a new database.

## Testing a library change before it is released

Consumers keep a source-mode switch (an MSBuild property that swaps the package references for project references to a
local checkout of the library). Run the consumer's suite in source mode before the release, then in package mode after it.
⛔ A commit waiting locally for a release is rebased onto the library's `main` before the bump and takes the next FREE
version: another line of work may have published meanwhile.

## Who changes the library

A fix that belongs in the library is made in the library — never a copy, a patch or a workaround in the app — and comes
back through a release. A claim about the library's behaviour comes from its source at the pinned version, never from a log
or a guess.
