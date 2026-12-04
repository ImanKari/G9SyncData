using System.Globalization;
using System.Text;

namespace G9SyncData.Server.PostgreSql;

/// <summary>
///     What <see cref="G9CPostgresSyncStore.RetireTablesOutsideModelAsync" /> does (ADR-0088). The defaults only REPORT: nothing changes
///     until <see cref="Apply" /> is true.
/// </summary>
public sealed class G9CPostgresRetirementOptions
{
    /// <summary>False (default): a dry run - every check runs, nothing is locked or changed, and the report says what would happen and why.</summary>
    public bool Apply { get; init; }

    /// <summary>
    ///     Registered tables to consider, as <c>schema.table</c> (exact case). Null (default): every registered table outside this store's
    ///     model. A name in the model is reported as <see cref="G9EPostgresRetirementOutcome.SkippedInModel" />, an unknown one as
    ///     <see cref="G9EPostgresRetirementOutcome.NotRegistered" />.
    /// </summary>
    public IReadOnlyCollection<string>? Tables { get; init; }

    /// <summary>
    ///     A table is kept while any server node whose model has it was seen within this period: every node of 1.5.30+ records the tables of
    ///     its model at startup and on every cleanup pass (<c>G9CSyncServerOptions.CleanupInterval</c>, default 6 h). Keep it above the
    ///     longest CleanupInterval of every node. Nodes of 1.5.29 and older record nothing: stop or upgrade them first. Default 24 h;
    ///     <see cref="TimeSpan.Zero" /> skips the check (only when you know no such node runs).
    /// </summary>
    public TimeSpan QuietPeriod { get; init; } = TimeSpan.FromHours(24);

    /// <summary>
    ///     How long one table's retirement may wait for a lock (its registration row, its base table's triggers). On a timeout the table
    ///     is skipped and reported (<see cref="G9EPostgresRetirementOutcome.SkippedLockTimeout" />); writers of the base table wait at
    ///     most this long behind it. Default 2 s.
    /// </summary>
    public TimeSpan LockTimeout { get; init; } = TimeSpan.FromSeconds(2);
}

/// <summary>What happened to one registered table.</summary>
public enum G9EPostgresRetirementOutcome
{
    /// <summary>Dry run: every check passed; <see cref="G9CPostgresRetiredTable.Statements" /> is what an applied run executes.</summary>
    WouldRetire = 0,

    /// <summary>Its triggers, capture functions, tracking and key-set tables and its registration are gone; the base table is untouched.</summary>
    Retired = 1,

    /// <summary>The table is in this store's model: never retired.</summary>
    SkippedInModel = 2,

    /// <summary>No registration of that name (already retired, or never captured).</summary>
    NotRegistered = 3,

    /// <summary>A server node whose model has the table was seen within <see cref="G9CPostgresRetirementOptions.QuietPeriod" />.</summary>
    SkippedRecentlySeen = 4,

    /// <summary>Upload effects of the table are still queued (pending or failed): they are never discarded.</summary>
    SkippedPendingWork = 5,

    /// <summary>A lock was not granted within <see cref="G9CPostgresRetirementOptions.LockTimeout" />; nothing changed.</summary>
    SkippedLockTimeout = 6,

    /// <summary>A server node is initialising (it holds the install lock); nothing changed. Run again later.</summary>
    SkippedBusy = 7,

    /// <summary>The database role may not drop an object; nothing changed. <see cref="G9CPostgresRetiredTable.Statements" /> is the script for its owner.</summary>
    SkippedPermission = 8,

    /// <summary>Its capture objects would share names with a table of the model; nothing changed.</summary>
    SkippedNameClash = 9,

    /// <summary>A statement failed (for example an object of the application depends on the tracking table); nothing changed.</summary>
    Failed = 10
}

/// <summary>One registered table in a retirement report.</summary>
public sealed class G9CPostgresRetiredTable
{
    /// <summary><c>schema.table</c> as registered.</summary>
    public required string Table { get; init; }

    /// <summary>The registration's id; 0 when there is none.</summary>
    public int TableId { get; init; }

    public G9EPostgresRetirementOutcome Outcome { get; init; }

    /// <summary>Why, in one sentence.</summary>
    public required string Reason { get; init; }

    /// <summary>Whether the base table exists. It is never altered beyond losing the library's triggers, and never dropped.</summary>
    public bool BaseTableExists { get; init; }

    /// <summary>When a node last recorded the table in its model (UTC), if known.</summary>
    public DateTimeOffset? LastSeenUtc { get; init; }

    /// <summary>Queued upload effects of the table (pending and failed).</summary>
    public long PendingEffects { get; init; }

    /// <summary>The statements a retirement runs, in order, in one transaction (empty when the table is skipped before they are known).</summary>
    public IReadOnlyList<string> Statements { get; init; } = [];
}

/// <summary>The report of <see cref="G9CPostgresSyncStore.RetireTablesOutsideModelAsync" />.</summary>
public sealed class G9CPostgresRetirementResult
{
    /// <summary>False for a dry run.</summary>
    public bool Applied { get; init; }

    public List<G9CPostgresRetiredTable> Tables { get; } = [];

    /// <summary>The report as text, one table per line followed by its statements - for a log or a review.</summary>
    public string Describe()
    {
        var text = new StringBuilder();
        text.Append(Applied ? "G9SyncData capture retirement" : "G9SyncData capture retirement (dry run)").Append(": ")
            .Append(Tables.Count.ToString(CultureInfo.InvariantCulture)).AppendLine(" table(s)");
        foreach (var table in Tables)
        {
            text.Append("- ").Append(table.Table).Append(" (id ").Append(table.TableId.ToString(CultureInfo.InvariantCulture)).Append("): ")
                .Append(table.Outcome).Append(" - ").AppendLine(table.Reason);
            foreach (var statement in table.Statements) text.Append("    ").Append(statement).AppendLine(";");
        }

        return text.ToString();
    }
}
