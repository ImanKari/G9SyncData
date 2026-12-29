using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using G9SyncData.Client.Model;

namespace G9SyncData.Client.Sqlite.Internal;

internal static partial class SqliteSql
{
    public const int EphemeralSlot = 63;
    public const string NowMs = "CAST((julianday('now') - 2440587.5) * 86400000 AS INTEGER)";
    public const string Applying = "(SELECT applying FROM g9_ctx WHERE id = 1) = 0";
    public const string Seq = "(SELECT seq FROM g9_clock WHERE id = 1)";

    public const string Metadata = """
        CREATE TABLE IF NOT EXISTS g9_meta (key TEXT NOT NULL PRIMARY KEY, value TEXT NULL) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS g9_clock (id INTEGER NOT NULL PRIMARY KEY CHECK (id = 1), seq INTEGER NOT NULL);
        INSERT OR IGNORE INTO g9_clock (id, seq) VALUES (1, 0);
        CREATE TABLE IF NOT EXISTS g9_ctx (id INTEGER NOT NULL PRIMARY KEY CHECK (id = 1), applying INTEGER NOT NULL DEFAULT 0);
        INSERT OR IGNORE INTO g9_ctx (id, applying) VALUES (1, 0);
        UPDATE g9_ctx SET applying = 0 WHERE id = 1 AND applying <> 0;
        CREATE TABLE IF NOT EXISTS g9_tables (
            tid INTEGER PRIMARY KEY AUTOINCREMENT,
            local_name TEXT NOT NULL UNIQUE,
            server_name TEXT NOT NULL,
            model_hash TEXT NOT NULL,
            server_table_id INTEGER NULL,
            negotiated_json TEXT NULL,
            synced_columns TEXT NULL);
        CREATE TABLE IF NOT EXISTS g9_rows (
            tid INTEGER NOT NULL,
            pk TEXT NOT NULL,
            server_ver INTEGER NOT NULL DEFAULT 0,
            local_seq INTEGER NOT NULL DEFAULT 0,
            dirty INTEGER NOT NULL DEFAULT 0,
            dirty_mask INTEGER NOT NULL DEFAULT 0,
            hlc_ms INTEGER NULL,
            subs INTEGER NOT NULL DEFAULT 0,
            rejected INTEGER NOT NULL DEFAULT 0,
            deleted INTEGER NOT NULL DEFAULT 0,
            unconfirmed INTEGER NOT NULL DEFAULT 0,
            bkt INTEGER NULL,
            rh INTEGER NULL,
            rh_ver INTEGER NULL,
            base_ver INTEGER NULL,
            PRIMARY KEY (tid, pk)) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS g9_rows_dirty ON g9_rows (local_seq) WHERE dirty <> 0;
        CREATE INDEX IF NOT EXISTS g9_rows_feed ON g9_rows (tid, local_seq);
        CREATE INDEX IF NOT EXISTS g9_rows_deleted ON g9_rows (local_seq) WHERE deleted = 1;
        CREATE TABLE IF NOT EXISTS g9_subscriptions (
            key TEXT NOT NULL PRIMARY KEY,
            name TEXT NOT NULL,
            params TEXT NOT NULL,
            slot INTEGER NOT NULL,
            ephemeral INTEGER NOT NULL,
            ttl_seconds INTEGER NULL,
            cursor TEXT NULL,
            definition_hash TEXT NULL,
            auth_hash TEXT NULL,
            state INTEGER NOT NULL DEFAULT 0,
            error_code TEXT NULL,
            move_out_policy INTEGER NULL,
            created_utc INTEGER NOT NULL,
            last_success_utc INTEGER NULL,
            last_reconcile_utc INTEGER NULL,
            last_access_utc INTEGER NULL) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS g9_ephemeral_rows (sub_key TEXT NOT NULL, tid INTEGER NOT NULL, pk TEXT NOT NULL, PRIMARY KEY (sub_key, tid, pk)) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS g9_ephemeral_rows_row ON g9_ephemeral_rows (tid, pk);
        CREATE TABLE IF NOT EXISTS g9_members (
            slot INTEGER NOT NULL, tid INTEGER NOT NULL, pk TEXT NOT NULL, unconfirmed INTEGER NOT NULL DEFAULT 0, waiting INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (slot, tid, pk)) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS g9_members_row ON g9_members (tid, pk);
        CREATE INDEX IF NOT EXISTS g9_members_waiting ON g9_members (slot) WHERE waiting = 1;
        CREATE TABLE IF NOT EXISTS g9_stage_runs (run_id TEXT NOT NULL PRIMARY KEY, plan_json TEXT NOT NULL, backfills_json TEXT NULL, created_utc INTEGER NOT NULL, complete INTEGER NOT NULL DEFAULT 0, generation TEXT NULL, stage_seq INTEGER NOT NULL DEFAULT 0, from_cursors_json TEXT NULL) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS g9_stage (run_id TEXT NOT NULL, seq INTEGER NOT NULL, subscription_key TEXT NULL, row_count INTEGER NOT NULL, continuation_json TEXT NULL, payload BLOB NULL, PRIMARY KEY (run_id, seq)) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS g9_stage_files (
            run_id TEXT NOT NULL, file_id TEXT NOT NULL, path TEXT NOT NULL, manifest_json TEXT NOT NULL, subscription_key TEXT NULL,
            first_seq INTEGER NOT NULL, segments_done INTEGER NOT NULL DEFAULT 0, bytes_received INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (run_id, file_id)) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS g9_rejections (
            tid INTEGER NOT NULL, pk TEXT NOT NULL, code TEXT NOT NULL, message TEXT NULL, sql_state TEXT NULL, constraint_name TEXT NULL,
            column_name TEXT NULL, details TEXT NULL, at_utc INTEGER NOT NULL, PRIMARY KEY (tid, pk)) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS g9_runs (run_id TEXT NOT NULL PRIMARY KEY, started_utc INTEGER NOT NULL, report_json TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS g9_stats (key TEXT NOT NULL PRIMARY KEY, value REAL NOT NULL, samples INTEGER NOT NULL) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS g9_commands (
            command_id TEXT NOT NULL PRIMARY KEY,
            seq INTEGER NOT NULL,
            name TEXT NOT NULL,
            version INTEGER NOT NULL,
            payload TEXT NOT NULL,
            created_utc INTEGER NOT NULL,
            state INTEGER NOT NULL DEFAULT 0,
            batch_id INTEGER NULL,
            code TEXT NULL,
            message TEXT NULL,
            result TEXT NULL,
            completed_utc INTEGER NULL) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS g9_commands_pending ON g9_commands (seq) WHERE state = 0;
        CREATE TABLE IF NOT EXISTS g9_command_rows (command_id TEXT NOT NULL, tid INTEGER NOT NULL, pk TEXT NOT NULL, PRIMARY KEY (command_id, tid, pk)) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS g9_command_rows_row ON g9_command_rows (tid, pk);
        CREATE TABLE IF NOT EXISTS g9_quarantine (
            tid INTEGER NOT NULL, pk TEXT NOT NULL, reason INTEGER NOT NULL, rule TEXT NULL, row_json TEXT NOT NULL,
            had_pending INTEGER NOT NULL, dirty_mask INTEGER NOT NULL, at_utc INTEGER NOT NULL, PRIMARY KEY (tid, pk)) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS g9_merge_base (
            tid INTEGER NOT NULL, pk TEXT NOT NULL, col INTEGER NOT NULL, value TEXT NULL, pushed TEXT NULL, pushed_batch INTEGER NULL,
            PRIMARY KEY (tid, pk, col)) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS g9_revoked (
            tid INTEGER NOT NULL, pk TEXT NOT NULL, disposition INTEGER NOT NULL, reason INTEGER NOT NULL, rule TEXT NULL, at_utc INTEGER NOT NULL,
            PRIMARY KEY (tid, pk)) WITHOUT ROWID;
        """;

    /// <summary>
    ///     The rows whose membership waits for a snapshot's confirmation (ADR-0083): empty except between a reconciliation's hand-over and
    ///     the end of the snapshot pull, so the sweep after a pull reads nothing when nothing was handed over.
    /// </summary>
    public const string UnconfirmedIndex = "CREATE INDEX IF NOT EXISTS g9_rows_unconfirmed ON g9_rows (tid) WHERE unconfirmed <> 0";

    /// <summary>
    ///     Rows waiting for the server's copy, fetched by key by the next run (ADR-0090, ADR-0102; TypeScript <c>WAITING_INDEX</c>): by
    ///     membership, then - g9_rows is WITHOUT ROWID - by primary key. It replaces <c>g9_rows_reverted</c>.
    /// </summary>
    public const string WaitingIndex = "DROP INDEX IF EXISTS g9_rows_reverted; " +
                                       "CREATE INDEX IF NOT EXISTS g9_rows_waiting ON g9_rows (subs) WHERE server_ver = -1 AND dirty = 0 AND rejected = 0";

    /// <summary>
    ///     Marks a row as waiting for the server's copy and keeps the version it had (<c>base_ver</c>, ADR-0107): an edit made before the
    ///     copy comes is pushed against it. <c>base_ver</c> means something only while <c>server_ver</c> is -1.
    /// </summary>
    public const string MarkWaiting = "base_ver = CASE WHEN server_ver >= 0 THEN server_ver ELSE base_ver END, server_ver = -1";

    /// <summary>
    ///     The version an edit is pushed against. A row marked before 1.6.0 lost it (-1 here) and gets the highest version the device has seen
    ///     of the table: what the server changed after the device's last pull still conflicts, what it changed before does not.
    /// </summary>
    public const string PushBase = "CASE WHEN server_ver >= 0 THEN server_ver ELSE coalesce(base_ver, -1) END";

    /// <summary>Command mode (ADR-0025): local effects of a command being recorded.</summary>
    public const string CommandMode = "(SELECT applying FROM g9_ctx WHERE id = 1) = 2";

    public static string Quote(string identifier) => "[" + identifier.Replace("]", "]]", StringComparison.Ordinal) + "]";

    /// <summary>The membership bit of a slot. Slot 63 is the sign bit, shared by every row a list holds (ephemeral, and slots from 64 up).</summary>
    public static long Bit(int slot) => slot >= 63 ? long.MinValue : 1L << slot;

    public static long AllColumnsMask(int count) => count >= 63 ? -1L : (1L << count) - 1;

    public static string Literal(long value) => value.ToString(CultureInfo.InvariantCulture);

    public static string ColumnType(G9ESyncColumnType type, G9CSqliteSyncStoreOptions options) => type switch
    {
        G9ESyncColumnType.Boolean or G9ESyncColumnType.Int32 or G9ESyncColumnType.Int64 or G9ESyncColumnType.TimeSpan => "INTEGER",
        G9ESyncColumnType.Double => "REAL",
        G9ESyncColumnType.Decimal => options.DecimalStorage == G9ESqliteDecimalStorage.Real ? "REAL" : "TEXT",
        G9ESyncColumnType.DateTime => options.DateTimeStorage == G9ESqliteDateTimeStorage.Ticks ? "INTEGER" : "TEXT",
        G9ESyncColumnType.Bytes => "BLOB",
        _ => "TEXT"
    };

    public static string DefaultLiteral(G9ESyncColumnType type, G9CSqliteSyncStoreOptions options) => ColumnType(type, options) switch
    {
        "INTEGER" => "0",
        "REAL" => "0",
        "BLOB" => "x''",
        _ => type switch
        {
            G9ESyncColumnType.Guid => "'00000000-0000-0000-0000-000000000000'",
            G9ESyncColumnType.DateTime => "'" + DateTime.MinValue.ToString(options.DateTimeFormat, CultureInfo.InvariantCulture) + "'",
            G9ESyncColumnType.Decimal => "'0'",
            _ => "''"
        }
    };

    public static string ColumnDefinition(G9CSyncClientColumn column, G9CSqliteSyncStoreOptions options) =>
        Quote(column.Name) + " " + ColumnType(column.Type, options) +
        // A GUID is stored as canonical LOWER-case text. An application that writes the same id in another casing - through its own
        // ORM, from a URL, out of a log - would then miss the row on a plain equality test, silently and only for some rows. The key
        // column has always carried this; a foreign key such as Pot.RidgeId is compared just as often (ADR-0054).
        (column.Type == G9ESyncColumnType.Guid ? " COLLATE NOCASE" : string.Empty) +
        (column.Nullable ? string.Empty : " NOT NULL DEFAULT " + DefaultLiteral(column.Type, options));

    public static string CreateTable(G9CSyncClientTable table, G9CSqliteSyncStoreOptions options)
    {
        var key = Quote(table.KeyColumn) + " " + (table.KeyType is G9ESyncColumnType.Int32 or G9ESyncColumnType.Int64 ? "INTEGER" : "TEXT") +
                  " NOT NULL" + (table.KeyType == G9ESyncColumnType.Guid ? " COLLATE NOCASE" : string.Empty) + " PRIMARY KEY";
        return "CREATE TABLE IF NOT EXISTS " + Quote(table.LocalName) + " (" + key +
               string.Concat(table.Columns.Select(c => ", " + ColumnDefinition(c, options))) + ")";
    }

    /// <summary>The DDL of a declared index - the device's (ProvisionTable) and a snapshot file's (ADR-0072) are the same text.</summary>
    public static string CreateIndex(G9CSyncClientTable table, G9CSyncClientIndex index) =>
        $"CREATE {(index.Unique ? "UNIQUE " : string.Empty)}INDEX IF NOT EXISTS {Quote(index.Name)} ON {Quote(table.LocalName)} ({string.Join(", ", index.Columns.Select(Quote))})";

    /// <summary>Canonical key text of a row alias (<c>NEW</c>, <c>OLD</c>, a table).</summary>
    public static string KeyExpression(G9CSyncClientTable table, string alias) =>
        table.KeyType == G9ESyncColumnType.Guid
            ? "lower(" + alias + "." + Quote(table.KeyColumn) + ")"
            : "CAST(" + alias + "." + Quote(table.KeyColumn) + " AS TEXT)";

    /// <summary>
    ///     Every trigger the library creates is <c>g9_{table}_{kind}</c> with a kind of this list - the ONE place that names them:
    ///     <see cref="TriggerName" /> takes only these, <see cref="DropTriggers" /> drops them all and the store's IsLibraryTrigger
    ///     recognises them. A kind missing from the check made the merge-base trigger (<c>mb</c>, ADR-0082) look foreign (1.5.26, LES-0096).
    ///     Capture: ai/au/ad; command mode: ci/cu/cd; merge base: mb.
    /// </summary>
    public static readonly IReadOnlyList<string> TriggerKinds = ["ai", "au", "ad", "ci", "cu", "cd", "mb"];

    public static string TriggerName(G9CSyncClientTable table, string kind) => Quote(TriggerBareName(table.LocalName, kind));

    /// <summary>The unquoted name, as <c>sqlite_master</c> lists it.</summary>
    public static string TriggerBareName(string localName, string kind) =>
        TriggerKinds.Contains(kind)
            ? "g9_" + localName + "_" + kind
            : throw new ArgumentOutOfRangeException(nameof(kind), kind, "Add a new trigger kind to SqliteSql.TriggerKinds.");

    public static string DropTriggers(G9CSyncClientTable table) =>
        string.Join("; ", TriggerKinds.Select(kind => "DROP TRIGGER IF EXISTS " + TriggerName(table, kind))) + ";";

    /// <summary>
    ///     The member condition of an ephemeral subscription's rows on alias <c>r</c> (1.5.31, ADR-0089): read FROM its membership list,
    ///     each row looked up by key. The <c>EXISTS</c> it replaced scanned every row of the table and probed the list per row (a site
    ///     of 1,700 rows in a farm table of 120,000: 700-830 ms a query on a mid-range Android phone). Binds <c>$sub</c> and <c>$tid</c>.
    /// </summary>
    public const string EphemeralMember = "r.pk IN (SELECT e.pk FROM g9_ephemeral_rows e WHERE e.sub_key = $sub AND e.tid = $tid)";

    /// <summary>
    ///     Every metadata table holding rows per table id (<c>tid</c>), besides <c>g9_tables</c> itself - the ONE list a retirement
    ///     (ADR-0088) clears. A test compares it with every <c>g9_</c> table that has a <c>tid</c> column, so a new one cannot be missed.
    /// </summary>
    public static readonly IReadOnlyList<string> TidTables =
        ["g9_rows", "g9_ephemeral_rows", "g9_members", "g9_rejections", "g9_command_rows", "g9_quarantine", "g9_merge_base", "g9_revoked"];

    /// <summary>
    ///     The merge-base trigger (ADR-0082): BEFORE the first local edit of a merge column since the row was last in step with the server,
    ///     the value it had - the server's - is kept in <c>g9_merge_base</c> (one row per key and column, in the edit's own transaction).
    ///     A later edit of the same column finds its bit in <c>dirty_mask</c> and keeps the first. Rows the server never had
    ///     (<c>server_ver</c> 0) have no base. Null when the table merges nothing. A push marks the bases it sends with
    ///     <c>pushed_batch = -batch</c>; the first edit while that push is in flight keeps what it sent (<c>OLD</c>) in <c>pushed</c> and
    ///     flips the sign, so only rows edited in flight carry a copy.
    /// </summary>
    public static string? CreateMergeBaseTrigger(G9CSyncClientTable table, long tid, IReadOnlyList<string> mergeColumns)
    {
        var columns = mergeColumns.Select(table.IndexOf).Where(i => i is >= 0 and < 63).Distinct().ToArray();
        if (columns.Length == 0) return null;
        var oldKey = KeyExpression(table, "OLD");
        var tidLiteral = Literal(tid);
        var body = new StringBuilder();
        var changed = string.Join(" OR ", columns.Select(i => $"OLD.{Quote(table.Columns[i].Name)} IS NOT NEW.{Quote(table.Columns[i].Name)}"));
        foreach (var i in columns)
        {
            var column = Quote(table.Columns[i].Name);
            body.Append($"    INSERT OR REPLACE INTO g9_merge_base (tid, pk, col, value) SELECT {tidLiteral}, r.pk, {Literal(i)}, OLD.{column} FROM g9_rows AS r ")
                .Append($"WHERE r.tid = {tidLiteral} AND r.pk = {oldKey} AND r.server_ver > 0 AND r.dirty <> 2 AND (r.dirty_mask & {Literal(1L << i)}) = 0 ")
                .Append($"AND OLD.{column} IS NOT NEW.{column}; ")
                .Append($"UPDATE g9_merge_base SET pushed = OLD.{column}, pushed_batch = -pushed_batch WHERE tid = {tidLiteral} AND pk = {oldKey} AND col = {Literal(i)} ")
                .Append($"AND pushed_batch < 0 AND OLD.{column} IS NOT NEW.{column}; ");
        }

        return $"CREATE TRIGGER {TriggerName(table, "mb")} BEFORE UPDATE ON {Quote(table.LocalName)} WHEN {Applying} AND ({changed}) BEGIN {body}END;";
    }

    /// <summary>
    ///     Command-mode triggers (ADR-0025), on EVERY table regardless of direction: a command may change a table the device cannot
    ///     upload. They record which rows the command touched, and nothing else.
    /// </summary>
    public static string CreateCommandTriggers(G9CSyncClientTable table, long tid)
    {
        var name = Quote(table.LocalName);
        var tidLiteral = Literal(tid);
        const string command = "(SELECT command_id FROM g9_ctx WHERE id = 1)";
        return $"""
            CREATE TRIGGER {TriggerName(table, "ci")} AFTER INSERT ON {name} WHEN {CommandMode}
            BEGIN
                INSERT OR IGNORE INTO g9_command_rows (command_id, tid, pk) VALUES ({command}, {tidLiteral}, {KeyExpression(table, "NEW")});
            END;
            CREATE TRIGGER {TriggerName(table, "cu")} AFTER UPDATE ON {name} WHEN {CommandMode}
            BEGIN
                INSERT OR IGNORE INTO g9_command_rows (command_id, tid, pk) VALUES ({command}, {tidLiteral}, {KeyExpression(table, "NEW")});
                INSERT OR IGNORE INTO g9_command_rows (command_id, tid, pk) VALUES ({command}, {tidLiteral}, {KeyExpression(table, "OLD")});
            END;
            CREATE TRIGGER {TriggerName(table, "cd")} AFTER DELETE ON {name} WHEN {CommandMode}
            BEGIN
                INSERT OR IGNORE INTO g9_command_rows (command_id, tid, pk) VALUES ({command}, {tidLiteral}, {KeyExpression(table, "OLD")});
            END;
            """;
    }

    public static string CreateTriggers(G9CSyncClientTable table, long tid)
    {
        var name = Quote(table.LocalName);
        var tidLiteral = Literal(tid);
        var newKey = KeyExpression(table, "NEW");
        var oldKey = KeyExpression(table, "OLD");
        var all = Literal(AllColumnsMask(table.Columns.Count));
        var mask = table.Columns.Count == 0
            ? "0"
            : string.Join(" | ", table.Columns.Select((c, i) =>
                $"(CASE WHEN OLD.{Quote(c.Name)} IS NOT NEW.{Quote(c.Name)} THEN {Literal(1L << i)} ELSE 0 END)"));

        return $"""
            CREATE TRIGGER {TriggerName(table, "ai")} AFTER INSERT ON {name} WHEN {Applying}
            BEGIN
                UPDATE g9_clock SET seq = seq + 1 WHERE id = 1;
                INSERT OR IGNORE INTO g9_rows (tid, pk) VALUES ({tidLiteral}, {newKey});
                UPDATE g9_rows SET local_seq = {Seq}, dirty = 1, dirty_mask = {all}, hlc_ms = {NowMs}, rejected = 0, deleted = 0
                    WHERE tid = {tidLiteral} AND pk = {newKey};
            END;
            CREATE TRIGGER {TriggerName(table, "au")} AFTER UPDATE ON {name} WHEN {Applying} AND ({mask}) <> 0
            BEGIN
                UPDATE g9_clock SET seq = seq + 1 WHERE id = 1;
                INSERT OR IGNORE INTO g9_rows (tid, pk) VALUES ({tidLiteral}, {newKey});
                UPDATE g9_rows SET local_seq = {Seq}, dirty = CASE WHEN dirty = 2 THEN 2 ELSE 1 END, dirty_mask = dirty_mask | ({mask}),
                    hlc_ms = {NowMs}, rejected = 0, deleted = 0
                    WHERE tid = {tidLiteral} AND pk = {newKey};
            END;
            CREATE TRIGGER {TriggerName(table, "ad")} AFTER DELETE ON {name} WHEN {Applying}
            BEGIN
                UPDATE g9_clock SET seq = seq + 1 WHERE id = 1;
                UPDATE g9_rows SET local_seq = {Seq}, dirty = 2, dirty_mask = 0, hlc_ms = {NowMs}, rejected = 0
                    WHERE tid = {tidLiteral} AND pk = {oldKey} AND NOT (server_ver = 0 AND subs = 0 AND dirty = 1);
                DELETE FROM g9_rows WHERE tid = {tidLiteral} AND pk = {oldKey} AND server_ver = 0 AND subs = 0 AND dirty = 1;
            END;
            """;
    }

    public static string ModelHash(G9CSyncClientTable table)
    {
        var text = new StringBuilder("v1|").Append(table.ServerName).Append('|').Append(table.LocalName).Append('|').Append(table.KeyColumn).Append(':').Append(table.KeyType);
        foreach (var column in table.Columns) text.Append('|').Append(column.Name).Append(':').Append(column.Type).Append(':').Append(column.Nullable);
        foreach (var index in table.Indexes) text.Append("|ix:").Append(index.Name).Append(':').Append(index.Unique).Append(':').AppendJoin(',', index.Columns);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())).AsSpan(0, 16));
    }
}
