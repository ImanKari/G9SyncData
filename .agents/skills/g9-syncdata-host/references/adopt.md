# Adopting G9SyncData in an app and its server

The path from nothing to a device that syncs, and the decisions to make on the way. Each step names the reference that
holds its detail. The library's own internals: `.agents/skills/g9-syncdata/SKILL.md`.

## Contents
- What you are building
- Packages and the one version
- The server
- The device
- The first runs
- Decisions to take before the first release
- Checklist

## What you are building

PostgreSQL is the truth; each device holds a SQLite replica; one SignalR connection carries Hello → Push → Plan → Pull →
Apply. The server decides what each device may hold (subscriptions with SQL or EF Core scopes) and what it may write
(write scopes, conflict rules, validators, row writers, commands). Devices keep writing their own tables as before:
capture triggers record what to upload. One engine per local database (per signed-in user partition when the app keeps
one database per user).

## Packages and the one version

| Side | Packages |
|---|---|
| Server | `G9SyncData.Server.PostgreSql`, `G9SyncData.Server.SignalR`; `G9SyncData.Server.EfCore` to derive the model and scopes from the application's EF Core model; `G9SyncData.Server.SnapshotFiles` for large first downloads |
| .NET device | `G9SyncData.Client.Sqlite`, `G9SyncData.Client.SignalR` (the client model generator ships inside `G9SyncData.Client`; ⛔ never also reference `G9SyncData.SourceGenerators` — the partials collide) |
| TypeScript / Lynx device | npm `@g9tm/syncdata` (+ `@g9tm/syncdata-lynx` on Lynx) |
| Tests | `G9SyncData.Testing` (in-memory transport with fault injection) |

⛔ Pin ONE version everywhere — the app, the server, the consumer's test project (a `<G9SyncDataVersion>` property each) —
and move them together; the frame layout is negotiated across client and server packages. A .NET app also pins
`G9SignalRSuperNetCore.Client` and `.Client.MessagePack` at the SAME version explicitly: a mismatch restores silently.
Upgrading later: `upgrade.md`.

## The server

```csharp
var dataSource = new NpgsqlDataSourceBuilder(connectionString)
    .UseNetTopologySuite()                         // every Npgsql plugin the application's DbContext needs
    .Build();
builder.Services.AddG9SyncDataServer((services, model) => model
        .FromEfCore<AppDbContext>(services, ef => { /* tables: contract-design.md */ })
        .Subscription("site", s => s
            .Parameter("SiteId", G9ESyncColumnType.Guid)
            .ServerParameter("PermissionStamp", G9ESyncColumnType.String)
            .IncludeQuery<AppDbContext, Pot>("Operation.Pot", (db, scope) =>
                db.Pots.Where(p => p.SiteId == scope.Get<Guid>("SiteId")))),
        options => options.TokenSigningKey = signingKey)          // REQUIRED with more than one instance
    .UsePostgreSql(dataSource)
    .UseSignalR();
app.UseWebSockets();
app.MapG9SyncHub().RequireAuthorization();
```

- An auth context provider (`IG9SyncAuthContextProvider`) turns the caller into server parameters (`@BusinessUnits`,
  `@PersonId`); their hash is part of each subscription's auth hash, so a permission change makes devices reconcile.
- The store installs its capture objects at start (`g9sync` schema) or writes a reviewable script
  (`GenerateInstallScriptAsync`). Capture mode: triggers by default; WAL where `wal_level=logical` is possible
  (`postgresql-setup.md`).
- Production settings, limits, logs and restored databases: `hosting.md`.

## The device

```csharp
[G9AttrSyncTable("Operation.Pot", LocalName = "Pot")]
public sealed class PotEntity { public Guid Id { get; set; } public Guid SiteId { get; set; } /* … */ }

SQLitePCL.Batteries_V2.Init();                       // the app owns native SQLite (one stack per process)
services.AddG9SyncDataClient(G9SyncGeneratedModel.Model, o => o.AppVersion = appVersion)
    .UseSqlite(o => { o.DatabasePath = dbPath; o.IncarnationMarkerPath = markerPath; o.KeepLostConflicts = true; })
    .UseSignalR((sp, o) => { o.Url = "https://sync.example.com/g9sync"; o.AccessTokenProvider = GetTokenAsync; });
var engine = provider.GetRequiredService<G9CSyncEngine>();
await engine.InitializeAsync();
await engine.SubscribeAsync("site", new G9CSyncParameters().Set("SiteId", siteId));
var result = await engine.Run(new G9CSyncRequest { Priority = G9ESyncPriority.UserInteractive }).Completion;
```

The mirror entities ARE the client model: their declared types, nullability and indexes must match the server
(`contract-design.md`). Device-side protections to switch on from the first build: `device-health.md`.

## The first runs

1. Start the server against a DISPOSABLE copy and read its start log: every table, its columns, `ordered apply` and the
   capture install. A declared column the database lacks stops the start (good: fix the model or migrate first).
2. Sync one device against it with Debug builds (`FailOnTypeMismatch = true`): a type mismatch is a build defect.
3. Write the consumer's end-to-end suite before the second table (`app-e2e.md`).
4. Moving from another engine: `migrate-from-dotmim.md` (shadow first, then per table).

## Decisions to take before the first release

| Decision | Default | Read |
|---|---|---|
| Conflict policy per writable table | `ServerWins`; `ColumnMerge` for tables both sides edit | `contract-design.md` |
| What a revoked row becomes on the device | clean rows deleted, edited rows quarantined | `.agents/skills/g9-syncdata/references/client-sqlite.md` |
| Rows written through the application's own persistence | off (set-based SQL) | `.agents/skills/g9-syncdata/references/server-efcore.md` |
| Capture mode | triggers | `postgresql-setup.md` |
| Snapshot files for large first downloads | off | `.agents/skills/g9-syncdata/references/snapshot-files.md` |
| When syncs run | the app's choice | `scheduling.md` |
| How refusals reach the operator | the app's job — never silent | `refusals.md` |

## Checklist

- [ ] One version pinned on app, server and tests; SignalR client + MessagePack pinned equal.
- [ ] `TokenSigningKey` configured and shared by every instance (`RequireTokenSigningKey = true` in production).
- [ ] Mirror model contract test and upload-order test in the consumer's suite (`app-e2e.md`).
- [ ] Incarnation marker on a no-backup path; damaged-database export wired (`device-health.md`).
- [ ] Refusals visible and actionable (`refusals.md`).
- [ ] Admission limits fit the database pool (`hosting.md`).
