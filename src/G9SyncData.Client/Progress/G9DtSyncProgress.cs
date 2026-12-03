namespace G9SyncData.Client.Progress;

/// <summary>Phases of a sync run, in execution order.</summary>
public enum G9ESyncPhase : byte
{
    Queued = 0,
    Connecting = 1,
    Pushing = 2,
    Reconciling = 3,
    Planning = 4,
    Downloading = 5,
    Applying = 6,
    PostStep = 7,
    Completed = 8,
    Canceled = 9,
    Failed = 10
}

/// <summary>What a reconciliation is doing, inside <see cref="G9ESyncPhase.Reconciling" /> (ADR-0083).</summary>
public enum G9EReconcileStep : byte
{
    /// <summary>Not reconciling.</summary>
    None = 0,

    /// <summary>Hashing the device's rows: RowsDone / RowsTotal = tables digested / tables.</summary>
    Digesting = 1,

    /// <summary>Receiving the server's keys of the buckets that differ: RowsDone = keys listed (RowsTotal 0, not known ahead).</summary>
    Listing = 2,

    /// <summary>Fetching the rows that differ: RowsDone / RowsTotal = rows fetched / rows to fetch of <c>Table</c>.</summary>
    Fetching = 3,

    /// <summary>Applying fetched rows: RowsDone / RowsTotal = rows applied / rows to fetch of <c>Table</c>.</summary>
    Applying = 4,

    /// <summary>The server judged the difference a download: RowsDone / RowsTotal = rows estimated to differ / rows; the pull follows.</summary>
    HandedOver = 5
}

/// <summary>What the <see cref="G9ESyncPhase.Applying" /> phase is doing (1.5.26).</summary>
public enum G9EApplyStep : byte
{
    /// <summary>Writing rows: RowsDone / RowsTotal = rows applied / rows downloaded. Also the value outside Applying.</summary>
    Rows = 0,

    /// <summary>
    ///     Moving out rows the server no longer sends: the sweep after a reconciliation handed over (ADR-0083), or a large MoveOut
    ///     section. RowsDone / RowsTotal = rows moved out / rows to move out; <c>Table</c> = the table being moved out.
    /// </summary>
    MovingOut = 1
}

/// <summary>A step of an apply, reported by a store through the rows-applied progress when that progress also implements this one.</summary>
public readonly record struct G9CApplyStepProgress(G9EApplyStep Step, long Done, long Total, string? Table);

/// <summary>
///     One progress sample. <see cref="Overall" /> is guaranteed monotonic within a run and reaches 1.0 only when the run
///     completed. The library emits numbers and phases; localising them is the app's job.
/// </summary>
/// <param name="RunId">The run.</param>
/// <param name="Phase">Current phase.</param>
/// <param name="Overall">0..1, monotonic.</param>
/// <param name="PhaseFraction">0..1 inside the phase.</param>
/// <param name="RowsDone">Rows pushed / downloaded / applied so far in the phase.</param>
/// <param name="RowsTotal">Rows expected in the phase (known before the data moves).</param>
/// <param name="BytesDone">Wire bytes so far (download).</param>
/// <param name="BytesTotal">Estimated wire bytes.</param>
/// <param name="SubscriptionKey">Subscription being worked on, when meaningful.</param>
/// <param name="Table">Table being worked on, when meaningful.</param>
/// <param name="RowsPerSecond">Current phase throughput.</param>
/// <param name="Eta">Estimated time to completion of the run.</param>
/// <param name="QueuedBehind">Runs waiting behind this one (the "queued" badge).</param>
/// <param name="PostStepName">Name of the running post-step.</param>
/// <param name="CancelPending">Cancel requested; the run is finishing a non-interruptible step.</param>
public sealed record G9DtSyncProgress(
    Guid RunId,
    G9ESyncPhase Phase,
    double Overall,
    double PhaseFraction,
    long RowsDone,
    long RowsTotal,
    long BytesDone,
    long BytesTotal,
    string? SubscriptionKey,
    string? Table,
    double RowsPerSecond,
    TimeSpan? Eta,
    int QueuedBehind,
    string? PostStepName,
    bool CancelPending)
{
    /// <summary>The reconciliation's step while <see cref="Phase" /> is <see cref="G9ESyncPhase.Reconciling" />; otherwise None (ADR-0083).</summary>
    public G9EReconcileStep ReconcileStep { get; init; }

    /// <summary>The apply's step while <see cref="Phase" /> is <see cref="G9ESyncPhase.Applying" /> (MovingOut: "removing rows the server no longer sends"); otherwise Rows (1.5.26).</summary>
    public G9EApplyStep ApplyStep { get; init; }
}
