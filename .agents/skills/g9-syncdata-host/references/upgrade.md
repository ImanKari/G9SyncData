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

## Testing a library change before it is released

Consumers keep a source-mode switch (an MSBuild property that swaps the package references for project references to a
local checkout of the library). Run the consumer's suite in source mode before the release, then in package mode after it.
⛔ A commit waiting locally for a release is rebased onto the library's `main` before the bump and takes the next FREE
version: another line of work may have published meanwhile.

## Who changes the library

A fix that belongs in the library is made in the library — never a copy, a patch or a workaround in the app — and comes
back through a release. A claim about the library's behaviour comes from its source at the pinned version, never from a log
or a guess.
