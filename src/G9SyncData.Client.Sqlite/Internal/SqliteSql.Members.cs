using System.Globalization;

namespace G9SyncData.Client.Sqlite.Internal;

/// <summary>
///     The rows of persistent subscriptions beyond the 63 bits of <c>g9_rows.subs</c> (1.9.0, ADR-0113): one <c>g9_members</c> row per slot,
///     table and key, slots from 64 up. Bit 63 of <c>subs</c> says "some list holds this row" - this one or <c>g9_ephemeral_rows</c> - so
///     <c>subs = 0</c> stays the one test of "held by nobody", for the capture triggers too. The bit goes only when NEITHER list has the
///     row. The TypeScript twin: <c>sqlite/members.ts</c>.
/// </summary>
internal static partial class SqliteSql
{
    /// <summary>The first slot kept as a list. 63 is the ephemeral subscriptions' shared bit.</summary>
    public const int FirstListSlot = EphemeralSlot + 1;

    /// <summary>Whether a slot's rows are in <c>g9_members</c> (a persistent subscription without a bit of its own).</summary>
    public static bool IsListSlot(int slot) => slot >= FirstListSlot;

    /// <summary>For an UPDATE of <c>g9_rows</c> that clears bit 63: no list has the row any more.</summary>
    public const string InNoList =
        "NOT EXISTS (SELECT 1 FROM g9_ephemeral_rows AS le WHERE le.tid = g9_rows.tid AND le.pk = g9_rows.pk) " +
        "AND NOT EXISTS (SELECT 1 FROM g9_members AS lm WHERE lm.tid = g9_rows.tid AND lm.pk = g9_rows.pk)";

    /// <summary>Whether a PERSISTENT subscription holds the row: a bit below 63, or a list. The arguments are SQL expressions.</summary>
    public static string HeldByPersistent(string subs, string tid, string pk) =>
        $"(EXISTS (SELECT 1 FROM g9_members AS lm WHERE lm.tid = {tid} AND lm.pk = {pk}) " +
        $"OR EXISTS (SELECT 1 FROM g9_subscriptions AS p WHERE p.ephemeral = 0 AND p.slot < 63 AND (({subs} >> p.slot) & 1) = 1))";

    /// <summary>What a list slot adds to "the metadata moves": the row is new to the list, or waits there for a snapshot's confirmation.</summary>
    public static string NewToList(int slot, string tid, string pk) =>
        IsListSlot(slot)
            ? $" OR NOT EXISTS (SELECT 1 FROM g9_members AS lm WHERE lm.slot = {slot.ToString(CultureInfo.InvariantCulture)} AND lm.tid = {tid} AND lm.pk = {pk} AND lm.unconfirmed = 0)"
            : string.Empty;

    /// <summary>After <c>INSERT INTO g9_members (slot, tid, pk) ...</c>: a row delivered again is confirmed and no longer waits.</summary>
    public const string ListConfirm = "ON CONFLICT(slot, tid, pk) DO UPDATE SET unconfirmed = 0, waiting = 0 WHERE unconfirmed <> 0 OR waiting <> 0";

    /// <summary>Marks list rows as waiting for the server's copy (<see cref="MarkWaiting" />), found per slot by <c>g9_members_waiting</c>.</summary>
    public static string MarkListWaiting(string where) => "UPDATE g9_members SET waiting = 1 WHERE waiting = 0 AND " + where;

    /// <summary>The member condition of a list subscription's rows on alias <c>r</c>: its own rows, never a scan of the table. Binds <c>$slot</c> and <c>$tid</c>.</summary>
    public const string ListMember = "r.pk IN (SELECT e.pk FROM g9_members e WHERE e.slot = $slot AND e.tid = $tid)";
}
