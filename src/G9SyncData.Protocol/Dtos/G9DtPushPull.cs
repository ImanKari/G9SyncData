namespace G9SyncData.Protocol;

/// <summary>
///     The column order the client uses for one table: the order of values inside push frames, and the columns a pull
///     must return. The server is stateless, so every request that moves rows names its columns.
/// </summary>
public sealed class G9DtTableColumns
{
    public int TableId { get; set; }
    public List<string> Columns { get; set; } = [];

    /// <summary>
    ///     Push only (ADR-0082): the merge columns whose BASE values ride in this table's <c>Upsert</c> sections of the push frames, in that
    ///     section's column order. Each base row is the device's key, a presence mask in the version field (bit i = a base for
    ///     <c>MergeColumns[i]</c>) and the values. Empty from older clients and for tables without declared merges.
    /// </summary>
    public List<string> MergeColumns { get; set; } = [];
}

public sealed class G9DtPushRequest
{
    public Guid ClientId { get; set; }

    /// <summary>Client-assigned, monotonic per client. A batch id at or below the last applied one is acknowledged, never re-applied.</summary>
    public long BatchId { get; set; }

    /// <summary>The client's subscriptions; write authorisation checks rows against these scopes.</summary>
    public List<G9DtSubscriptionRef> Subscriptions { get; set; } = [];

    public List<G9DtTableColumns> Tables { get; set; } = [];

    /// <summary>Commands to execute, in device order, before the rows (ADR-0025).</summary>
    public List<G9DtCommand> Commands { get; set; } = [];

    /// <summary>
    ///     The columns the device holds for every table, in its order. Sent with commands, so the server can return canonical rows
    ///     for tables the push itself does not carry.
    /// </summary>
    public List<G9DtTableColumns> HeldTables { get; set; } = [];

    /// <summary>
    ///     The newest G9RowBatch body layout the client reads (ADR-0040): 2 = column-grouped. Absent (0) from older clients, which get
    ///     layout 1. The server answers with at most this.
    /// </summary>
    public int FrameVersion { get; set; }
}

public sealed class G9DtAcceptedRows
{
    public int TableId { get; set; }
    public List<string> Keys { get; set; } = [];

    /// <summary>The server version of each accepted row after the push (0 when the delete removed nothing tracked).</summary>
    public List<long> Versions { get; set; } = [];

    public List<bool> Deleted { get; set; } = [];
}

public sealed class G9DtRowRejection
{
    public int TableId { get; set; }
    public string Key { get; set; } = string.Empty;
    public string Code { get; set; } = G9SyncErrorCodes.RejectConstraint;
    public string? Message { get; set; }
    public string? SqlState { get; set; }
    public string? Constraint { get; set; }
    public string? Column { get; set; }
    public string? Details { get; set; }
}

public sealed class G9DtRowConflict
{
    public int TableId { get; set; }
    public string Key { get; set; } = string.Empty;
    public string Code { get; set; } = G9SyncErrorCodes.ConflictServerWins;

    /// <summary>Bits (in push column order) of columns the server changed after the client's base version; -1 when unknown.</summary>
    public long ServerChangedMask { get; set; }

    /// <summary>True when some of the client's columns were applied (column merge).</summary>
    public bool PartiallyApplied { get; set; }
}

public sealed class G9DtPushResult
{
    public long BatchId { get; set; }
    public bool AlreadyApplied { get; set; }
    public List<G9DtAcceptedRows> Accepted { get; set; } = [];
    public List<G9DtRowRejection> Rejections { get; set; } = [];
    public List<G9DtRowConflict> Conflicts { get; set; } = [];

    /// <summary>G9RowBatch frames with the canonical server rows for conflicted or server-transformed rows.</summary>
    public List<byte[]> CanonicalFrames { get; set; } = [];

    /// <summary>One result per pushed command, in the order sent.</summary>
    public List<G9DtCommandResult> CommandResults { get; set; } = [];

    public G9DtSyncError? Error { get; set; }
}

public sealed class G9DtBackfillRequest
{
    public int TableId { get; set; }
    public List<string> Columns { get; set; } = [];
}

public sealed class G9DtPullRequest
{
    public Guid ClientId { get; set; }
    public List<G9DtSubscriptionRef> Subscriptions { get; set; } = [];

    /// <summary>The negotiated columns the client wants for every table it holds.</summary>
    public List<G9DtTableColumns> Tables { get; set; } = [];

    public List<G9DtBackfillRequest> Backfills { get; set; } = [];

    /// <summary>
    ///     The newest G9RowBatch body layout the client reads (ADR-0040): 2 = column-grouped. Absent (0) from older clients, which get
    ///     layout 1. The server answers with at most this.
    /// </summary>
    public int FrameVersion { get; set; }

    /// <summary>
    ///     Set when the client accepts large first downloads as SQLite snapshot files (ADR-0072). Null - and from every client older than
    ///     the field - means rows only.
    /// </summary>
    public G9DtSnapshotFileRequest? SnapshotFiles { get; set; }
}

public sealed class G9DtPlannedPart
{
    public string SubscriptionKey { get; set; } = string.Empty;

    /// <summary>The table the part reads; 0 for a <see cref="G9EPullPartKind.SnapshotFile" /> part, whose tables are in <see cref="File" />.</summary>
    public int TableId { get; set; }

    public G9EPullPartKind Kind { get; set; }
    public long Rows { get; set; }
    public long EstimatedBytes { get; set; }

    /// <summary>The file a <see cref="G9EPullPartKind.SnapshotFile" /> part delivers; null for every other kind.</summary>
    public G9DtPlannedFile? File { get; set; }
}

public sealed class G9DtSubscriptionCursor
{
    public string Key { get; set; } = string.Empty;
    public string Cursor { get; set; } = string.Empty;
    public string DefinitionHash { get; set; } = string.Empty;
    public string AuthHash { get; set; } = string.Empty;
}

public sealed class G9DtPullPlan
{
    /// <summary>Signed token naming every part. Any server instance can serve it (stateless).</summary>
    public string Token { get; set; } = string.Empty;

    public List<G9DtPlannedPart> Parts { get; set; } = [];
    public long TotalRows { get; set; }
    public long EstimatedBytes { get; set; }

    /// <summary>The cursors to store once every chunk has been applied.</summary>
    public List<G9DtSubscriptionCursor> Cursors { get; set; } = [];

    /// <summary>Subscriptions left out of the plan and why (the client reconciles or reports them).</summary>
    public List<G9DtSubscriptionState> Skipped { get; set; } = [];

    public G9DtSyncError? Error { get; set; }
}

public sealed class G9DtTableDigest
{
    public int TableId { get; set; }

    /// <summary>Computed columns (in order) whose canonical text the client folded into each row hash.</summary>
    public List<string> ComputedColumns { get; set; } = [];

    public long[] Digests { get; set; } = new long[G9CSyncDigest.BucketCount];
    public int[] Counts { get; set; } = new int[G9CSyncDigest.BucketCount];

    /// <summary>
    ///     The sampled buckets (ADR-0083, <see cref="G9CSyncDigest.SampleBuckets" />) whose 256 second-level cells follow in
    ///     <see cref="SampleDigests" /> / <see cref="SampleCounts" />, bucket by bucket, so the server can estimate how many rows really
    ///     differ - a bucket of a large table mismatches when any one of its rows does. Empty from older clients and for small tables.
    /// </summary>
    public List<int> SampleBuckets { get; set; } = [];

    /// <summary>256 cell digests per sampled bucket (XOR of row hashes), in <see cref="SampleBuckets" /> order.</summary>
    public long[] SampleDigests { get; set; } = [];

    /// <summary>256 cell row counts per sampled bucket, in <see cref="SampleBuckets" /> order.</summary>
    public int[] SampleCounts { get; set; } = [];
}

public sealed class G9DtReconcileRequest
{
    public Guid ClientId { get; set; }
    public G9DtSubscriptionRef Subscription { get; set; } = new();
    public List<G9DtTableDigest> Tables { get; set; } = [];

    /// <summary>
    ///     The newest G9RowBatch body layout the client reads (ADR-0040): 2 = column-grouped. Absent (0) from older clients, which get
    ///     layout 1. The server answers with at most this.
    /// </summary>
    public int FrameVersion { get; set; }

    /// <summary>
    ///     The client hands a large difference over to a snapshot pull when the summary says <see cref="G9DtReconcileSummary.HandOver" />,
    ///     and moves out the member rows that snapshot does not deliver (ADR-0083). False from older clients: the server lists keys as before.
    /// </summary>
    public bool HandOver { get; set; }
}

/// <summary>The server's view of one table's difference (ADR-0083), in the reconcile summary.</summary>
public sealed class G9DtTableDifference
{
    public int TableId { get; set; }

    /// <summary>Rows of the table in the subscription: the larger of the server's and the device's count.</summary>
    public long Rows { get; set; }

    /// <summary>Estimated rows that differ (missing on either side or another version), from the buckets and the sampled cells.</summary>
    public long Differing { get; set; }

    /// <summary>Buckets that differ.</summary>
    public int Buckets { get; set; }
}

public sealed class G9DtTableBuckets
{
    public int TableId { get; set; }
    public List<int> Buckets { get; set; } = [];
}

/// <summary>Carried by the final reconcile chunk.</summary>
public sealed class G9DtReconcileSummary
{
    public string Cursor { get; set; } = string.Empty;
    public string DefinitionHash { get; set; } = string.Empty;
    public string AuthHash { get; set; } = string.Empty;
    public List<G9DtTableBuckets> Mismatched { get; set; } = [];

    /// <summary>
    ///     The server judged the difference a download, not a repair (ADR-0083): it listed no keys, and the client clears the cursor so
    ///     the same run pulls the subscription as a staged snapshot. Only for a request with <see cref="G9DtReconcileRequest.HandOver" />.
    /// </summary>
    public bool HandOver { get; set; }

    /// <summary>The server's estimate per table that differs (ADR-0083); empty from older servers.</summary>
    public List<G9DtTableDifference> Differences { get; set; } = [];

    /// <summary>
    ///     Milliseconds from the call's arrival until the server's store started: initialisation, the caller's authorisation, the
    ///     subscription and the wait for a pull slot (ADR-0062). This and the three below say where the server's part of a slow
    ///     reconciliation went (1.5.31, ADR-0089); all 0 from older servers.
    /// </summary>
    public long StartMs { get; set; }

    /// <summary>Milliseconds the server spent until every table's digest was known (connection, snapshot, cache proofs, digest queries).</summary>
    public long DigestMs { get; set; }

    /// <summary>Milliseconds the server spent after the digests: listing the keys of the mismatched buckets and streaming them.</summary>
    public long ListingMs { get; set; }

    /// <summary>Tables whose digest the server's digest cache answered (ADR-0024); the others were read from the database.</summary>
    public int CachedTables { get; set; }
}

public sealed class G9DtFetchRowsRequest
{
    public Guid ClientId { get; set; }
    public G9DtSubscriptionRef Subscription { get; set; } = new();
    public int TableId { get; set; }
    public List<string> Keys { get; set; } = [];
    public List<string> Columns { get; set; } = [];

    /// <summary>
    ///     The newest G9RowBatch body layout the client reads (ADR-0040): 2 = column-grouped. Absent (0) from older clients, which get
    ///     layout 1. The server answers with at most this.
    /// </summary>
    public int FrameVersion { get; set; }
}
