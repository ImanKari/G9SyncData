# Observability and the server-side change feed

What operators and server code can watch: metrics, traces, logs, run reports, and the change stream for server-side consumers.

## Observability (ADR-0019)

| Side | Source / meter | Instruments and activities |
|---|---|---|
| Client | `G9SyncData.Client` (`G9CSyncClientTelemetry`) | counters `g9sync.client.runs` (outcome, priority), `g9sync.client.rows.pushed`, `…rows.downloaded`, `…rows.applied`, `g9sync.client.rejections`, `g9sync.client.conflicts`; histogram `g9sync.client.run.duration` (ms); activity `G9Sync.Run` (run id, priority, outcome, counts, error code) |
| Server | `G9SyncData.Server` (`G9CSyncServerTelemetry`) | counters `g9sync.server.hellos`, `…pull.plans`, `…pull.planned_rows`, `…pull.rows`, `…pushes` (already_applied), `…push.rows` (result), `…reconciles`, `…reconcile.mismatched_buckets`; histogram `g9sync.server.push.duration` (ms); activities `G9Sync.PlanPull`, `G9Sync.Push` |

```csharp
builder.Services.AddOpenTelemetry()
    .WithTracing(t => t.AddSource(G9CSyncServerTelemetry.Name).AddSource("Microsoft.AspNetCore.SignalR.Server"))
    .WithMetrics(m => m.AddMeter(G9CSyncServerTelemetry.Name));
```
Structured logs (`[LoggerMessage]`, event id ranges in `working.md`) and the client's persisted run reports
(`GetHealthAsync().RecentRuns`, with per-phase milliseconds) complete the picture. The server's push line (21003, 1.5.22) splits
each push's time into authorisation, waiting for a push slot, receiving, applying and the post-commit handlers - a push costs the
same at 59 rows and at 954 when its time is fixed overhead, and only the split says which.

## Server-side change feed (ADR-0018, plan D-15)

Server code that must follow a synced table — a map cache, a search index, a projection — reads the same exact change
stream devices get, without subscriptions and without touching capture internals:

```csharp
var feed = services.GetRequiredService<IG9SyncServerChangeFeed>();   // registered by AddG9SyncDataServer
var cursor = await store.LoadCursorAsync() ?? await feed.GetCurrentCursorAsync();   // first run: rebuild from the table, then follow
while (true)
{
    var page = await feed.ReadAsync("Operation.Pot", cursor, limit: 1000);
    foreach (var change in page.Changes) Apply(change);   // Key, Version, Deleted, ChangedColumns, OriginClient, ChangedAtUtc
    cursor = page.NextCursor;
    await store.SaveCursorAsync(cursor);                  // only after the page was processed
    if (!page.HasMore) break;
}
```
Cursors are stateless strings; store one per consumer and table. `G9S-RSY-HORIZON` or `G9S-RSY-EPOCH` means rebuild from
the table and start again from `GetCurrentCursorAsync()`. The notifier (`G9CSyncChangeNotifier.TablesChanged`) says when
to read.

## Change feed in PostgreSQL (ADR-0018)

`ReadChangesAsync` (`.ChangeFeed.cs`) serves `IG9SyncServerChangeFeed` with the delta visibility rule on the tracking
table alone — no scope, no base-table join:

```sql
SELECT key_text, k.ver, k.deleted, k.last_mask, k.origin_client, k.changed_at
FROM tracking k
WHERE k.xid >= pg_snapshot_xmin(@prev) AND NOT pg_visible_in_snapshot(k.xid, @prev)
  AND pg_visible_in_snapshot(k.xid, @page) [AND k.key > @after]
ORDER BY k.key LIMIT @limit
```
`last_mask` maps to changed column names (physical column order); `-1` (inserts, deletes) maps to null.
