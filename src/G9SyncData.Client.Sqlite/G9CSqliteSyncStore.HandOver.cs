using System.Diagnostics;
using G9SyncData.Client.Model;
using G9SyncData.Client.Progress;
using G9SyncData.Client.Sqlite.Internal;
using G9SyncData.Client.Storage;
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
                if (SqliteSql.IsListSlot(record.Slot))
                {
                    marked += Exec(connection, transaction,
                        "UPDATE g9_members SET unconfirmed = 1 WHERE slot = $s AND tid = $t AND EXISTS (SELECT 1 FROM g9_rows AS r WHERE r.tid = g9_members.tid AND r.pk = g9_members.pk AND r.deleted = 0)",
                        ("$s", record.Slot), ("$t", local.Tid));
                    continue;
                }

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
    /// <summary>
    ///     Set-based (1.5.26), as the TypeScript store's <c>sweepUnconfirmed</c>: the membership of every swept row goes in ONE statement and
    ///     the rows are disposed table by table through <see cref="DisposeReleasedRows" /> in (tid, pk) order, each taking the next clock
    ///     value whether or not it moved - the database the row-by-row <see cref="MoveOut" /> leaves. Reports MovingOut per table.
    /// </summary>
    private void SweepUnconfirmed(ApplyContext context, string subscriptionKey)
    {
        if (!context.Subscriptions.TryGetValue(subscriptionKey, out var subscription) || subscription.Ephemeral) return;
        var started = Stopwatch.StartNew();
        var bit = SqliteSql.Bit(subscription.Slot);
        var list = SqliteSql.IsListSlot(subscription.Slot);
        var policy = context.Policies.GetValueOrDefault(subscriptionKey, G9EMoveOutPolicy.Delete);
        var rows = new List<(long Tid, string Key)>();
        using (var command = Command(context.Connection, context.Transaction, list
                   ? "SELECT tid, pk FROM g9_members WHERE slot = $b AND unconfirmed <> 0 ORDER BY tid, pk"
                   : "SELECT tid, pk FROM g9_rows WHERE unconfirmed <> 0 AND (unconfirmed & $b) <> 0 AND (subs & $b) <> 0 ORDER BY tid, pk"))
        {
            command.Parameters.AddWithValue("$b", list ? subscription.Slot : bit);
            using var reader = command.ExecuteReader();
            while (reader.Read()) rows.Add((reader.GetInt64(0), reader.GetString(1)));
        }

        if (rows.Count > 0)
        {
            context.ReportStep(G9EApplyStep.MovingOut, 0, rows.Count, null);
            if (list)
            {
                Exec(context.Connection, context.Transaction,
                    "DROP TABLE IF EXISTS temp.g9_swept; CREATE TEMP TABLE g9_swept (tid INTEGER NOT NULL, pk TEXT NOT NULL, PRIMARY KEY (tid, pk)) WITHOUT ROWID; " +
                    "INSERT INTO temp.g9_swept (tid, pk) SELECT tid, pk FROM g9_members WHERE slot = $s AND unconfirmed <> 0; " +
                    "DELETE FROM g9_members WHERE slot = $s AND unconfirmed <> 0; " +
                    "UPDATE g9_rows SET subs = subs & $n WHERE (tid, pk) IN (SELECT tid, pk FROM temp.g9_swept) AND " + SqliteSql.InNoList + "; " +
                    "DROP TABLE temp.g9_swept", ("$s", subscription.Slot), ("$n", ~bit));
            }
            else
            {
                Exec(context.Connection, context.Transaction,
                    "UPDATE g9_rows SET unconfirmed = unconfirmed & ~$b WHERE unconfirmed <> 0 AND (unconfirmed & $b) <> 0 AND (subs & $b) = 0", ("$b", bit));
                Exec(context.Connection, context.Transaction,
                    "UPDATE g9_rows SET subs = subs & $n WHERE unconfirmed <> 0 AND (unconfirmed & $b) <> 0 AND (subs & $b) <> 0", ("$n", ~bit), ("$b", bit));
            }

            context.Report.MoveOuts += rows.Count;
            var byTid = _byLocal.Values.ToDictionary(t => t.Tid);
            long done = 0;
            foreach (var group in rows.GroupBy(r => r.Tid))
            {
                var released = group.ToList();
                byTid.TryGetValue(group.Key, out var table);
                if (policy == G9EMoveOutPolicy.Delete)
                {
                    var sequence = context.Clock;
                    DisposeReleasedRows(context.Connection, context.Transaction, released, G9ERevocationReason.LeftScope, subscriptionKey, ref sequence,
                        context.Report, (t, key) => context.AddChanged(t.Model.LocalName, key));
                    context.Clock = sequence;
                }

                done += released.Count;
                context.ReportStep(G9EApplyStep.MovingOut, done, rows.Count, table?.Model.LocalName);
            }
        }

        if (!list)
        {
            Exec(context.Connection, context.Transaction, "UPDATE g9_rows SET unconfirmed = unconfirmed & ~$b WHERE unconfirmed <> 0 AND (unconfirmed & $b) <> 0",
                ("$b", bit));
        }

        if (rows.Count > 0) LogSwept(_logger, subscriptionKey, rows.Count, (long)started.Elapsed.TotalMilliseconds);
    }

    [LoggerMessage(EventId = 20123, Level = LogLevel.Information,
        Message = "The snapshot of {Subscription} did not deliver {Rows} row(s) it held before a reconciliation handed over: moved out in {Ms} ms")]
    private static partial void LogSwept(ILogger logger, string subscription, int rows, long ms);
}
