// The rows of persistent subscriptions beyond the 63 bits of `g9_rows.subs` (1.9.0, ADR-0113): one row per (slot, table, key), slots from
// 64 up. Bit 63 of `subs` says "some list holds this row" - this one or `g9_ephemeral_rows` - so `subs = 0` stays the one test of "held by
// nobody", for the capture triggers too. The bit goes only when NEITHER list has the row. The C# twin: `SqliteSql.Members.cs`.
import { EPHEMERAL_SLOT } from './sql.js';

/** The first slot kept as a list. 63 is the ephemeral subscriptions' shared bit. */
export const FIRST_LIST_SLOT = EPHEMERAL_SLOT + 1;

/** Whether a slot's rows are in `g9_members` (a persistent subscription without a bit of its own). */
export function isListSlot(slot: number): boolean {
  return slot >= FIRST_LIST_SLOT;
}

/** For an UPDATE of `g9_rows` that clears bit 63: no list has the row any more. */
export const IN_NO_LIST =
  'NOT EXISTS (SELECT 1 FROM g9_ephemeral_rows AS le WHERE le.tid = g9_rows.tid AND le.pk = g9_rows.pk) ' +
  'AND NOT EXISTS (SELECT 1 FROM g9_members AS lm WHERE lm.tid = g9_rows.tid AND lm.pk = g9_rows.pk)';

/** Whether a PERSISTENT subscription holds the row: a bit below 63, or a list. The arguments are SQL expressions. */
export function heldByPersistent(subs: string, tid: string, pk: string): string {
  return (
    `(EXISTS (SELECT 1 FROM g9_members AS lm WHERE lm.tid = ${tid} AND lm.pk = ${pk}) ` +
    `OR EXISTS (SELECT 1 FROM g9_subscriptions AS p WHERE p.ephemeral = 0 AND p.slot < ${EPHEMERAL_SLOT} AND ((${subs} >> p.slot) & 1) = 1))`
  );
}

/** What a list slot adds to "the metadata moves": the row is new to the list, or waits there for a snapshot's confirmation. */
export function newToList(slot: number, tid: string, pk: string): string {
  return isListSlot(slot) ? ` OR NOT EXISTS (SELECT 1 FROM g9_members AS lm WHERE lm.slot = ${slot} AND lm.tid = ${tid} AND lm.pk = ${pk} AND lm.unconfirmed = 0)` : '';
}

/** After `INSERT INTO g9_members (slot, tid, pk) ...`: a row delivered again is confirmed and no longer waits. */
export const LIST_CONFIRM = 'ON CONFLICT(slot, tid, pk) DO UPDATE SET unconfirmed = 0, waiting = 0 WHERE unconfirmed <> 0 OR waiting <> 0';

/** Rows of one table marked as waiting for the server's copy (`MARK_WAITING`) are found per list slot (`g9_members_waiting`). */
export function markListWaiting(where: string): string {
  return `UPDATE g9_members SET waiting = 1 WHERE waiting = 0 AND ${where}`;
}
