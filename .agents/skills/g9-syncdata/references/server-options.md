# Server: digest cache, upload hooks, options

## Digest cache (ADR-0024)

```csharp
builder.Services.AddG9SyncDataServer(model, options)
    .UsePostgreSql(dataSource)
    .UseDigestCache(cache =>
    {
        cache.MaxBytes = 256L * 1024 * 1024;       // LRU ceiling
        cache.MaxAge = TimeSpan.FromHours(6);      // idle entries dropped
        cache.MaxIncrementalKeys = 20_000;         // beyond this many changed keys, derive instead
    });
```
Reconciliations of a view (a subscription include for one set of parameter and auth values) are served from memory once the
store has proven the cached entry exact at the reconciliation's snapshot; otherwise they are derived exactly as without the cache.
Enabling, disabling, restarting or evicting never changes a result, only its cost. A view is cacheable when every table its scope
reads is synced (tracked) — so sync the parent tables a scope joins through — and it has no computed columns in its hash. A
scope that reads other tables inside a **function** must be listed in `G9CPostgresSyncOptions.DigestCacheExcludedSubscriptions`.

**Why a view was derived** (1.5.40): event 21004 ("Reconciled …") ends with `digest sources:` - per table `cache`, or `miss (cache
started N min ago)` (never held since the process started: a restart, or the view's first reconcile), `expired (idle N min)`,
`evicted`, `in_use`, `dependency:<table>`, `too_many_changes`, `epoch`, `horizon`, `excluded`, `computed_columns`,
`untracked_dependency (<why>)`, `off`. The metric `g9sync.digest_cache.derivations{reason}` keeps the bare tag.

**What the cache can and cannot save** (LES-0110): the dependency proof is TABLE-wide - any change to any row of a table the scope
joins through, anywhere, since the entry re-derives the view. A per-site scope that joins a busy shared table (farm → block → pot →
placement) is therefore derived about once a day whatever the cache's size or lifetime; only the scope query's own cost helps there.
`MaxAge` is an IDLE bound: set it above the longest `ReconcileEvery` of a cacheable subscription, or a view reconciled by one device
on that schedule always meets an expired entry. Size `MaxBytes` at ~48 bytes per GUID key (40 per integer key) of the views you
want kept.

## Upload pipeline hooks (scoped services)

| Hook | Runs | Can |
|---|---|---|
| `IG9UploadValidator` | after staging, before apply | reject rows with a code and message |
| `IG9UploadTransformer` | after validation | rewrite staged values (the changed row returns to the device as canonical) |
| `IG9DeleteHandler` | for delete rows | turn a delete into a soft delete or reject it |
| `IG9ConflictResolver` | for `Custom` policy conflicts | pick or merge |
| `IG9PostCommitHandler` | in-process, right after the push transaction committed | best-effort notifications: metrics, caches, UI hints. A throw is logged, a replayed batch skips it, a crash loses it |
| `IG9EffectHandler` | recorded IN the push transaction, delivered by a worker with retry | work that must not be lost: workflow transitions, projections, external calls. At-least-once, so make it idempotent on `EffectId` (ADR-0052) |

## Server options (`G9CSyncServerOptions`)

| Option | Default | Notes |
|---|---|---|
| `TokenSigningKey` | random per process | **set it** (≥ 32 bytes) with more than one instance, or pulls cannot resume elsewhere |
| `TokenLifetime` | 2 h | pull token validity |
| `PageRows` | 2000 | rows per pull chunk |
| `MaxPushRows` / `MaxPushBytes` | 50 000 / 128 MiB | per push; announced in Hello, devices batch to them and reject a single row larger than the byte limit locally (`G9S-REJ-TOO-LARGE`, ADR-0037) |
| `MaxRejectionsPerPush` | 50 | above it the push fails as a whole (`G9S-REJ-TOO-MANY`) |
| `MaxFetchKeys` | 10 000 | per reconcile fetch; announced in Hello (`MaxFetchKeys`), devices cap `FetchKeysPerRequest` to it |
| `ReconcileHandOverRatio` | 0.3 | a reconcile whose estimated differing rows reach this share of the rows is handed over to a snapshot; 0 = off (ADR-0083) |
| `ReconcileHandOverRows` | 0 (off) | ... or reach this many rows |
| `ReconcileHandOverMinRows` | 2 000 | never hand over fewer differing rows (a key repair is cheaper) - a resync too |
| `StreamHeartbeatInterval` | 15 s | heartbeat chunks on Reconcile and FetchRows while the next is not ready; zero = off |
| `TombstoneRetention` | 30 days | clients offline longer reconcile |
| `CleanupInterval` | 6 h | tombstone purge timer |
| `EnableChangeNotifications` | true | LISTEN for committed changes (drives pokes) |
| `InitializeOnStartup` | true | install/verify capture at host start; a failure stops the host |

## Further server options

| Option (`G9CSyncServerOptions`) | Default | Meaning |
|---|---|---|
| `PreviousTokenSigningKeys` | empty | accepted for verification, never used to sign - rotate without discarding pulls in flight (ADR-0064) |
| `RequireTokenSigningKey` | false | refuse to start without a key. Set it in production |
| `MaxConcurrentPulls` / `MaxConcurrentPushes` / `MaxConcurrentPlans` | 48 / 32 / 16 | admission control; pull, reconcile and row fetch share the pull slots, Hello and PlanPull the plan slots (ADR-0062, LES-0074). Keep their sum + 4 below the pool size - the store warns at startup otherwise |
| `PlanParallelism` | 4 | parts of one plan counted at once, each extra on a free `MaxConcurrentPlans` slot while more than half are free (ADR-0106); 1 = in turn |
| `AdmissionWait` | 5 s | how long a request waits for a slot before `G9S-SRV-BUSY` |

- A push authorises the caller and takes its slot BEFORE it buffers the upload.
- Hello reports `TypeMismatchColumns` per table (ADR-0061).
- Effect outbox operations on `G9CSyncServerEngine`: `GetEffectQueueStatusAsync`, `GetFailedEffectsAsync`,
  `RequeueFailedEffectsAsync` (ADR-0065). Metrics `g9sync.server.effects.pending`, `.failed`, `.deliveries`, and
  `g9sync.server.refused`.
- `g9sync.install.library_version` records the real assembly version and is updated on every initialise (it said `0.1.0` for ever).
- Events: 21006 type mismatch (Debug), 21007 ephemeral signing key, 21008 configured key, 21009 busy, 21013 effects requeued,
  21014 effect delivery is waiting for a store whose initialisation failed (Warning; delivery starts only once the store is
  initialised, like change listening and cleanup), 21025 effects have failed for good (Error, once per dispatch pass while any remain), 21026 the queue status could not be read.
