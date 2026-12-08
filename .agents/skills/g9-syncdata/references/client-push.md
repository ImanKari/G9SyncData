# Client store: push batching

## Push batching (`G9CSqliteSyncStore.Push.cs`)

- Dirty, non-rejected rows of uploadable tables, ordered by `local_seq`, up to the batch's row limit AND byte budget
  (`BuildPushBatchAsync(tables, maxRows, maxBytes)`): each row's encoded size is estimated, the batch is the longest prefix that fits
  (`Truncated` when rows remain), and a row larger than the whole budget gets `rejected = 1` and a `G9S-REJ-TOO-LARGE` rejection
  (`RejectedLocally`) instead of blocking the rows behind it (ADR-0037). A merge column's base counts in the row's size; the bases ride
  in an `Upsert` section after the table's rows and are settled with the answer (ADR-0082, `server-merge.md`).
- Local mask bits (model column order) are remapped to the negotiated column order; read-only and computed columns are
  never uploaded.
- The first build of a batch stores `inflight_batch_id` / `inflight_max_seq`; rebuilding before the acknowledgement reuses
  the id and the sequence bound, so a retry is recognised server-side. When nothing is left under the bound (resolved, or
  moved past it by `ResequencePendingAsync`), the batch is forgotten and the next one is built in the same call (1.5.23).
- `ResequencePendingAsync((localTable, key)[])` (1.5.22, ADR-0080): new `local_seq` values for these pending rows in exactly
  this order, after everything queued, in one transaction - rows of the batch in flight included since 1.5.23.
- The acknowledgement clears `dirty` only for rows with `local_seq <= MaxSequence`; a row edited meanwhile stays dirty.
  Rejections set `rejected = 1` (until the row is edited again, `RetryRejectedAsync` or `RevertRejectedAsync`). Canonical rows from
  the server are applied - except, in a REPLAYED answer (`AlreadyApplied`), a section encoded under an older negotiation (1.5.34,
  ADR-0092): its rows get `server_ver = -1` (clean) and this run fetches them by key; event 20129. A lost conflict on such a row is
  kept with all its lost columns and no server values. A rejection-cap result (ADR-0078) goes through the same method: it names refusals only, so they are
  parked and every other row of the batch stays pending for the next batch.
- `RetryRejectedRowsAsync((tableId, key)[])` (1.5.22, ADR-0080): clears exactly these rejections - by SERVER table id, as a push
  result names them - in one transaction, keeping each row's `local_seq` (the engine's second push round sends them at the head of
  the queue). A row no longer rejected is skipped and not counted.
- `KeepLostConflicts` (1.5.6, LES-0072): a conflict the device LOST is kept, not overwritten. Before the apply the store reads each
  conflicted row as it was sent (`ReadLostConflicts`; a row edited again after the batch is skipped — the apply leaves it alone
  anyway; both sides deleting is not a loss; a column merge whose overlap is empty is not either). After the canonical rows:
  `KeepLostConflicts` writes the device's values back for the lost columns only (a delete is re-applied, a row the server deleted is
  re-inserted whole), sets `dirty` (1, or 2 for a delete), `dirty_mask` = the lost columns, `rejected = 1`, `local_seq` = a new tick, and
  writes `g9_rejections` with the conflict code, `column_name` = the lost columns (comma-separated) and `details` = the server's values
  for them (JSON, the quarantine format). `server_ver` stays the canonical version, so a retry is no longer a conflict.
  A lost column whose value the canonical row already holds lost nothing (LES-0085): only the columns whose values differ are
  kept, and when none does the row stays as the apply left it — clean, at the server's version, no rejection — and the run counts
  it in `G9CApplyReport.ConflictsSameValue`, not as rejected. Values compare as SQLite returns them (a blob by its bytes); a
  different storage class counts as different, so the doubt still ends on the operator's list - except a DateTime/DateTimeOffset
  column, which compares as an INSTANT to the microsecond, in either text form or as ticks (1.5.14, LES-0086: the device keeps
  100 ns, PostgreSQL microseconds, so the device's own value came back one digit shorter and was listed as changed).
- Only what the push CARRIED can be lost (1.5.14, LES-0086): the lost mask is the device's dirty mask restricted to the batch's
  pushed columns (`PushedMask`). A column the device changed but never sends - read-only on the server, not negotiated - is simply
  replaced by the canonical row; it used to be listed as lost on every whole-row conflict.
- ⛔ `GetPendingSummaryAsync().TotalRows` does NOT count refused rows (a push does not resend them). An app that shows only that
  count makes a refusal invisible — read `GetRejectionsAsync()` too and show it.
- `RevertRejectedAsync(localTable?, key?)` (LES-0070), one transaction with `g9_ctx.applying = 1` (nothing is captured): a refused row
  the server never had (`server_ver = 0 AND subs = 0`, the same rule as a key change) is removed locally like a server delete; any
  other row gets `dirty = 0`, `dirty_mask = 0`, `rejected = 0`, `server_ver = -1` and loses its `g9_rejections` row; the next
  pulling run fetches it BY KEY (1.5.32, ADR-0090, `client-engine.md` run step 4). Only a row no PERSISTENT subscription holds marks
  its (ephemeral) holders `NeedsReconcile`. The reconcile digest hashes (key, server version), not content. ⛔ Not `server_ver = 0`: a server reports 0 for every row unchanged since its tracking began (`coalesce(k.ver, 0)`), so
  0 would leave the hash equal and the refused values on the device for good (1.5.3, found on the emulator). -1 is never issued;
  the apply of the fetched row writes the real version back.
