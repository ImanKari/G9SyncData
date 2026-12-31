namespace G9SyncData.Server.PostgreSql;

/// <summary>
///     How change capture is doing: the answer of <see cref="G9CPostgresSyncStore.GetCaptureStatusAsync" />, made for a host's health
///     check. <see cref="IsReady" /> is the verdict; the rest says why.
/// </summary>
public sealed record G9CPostgresCaptureStatus
{
    /// <summary>The capture mode this process runs with.</summary>
    public G9EPostgresCaptureMode Mode { get; init; }

    /// <summary>The store has started: capture is installed and the model matches the database.</summary>
    public bool IsInitialized { get; init; }

    /// <summary>
    ///     Every committed server change reaches the devices. Trigger mode: the store has started. WAL mode: also the slot exists, some node
    ///     reads it, it has all its WAL, every table has its baseline and no rescan is pending. Not ready never means a push is unsafe:
    ///     pushes record the rows they touch themselves, only changes by other writers arrive later.
    /// </summary>
    public bool IsReady { get; init; }

    /// <summary>The configured replication slot; null in trigger mode.</summary>
    public string? SlotName { get; init; }

    /// <summary>The slot exists in this database.</summary>
    public bool SlotExists { get; init; }

    /// <summary>A process - this one or another node - reads the slot now.</summary>
    public bool IsSlotActive { get; init; }

    /// <summary>PostgreSQL's <c>wal_status</c>: <c>reserved</c> or <c>extended</c> is healthy, <c>unreserved</c> or <c>lost</c> means a gap.</summary>
    public string? WalStatus { get; init; }

    /// <summary>WAL kept on disk for this slot. Growing without end means nobody reads it.</summary>
    public long? RetainedWalBytes { get; init; }

    /// <summary>What may still be written before the slot is lost; null when <c>max_slot_wal_keep_size</c> sets no limit.</summary>
    public long? SafeWalBytes { get; init; }

    /// <summary>A capture gap is still being repaired: changes made while no slot recorded may be missing until it ends.</summary>
    public bool IsRescanPending { get; init; }

    /// <summary>Tables (<c>schema.table</c>) whose baseline is not complete. Triggers record their writers until it is.</summary>
    public IReadOnlyList<string> TablesWithoutBaseline { get; init; } = [];

    /// <summary>Slots this installation stopped using and could not drop yet. Each retains WAL until its reader ends.</summary>
    public IReadOnlyList<string> SlotsToDrop { get; init; } = [];

    /// <summary>
    ///     The last failure of the consumer in THIS process; null while it reads. On all nodes but one it says that the slot is in use, which
    ///     is how they stand by.
    /// </summary>
    public string? LastConsumerError { get; init; }
}
