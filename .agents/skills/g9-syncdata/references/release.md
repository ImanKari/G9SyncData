# Releasing

Every release is made by hand ("Releasing by hand" below); what the pipeline did, and why in that order.

## The pipeline (switched off)

⛔ **The Azure pipeline (definition 28) is disabled on the owner's order (2026-12-23): agents do its work.** Do not queue, enable or
repair it. `azure-pipelines.yml` stays as the recipe: the list of libraries, the order and the checks. No push builds or tests
anything any more, so what you did not run yourself was not run.

`azure-pipelines.yml` built, tested, packed, mirrored to GitHub and published to nuget.org. It ran on **ubuntu-latest**,
because every project targets `net10.0` (`netstandard2.0` for the generator) and the end-to-end suite needs a real
PostgreSQL.

⛔ **PostgreSQL is started with `docker run`, not as an Azure `services:` container**, and that is load-bearing. The WAL
backend needs `wal_level=logical`, which postgres takes as a server ARGUMENT; an Azure `container:` resource splices
its `options` into `docker create` *before* the image name, so it can pass flags but never arguments, and
`POSTGRES_INITDB_ARGS` cannot reach `wal_level` either. On the default `wal_level=replica` the **11**
`[PostgresLogicalFact]` tests (6 in `WalCaptureModeTests`, 5 in `LogicalReplicationChangeSourceTests`) **skip** —
reported as skipped, not failed — so the capture mode these guides recommend had zero coverage and a regression in it
would have passed CI. That is exactly what happened on the first green run (build 461: 149 passed, 16 skipped).

Build 462, with the argument set: **160 passed, 5 skipped** — all 11 WAL tests now run. ⛔ The 5 that remain are
`AndroidDeviceTests` and are SUPPOSED to skip on a hosted agent: they need a real device or emulator. Do not chase
that number to zero, and do not let it hide a WAL regression — that is what the assert step is for.

A dedicated step now asserts `current_setting('wal_level') = 'logical'` and **fails the build** if it is not, so the
tests can never silently go back to skipping. A later step reports any replication slot the suite left behind — as a
warning, not a failure, because a slot survives a dropped database and wedges the NEXT run, which is worth seeing
without burying a good test result.

**The pipeline computes no version.** Bump `G9SyncDataVersion` by hand, with release notes, and let it publish. A
re-run without a bump republishes nothing — the skip-duplicate flag makes that a no-op rather than a failure.

It needed these secrets; by hand they come from `g9deck secret run`:

| Variable | Scope | Used for |
|---|---|---|
| `AzureDevOps.PAT` | Code (Read **& Write**) on g9tm | clones this repo for the GitHub mirror, and pushes the release tag |
| `Github.PAT` | repo | creates/pushes `github.com/ImanKari/G9SyncData` |
| `NuGetApiKey` | Push on nuget.org | publishes the packages |

nuget.org gives a key 30 days at most (since 2026-08): a push that warns "expires in N days" means a new key now, with the scopes
of the old one, in every place that keeps it. Prove it by pushing a version that exists: `409` = valid, `403` = not.

**Every release is tagged `v<G9SyncDataVersion>`** on the commit the packages were built from, BEFORE the mirror so the tag reaches
GitHub with it. The step only WARNS when it cannot: a PAT with Code (Read) alone cannot push a tag, and a tag that already exists on
another commit means `main` moved without a version bump - in which case the publish below skips every package as a duplicate, and
the warning is the only thing that says why.

Order that matters, and why:

1. **The `github` remote is added before pack.** SourceLink maps only `github.com` remotes, and this repo's `origin` is
   the private Azure DevOps one. `GitRepositoryRemoteName=github` (set when `CI=true`) tells the Git task which remote
   to read. Left on `origin` it would emit no `source-link.json` at all; pointed at Azure it would emit links that 403
   for every consumer, which is worse than none.
2. **The mirror runs before the NuGet push.** The packages' SourceLink points at github.com at a specific commit;
   publishing first would put packages on nuget.org whose source links 404 until the mirror happens to succeed.

A **pull-request** build runs everything up to and including pack and publishes the packages as a build artifact, but
never mirrors and never pushes. That is the point: a PR proves the packages can be produced without making any of it
public.

### Releasing by hand (the only way)

A pre-release (1.6.0-rc.1) is published to npm with `--tag rc`, or it becomes `latest`. Used for 1.5.2 – 1.5.12 (2026-10-22 – 2026-10-26) and again from 1.5.16 (1.5.22 on 2026-11-15: build 742; 1.5.20 on 2026-11-10: build 725 failed the same way; 1.5.19 on 2026-11-09: builds 711–720 all failed on
the Azure limit — `GET _apis/build/builds` with the Azure PAT shows it at once): the Azure DevOps free minutes were used up. The
same steps as the pipeline, in its order. ⛔ Before the bump, `git fetch`: a commit that waited locally for a release found
1.5.17 and 1.5.18 already published from another line of work — rebase and take the next FREE number. The clone folder of an
earlier release may be protected from deletion; clone into a new short path instead (`D:\g9s19`).

1. Bump `G9SyncDataVersion` **and** the npm packages (`js/packages/*/package.json`, their `@g9tm/syncdata` dependency, the
   lockfile, the Lynx module's version constants: `src/index.ts`, `lynxtron/index.ts`, `G9SyncDataLynxModule.kt` / `.m`,
   the podspec, `ios/Tests/linux/main.m`) — `npm run verify` checks they agree. Retitle `CHANGELOG.md`'s `Unreleased` to the
   version (the version check reads it); `README.md` has no "What's new" any more, only a guarantee row for a new capability.
2. Unit tests, `npm run verify`, the interop suite and the integration suite on a disposable PostgreSQL with `wal_level=logical`
   (else the WAL tests skip) green; `npm run test:ios-core` on a Mac when the iOS native code changed; commit on `main`, tag `v<version>`, push both to `origin`.
3. A CLEAN clone of the tag in a SHORT path (`D:\g9r-sd`), `CI=true`, a `github` remote
   (`https://github.com/ImanKari/G9SyncData.git`) for SourceLink, `dotnet build G9SyncData.slnx -c Release`, then
   `dotnet pack <each csproj of the pipeline's libraries list> -c Release --no-build -o <out>` (12 `.nupkg`, 11 `.snupkg`).
   Check one nuspec: `<repository url="https://github.com/…" commit="<the tag's commit>">`.
4. **Mirror BEFORE publishing**: push `main` and the tag to GitHub (a token through `http.extraheader`; the credential
   manager prompt hangs a non-interactive shell). ⛔ The header is `basic base64("ImanKari:<token>")` — the account's
   real name. With `x-access-token:` (the GitHub-App form) the stored classic PAT is refused, git falls back to the
   credential prompt and the push hangs silently for as long as you let it (1.5.8). Set `GIT_TERMINAL_PROMPT=0` and an
   empty `credential.helper` so a refusal fails at once; prove the header with `git ls-remote github` first.
5. `dotnet nuget push <each .nupkg> --source https://api.nuget.org/v3/index.json --skip-duplicate` (symbols go with it).
6. `npm run pack:all` in `js/`, then `npm publish artifacts/npm/<tgz> --access public` with a temporary `--userconfig`.
   ⛔ `npm ci` in a fresh clone can fail on a dependency the registry withdrew (1.5.22: `url-parse-1.5.11.tgz` 404): pack in
   the working copy where `npm run verify` just passed, with `git status` clean at the release commit - the tarballs hold
   the built `dist/` only, so they are the same bytes. Fix the lockfile in the SAME change (1.5.24 pinned `url-parse` 1.5.10,
   the registry's latest; the withdrawn 1.5.11 had the same integrity). ⛔ A failed `npm ci` has already deleted `node_modules`.
   ⛔ npm answers a publish `202` and processes it ASYNCHRONOUSLY (1.5.24: `@g9tm/syncdata`, 650 kB, appeared after ~3.5 min;
   the Lynx package at once; 1.5.26: both ~3-4 min, nuget.org 12/12 after ~6 min). Publishing again meanwhile is `409 Cannot publish over previously staged version` and
   `npm view` says 404: poll `https://registry.npmjs.org/@g9tm%2fsyncdata` until `versions` has it, never republish.
   Keys through `g9deck secret run`: run a script file with Git Bash's full path (`cygpath -w "$(which bash)"`) - a bare
   `bash` is WSL's, which sees no `D:` paths, and an inline `bash -c` with pipes is refused.
   An upload with no progress after a minute is stuck, not slow (a push takes ~30 s; 1.5.46 hung behind an agent shell's local
   `HTTPS_PROXY`): stop it, check the registry, and publish from a shell without the proxy.
7. A consumer behind a private feed (a Nexus group proxying nuget.org): push the signed copies nuget.org serves
   (`v3-flatcontainer/<id>/<v>/<id>.<v>.nupkg`, once all 12 answer 200) to the feed's HOSTED repository with the reference
   app's Nexus publish script (Publish-NuGetToNexus, in its own repository), then pin. Check the group's v3 `v3/content/<id>/index.json`: its v2
   `FindPackagesById()` answered 502 for every package on 2026-12-03. A hosted package is listed at once; through the nuget.org proxy it took hours (the
   proxy caches the version list).

### Verifying a version locally before publishing

`dotnet pack` writes to `artifacts/pack`. Point a consumer at that folder as a package source and the exact package the
pipeline would publish can be built against first:

```bash
dotnet pack G9SyncData.slnx -c Release          # -> artifacts/pack
dotnet restore <consumer.csproj> --configfile <a config listing artifacts/pack as a source>
```
⛔ Do NOT pass the folder with `dotnet restore -s <path>` from Git Bash — MSYS rewrites the `https://` sources
alongside it into local paths and restore fails with `NU1301` naming a nonsense directory. A `--configfile` avoids the
rewrite entirely.
