namespace G9SyncData.Server.PostgreSql.Capture;

/// <summary>A replication slot of this database.</summary>
internal sealed record G9CPostgresSlot(bool Active, string? WalStatus, string? Position)
{
    /// <summary>'unreserved' and 'lost' mean the WAL it needed is gone, or about to be; null, that its creation never finished.</summary>
    public bool Healthy => WalStatus is "reserved" or "extended";

    /// <summary>
    ///     Slot names are unique in the whole cluster, not in a database (ADR-0117): the slot of that name may be another database's, or
    ///     another program's. Reading it would record nothing of this database and take the changes away from its owner.
    /// </summary>
    public static void Check(string slot, string? plugin, string? database, string currentDatabase)
    {
        if (!string.Equals(database, currentDatabase, StringComparison.Ordinal))
        {
            throw new G9CSyncException(G9SyncErrorCodes.ModelInvalid,
                $"Replication slot '{slot}' belongs to {(database is null ? "physical replication" : $"database '{database}'")}, not to '{currentDatabase}'. Slot names are " +
                "unique in the whole PostgreSQL cluster: give every database its own Wal.SlotName. Nothing was changed.");
        }

        if (!string.Equals(plugin, "pgoutput", StringComparison.Ordinal))
        {
            throw new G9CSyncException(G9SyncErrorCodes.ModelInvalid,
                $"Replication slot '{slot}' uses the output plugin '{plugin}', so another program owns it; G9SyncData needs one of 'pgoutput'. Set another Wal.SlotName. Nothing was changed.");
        }
    }
}
