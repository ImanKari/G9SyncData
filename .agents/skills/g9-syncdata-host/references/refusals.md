# Refused changes in an app: never silent, explained, two ways out

A refusal is a user's change that did not land. The library parks it so a push cannot spin on it; what the operator sees
and can do about it is the app's job. The rule a fleet learned the hard way: **nothing may be lost silently** — every
refused, conflicted or quarantined change must end somewhere a person sees it.

## Contents
- How the server finds refusals
- What the app must show
- Telling the operator why
- The two ways out
- What re-arms by itself
- Server side: validators, hooks, logs

## How the server finds refusals

A push is ONE set-based server transaction: staging (COPY), write authorisation, conflicts, validators and missing
parents (23503, refused for the whole set before the write) are statements over the whole batch. Only failures the database
alone detects (a unique or check violation, an application exception) are isolated by bisection under savepoints. The
rest of the push lands. Over `MaxRejectionsPerPush` (50) the push is rolled back whole and NAMES the refused rows; the
device parks them and sends the rest at once (library ADR-0078). A push costs about the same at 59 rows and at 954: a slow
upload is too many pushes or a fixed cost per push, never "row by row" — read the server's push line (event 21003).

| Code | Meaning | Usual action |
|---|---|---|
| `G9S-REJ-PERMISSION` | no held subscription authorises uploads to the table | take out the subscription; re-armed when the held set changes |
| `G9S-REJ-OUTSIDE-SCOPE` | the row as it is on the server is outside every writable scope | the row is no longer the user's: take the server's version |
| `G9S-REJ-LEAVES-SCOPE` | the push would put the row outside every writable scope | fix the write (scope-giver beside it) or take the server's |
| `G9S-REJ-CONSTRAINT` + SQLSTATE | a database constraint (23503 missing parent, 23505 unique) | the parent must land first / the value is taken |
| `G9S-CON-*` (kept) | a conflict the server's policy did not take from the device (`KeepLostConflicts`) | the operator decides: send again over the server or take the server's |
| `G9S-REJ-MALFORMED`, `-TOO-LARGE` | refused ON the device: a value the column cannot carry, a row larger than any push | an app defect: fix the writer |
| app codes | an `IG9UploadValidator` refused it | per the validator's message |

## What the app must show

- **Anything that shows "pending" also shows "refused".** `GetPendingSummaryAsync().TotalRows` leaves refused rows out (a
  push does not resend them), so a pending count alone makes a refused change look synced.
- Count what the server TOOK: `G9CSyncRunResult.Accepted`, never `Pushed` or `Pushed − Rejected` (rows refused on the device
  are in `Rejected` but were never pushed).
- Read `GetRejectionsAsync()` after every run, log each refusal ONCE at Warning (table, key, code, SQLSTATE, constraint),
  and tell the operator about changes they have not been told about — by change, not by count. A success message never says
  "everything is up to date" while refusals are held. Reset all of it on sign-out or user switch.
- A kept conflict (`KeepLostConflicts = true`) carries the lost columns (`column_name`) and the server's values (`details`,
  JSON): show the office's value next to the device's. A conflict on a value the server already holds is never kept.

## Telling the operator why

One card per decision, told from the device's own database — never a raw code on screen: what and which one in the app's
own names; whether it exists only on this device (`server_ver = 0 AND subs = 0`), is an edit or a delete (`dirty = 2`);
why, with the server's side (the row that caused a refusal usually arrives in the same pull, so the card can name it);
what to do (take the server / send again / fix first / wait / report — an app defect says "send again" cannot help).
Group dependents: a refused child whose parent is refused too goes inside the parent's card and is decided with it.

## The two ways out

- **Send again** — `RetryRejectedAsync(table, key)` then an upload. Check the server is reachable first: a retry clears the
  refusal BEFORE it pushes, so offline it would turn into a merely pending change. Report the result on the card from the
  list read right after the push.
- **Take the server's version** — `RevertRejectedAsync(...)`: a row the server never had is removed; any other gets version
  −1 (never issued) and the next sync that pulls fetches it by key (1.5.32): run one with push off and no subscription
  (`Subscriptions = []` / `subscriptions: []`) - seconds, not a reconcile of the farm. Offline the revert stands and the copy
  comes with the next sync. A reverted row no subscription holds comes back only when one covering it pulls — say
  so instead of claiming it was replaced. Ask with a countdown; say what is lost; it cannot be undone.
- A refused NEW row often has companions that exist only for it (its attribute values, grafts, the placement of a new tree):
  collect them while they are still pending-new and remove them in one transaction with the revert, or they stay pending
  forever in no place.

## What re-arms by itself

The library parks; the app decides what retries without a person:

- permission refusals once per change of the device's PERSISTENT subscription set;
- every code once per app version (an upgrade is where a model bug gets fixed) — ⛔ except kept conflicts: re-sending one
  overwrites the office's change, which is the operator's decision;
- inside one run the library itself pushes refusals a later row may cure (scope, 23503) once more, together (ADR-0080).

Nothing else retries by itself; a resend after its parent landed still needs the subscription that authorises it held.

## Server side: validators, hooks, logs

- ⛔ Hooks (`IG9UploadValidator`, `IG9UploadTransformer`, `IG9DeleteHandler`, `IG9ConflictResolver`) run inside the push and
  are not exception-isolated: a hook that throws fails the whole push and blocks every upload from that device until the
  server is fixed. Validate defensively and REJECT rows; never throw.
- Work a push owes (a state transition, a counter) is an `IG9EffectHandler` (recorded in the push transaction, delivered
  with retry), not an `IG9PostCommitHandler` (best effort). An effect runs in its own scope with no HTTP context: a service
  whose constructor reads the request cannot be resolved there.
- Every refused row is logged at Warning by the server (event 22010). In a log store that batches events, split batches
  before counting.
