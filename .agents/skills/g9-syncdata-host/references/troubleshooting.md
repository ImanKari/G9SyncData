# Troubleshooting: symptom → cause → fix

Look the symptom up, then read the reference named. A claim about the engine comes from its source and its logs, never a
guess. Codes: `.agents/skills/g9-syncdata/references/error-codes.md`.

## Uploads

| Symptom | Cause | Fix |
|---|---|---|
| "The upload goes row by row" / a push takes the same ~seconds at 50 and 950 rows | it does not: a push is set-based; a constant time is round trips and fixed overhead | read event 21003's split; fewer, larger pushes; a per-row path is a library defect (LES-0093) |
| Thousands of rows parked: `G9S-REJ-LEAVES-SCOPE` then 23503 | parents written before the rows that put them in scope, parted by a batch boundary | write the scope-giver beside each row; `ResequencePendingAsync`; the run's second round cures a single boundary (`contract-design.md`) |
| A pending count that never clears | a row in a table the device may not upload, or refused rows hidden by the count | show refusals (`refusals.md`); Hello clears pending rows of download-only tables |
| The first sync of a new database downloads tables a second time (a reconcile right after the download) | the app calls `RefetchRowsAsync`/`refetchRows` after the download, e.g. a "served columns changed" check that treats a new database as stale; the library's own first sync is one plan and one pull | skip the refetch on a database created after the server change (`device-health.md`). `AdoptExistingRows` on an empty database costs one reconcile per subscription, not a second download (LES-0100) |
| Every push of a device fails, forever | one row's value the frame cannot carry (an empty GUID text) on an old library, or a server hook that throws | `G9S-REJ-MALFORMED` on current versions — fix the writer; hooks reject rows, never throw |
| `23505` on a partial unique index, then accepted on retry | an ordered table written out of device order | registration order + ordered apply; never two claims on one value in a push |
| A refused change re-sent and refused on every sync | the app re-arms a code that needs a person (`OUTSIDE-SCOPE`, a kept conflict) | re-arm only permission refusals on subscription change and every code once per app version (`refusals.md`) |
| Conflicts on rows the device already uploaded | a resend (restored copy, second device, an import) on a server below 1.5.14 | upgrade the server (identical values are no change, ADR-0077) |

## Downloads and data

| Symptom | Cause | Fix |
|---|---|---|
| One column always stale on devices | the column's declared type differs from the server's: dropped from negotiation both ways | declare the database type; `FailOnTypeMismatch` in Debug (`contract-design.md`) |
| `NOT NULL constraint failed: T.C` after an upgrade, the whole pull rolled back | an undeclared NOT NULL column created by an older engine | declare it on the mirror entity |
| A forced or scheduled reconciliation of a large subscription takes minutes, the bar stuck in Reconciling | below 1.5.25: a difference under 100k rows was repaired key by key (per-row statements over the bridge), and a long server query could trip the idle watchdog | 1.5.25 on BOTH sides: the server hands a large difference over to a snapshot (`ReconcileHandOverRatio`), heartbeats keep the stream alive; show `ReconcileStep` as the sub-label |
| Downloads apply slowly with triggers on; `GetForeignTriggersAsync` / `getForeignTriggers` names `g9_{Table}_*`, or a subscription fails every run with `G9S-SUB-UNKNOWN` | a table or subscription left the model and its triggers and records stayed: triggers of no model table are foreign | `RetireOutsideModelAsync` / `retireOutsideModel` on the device, `RetireTablesOutsideModelAsync` on the server (`upgrade.md` "Removing a table") |
| After a reconciliation hands over, the bar sits at 99 % for minutes, no 20123 in the log | below 1.5.26 with a merge column (`G9CSyncMerge`): its base trigger counted as an app trigger, so the sweep moved rows out one at a time and triggers stayed on | 1.5.26; show `ApplyStep == MovingOut` with its counts; a device synced against another environment now hands over at once (event 20028) |
| A reconcile's Listing takes ~20 s with `link: slow (no-answer)`, the same call again well under a second | not a lost request: the device waits for the first page while the server digests every table (a cold digest cache or database), waits for a pull slot, or the network is slow | 1.5.31 on both sides: the device's 20020 (TypeScript) / 20033 (.NET) line and the server's 21004 split it into start, digests (how many from the digest cache), listing and "network and waiting"; enable `UseDigestCache` on the server. A per-site (ephemeral) subscription's digest no longer scans the whole table on the phone |
| On a weak link the bar freezes, then "network problem" | below 1.5.27 the progress had no word for a slow answer or a silent retry | show `link` (`slow`; `retrying` attempt / maxAttempts, `retryInMs`); classify a failure with `error.timedOut`, never the message |
| A slow first download on some devices only | a trigger the library does not own turned the fast path off | `G9CApplyReport.Diagnostics.ForeignTriggers` names it; retire it (`device-health.md`) |
| Rows the user should no longer see stay | a permission read only inside a scope query (no auth-hash change), or adopted rows nobody claims | a server parameter (permission stamp); `ReleaseUnclaimedRowsAsync` |
| A When filter never moves rows out | it reads a column that is not synced | sync the column or change the filter (refused at start since 1.5.19) |
| A restored server copy serves fewer rows than it holds | captured xids from the source cluster | restart the server after the restore; on an old copy: `hosting.md` "Restored and copied databases" |
| A device stuck at a fixed percentage with no error | a proxy that never answers, on a version without call limits | current versions end every call and stream by a limit (`hosting.md`) |
| A dropped connection on every large page over LongPolling | a page larger than the link carries before the disconnect timeout | `MaxPageBytes` (1 MiB default) |
| Office edits reach devices only at the next timer | pokes off, a closed hub, or groups lost after an automatic reconnect | `EnablePokes`; one silent refresh reconnects; current transports rejoin on reconnect (`scheduling.md`) |

## The server

| Symptom | Cause | Fix |
|---|---|---|
| The server does not start: "column 'X' does not exist" | a declared column the database lacks | run the migration first, or fix the model |
| "Capture objects for … are missing or out of date" | capture changed and the server may not install | grant install rights or apply `GenerateInstallScriptAsync` |
| `42703` in a `g9sync` trigger on every UPDATE of a table | a migration dropped or renamed a synced column; capture is rebuilt only at start | restart the sync server |
| `G9S-SRV-BUSY` under load, or pool timeouts | admission limits above the pool, or a reconnect storm | fit the limits to the pool (`hosting.md`) |
| Instances refuse each other's pull tokens; pulls restart after deploys | no shared `TokenSigningKey` | configure one; `RequireTokenSigningKey`. From 1.5.41 a device replans once in the run (event 20037) instead of failing it |
| WAL mode does not start: `Replication slot … belongs to database …` / `uses the output plugin …` | the slot name is taken in the cluster | a `Wal.SlotName` per database |
| WAL disk growing | a stalled replication slot | `postgresql-operations.md` runbook |

## The device

| Symptom | Cause | Fix |
|---|---|---|
| Edits marked sent that the server never got, after a phone migration | a copied database shares the push history | `IncarnationMarkerPath` on a no-backup path |
| A UI write lost with "database is locked" during a sync | the app's busy timeout shorter than an apply slice | `busy_timeout` 30 s on the app's connections |
| `G9S-LOCAL-CORRUPT` | a damaged file | export pending changes, never delete it (`device-health.md`) |
| A crash page for a sync nobody waited for | an unobserved faulted connect on an old version | upgrade (LES-0082) |
