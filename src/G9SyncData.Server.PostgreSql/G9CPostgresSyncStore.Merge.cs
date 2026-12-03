using System.Globalization;
using System.Text;
using G9SyncData.Protocol.RowBatch;
using G9SyncData.Server.Model;
using G9SyncData.Server.PostgreSql.Internal;
using G9SyncData.Server.Storage;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace G9SyncData.Server.PostgreSql;

/// <summary>
///     Declared merges of JSON and array columns (ADR-0082). The device uploads, for every merge column it changed, the value it last had
///     from the server (its BASE) in an <c>Upsert</c> section of the push frame. Before validators and transformers run, one statement per
///     merge column replaces the staged value of every row whose column the server ALSO changed since the device's base version with the
///     three-way merge of base, server and device (<c>merge_list</c> / <c>merge_object</c>, installed with the store), and marks the column
///     in <c>g9_merged_mask</c>: it is then no conflict, the merged value is applied, and the row goes back to the device as a canonical row.
/// </summary>
/// <remarks>
///     <para>
///         <b>Zero cost when nothing overlaps.</b> A push without bases creates nothing and runs nothing. With bases, the statement joins only
///         the rows the server changed in that column since the base version (the per-column versions the conflict check reads anyway);
///         every other row is left alone and judged exactly as before.
///     </para>
///     <para>
///         ⛔ <b>Never fails a push.</b> The statement runs under a savepoint. A value that is not JSON (or not an array of the column's type)
///         on any side makes it fail; it is then run again with every value checked first (<c>merge_castable</c>, only on this path), so
///         the bad rows are simply not merged. Any other failure rolls the merge of that column back: its rows are judged as conflicts,
///         exactly as without a merge, and event 22015 says so once.
///     </para>
/// </remarks>
public sealed partial class G9CPostgresSyncStore
{
    /// <summary>An <c>Upsert</c> section of a push frame carries merge bases for a table that declared them (ADR-0082).</summary>
    private bool AcceptsMergeBases(G9CRowBatchReader reader, G9CStorePushRequest request)
    {
        if (!_byId.TryGetValue(reader.TableId, out var table) || !request.Tables.TryGetValue(reader.TableId, out var shape)) return false;
        if (shape.MergeColumns.Count == 0 || reader.KeyType != table.Model.KeyType || reader.ColumnCount != shape.MergeColumns.Count) return false;
        return reader.ColumnTypes.All(t => t == G9ESyncColumnType.String);
    }

    /// <summary>
    ///     Copies the bases of the <paramref name="overlapping"/> keys only into a temp table (key, presence mask, one text column per merge
    ///     column); null when none of them carries one. The other uploaded bases are never staged.
    /// </summary>
    private async Task<string?> StageMergeBasesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, G9CStorePushRequest request, PushWork work,
        HashSet<string> overlapping, CancellationToken ct)
    {
        var merges = work.Shape.MergeColumns;
        var table = work.Table;
        var bases = PgNames.Quote("g9_mb_" + table.TableId.ToString(CultureInfo.InvariantCulture) + "_" + Guid.NewGuid().ToString("N")[..12]);
        var ddl = new StringBuilder("CREATE TEMP TABLE ").Append(bases).Append(" (g9_key ").Append(table.KeyStagingType).Append(" NOT NULL, g9_mask bigint NOT NULL");
        for (var j = 0; j < merges.Count; j++) ddl.Append(", b").Append(j.ToString(CultureInfo.InvariantCulture)).Append(" text NULL");
        ddl.Append(") ON COMMIT DROP");
        await ExecuteAsync(connection, transaction, ddl.ToString(), ct).ConfigureAwait(false);

        var names = string.Concat(Enumerable.Range(0, merges.Count).Select(j => ", b" + j.ToString(CultureInfo.InvariantCulture)));
        ulong copied;
        var importer = await connection.BeginBinaryImportAsync($"COPY {bases} (g9_key, g9_mask{names}) FROM STDIN (FORMAT BINARY)", ct).ConfigureAwait(false);
        await using (importer.ConfigureAwait(false))
        {
            foreach (var (frameIndex, sectionIndex) in work.BaseSections)
            {
                using var reader = G9CRowBatchReader.Open(request.Frames[frameIndex], request.MaxDecodedFrameBytes);
                for (var i = 0; i <= sectionIndex; i++) reader.NextSection();
                while (reader.ReadRow())
                {
                    if (!overlapping.Contains(OverlapKey(reader, table.Model.KeyType))) continue;
                    await importer.StartRowAsync(ct).ConfigureAwait(false);
                    switch (table.Model.KeyType)
                    {
                        case G9ESyncColumnType.Guid:
                            await importer.WriteAsync(reader.KeyGuid, NpgsqlDbType.Uuid, ct).ConfigureAwait(false);
                            break;
                        case G9ESyncColumnType.Int32 or G9ESyncColumnType.Int64:
                            await importer.WriteAsync(reader.KeyInt64, NpgsqlDbType.Bigint, ct).ConfigureAwait(false);
                            break;
                        default:
                            await importer.WriteAsync(reader.Key, NpgsqlDbType.Text, ct).ConfigureAwait(false);
                            break;
                    }

                    await importer.WriteAsync(reader.Version, NpgsqlDbType.Bigint, ct).ConfigureAwait(false);
                    for (var j = 0; j < merges.Count; j++)
                    {
                        if (!reader.HasValues || reader.IsNull(j)) await importer.WriteNullAsync(ct).ConfigureAwait(false);
                        else await importer.WriteAsync(reader.GetString(j), NpgsqlDbType.Text, ct).ConfigureAwait(false);
                    }
                }
            }

            copied = await importer.CompleteAsync(ct).ConfigureAwait(false);
        }

        if (copied == 0)
        {
            await ExecuteAsync(connection, transaction, "DROP TABLE " + bases, ct).ConfigureAwait(false);
            return null;
        }

        // One base per key (the last one sent wins), indexed for the join.
        await ExecuteAsync(connection, transaction,
            $"DELETE FROM {bases} AS a USING {bases} AS b WHERE a.g9_key = b.g9_key AND a.ctid < b.ctid; CREATE INDEX ON {bases} (g9_key); ANALYZE {bases}", ct)
            .ConfigureAwait(false);
        return bases;
    }

    /// <summary>The key of a base row as <c>g9_key::text</c> prints it.</summary>
    private static string OverlapKey(G9CRowBatchReader reader, G9ESyncColumnType keyType) => keyType switch
    {
        G9ESyncColumnType.Guid => reader.KeyGuid.ToString("D", CultureInfo.InvariantCulture),
        G9ESyncColumnType.Int32 or G9ESyncColumnType.Int64 => reader.KeyInt64.ToString(CultureInfo.InvariantCulture),
        _ => reader.Key,
    };

    /// <summary>
    ///     The overlapping rows first - one query over the per-column versions the conflict check reads anyway - then their bases only, then one
    ///     statement per merge column (see the type's remarks). A push where nothing overlaps stages no base at all.
    /// </summary>
    private async Task MergeStagedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, G9CStorePushRequest request, StagedTable staged,
        CancellationToken ct)
    {
        var table = staged.Work.Table;
        // WAL mode records the rows' current state (other writers reach tracking asynchronously, ADR-0028) before anything reads it.
        if (IsWalMode) await LockAndRecordCurrentStateAsync(connection, transaction, table, staged.Stage, ct).ConfigureAwait(false);

        var merges = staged.Work.Shape.MergeColumns;
        var any = new List<string>(merges.Count);
        foreach (var merge in merges)
        {
            var at = Array.FindIndex(staged.Columns, c => ReferenceEquals(c.Model, merge));
            if (at is < 0 or >= 63) continue;
            any.Add($"((s2.g9_dirty_mask & {PgNames.Bits(at)}) <> 0 AND {_schema}.changed_mask(k.col_vers, s2.g9_base_ver, ARRAY[{(merge.CaptureIndex + 1).ToString(CultureInfo.InvariantCulture)}]) <> 0)");
        }

        if (any.Count == 0) return;
        var overlapping = new HashSet<string>(await ReadKeysAsync(connection, transaction, $"""
            SELECT s2.g9_key::text FROM {staged.Stage} AS s2 JOIN {table.TrackingName} AS k ON k.{table.Key.Quoted} = s2.g9_key
             WHERE s2.g9_action = 1 AND s2.g9_op = 1 AND s2.g9_exists AND NOT k.deleted AND k.col_vers IS NOT NULL AND k.ver <> s2.g9_base_ver
               AND ({string.Join(" OR ", any)})
            """, ct).ConfigureAwait(false), StringComparer.Ordinal);
        if (overlapping.Count == 0) return;
        staged.BaseStage = await StageMergeBasesAsync(connection, transaction, request, staged.Work, overlapping, ct).ConfigureAwait(false);
        if (staged.BaseStage is null) return;

        for (var j = 0; j < merges.Count; j++)
        {
            var index = Array.FindIndex(staged.Columns, c => ReferenceEquals(c.Model, merges[j]));
            if (index is < 0 or >= 63) continue;
            var column = staged.Columns[index];
            var merged = await MergeColumnAsync(connection, transaction, staged, column, index, j, guarded: false, ct).ConfigureAwait(false);
            if (merged >= 0)
            {
                if (merged > 0) LogMerged(_logger, merged, table.Model.LogicalName, column.Model.Name);
                continue;
            }

            // A value that is not JSON or not an array of the column's type: again, with every value checked first (ADR-0082).
            merged = await MergeColumnAsync(connection, transaction, staged, column, index, j, guarded: true, ct).ConfigureAwait(false);
            if (merged > 0) LogMerged(_logger, merged, table.Model.LogicalName, column.Model.Name);
        }
    }

    /// <summary>The merge of one column; the number of rows merged, or -1 when the statement failed (rolled back to its savepoint).</summary>
    private async Task<int> MergeColumnAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, StagedTable staged, PgBoundColumn column,
        int index, int baseIndex, bool guarded, CancellationToken ct)
    {
        var table = staged.Work.Table;
        var merge = column.Model.Merge!;
        var key = table.Key.Quoted;
        var stage = staged.Stage;
        var quoted = column.Db!.Quoted;
        var baseColumn = "b.b" + baseIndex.ToString(CultureInfo.InvariantCulture);
        var isArray = column.Db.DbType.EndsWith("[]", StringComparison.Ordinal);

        // Each side as jsonb: the device's values through the column's own write expression (the value as the apply would write it), the
        // server's as stored. A Set over a PostgreSQL array goes through to_jsonb, so uuid text is compared in its canonical form.
        string AsJson(string value) => isArray ? $"to_jsonb({value})" : $"({value})::jsonb";
        var device = AsJson(WriteExpression(column, "s2." + quoted));
        var server = AsJson("t." + quoted);
        var baseValue = AsJson(WriteExpression(column, baseColumn));
        var newer = "s2.g9_hlc > (extract(epoch FROM k.changed_at) * 1000)::bigint";
        var mergeSql = merge.Kind is G9ESyncMergeKind.Object or G9ESyncMergeKind.WholeValue
            ? $"{_schema}.merge_object({baseValue}, {server}, {device}, {(merge.Kind == G9ESyncMergeKind.WholeValue ? "true" : "false")}, {newer})"
            : $"{_schema}.merge_list({baseValue}, {server}, {device}, {(merge.Kind == G9ESyncMergeKind.Set ? 1 : merge.Kind == G9ESyncMergeKind.ListByKey ? 2 : 3)}::smallint, " +
              $"@g9_key_path, @g9_fallback, {newer}, @g9_mins, @g9_maxs)";
        // Back to the staged text: jsonb as its text, an array as PostgreSQL array text ('{a,b}') for the write expression to cast.
        var asText = isArray
            ? "(SELECT coalesce(array_agg(x.e ORDER BY x.o), '{}'::text[]) FROM jsonb_array_elements_text(m.v) WITH ORDINALITY AS x(e, o))::text"
            : "m.v::text";
        var check = !guarded
            ? string.Empty
            : $" AND {_schema}.merge_castable(s2.{quoted}, @g9_type) AND {_schema}.merge_castable({baseColumn}, @g9_type)" +
              (isArray || column.Db.TypeName is "json" or "jsonb" ? string.Empty : $" AND {_schema}.merge_castable(t.{quoted}::text, @g9_type)");
        var bit = PgNames.Bits(index);
        // MATERIALIZED: the merge runs once per row (a pulled-up subquery evaluated it in the WHERE and again in every use of the value).
        var sql = $"""
            WITH m0 AS MATERIALIZED (SELECT s2.g9_seq, {mergeSql} AS v
                      FROM {stage} AS s2
                      JOIN {staged.BaseStage} AS b ON b.g9_key = s2.g9_key
                      JOIN {table.TrackingName} AS k ON k.{key} = s2.g9_key
                      JOIN {table.BaseName} AS t ON t.{key} = s2.g9_key
                     WHERE s2.g9_action = 1 AND s2.g9_op = 1 AND s2.g9_exists AND (s2.g9_dirty_mask & {bit}) <> 0
                       AND (b.g9_mask & {PgNames.Bits(baseIndex)}) <> 0
                       AND NOT k.deleted AND k.col_vers IS NOT NULL AND k.ver <> s2.g9_base_ver
                       AND {_schema}.changed_mask(k.col_vers, s2.g9_base_ver, ARRAY[{(column.Model.CaptureIndex + 1).ToString(CultureInfo.InvariantCulture)}]) <> 0{check}),
                 m AS MATERIALIZED (SELECT g9_seq, CASE WHEN v = 'null'::jsonb THEN NULL ELSE {asText} END AS t FROM m0 AS m WHERE v IS NOT NULL)
            UPDATE {stage} AS s
               SET {quoted} = m.t, g9_merged_mask = s.g9_merged_mask | {bit}
              FROM m
             WHERE m.g9_seq = s.g9_seq
            """;

        var savepoint = guarded ? "g9_merge_checked" : "g9_merge";
        await transaction.SaveAsync(savepoint, ct).ConfigureAwait(false);
        try
        {
            await using var command = Command(connection, transaction, sql);
            command.Parameters.Add(P("g9_key_path", NpgsqlDbType.Array | NpgsqlDbType.Text, merge.KeyPath?.ToArray()));
            command.Parameters.Add(P("g9_fallback", NpgsqlDbType.Array | NpgsqlDbType.Text, merge.FallbackKeyPath?.ToArray()));
            // A map entry both sides changed is combined (newer fields over older ones, then min / max); a list item goes to the newer edit.
            var map = merge.Kind == G9ESyncMergeKind.MapByKey;
            command.Parameters.Add(P("g9_mins", NpgsqlDbType.Array | NpgsqlDbType.Text, map ? merge.MinFields.ToArray() : null));
            command.Parameters.Add(P("g9_maxs", NpgsqlDbType.Array | NpgsqlDbType.Text, map ? merge.MaxFields.ToArray() : null));
            if (guarded) command.Parameters.Add(P("g9_type", NpgsqlDbType.Text, isArray ? column.Db.DbType : "jsonb"));
            var merged = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            await transaction.ReleaseAsync(savepoint, ct).ConfigureAwait(false);
            return merged;
        }
        catch (PostgresException exception)
        {
            await transaction.RollbackAsync(savepoint, ct).ConfigureAwait(false);
            if (guarded || !IsRowLevelFailure(exception)) LogMergeSkipped(_logger, table.Model.LogicalName, column.Model.Name, exception.SqlState);
            return guarded || !IsRowLevelFailure(exception) ? 0 : -1;
        }
    }

    /// <summary>The column's write expression over an arbitrary staged expression (the device's value or its base).</summary>
    private static string WriteExpression(PgBoundColumn column, string staged)
    {
        if (column.Model.WriteSql is not null) return "(" + G9CSqlTemplate.BindValue(column.Model.WriteSql, staged) + ")";
        return string.Equals(column.StagingTypeName, column.Db!.TypeName, StringComparison.Ordinal) ? staged : staged + "::" + column.Db.DbType;
    }

    [LoggerMessage(EventId = 22015, Level = LogLevel.Warning,
        Message = "Merging {Column} of {Table} failed ({SqlState}); its overlapping rows are judged as conflicts, as without a merge (ADR-0082)")]
    private static partial void LogMergeSkipped(ILogger logger, string table, string column, string sqlState);

    [LoggerMessage(EventId = 22016, Level = LogLevel.Debug, Message = "Merged {Count} uploaded row(s) of {Table}.{Column} with the server's changes (ADR-0082)")]
    private static partial void LogMerged(ILogger logger, int count, string table, string column);
}
