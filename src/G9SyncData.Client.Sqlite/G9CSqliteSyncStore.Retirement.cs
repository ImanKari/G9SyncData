using System.Globalization;
using System.Text.Json;
using G9SyncData.Client.Sqlite.Internal;
using G9SyncData.Client.Sqlite.Native;
using G9SyncData.Protocol;
using Microsoft.Extensions.Logging;

namespace G9SyncData.Client.Sqlite;

/// <summary>Retiring what the store keeps for tables and subscriptions the model no longer has (ADR-0088).</summary>
public sealed partial class G9CSqliteSyncStore
{
    /// <summary>
    ///     Retires the library's records and triggers of tables the store registered that are no longer in its model - their
    ///     <c>g9_tables</c> row, every metadata row of that table id and every <c>g9_{table}_{kind}</c> trigger - and removes subscriptions
    ///     the server no longer defines. The local table and its rows stay unless <see cref="G9CSqliteRetirementOptions.DropLocalTables" />.
    ///     A table with pending local changes, rejections, queued command rows or quarantined rows is KEPT whole and reported. A dry run
    ///     unless <see cref="G9CSqliteRetirementOptions.Apply" />; one transaction per table; running it again does nothing more.
    /// </summary>
    /// <remarks>
    ///     Why it matters: a table outside the model is not recognised as the library's, so its leftover triggers count as foreign and keep
    ///     every download on the slow path (ADR-0034); a subscription the server dropped fails every run with <c>G9S-SUB-UNKNOWN</c>. A table
    ///     the model gains again later gets a new id and adopts the rows found in it, as any new table does.
    /// </remarks>
    public async Task<G9CSqliteRetirementResult> RetireOutsideModelAsync(G9CSqliteRetirementOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new G9CSqliteRetirementOptions();
        EnsureInitialized();
        var result = new G9CSqliteRetirementResult { Applied = options.Apply };
        var unknown = new List<G9CSyncSubscriptionRecordName>();

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            result.ForeignTriggersBefore.AddRange(ForeignTriggerNames(connection, null));

            var registered = new List<(long Tid, string LocalName)>();
            using (var command = Command(connection, null, "SELECT tid, local_name FROM g9_tables ORDER BY tid"))
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read()) registered.Add((reader.GetInt64(0), reader.GetString(1)));
            }

            var wanted = options.Tables is null ? null : new HashSet<string>(options.Tables, StringComparer.OrdinalIgnoreCase);
            if (wanted is not null)
            {
                foreach (var name in wanted.Order(StringComparer.OrdinalIgnoreCase))
                {
                    if (_byLocal.ContainsKey(name))
                    {
                        result.Tables.Add(new G9CSqliteRetiredTable
                        {
                            LocalName = name, Outcome = G9ESqliteRetirementOutcome.SkippedInModel, Reason = "the table is in the store's model", LocalTableExists = true
                        });
                    }
                    else if (!registered.Any(r => string.Equals(r.LocalName, name, StringComparison.OrdinalIgnoreCase)))
                    {
                        result.Tables.Add(new G9CSqliteRetiredTable
                        {
                            LocalName = name, Outcome = G9ESqliteRetirementOutcome.NotRegistered, Reason = "the store has no record of this table"
                        });
                    }
                }
            }

            foreach (var (tid, localName) in registered)
            {
                if (_byLocal.ContainsKey(localName) || (wanted is not null && !wanted.Contains(localName))) continue;
                var entry = RetireTable(connection, tid, localName, options);
                result.Tables.Add(entry);
                if (!options.Apply) LogRetirementPlanned(_logger, "table", entry.LocalName, entry.Outcome, entry.Reason);
                else if (entry.Outcome == G9ESqliteRetirementOutcome.Retired) LogTableRetired(_logger, entry.LocalName, entry.Tid, entry.TrackedRows, entry.Triggers.Count, entry.LocalTableDropped);
                else LogTableKept(_logger, entry.LocalName, entry.Tid, entry.Reason);
            }

            if (options.RemoveUnknownSubscriptions && Meta(connection, null, "definitions_json") is { } json)
            {
                var defined = new HashSet<string>(
                    (JsonSerializer.Deserialize(json, G9SyncJsonContext.Default.ListG9DtSubscriptionDefinition) ?? []).Select(d => d.Name), StringComparer.Ordinal);
                unknown.AddRange(ReadSubscriptions(connection, null, key: null)
                    .Where(s => s.LastErrorCode == G9SyncErrorCodes.UnknownSubscription && !defined.Contains(s.Name))
                    .Select(s => new G9CSyncSubscriptionRecordName(s.Key, s.Name)));
            }

            if (!options.Apply)
            {
                var going = result.Tables.Where(t => t.Outcome == G9ESqliteRetirementOutcome.WouldRetire).SelectMany(t => t.Triggers).ToHashSet(StringComparer.OrdinalIgnoreCase);
                result.ForeignTriggersAfter.AddRange(result.ForeignTriggersBefore.Where(t => !going.Contains(t)));
            }
        }
        finally
        {
            _writeLock.Release();
        }

        // Each through the store's own removal (its own lock and transaction): the record goes, the rows stay where they are.
        foreach (var (key, name) in unknown)
        {
            const string Reason = "the server no longer defines it (G9S-SUB-UNKNOWN); its rows are kept";
            if (options.Apply) await RemoveSubscriptionAsync(key, G9EMoveOutPolicy.Keep, cancellationToken).ConfigureAwait(false);
            var outcome = options.Apply ? G9ESqliteRetirementOutcome.Retired : G9ESqliteRetirementOutcome.WouldRetire;
            result.Subscriptions.Add(new G9CSqliteRetiredSubscription { Key = key, Name = name, Outcome = outcome, Reason = Reason });
            if (options.Apply) LogSubscriptionRetired(_logger, key);
            else LogRetirementPlanned(_logger, "subscription", key, outcome, Reason);
        }

        if (options.Apply)
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            result.ForeignTriggersAfter.AddRange(ForeignTriggerNames(connection, null));
        }

        return result;
    }

    private G9CSqliteRetiredTable RetireTable(SqliteConnection connection, long tid, string localName, G9CSqliteRetirementOptions options)
    {
        // Counted inside the transaction that acts on them: an immediate one takes SQLite's write lock, so an app write through a leftover
        // trigger cannot add a pending change between the count and the deletes.
        using var transaction = connection.BeginTransaction(deferred: !options.Apply);
        long Count(string sql) => Convert.ToInt64(Scalar(connection, transaction, sql, ("$t", tid)), CultureInfo.InvariantCulture);

        var tracked = Count("SELECT count(*) FROM g9_rows WHERE tid = $t");
        var dirty = Count("SELECT count(*) FROM g9_rows WHERE tid = $t AND dirty <> 0");
        var rejected = Count("SELECT count(*) FROM (SELECT pk FROM g9_rows WHERE tid = $t AND rejected <> 0 UNION SELECT pk FROM g9_rejections WHERE tid = $t)");
        var commands = Count("SELECT count(*) FROM g9_command_rows AS r JOIN g9_commands AS c ON c.command_id = r.command_id WHERE r.tid = $t AND c.state = 0");
        var quarantined = Count("SELECT count(*) FROM g9_quarantine WHERE tid = $t");
        var exists = Scalar(connection, transaction, "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $n COLLATE NOCASE", ("$n", localName)) is not null;

        var triggers = new List<string>();
        foreach (var kind in SqliteSql.TriggerKinds)
        {
            var name = SqliteSql.TriggerBareName(localName, kind);
            if (Scalar(connection, transaction, "SELECT 1 FROM sqlite_master WHERE type = 'trigger' AND name = $n COLLATE NOCASE", ("$n", name)) is not null) triggers.Add(name);
        }

        if (dirty + rejected + commands + quarantined > 0)
        {
            return new G9CSqliteRetiredTable
            {
                LocalName = localName, Tid = tid, Outcome = G9ESqliteRetirementOutcome.KeptPendingChanges, TrackedRows = tracked, DirtyRows = dirty,
                RejectedRows = rejected, PendingCommandRows = commands, QuarantinedRows = quarantined, Triggers = triggers, LocalTableExists = exists,
                Reason = $"it holds {dirty} pending change(s), {rejected} rejection(s), {commands} queued command row(s) and {quarantined} quarantined row(s); " +
                         "everything is kept - export or resolve them first"
            };
        }

        var drop = options.DropLocalTables && exists;
        if (options.Apply)
        {
            foreach (var trigger in triggers) Exec(connection, transaction, "DROP TRIGGER IF EXISTS " + SqliteSql.Quote(trigger));
            foreach (var table in SqliteSql.TidTables) Exec(connection, transaction, $"DELETE FROM {table} WHERE tid = $t", ("$t", tid));
            Exec(connection, transaction, "DELETE FROM g9_tables WHERE tid = $t", ("$t", tid));
            if (drop) Exec(connection, transaction, "DROP TABLE " + SqliteSql.Quote(localName));
            transaction.Commit();
        }

        return new G9CSqliteRetiredTable
        {
            LocalName = localName, Tid = tid, Outcome = options.Apply ? G9ESqliteRetirementOutcome.Retired : G9ESqliteRetirementOutcome.WouldRetire,
            TrackedRows = tracked, Triggers = triggers, LocalTableExists = exists, LocalTableDropped = options.Apply && drop,
            Reason = !exists ? "outside the model, nothing pending; the local table no longer exists"
                : drop ? "outside the model, nothing pending; the local table and its rows are dropped (DropLocalTables)"
                : "outside the model, nothing pending; the local table keeps its rows"
        };
    }

    private readonly record struct G9CSyncSubscriptionRecordName(string Key, string Name);

    [LoggerMessage(EventId = 20125, Level = LogLevel.Information,
        Message = "G9SyncData retired table {Table} (tid {Tid}) outside the model: {Rows} tracked row record(s) and {Triggers} trigger(s) removed, local table dropped: {Dropped}")]
    private static partial void LogTableRetired(ILogger logger, string table, long tid, long rows, int triggers, bool dropped);

    [LoggerMessage(EventId = 20126, Level = LogLevel.Warning, Message = "G9SyncData kept table {Table} (tid {Tid}) outside the model: {Reason}")]
    private static partial void LogTableKept(ILogger logger, string table, long tid, string reason);

    [LoggerMessage(EventId = 20127, Level = LogLevel.Information,
        Message = "G9SyncData removed subscription {Key}: the server no longer defines it (G9S-SUB-UNKNOWN); its rows are kept")]
    private static partial void LogSubscriptionRetired(ILogger logger, string key);

    [LoggerMessage(EventId = 20128, Level = LogLevel.Information, Message = "G9SyncData retirement dry run: {Kind} {Name}: {Outcome} - {Reason}")]
    private static partial void LogRetirementPlanned(ILogger logger, string kind, string name, G9ESqliteRetirementOutcome outcome, string reason);
}
