using System.Globalization;
using System.Text;

namespace G9SyncData.Client.Sqlite;

/// <summary>
///     What <see cref="G9CSqliteSyncStore.RetireOutsideModelAsync" /> does (ADR-0088). The defaults only REPORT: nothing changes until
///     <see cref="Apply" /> is true.
/// </summary>
public sealed class G9CSqliteRetirementOptions
{
    /// <summary>False (default): a dry run - every check runs, nothing changes, and the report says what would happen and why.</summary>
    public bool Apply { get; init; }

    /// <summary>Local tables to consider. Null (default): every table the store registered that is not in its model.</summary>
    public IReadOnlyCollection<string>? Tables { get; init; }

    /// <summary>
    ///     Also drop the local table itself, with its rows. Off by default: the library retires only its own records and triggers, and the
    ///     app may still read the data (or keep it as a local-only table). A table kept for pending changes is never dropped.
    /// </summary>
    public bool DropLocalTables { get; init; }

    /// <summary>
    ///     Remove subscriptions the server no longer defines: the last Hello did not define the name AND the server answered
    ///     <c>G9S-SUB-UNKNOWN</c> for it. Their rows stay where they are (<c>Keep</c>): a subscription the server forgot says nothing about
    ///     whether its data may go. Default true.
    /// </summary>
    public bool RemoveUnknownSubscriptions { get; init; } = true;
}

/// <summary>What happened to one table or subscription.</summary>
public enum G9ESqliteRetirementOutcome
{
    /// <summary>Dry run: every check passed.</summary>
    WouldRetire = 0,

    /// <summary>Its triggers and the library's records of it are gone (and the local table, with <see cref="G9CSqliteRetirementOptions.DropLocalTables" />).</summary>
    Retired = 1,

    /// <summary>It still holds local changes, rejections, queued command rows or quarantined rows: everything is kept.</summary>
    KeptPendingChanges = 2,

    /// <summary>The table is in the store's model: never retired.</summary>
    SkippedInModel = 3,

    /// <summary>The store has no record of that table.</summary>
    NotRegistered = 4
}

/// <summary>One registered table in a retirement report.</summary>
public sealed class G9CSqliteRetiredTable
{
    public required string LocalName { get; init; }

    /// <summary>The store's id of the table; 0 when there is none.</summary>
    public long Tid { get; init; }

    public G9ESqliteRetirementOutcome Outcome { get; init; }

    /// <summary>Why, in one sentence.</summary>
    public required string Reason { get; init; }

    /// <summary>Rows the library tracked for it (its <c>g9_rows</c>).</summary>
    public long TrackedRows { get; init; }

    public long DirtyRows { get; init; }

    public long RejectedRows { get; init; }

    public long PendingCommandRows { get; init; }

    public long QuarantinedRows { get; init; }

    /// <summary>The library's triggers on it (dropped, or that would be).</summary>
    public IReadOnlyList<string> Triggers { get; init; } = [];

    public bool LocalTableExists { get; init; }

    public bool LocalTableDropped { get; init; }
}

/// <summary>One subscription in a retirement report.</summary>
public sealed class G9CSqliteRetiredSubscription
{
    public required string Key { get; init; }

    public required string Name { get; init; }

    /// <summary><see cref="G9ESqliteRetirementOutcome.WouldRetire" /> or <see cref="G9ESqliteRetirementOutcome.Retired" /> (removed).</summary>
    public G9ESqliteRetirementOutcome Outcome { get; init; }

    public required string Reason { get; init; }
}

/// <summary>The report of <see cref="G9CSqliteSyncStore.RetireOutsideModelAsync" />.</summary>
public sealed class G9CSqliteRetirementResult
{
    /// <summary>False for a dry run.</summary>
    public bool Applied { get; init; }

    public List<G9CSqliteRetiredTable> Tables { get; } = [];

    public List<G9CSqliteRetiredSubscription> Subscriptions { get; } = [];

    /// <summary>Triggers the library does not recognise, before. Any one keeps downloads on the slow path (ADR-0034).</summary>
    public List<string> ForeignTriggersBefore { get; } = [];

    /// <summary>The same, after (a dry run: what would remain).</summary>
    public List<string> ForeignTriggersAfter { get; } = [];

    /// <summary>The report as text, one line per table and subscription - for a log or a review.</summary>
    public string Describe()
    {
        var text = new StringBuilder();
        text.Append(Applied ? "G9SyncData device retirement" : "G9SyncData device retirement (dry run)").Append(": ")
            .Append(Tables.Count.ToString(CultureInfo.InvariantCulture)).Append(" table(s), ")
            .Append(Subscriptions.Count.ToString(CultureInfo.InvariantCulture)).Append(" subscription(s); foreign triggers ")
            .Append(ForeignTriggersBefore.Count.ToString(CultureInfo.InvariantCulture)).Append(" -> ")
            .Append(ForeignTriggersAfter.Count.ToString(CultureInfo.InvariantCulture)).AppendLine();
        foreach (var table in Tables)
        {
            text.Append("- table ").Append(table.LocalName).Append(": ").Append(table.Outcome).Append(" - ").AppendLine(table.Reason);
        }

        foreach (var subscription in Subscriptions)
        {
            text.Append("- subscription ").Append(subscription.Key).Append(": ").Append(subscription.Outcome).Append(" - ").AppendLine(subscription.Reason);
        }

        return text.ToString();
    }
}
