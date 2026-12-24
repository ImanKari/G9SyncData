using System.Runtime.CompilerServices;
using G9SyncData.Protocol;
using G9SyncData.Protocol.RowBatch;
using G9SyncData.Server.PostgreSql.Internal;
using G9SyncData.Server.Storage;
using Npgsql;
using NpgsqlTypes;

namespace G9SyncData.Server.PostgreSql;

/// <summary>
///     A delta part of a real scope (ADR-0106): the keys are found ONCE, when the plan counts them, and the pages read them by key.
///     <para>
///         <b>Why.</b> The part used to be one statement with <c>deleted OR row is gone OR coalesce(scope, false)</c>, run once for the count
///         and again for the read. That <c>OR</c> hides the scope from the planner, so a site's delta was paid by the changes of every other
///         site: an old cursor of one farm cost 6-11 s to plan and 6-8 s to read 0 rows (a field report: 360,000 changes of other farms).
///     </para>
///     <para>
///         <b>How.</b> The three cases are three statements of a <c>UNION ALL</c>: the scope is then a plain condition of a join, and
///         PostgreSQL starts from the changes or from the scope's rows, whichever is fewer. Few keys travel in the plan's token, more are kept
///         as a key set (ADR-0030), none means the part is not planned at all.
///     </para>
///     <para>
///         <b>Correctness never depends on the keys.</b> A page checks the window again: a row changed after the plan is no longer visible in
///         the plan's snapshot and belongs to the next delta, as before. A lost set is rebuilt from the same window.
///     </para>
/// </summary>
public sealed partial class G9CPostgresSyncStore
{
    /// <summary>A delta of at most this many keys travels in the plan's token (a GUID key is 39 bytes there).</summary>
    private const int InlineDeltaKeys = 32;

    /// <summary>The most keys the plan holds in memory to store them as a set; a larger delta's set is built by its own statement.</summary>
    private const int BufferedDeltaKeys = 20_000;

    private bool UsesDeltaKeys(G9CStorePartRequest request, PgScope scope) => request.Kind == G9EPullPartKind.Delta && UsesKeyTable(scope);

    private static string DeltaWindow(string alias) =>
        $"{alias}.xid >= pg_snapshot_xmin(@g9_prev::pg_snapshot) AND NOT pg_visible_in_snapshot({alias}.xid, @g9_prev::pg_snapshot) " +
        $"AND pg_visible_in_snapshot({alias}.xid, @g9_new::pg_snapshot)";

    private static void BindDeltaWindow(NpgsqlParameterCollection parameters, G9CStorePartRequest request)
    {
        parameters.Add(P("g9_prev", NpgsqlDbType.Text,
            request.PreviousSnapshot ?? throw new InvalidOperationException("A delta part needs a previous snapshot.")));
        parameters.Add(P("g9_new", NpgsqlDbType.Text, request.NewSnapshot));
    }

    /// <summary>
    ///     The keys of a delta: rows deleted in the window, rows changed in it that the scope admits, and changed rows that are gone without a
    ///     recorded delete (a TRUNCATE, or WAL capture not there yet). No <c>coalesce</c>: a NULL condition rejects the row here too.
    /// </summary>
    private static string BuildDeltaKeysSql(PgTable table, G9CStorePartRequest request, PgScope scope)
    {
        var key = table.Key.Quoted;
        var changed = $"SELECT k.{key} FROM {table.TrackingName} AS k";
        return $"""
            {changed} WHERE {DeltaWindow("k")} AND k.deleted
            UNION ALL
            {changed} JOIN {table.BaseName} AS t ON t.{key} = k.{key} WHERE {DeltaWindow("k")} AND NOT k.deleted AND ({BindScope(scope, "t", request.Subscription.Definition, "p_")})
            UNION ALL
            {changed} WHERE {DeltaWindow("k")} AND NOT k.deleted AND NOT EXISTS (SELECT 1 FROM {table.BaseName} AS b WHERE b.{key} = k.{key})
            """;
    }

    /// <summary>Finds and counts a delta's keys: returned when few, stored as the set the read will use when more.</summary>
    private async Task<(long Rows, IReadOnlyList<string>? Keys)> FindDeltaKeysAsync(PgTable table, G9CStorePartRequest request, PgScope scope, CancellationToken ct)
    {
        long rows = 0;
        var keys = new List<string>();
        await using (var connection = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false))
        {
            await using var command = Command(connection, null, BuildDeltaKeysSql(table, request, scope));
            BindSubscription(command.Parameters, request.Subscription, "p_");
            BindScopeParameters(command.Parameters, scope, "p_");
            BindDeltaWindow(command.Parameters, request);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if (++rows <= BufferedDeltaKeys) keys.Add(ReadKey(reader, table));
            }
        }

        if (rows <= InlineDeltaKeys) return (rows, keys);
        await AcquireKeySetAsync(table, request, scope, ct, rows <= BufferedDeltaKeys ? keys : null).ConfigureAwait(false);
        return (rows, null);
    }

    /// <summary>A small delta, read by the keys its token carries.</summary>
    private async IAsyncEnumerable<G9CStorePage> ReadDeltaKeysPartAsync(PgTable table, G9CStorePartRequest request, string? after,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        while (true)
        {
            var page = await ReadDeltaPageAsync(table, request, set: null, after, request.PageRows, cancellationToken).ConfigureAwait(false);
            var isLast = !page.Truncated && page.KeysRead < request.PageRows;
            if (page.Rows > 0) yield return new G9CStorePage(page.Frame!, page.Rows, page.LastKey, isLast);
            if (isLast) yield break;
            after = page.LastKey;
        }
    }

    /// <summary>
    ///     One page of a delta: its keys first, by a range scan of the set or from the token, then their rows by primary key. Kind 0 = no longer
    ///     in the window (changed again, or removed from tracking): read, not sent.
    /// </summary>
    private static string BuildDeltaPageSql(PgTable table, G9CStorePartRequest request, bool fromSet, bool withAfter)
    {
        var key = table.Key.Quoted;
        var when = request.Include.WhenSql is null ? "true" : Bind(request.Include.WhenSql, "t", request.Subscription.Definition);
        var columns = string.Concat(request.Columns.Select(c => ", " + ReadExpression(table, c, "t")));
        var source = fromSet
            ? $"SELECT key FROM {table.KeySetName} WHERE set_id = @g9_set{(withAfter ? " AND key > @g9_after" : string.Empty)}"
            : $"SELECT u.key FROM unnest(@g9_keys) AS u(key){(withAfter ? " WHERE u.key > @g9_after" : string.Empty)}";
        return $"""
            SELECT s.key, coalesce(k.ver, 0),
                   CASE WHEN k.{key} IS NULL THEN 0 WHEN k.deleted OR t.{key} IS NULL THEN 2 WHEN coalesce(({when}), false) THEN 1 ELSE 3 END{columns}
            FROM ({source} ORDER BY key LIMIT @g9_limit) AS s
            LEFT JOIN {table.TrackingName} AS k ON k.{key} = s.key AND {DeltaWindow("k")}
            LEFT JOIN {table.BaseName} AS t ON t.{key} = k.{key}
            ORDER BY s.key
            """;
    }

    private static void BindDeltaPage(NpgsqlParameterCollection parameters, PgTable table, G9CStorePartRequest request, PgKeySet? set, string? after, int limit)
    {
        BindSubscription(parameters, request.Subscription, "p_");
        BindDeltaWindow(parameters, request);
        parameters.Add(set is not null ? P("g9_set", NpgsqlDbType.Bigint, set.SetId) : KeyArrayParameter("g9_keys", table, request.DeltaKeys!));
        if (after is not null) parameters.Add(KeyParameter("g9_after", table, after));
        parameters.Add(P("g9_limit", NpgsqlDbType.Integer, limit));
    }

    private async Task<(byte[]? Frame, int Rows, int KeysRead, string? LastKey, bool Truncated, long Bytes)> ReadDeltaPageAsync(PgTable table,
        G9CStorePartRequest request, PgKeySet? set, string? after, int limit, CancellationToken cancellationToken)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Command(connection, null, BuildDeltaPageSql(table, request, set is not null, after is not null));
        BindDeltaPage(command.Parameters, table, request, set, after, limit);

        var types = request.Columns.Select(c => c.Type).ToArray();
        using var writer = new G9CRowBatchWriter();
        List<(string Key, long Version)>? tombstones = null;
        List<(string Key, long Version)>? moveOuts = null;
        var rows = 0;
        var keys = 0;
        var truncated = false;
        string? lastKey = null;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                keys++;
                var version = reader.GetInt64(1);
                switch (reader.GetInt32(2))
                {
                    case 1:
                        if (!writer.InSection) writer.BeginSection(G9ERowBatchOp.Upsert, table.TableId, table.Model.KeyType, types);
                        lastKey = BeginRow(writer, reader, table, version);
                        for (var i = 0; i < types.Length; i++) WriteValue(writer, reader, 3 + i, types[i]);
                        writer.EndRow();
                        rows++;
                        truncated = PageFull(request.MaxPageBytes, writer);
                        break;
                    case 2:
                        (tombstones ??= []).Add((lastKey = ReadKey(reader, table), version));
                        rows++;
                        break;
                    case 3:
                        (moveOuts ??= []).Add((lastKey = ReadKey(reader, table), version));
                        rows++;
                        break;
                    default:
                        lastKey = ReadKey(reader, table);
                        break;
                }

                if (truncated) break;
            }
        }

        if (rows == 0) return (null, 0, keys, lastKey, truncated, 0);
        long bytes = writer.Length;
        if (writer.InSection) writer.EndSection();
        AppendKeySection(writer, G9ERowBatchOp.Tombstone, table, tombstones);
        AppendKeySection(writer, G9ERowBatchOp.MoveOut, table, moveOuts);
        return (writer.ToFrame(version: request.FrameVersion), rows, keys, lastKey, truncated, bytes);
    }
}
