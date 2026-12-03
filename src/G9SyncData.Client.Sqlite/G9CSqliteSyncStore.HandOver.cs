using G9SyncData.Client.Model;
using G9SyncData.Client.Sqlite.Internal;
using G9SyncData.Protocol;
using Microsoft.Extensions.Logging;

namespace G9SyncData.Client.Sqlite;

/// <summary>
///     A reconciliation handed over to a snapshot (ADR-0083). The server listed no keys, so the device cannot tell which member rows
///     left the scope: it marks every member row of the subscription's tables as UNCONFIRMED, the snapshot confirms each row it
///     delivers (the row's metadata upsert or <c>AddMembership</c> clears the bit), and the sweep after the snapshot's last slice moves
///     out what is still unconfirmed - under the subscription's move-out policy, pending changes included, exactly like a
///     reconciliation's move-outs (ADR-0026). Rows stay readable the whole time; nothing is deleted before the snapshot is in.
/// </summary>
public sealed partial class G9CSqliteSyncStore
{
    public bool SupportsSnapshotHandOver => true;

    public async Task<long> MarkForSnapshotAsync(string subscriptionKey, IReadOnlyList<G9DtNegotiatedTable> tables, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subscriptionKey);
        ArgumentNullException.ThrowIfNull(tables);
        EnsureInitialized();
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            using var transaction = connection.BeginTransaction(deferred: false);
            var record = ReadSubscriptions(connection, transaction, subscriptionKey).FirstOrDefault();
            if (record is null || record.Ephemeral) return 0;
            var bit = SqliteSql.Bit(record.Slot);
            long marked = 0;
            foreach (var table in tables)
            {
                var local = FindByServerName(table.Name);
                if (local is null) continue;
                marked += Exec(connection, transaction, "UPDATE g9_rows SET unconfirmed = unconfirmed | $b WHERE tid = $t AND (subs & $b) <> 0 AND deleted = 0",
                    ("$b", bit), ("$t", local.Tid));
            }

            // In the same transaction: a mark without the cleared cursor would wait for a snapshot that never comes (harmless), a cleared
            // cursor without the marks would let the snapshot leave rows that left the scope.
            Exec(connection, transaction, "UPDATE g9_subscriptions SET cursor = NULL WHERE key = $k", ("$k", subscriptionKey));
            transaction.Commit();
            return marked;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    ///     After a staged pull that downloaded <paramref name="subscriptionKey" /> from no cursor: its member rows the snapshot did not
    ///     confirm left the scope. Runs in the last slice's transaction, before the cursor moves.
    /// </summary>
    private void SweepUnconfirmed(ApplyContext context, string subscriptionKey)
    {
        if (!context.Subscriptions.TryGetValue(subscriptionKey, out var subscription) || subscription.Ephemeral) return;
        var bit = SqliteSql.Bit(subscription.Slot);
        var policy = context.Policies.GetValueOrDefault(subscriptionKey, G9EMoveOutPolicy.Delete);
        var rows = new List<(long Tid, string Key)>();
        using (var command = Command(context.Connection, context.Transaction,
                   "SELECT tid, pk FROM g9_rows WHERE unconfirmed <> 0 AND (unconfirmed & $b) <> 0 AND (subs & $b) <> 0 ORDER BY tid, pk"))
        {
            command.Parameters.AddWithValue("$b", bit);
            using var reader = command.ExecuteReader();
            while (reader.Read()) rows.Add((reader.GetInt64(0), reader.GetString(1)));
        }

        var byTid = _byLocal.Values.ToDictionary(t => t.Tid);
        foreach (var (tid, key) in rows)
        {
            if (byTid.TryGetValue(tid, out var table)) MoveOut(context, table, key, subscriptionKey, subscription.Slot, ephemeral: false, policy);
        }

        Exec(context.Connection, context.Transaction, "UPDATE g9_rows SET unconfirmed = unconfirmed & ~$b WHERE unconfirmed <> 0 AND (unconfirmed & $b) <> 0",
            ("$b", bit));
        if (rows.Count > 0) LogSwept(_logger, subscriptionKey, rows.Count);
    }

    [LoggerMessage(EventId = 20123, Level = LogLevel.Information,
        Message = "The snapshot of {Subscription} did not deliver {Rows} row(s) it held before a reconciliation handed over: moved out")]
    private static partial void LogSwept(ILogger logger, string subscription, int rows);
}
