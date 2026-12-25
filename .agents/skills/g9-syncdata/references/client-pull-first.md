# New data before checking (ADR-0102, TypeScript client since 1.6.0)

What a run of the TypeScript engine does after its pull: rows by key, then the comparisons it was asked for. The .NET client still
works as `client-engine.md` says (reverted rows before the pull, a due comparison inside the run); only the SQLite index is shared.

## The order of a run

1. Hello, push. 2. The comparisons that cannot wait. 3. The pull. 4. Waiting rows by key. 5. The comparisons the request named.
6. A second pull, only when step 5 was handed over to a snapshot.

| Reason (`G9ReconcileReason`) | Where |
|---|---|
| `needs-reconcile`, `definition`, `auth`, `epoch`, `resync`, `forced` | step 2, always: rows whose access changed must not wait |
| `interval` (only `ReconcileEvery` passed) | step 2; with `deferDueReconciles: true` not done, the key goes to `result.dueReconciles` |
| `requested` (`reconcileSubscriptions`) | step 5, after the pull, so a digest finds only what a delta cannot say |

- The engine never queues a deferred comparison and never forces one that is long overdue: the host owns the moment.
- `engine.reconcileSubscriptions(keys, {priority, progress, signal})` = a Background run, push off. Pre-empted, it is NOT queued again
  (every other Background run is, ADR-0020): its keys are in `dueReconciles`. What it repaired stays; the next one lists only the rest.
- The request of step 5 is built from subscription records read AFTER the pull: the server reads the cursor in it.
- `result.reconciles` and the run report say which subscriptions were compared and why; event 20020 has it in its first and last line.
- A repair group closes at `reconcileApplyRows` or `reconcileApplyBytes` (4 MiB), at a bucket boundary by the measured bytes per row; a
  group that passes the limit anyway commits what it holds.

## Rows by key (`_fetchWaitingRows`)

`revertRejected` and `refetchRows` only set `server_ver = -1`. The queue is the database (partial index `g9_rows_waiting` on `subs`):
a row leaves it in the commit that writes it, so a cut run repeats at most one commit.

- Through a subscription that is persistent, HAS a cursor, is not Failed / NeedsReconcile / refused at Hello; one the run pulls first.
  Without a cursor the subscription's rows come with its own download.
- Subscriptions the run did not select: none in a UserInteractive run, at most `otherWaitingRows` (500) in the others; a run that
  selects nothing takes at least 500 whatever its priority (ADR-0110). The groups are read by seeks on distinct `subs`, never by a scan:
  100,000 waiting rows of another subscription cost a run under 50 ms.
- At most 2,000 keys a request; a commit at 1,000 rows or 1 MiB, taken at the end of a server page (a page is up to 2,000 small rows).
- A key the server did not return is moved out only after the stream's final chunk arrived.
- `refetchRows` marks a holder NeedsReconcile only when it is ephemeral and no persistent subscription holds the row.
- `result.downloaded` counts these rows; the learned cost of a download does not.

## Server side of it

A reconcile takes each table's digest out of the cache and puts it back as soon as it is finished with (`HeldDigestEntries`), also when
the device is gone: a comparison that is cut every time gets further every time. Ship the server before or with the client.

Tests: `test/pullFirst.test.ts`, `test/interop/pullFirst.test.ts`,
`DigestCacheIntegrationTests.A_digest_a_cut_reconciliation_finished_is_kept_so_a_device_that_is_always_cut_still_ends`.
