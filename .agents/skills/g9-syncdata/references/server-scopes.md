# Server: scopes, provider queries and key sets

## Scopes: templates, provider queries and key sets (ADR-0029, ADR-0030)

> A build of at least 10,000 keys runs `ANALYZE` on the key table when its statistics describe fewer rows than the new set (ADR-0035):
> without statistics a fresh set is estimated at a few hundred rows and each page sorts every remaining key. The service role needs
> ownership of the key tables or `MAINTAIN` (PostgreSQL 17+); otherwise event 7336 is logged and pulls stay correct but slower.

**Two kinds of scope.** A SQL template (`{row}."SiteId" = @SiteId`) is bound per statement as before. A provider scope
(`IG9SyncScopeProvider`, e.g. an EF Core query) yields a key query that is embedded as
`EXISTS (SELECT 1 FROM (<keys>) AS g9s(g9k) WHERE g9s.g9k = t.key)` for row checks (deltas, fetches, push authorisation) — the
row reference sits outside the provider's SQL, and the provider's parameters are renamed `p_f_<name>` in one regex pass that
never touches declared parameters (`G9CPostgresSyncStore.Scopes.cs`). A resolved subscription builds each provider fragment
once per request.

**Why key sets.** Measured on a 1.28 M-pot copy of a production (LES-0021, LES-0022):

| Shape of a 2,000-row page | Large farm (144 k) | Small farm (560) |
|---|---|---|
| provider `EXISTS` inside `coalesce` (the v1 wrapper) | 2.4 s **per page** (whole key set rebuilt each time) | — |
| provider `EXISTS`, bare | 14 ms first page, **724 ms** middle page | fast |
| SQL template inside `coalesce` | fast | **182 ms per page** (whole primary key scanned) |
| key set (built once) | ~0.3 s build + ~7 ms per page | ~4 ms build + ~4 ms per page |

**Objects** (UNLOGGED, created with the capture objects): `g9sync.key_sets (set_id, table_id, identity, build_snapshot,
row_count, build_ms, created_at, last_used_at)` and one `g9sync."<schema>__<table>_keys" (set_id, key)` per synced table.

**Build** (`AcquireKeySetAsync`): a READ COMMITTED transaction takes `pg_advisory_xact_lock(identity)`; an existing set with the
same identity is reused, otherwise ONE statement inserts the registry row with `pg_current_snapshot()` and
`SELECT DISTINCT` keys of the scope. Identity = SHA-256(table, key type, part snapshot, key SQL, bound values; templates also the
subscription key and auth hash). Template keys come from `SELECT t.key FROM base t WHERE (template)` — bare, so the planner can
join from the scope's side.

**Pages** (`ReadKeySetPageAsync`):

```sql
SELECT s.key,
       (t.key IS NOT NULL AND coalesce((when), false)
        AND (k.xid IS NULL OR pg_visible_in_snapshot(k.xid, @build))) AS visible,
       t.key, coalesce(k.ver, 0), <columns>
FROM (SELECT key FROM <table>_keys WHERE set_id = @set AND key > @after ORDER BY key LIMIT @page) AS s
LEFT JOIN base t ON t.key = s.key
LEFT JOIN tracking k ON k.key = t.key
ORDER BY s.key
```
Keys are chosen first, so the statement is bounded by the page size whatever the statistics say. Only visible rows are sent;
the page end is `keys read < page` and the continuation is the last key READ. The `@build` check leaves out rows changed after
the build — invisible to the part's snapshot as well, so the next delta delivers them and evaluates the scope live.

**Lifecycle.** A short page first checks the set still exists; if not (swept, released by another reader sharing it, lost in a
crash) it is rebuilt and the page re-read from the same key. The set is released after the last page is handed over. Idle sets
(`KeySets.IdleTimeout`, 15 min) are swept by the maintenance loop and, at most once a minute, by builders; last use is stamped at
most every `KeySets.TouchInterval` (30 s). Metrics `g9sync.keyset.builds|reuses|rebuilds|released|swept|build_rows|build_duration`;
log events 7330–7334 (7331 warns above `KeySets.WarnRows`).

**Tombstone horizon.** Cleanup deletes deleted tracking rows older than `TombstoneRetention` and records the newest removed
xid in `g9sync.tables.max_removed_xid` (M). A client snapshot S is still usable only if every purged tombstone is visible
in it: M is visible in S, and no xid in S's in-progress list that is ≤ M has committed since (`pg_snapshot_xip` +
`pg_xact_status`). Otherwise the subscription gets `ResyncRequired`. Never compare `pg_snapshot_xmin(S)` with M: xids are
cluster-wide, so one long transaction anywhere on the server pins the xmin of every new snapshot, and every client would
reconcile forever (2026-09-16 log entry).
