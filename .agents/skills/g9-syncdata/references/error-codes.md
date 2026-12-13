# Error codes

Source: `src/G9SyncData.Abstractions/G9SyncErrorCodes.cs`. Codes are public API: add, never rename or repurpose. Clients
classify failures by code, never by message (plan P-19).

## How codes travel

| Where | Carrier |
|---|---|
| In process | `G9CSyncException.Code`, `.Retryable`, `.Details`, `.TimedOut` (a time limit ran out; 1.5.27, not on the wire) |
| In DTOs | `G9DtSyncError { Code, Message, Retryable, Details }` on Hello/plan/push results |
| Through SignalR | `HubException("[G9S|code|0/1] message")`, parsed back by the client transport |
| Per row | `G9DtRowRejection { Code, Message, SqlState, Constraint, Column, Details }` → `G9CSyncRejection` |
| Per conflict | `G9DtRowConflict { Code, ServerChangedMask, PartiallyApplied }` |
| Run result | `G9CSyncRunResult.Error`, `.Problems` (per subscription) |

`G9SyncErrorCodes.IsRetryable(code)`: `NET-FAILURE`, `SRV-ERROR`, `SRV-BUSY`, `TOKEN-EXPIRED`, `RSY-EPOCH`, `RSY-HORIZON`, `RSY-AUTH`,
`LOCAL-BUSY`.

## Codes

| Code | Meaning | Typical handling |
|---|---|---|
| `G9S-NET-FAILURE` | connection, timeout, stream broken | engine retries; UI: offline |
| `G9S-SRV-ERROR` | unexpected server failure (details logged server-side) | engine retries; persistent → support |
| `G9S-CANCELED` | run cancelled or engine disposed | none |
| `G9S-AUTH-401` | credentials refused | re-login |
| `G9S-VER-UPGRADE` | a connect gate refused this app version | show upgrade screen |
| `G9S-VER-PROTOCOL` | wire protocol version mismatch | upgrade app or server |
| `G9S-MODEL-INVALID` | model failed validation (server boot or client build) | developer error |
| `G9S-SCH-UPGRADE` | database schema does not match the model | deploy the migration |
| `G9S-SCH-UNKNOWN-TABLE` | a client table the server does not know | listed in Hello `UnknownTables` |
| `G9S-SUB-UNKNOWN` | subscription not defined on the server | subscription marked failed |
| `G9S-SUB-PARAM` | missing or invalid parameters | fix the subscribe call |
| `G9S-SUB-FORBIDDEN` | auth context disallows the subscription | hide the feature |
| `G9S-RSY-EPOCH` | database restored or capture reinstalled | automatic reconcile |
| `G9S-RSY-HORIZON` | offline longer than tombstone retention | automatic reconcile |
| `G9S-RSY-AUTH` | permissions changed | automatic reconcile |
| `G9S-TOKEN-INVALID` | pull token forged, for another plan, or signed by a key the server no longer has (a restart without `TokenSigningKey`) | the engine re-plans once in the same run (event 20037, ADR-0099); a second refusal fails the run. Repeated → set `TokenSigningKey` on every instance |
| `G9S-TOKEN-EXPIRED` | pull token past its lifetime | the same: one re-plan in the run (ADR-0099) |
| `G9S-REJ-VALIDATION` | a validator rejected the row | show `G9CSyncRejection`, let the user fix |
| `G9S-REJ-CONSTRAINT` | database constraint (SQLSTATE and constraint name attached) | show, fix, row re-uploads on edit |
| `G9S-REJ-PERMISSION` | no subscription the caller holds authorises uploads to the table ("not yet") | send again once the missing subscription is held - only then, never after every run |
| `G9S-REJ-OUTSIDE-SCOPE` | the row AS IT IS ON THE SERVER is outside every writable scope: an update/delete of a row that is no longer the caller's (moved away, protected by a write rule) - since 1.5.9 | show it; the user keeps their copy (send again) or takes the server's - sending it again by itself changes nothing |
| `G9S-REJ-LEAVES-SCOPE` | after the push the row would be outside every writable scope: an insert or a move into something the caller cannot write (a parent they do not hold, a value the write rule refuses) - since 1.5.9 | show it; it can pass only if the caller's subscriptions change |
| `G9S-REJ-DIRECTION` | upload to a DownloadOnly table / include | developer error |
| `G9S-CMD-UNKNOWN` | no server handler for the command's name and version | ship the handler before the app version that records the command |
| `G9S-CMD-REJECTED` | a command handler refused without an application code | show the command's message |
| `G9S-REJ-TOO-LARGE` | one row is larger than the server's announced `MaxPushBytes`; rejected on the device, every other row uploads | shrink the row (attachments belong in files) |
| `G9S-REJ-TOO-MANY` | more rejections than `MaxRejectionsPerPush`: whole push rolled back; since 1.5.22 answered as a push RESULT carrying the refusals (ADR-0078) - the client parks them and sends the rest. Also a push too large (rows, bytes): a hub error, the client halves | systematic bug; investigate |
| `G9S-REJ-MALFORMED` | frame could not be decoded (server); since 1.5.15 also a row the DEVICE refused because a stored value cannot be encoded as its column type - `column_name` names it (LES-0088) | library bug (server); app data defect (device): fix the value, then send again |
| `G9S-CON-SERVER-WINS` | client change dropped by ServerWins | canonical row applied |
| `G9S-CON-COLUMNS` | ColumnMerge kept some server columns | canonical row applied |
| `G9S-CON-DELETED` | row was deleted on the server | local row removed |
| `G9S-CON-RESOLVER` | a custom resolver rejected the change | show |
| `G9S-LOCAL-STORE` | local database failure or limit (e.g. > 63 persistent subscriptions) | report |
| `G9S-LOCAL-CORRUPT` | SQLite reported the device database as damaged (`SQLITE_CORRUPT`, `SQLITE_NOTADB`) (ADR-0068) | final. Call `CheckIntegrityAsync`, then `ExportPendingChangesAsync` BEFORE anything else touches the file |
| `G9S-LOCAL-DISK-FULL` | `SQLITE_FULL`: the device ran out of storage mid-apply; the slice rolled back (ADR-0068) | final. Tell the user to free space |
| `G9S-LOCAL-BUSY` | `SQLITE_BUSY` / `SQLITE_LOCKED` past the busy timeout (ADR-0068) | engine retries |
| `G9S-SRV-BUSY` | the server is at `MaxConcurrentPulls` / `MaxConcurrentPushes` / `MaxConcurrentPlans` and the wait ran out (ADR-0062) | engine retries with backoff |
| `G9S-MODEL-TYPE-MISMATCH` | a client column's type differs from the server's and `FailOnTypeMismatch` is on (ADR-0061) | developer error: fix the mirror entity |
| `G9S-FILE-UNAVAILABLE` | the server planned a snapshot file (ADR-0072) it can no longer produce: the build failed, the cache entry was evicted, or the instance serving a resume has another build | the engine discards the staged file and replans the same pull as rows, once per run; nothing for the app to do |
| `G9S-FILE-CORRUPT` | a staged snapshot file failed a check on the device: a segment's SHA-256 or length, the manifest, the SQLite header or "G9SF" application id, a missing table, or the sink refused a write | the same fallback: discard, replan as rows, once per run. Repeated → look at the device's storage (event 20026) |
| `G9S-UNKNOWN` | not classified | a bug: classify it |

## Lynx native module codes

`@g9tm/syncdata-lynx`'s native module answers with its own codes; they never reach a run result as such — a frame that
cannot be decoded fails the apply as a malformed frame, and the module's code is in the message.

| Code | Meaning |
|---|---|
| `G9SYNC-BROTLI-ARG` | no data, or an expected length outside 0 … 576 MiB |
| `G9SYNC-BROTLI-INVALID` | corrupt stream, or one that decodes to a different length than the frame header says |
| `G9SYNC-BROTLI-UNAVAILABLE` | no native decoder (module not linked); use `jsBrotliDecompressor()` of `@g9tm/syncdata/brotli-js` |

The snapshot-file methods of the same module (ADR-0072) answer with `G9SYNC-FILE-*`. The store turns any of them into
`G9S-FILE-CORRUPT`, so the run falls back to rows; the module's code and reason stay in the message.

| Code | Meaning |
|---|---|
| `G9SYNC-FILE-ARG` | an empty path, a negative or fractional size/offset/length, a segment above 64 MiB, a SHA-256 that is not 64 lower-case hex characters |
| `G9SYNC-FILE-INVALID` | the segment does not decompress to its length or fails its SHA-256; nothing was written |
| `G9SYNC-FILE-IO` | the file system refused (no space, permissions, the staged file is gone); the system's reason (e.g. `ENOSPC`) leads the message |
| `G9SYNC-FILE-UNAVAILABLE` | JS side only: no module with the snapshot-file methods (none linked, or one built before 1.2.2) - `lynxSnapshotFileSink()` answers null instead, so the device never asks for files |
