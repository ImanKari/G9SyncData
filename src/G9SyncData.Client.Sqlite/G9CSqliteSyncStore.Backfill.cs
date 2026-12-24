using System.Globalization;
using System.Text.Json;
using G9SyncData.Client;
using G9SyncData.Client.Sqlite.Internal;
using G9SyncData.Client.Sqlite.Native;
using G9SyncData.Protocol;
using G9SyncData.Client.Storage;

namespace G9SyncData.Client.Sqlite;

/// <summary>
///     Which subscriptions brought the values of a column the server newly serves (ADR-0103). The server fills such a column only for the
///     subscriptions of the run that asks, so "asked" is not "filled": a column is done when every subscription that holds rows of the table
///     was covered. Progress lives in <c>g9_meta</c> as <c>{ tid: { column: [subscription keys] } }</c> - the TypeScript store's format - and
///     moves in the transaction of the cursors.
/// </summary>
public sealed partial class G9CSqliteSyncStore
{
    private const string BackfillCoveredKey = "backfill_covered";

    private sealed record BackfillHolder(string Key, string Name, bool HasCursor);

    /// <inheritdoc />
    public async Task<IReadOnlyList<G9DtBackfillRequest>> GetPendingBackfillsAsync(IReadOnlyCollection<string> subscriptions, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subscriptions);
        var pending = await GetPendingBackfillsAsync(cancellationToken).ConfigureAwait(false);
        if (pending.Count == 0) return pending;
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var covered = ReadBackfillCovered(Meta(connection, null, BackfillCoveredKey));
        var definitions = ReadBackfillDefinitions(connection, null);
        var selected = subscriptions.ToHashSet(StringComparer.Ordinal);
        var holders = ReadBackfillHolders(connection, null).Where(h => h.HasCursor && selected.Contains(h.Key)).ToList();
        var result = new List<G9DtBackfillRequest>();
        foreach (var request in pending)
        {
            if (!_byServerId.TryGetValue(request.TableId, out var table) || table.Negotiated is null) continue;
            var mine = holders.Where(h => Includes(definitions, h.Name, table.Negotiated.Name) != false).ToList();
            var columns = request.Columns.Where(c => mine.Exists(h => !CoveredBy(covered, table.Tid, c).Contains(h.Key))).ToList();
            if (columns.Count > 0) result.Add(new G9DtBackfillRequest { TableId = request.TableId, Columns = columns });
        }

        return result;
    }

    /// <summary>
    ///     In the transaction that moves the cursors: records what this pull covered - the subscriptions with a backfill part, and those
    ///     downloaded whole - and returns the tables whose columns are complete now, already persisted.
    /// </summary>
    private List<(LocalTable Table, List<string> Synced)> SettleBackfills(SqliteConnection connection, SqliteTransaction transaction, G9CStagedPull staged)
    {
        var updates = new List<(LocalTable Table, List<string> Synced)>();
        var open = _byServerId.Values.Where(t => t.Negotiated is not null)
            .Select(t => (Table: t, Missing: t.Negotiated!.Columns.Select(c => c.Name).Where(n => !t.SyncedColumns.Contains(n, StringComparer.OrdinalIgnoreCase)).ToList()))
            .Where(t => t.Missing.Count > 0).ToList();
        if (open.Count == 0) return updates;

        var before = Meta(connection, transaction, BackfillCoveredKey);
        var covered = ReadBackfillCovered(before);
        var definitions = ReadBackfillDefinitions(connection, transaction);
        var holders = ReadBackfillHolders(connection, transaction);
        var whole = staged.Plan.Cursors.Where(c => staged.PlannedFromCursors.TryGetValue(c.Key, out var from) && from is null)
            .Select(c => c.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var (table, missing) in open)
        {
            var negotiated = table.Negotiated!;
            var asked = staged.Backfills.FirstOrDefault(b => b.TableId == negotiated.TableId)?.Columns ?? [];
            var parts = staged.Plan.Parts.Where(p => p.Kind == G9EPullPartKind.Backfill && p.TableId == negotiated.TableId).Select(p => p.SubscriptionKey).ToList();
            var columns = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            var filled = new List<string>();
            foreach (var column in missing)
            {
                var by = CoveredBy(covered, table.Tid, column).ToHashSet(StringComparer.Ordinal);
                if (asked.Contains(column, StringComparer.OrdinalIgnoreCase)) by.UnionWith(parts);
                by.UnionWith(holders.Where(h => whole.Contains(h.Key) && Includes(definitions, h.Name, negotiated.Name) == true).Select(h => h.Key));
                if (by.Count == 0) continue;
                // A subscription whose definition the device is not told (ADR-0048) counts as a holder: its rows are still here, and still
                // without the value.
                if (holders.TrueForAll(h => !h.HasCursor || by.Contains(h.Key) || Includes(definitions, h.Name, negotiated.Name) == false)) filled.Add(column);
                else columns[column.ToLowerInvariant()] = by.ToList();
            }

            var tid = table.Tid.ToString(CultureInfo.InvariantCulture);
            if (columns.Count > 0) covered[tid] = columns;
            else covered.Remove(tid);
            if (filled.Count == 0) continue;
            var synced = table.SyncedColumns.Concat(filled).ToList();
            Exec(connection, transaction, "UPDATE g9_tables SET synced_columns = $c WHERE tid = $t",
                ("$c", JsonSerializer.Serialize(synced, G9SyncClientJsonContext.Default.ListString)), ("$t", table.Tid));
            updates.Add((table, synced));
        }

        var after = covered.Count == 0 ? null : JsonSerializer.Serialize(covered, G9SyncClientJsonContext.Default.DictionaryStringDictionaryStringListString);
        if (!string.Equals(after, before, StringComparison.Ordinal)) SetMeta(connection, transaction, BackfillCoveredKey, after);
        return updates;
    }

    private static Dictionary<string, Dictionary<string, List<string>>> ReadBackfillCovered(string? json)
    {
        if (json is null) return [];
        try
        {
            return JsonSerializer.Deserialize(json, G9SyncClientJsonContext.Default.DictionaryStringDictionaryStringListString) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static List<string> CoveredBy(Dictionary<string, Dictionary<string, List<string>>> covered, long tid, string column) =>
        covered.TryGetValue(tid.ToString(CultureInfo.InvariantCulture), out var columns) && columns.TryGetValue(column.ToLowerInvariant(), out var keys) ? keys : [];

    private static List<G9DtSubscriptionDefinition> ReadBackfillDefinitions(SqliteConnection connection, SqliteTransaction? transaction) =>
        Meta(connection, transaction, "definitions_json") is { } json
            ? JsonSerializer.Deserialize(json, G9SyncJsonContext.Default.ListG9DtSubscriptionDefinition) ?? []
            : [];

    private static List<BackfillHolder> ReadBackfillHolders(SqliteConnection connection, SqliteTransaction? transaction)
    {
        var holders = new List<BackfillHolder>();
        using var command = Command(connection, transaction, "SELECT key, name, cursor IS NOT NULL FROM g9_subscriptions");
        using var reader = command.ExecuteReader();
        while (reader.Read()) holders.Add(new BackfillHolder(reader.GetString(0), reader.GetString(1), reader.GetInt64(2) != 0));
        return holders;
    }

    /// <summary>Whether a subscription's definition includes the table; null = the device is not told the definition now.</summary>
    private static bool? Includes(List<G9DtSubscriptionDefinition> definitions, string name, string table) =>
        definitions.Find(d => string.Equals(d.Name, name, StringComparison.Ordinal))?.Tables.Contains(table, StringComparer.OrdinalIgnoreCase);
}
