# Server: tables from EF Core and writes through the application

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

## Writes through the application (ADR-0025)

**Row writers.** Uploaded rows of a table are written by application code instead of the store's SQL; everything around the write
(authorisation, validators, transformers, conflict policy, capture, bisection, results) is unchanged:

```csharp
.WriteThroughEfCore<AppDbContext>(ef => ef
    .Entity<Placement>()
    .Entity<Pot>(pot => pot.Convert("Location", wkbHex => WkbToPoint((string?)wkbHex))))   // columns the store writes with SQL casts
```
**Owned and complex columns through EF.** A JSON document column is written to its owned navigation or complex property only with a
converter — `Convert("Counts", json => JsonSerializer.Deserialize<TallyCount>((string)json!, options))` — or is declared
read-only when the server owns it (EF then keeps the entity's own value, e.g. a new owned instance's defaults on insert). Scalar
columns of a complex property split into the table are written directly; columns of an owned type split into the table cannot be
written through EF (exclude them or make them read-only). Each case is checked at server start.

`SaveChangesAsync` runs on a context bound to the push transaction, so the application's SaveChanges logic and interceptors apply to
device writes. Throw `G9CRowRejectedException(code, message)` from that logic to reject one row with your own code; the store isolates
it by bisection. Written rows return to the device as canonical rows. A context with `EnableRetryOnFailure` cannot join the push
transaction — register one without it for G9SyncData. Custom writers implement `IG9RowWriter` (`AddRowWriter<T>()`).

**Commands.** A named intent recorded on the device and executed by the server's own code:

```csharp
.AddCommand("replant", AppJson.Default.Replant, async (context, cmd, ct) =>
{
    await using var bound = await context.OpenDbContextAsync<AppDbContext>(ct);
    await placements.ReplantAsync(bound.Db, cmd.PotId, cmd.TreeId, ct);   // existing service, existing rules, the right order
    await bound.Db.SaveChangesAsync(ct);
    return G9CCommandResult.Ok();                                          // or Rejected("APP-CODE", "…") / Superseded()
}, minVersion: 1, maxVersion: 1)
```
Guarantees: once per command id (a stored outcome is returned for a retry or a resend), device order, before the pushed rows, each
command isolated by a savepoint (a refusal keeps nothing it wrote), canonical rows for everything the command touched or changed.
Handlers must be deterministic with respect to the data they read. Unknown name/version → `G9S-CMD-UNKNOWN`.
