# Server model: tables, subscriptions, authorisation, conflicts

The server model is declared once in code, validated at `Build()` and again against the live database at boot. A bad
model stops the server; it never reaches a device (P-07). Source: `src/G9SyncData.Server/Model`.

## Contents
- Registration
- Tables
- Subscriptions
- Authorisation
- Conflict rules (ADR-0031)
- Tables from an EF Core model (`G9SyncData.Server.EfCore`)

## Registration

```csharp
services.AddG9SyncDataServer(model => { /* tables, subscriptions */ }, options => { /* G9CSyncServerOptions */ })
    .UsePostgreSql(dataSource)          // the store
    .UseSignalR()                       // the transport (G9SyncData.Server.SignalR)
    .UseAuthContextProvider<MyAuth>()   // optional; default reads the user id from claims
    .AddValidator<MyValidator>()        // optional pipeline hooks (scoped)
    .AddConnectGate<MinimumVersionGate>();
```
`AddG9SyncDataServer` registers the model, the engine, the change notifier and a hosted service that initialises the
store, listens for committed changes and purges old tombstones.

## Tables

```csharp
model.Table("Operation", "Pot", t => t
    .Key("Id")                                                  // single column: Guid (default), String, Int32, Int64
    .Column("Code", G9ESyncColumnType.String, nullable: false)
    .Column("Location", G9ESyncColumnType.String, configure: c => c
        .ReadAs("ST_AsText({row}.\"Location\")")                // read expression
        .WriteAs("ST_GeomFromText({value})"))                   // write expression
    .Column("CreatedBy", G9ESyncColumnType.String, configure: c => c.ReadOnly())
    .Computed("CanEdit", G9ESyncColumnType.Boolean, "{row}.\"OwnerId\" = @UserId")   // folded into reconcile hashes
    .Direction(G9ESyncDirection.Bidirectional)                  // DownloadOnly: no client capture at all
    .Conflicts(G9EConflictPolicy.ColumnMerge)
    .OrderedApply(true)                                         // force device order, strictly one row after another (no runs, ADR-0079)
    .WriteRule("{row}.\"IsLocked\" = false"));                  // must hold before and after an uploaded change
```
- **Register parents before children**: uploads apply tables in registration order.
- **Directions.** `Bidirectional` (default); `DownloadOnly` — no device capture, uploads refused; `UploadOnly` — the device writes, the
  server never sends: no download, reconciliation, canonical rows or pokes, and `FetchRows` is refused. Uploaded rows stay on the device
  until the app calls `engine.ForgetUploadedRowsAsync(table, keys?)` (ADR-0037).
- At most 62 physical columns (the change mask is 64 bits, one bit reserved).
- Logical name = `schema.table`; the client refers to tables by it.

### Conflict policies

| Policy | When the server changed the row after the client's base version |
|---|---|
| `ServerWins` (default) | client change dropped, conflict reported, canonical row returned |
| `ClientWins` | client's changed columns applied |
| `ColumnMerge` | client's changed columns the server did **not** change are applied; overlapping ones keep the server value. Tracks per-column versions |
| `LastWriterWins` | newer of client edit time (server-clock corrected) and server change time |
| `Custom` | a registered `IG9ConflictResolver` decides |

## Subscriptions

```csharp
model.Subscription("site-pots", s => s
    .Parameter("SiteId", G9ESyncColumnType.Guid)                   // client-supplied, @SiteId in SQL
    .ServerParameter("AllowedUnits", G9ESyncColumnType.Guid, isList: true)   // from the auth context, never from the client
    .Include("Operation.Pot",
        scopeSql: "{row}.\"SiteId\" = @SiteId AND {row}.\"UnitId\" = ANY(@AllowedUnits)",
        whenSql: "NOT {row}.\"IsDeleted\"",
        allowUpload: true)
    .DependsOn("sites")                                            // parameterless, synced first
    .MoveOut(G9EMoveOutPolicy.Delete)
    .ReconcileEvery(TimeSpan.FromHours(24)));

model.Subscription("sampling-detail", s => s
    .Parameter("SamplingId", G9ESyncColumnType.Guid)
    .Include("Operation.SamplingItem", "{row}.\"SamplingId\" = @SamplingId")
    .Ephemeral(TimeSpan.FromDays(7))                                // per-item, garbage-collected on the device
    .Heavy());                                                      // never started by background runs
```
- **Scope SQL** says which rows belong; **When SQL** filters by row state. A changed row inside the scope that fails
  *When* is delivered as a **move-out**, so the device drops it. A row that leaves the *scope* (e.g. moved to another
  site) is invisible to a delta and is repaired by reconciliation — keep volatile predicates in *When*.
- ⛔ **A When filter reads only SYNCED columns of its row** (`{row}."Col"`; the store refuses the model at startup otherwise,
  1.5.19). Changes are captured per synced column, so a row whose filter column is not synced never gets a new version when
  that column changes: the delta never re-evaluates it and it never moves out. Sync the column even if the client ignores it.
- Parameter types: Boolean, Int32, Int64, String, Guid; lists with `isList: true`. Names starting with `g9` are reserved.
- Declared `@Name` tokens are renamed per subscription when bound, so two subscriptions with the same parameter can
  share one statement; undeclared `@x` fails boot validation.
- **Definition hash**: any change to parameters, includes, SQL, computed columns or move-out policy changes the hash;
  clients holding the old hash reconcile automatically.

### Visibility as a query (scope providers, ADR-0029)

An include can take its membership from an `IG9SyncScopeProvider` instead of a SQL string. The provider returns, per request,
a SELECT of the table's keys; the store embeds it in its own statements and never runs it separately, so membership is read in
the same snapshot as the rows it gates. `G9SyncData.Server.EfCore` provides one over the application's `DbContext`:

```csharp
model.Subscription("farm-pots", s => s
    .Parameter("FarmId", G9ESyncColumnType.Guid)
    .ServerParameter("PermissionStamp", G9ESyncColumnType.String)          // see the rule below
    .IncludeQuery<AppDbContext, Pot>("Operation.Pot", (db, scope) =>
    {
        var farm = scope.Get<Guid>("FarmId");
        var user = scope.Auth.UserId;
        return db.Pots.Where(p => p.Ridge.Block.Field.FarmId == farm
                                  && db.UserFarms.Any(u => u.FarmId == farm && u.UserId == user));
    },
    whenSql: "NOT {row}.\"IsDeleted\"",
    version: "1"));                                                          // bump when the query's MEANING changes
```
- **The application's EF filters apply** — global and named query filters, converters, navigations. Opt out per query with
  `IgnoreQueryFilters()` / `IgnoreQueryFilters(["name"])` when a filter depends on an HTTP request the sync call does not have
  (the reference server's state-machine filter reads the current user from `IHttpContextAccessor`).
- **The DbContext** comes from `IDbContextFactory<TContext>` when registered, otherwise from a fresh DI scope. It is only used to
  translate; `CreateDbCommand()` never opens a connection.
- ⚠ **Permissions read only inside the query tell no device to look again.** Surface them as a server parameter (a permission
  stamp is enough): a changed value changes the auth hash and every affected device reconciles, dropping exactly what it lost.
  Pinned by `Revoking_a_membership_removes_exactly_the_revoked_rows_once_the_permission_stamp_changes`.
- **Row state stays in `whenSql`.** A changed row failing *when* is sent as a delete by the next delta; a row leaving the query
  is only noticed by reconciliation.
- **Uploads are authorised by the same query**, before and after the change, inside the push transaction.
- **Startup probe** (`G9CPostgresSyncOptions.ValidateScopeProviders`, on by default): each provider is built with typed sample
  values and again with every value null, and both are EXPLAINed. A query over the wrong entity, an untranslatable query, a
  missing table or a key-type mismatch stops the server with `G9S-MODEL-INVALID`. A query must therefore tolerate null
  parameters — which it must anyway, because a missing server parameter binds null at run time.
- **Version**: a delegate cannot be compared across deployments, so the fingerprint carries `version`; bump it when the query's
  meaning changes and devices reconcile once.
- A consumer without EF implements `IG9SyncScopeProvider` directly with SQL; parameters are renamed per statement, so any name is safe.

## Authorisation

- The endpoint authenticates (`MapG9SyncHub().RequireAuthorization()`).
- `IG9SyncAuthContextProvider.ResolveAsync(caller)` turns the caller into a `G9CSyncAuthContext`: user id,
  `ServerParameters` (values for `ServerParameter` declarations) and an optional `SubscriptionFilter`. Called on every
  operation — cache inside if expensive.
- **Auth hash**: a hash of the server parameter values is stored with each client cursor. When a user's permissions
  change, the hash changes and the client reconciles — no app-level permission stamps.
- Pushes are authorised against the client's subscription scopes before and after the change, plus `WriteRule` — scope
  providers included.
- `IG9SyncConnectGate` runs at Hello first; return an error such as `G9S-VER-UPGRADE` to refuse old apps. The connection's headers and
  query values are in `caller.Items` (1.9.0, ADR-0114).

## Conflict rules (ADR-0031)

```csharp
.Table("Operation", "Pot", t => t
    .Key("Id") /* … */
    .Conflicts(G9EConflictPolicy.ServerWins)                                   // for conflicts no rule matches
    .OnConflict(rules => rules
        .WhenAsync("site-closed", async (c, ct) => await IsClosedAsync(c.Connection, c.Client("SiteId"), ct))
            .Reject("APP-SITE-CLOSED", "The site was closed while you were offline.")
        .When("gone", c => c.ServerDeleted && !c.ClientDeletes).Reject("APP-GONE")
        .When("status-only-newer", c => c.ChangedOnly("Status") && c.ClientIsNewer).TakeClient()
        .When("device-owns-note", c => c.Overlapping.Contains("Note")).ApplyColumns("Note")
        .When("disjoint", c => c.Disjoint).MergeColumns()))
```
- Rules run only for CONFLICTS: uploads of rows the server changed since the device's base version. First match wins.
- Facts: `ClientChanged`, `ServerChanged` (null when unknown), `Overlapping`, `Disjoint`, `ChangedOnly(...)`, `ServerDeleted`,
  `ClientDeletes`, `ClientEditedUtc`/`ServerChangedUtc`/`ClientIsNewer`, `Client(col)`/`Server(col)`, `Auth`, `Connection`/`Transaction`,
  `Services`.
- Actions: `TakeServer`, `TakeClient`, `MergeColumns`, `ApplyColumns(...)`, `Reject(code, message)`, `Decide((c, ct) => outcome)`.
- A table with rules tracks per-column versions. Rules cannot be combined with `G9EConflictPolicy.Custom`.

## Tables from an EF Core model (`G9SyncData.Server.EfCore`)

```csharp
// Deferred: the model is built at host start from the application's OWN context registration (never construct a context
// by hand for this - EF caches one model per context type, so a differently configured context would replace the app's model).
builder.Services.AddG9SyncDataServer((services, model) => model.FromEfCore<AppDbContext>(services, ef =>
{
    ef.DefaultDirection = G9ESyncDirection.Bidirectional;
    ef.Entity<AttributeDefinition>(e => e.Direction(G9ESyncDirection.DownloadOnly));
    ef.Entity<EntityAttributeValue>(e => e
        .Exclude("Buid", "SerialNumber")                       // CLR member path or column name
        .Property("AttachmentCount", p => p.ReadOnly()));      // server-owned JSON document
    ef.Entity<TaskType>(e => e                                 // a column the EF model does not have (2026-11-08)
        .Computed("AssigneeRoleIds", G9ESyncColumnType.String,
            "(SELECT array_agg(r.\"RoleId\")::text FROM \"Tasks\".\"TaskTypeAssigneeRole\" r WHERE r.\"TaskTypeId\" = {row}.\"Id\")"));
}).Subscription(/* … */));
```
**A computed column on an EF table** (`G9CEfCoreEntityBuilder.Computed`, 2026-11-08): the EF twin of `G9CSyncTableBuilder.Computed`
— read on every pull, never uploaded, folded into the reconciliation hash. The way to carry what lives in ANOTHER table, e.g. a
junction with a composite key that cannot be synced itself (ADR-0006): a change there is not a change of this row, so it reaches
devices with the subscription's reconcile. A name already in the table is refused at start. Tests:
`EfCoreModelExtractorTests.A_computed_column_*`.

**Conflict rules on an EF table** (`G9CEfCoreEntityBuilder.OnConflict`, 1.5.18, 2026-11-09): the EF twin of
`G9CSyncTableBuilder.OnConflict` above — the same builder, the same facts and actions, several calls appended in order. The case it
was added for: a column BOTH sides append to (the reference app's «seen by» `Views` list of a task or a note). An `IG9UploadTransformer`
merges the stored value into the staged one — transformers run BEFORE the conflict check (`ApplyStagedAsync`, step 3 then 4) — and
`OnConflict(r => r.When("views-only", c => c.Overlapping.All(col => col == "Views")).TakeClient())` takes the merged row whole when
that column is the only overlap; every other conflict falls back to the entity's `Conflicts(...)`. Without the rule the overlap was
`G9S-CON-COLUMNS`, kept on the device as a refused change for something nobody edited. Test:
`EfCoreModelExtractorTests.Conflict_rules_of_an_ef_entity_reach_its_table`.

Everything the EF model knows is READ, not restated: schema, table, key, column names, provider types (value converters win over
CLR types), nullability, store-generated columns (read-only), spatial columns (text on the wire, `::geometry` on write) and indexes.
Problems are collected and reported together at server start (`G9S-MODEL-INVALID`).

**Owned types and complex properties** (LES-0034) — their columns live in the owner's row too:

| Mapping | Sync columns |
|---|---|
| `OwnsOne(...).ToJson()` / `OwnsMany(...).ToJson()` / `ComplexProperty(...).ToJson()` | ONE `String` column named after the container column, read as `{row}."Col"::text`, written as `{value}::jsonb` (the column's store type) |
| owned type or complex property split into the owner's table | its scalar columns (`Audit_By`, `Dimensions_Width`), recursively |
| owned type in a table of its own | none: it is a different table |

Nullability comes from the relational table, so an optional owned type's columns are nullable even for non-nullable properties.
`Exclude`/`Property` accept the member path (`Counts`, `Dimensions.Width`) or the column name.

**An allow-list: `OnlyColumns("Title", "SiteId", …)`** (1.5.19) — only the listed columns (and the key) are synced; a column the
entity gains later is NOT, which is the point for a download-only table that holds data a device must never receive. Member paths
or column names; `Exclude` still applies on top. Remember the When rule above: a filter's column must be in the list.
