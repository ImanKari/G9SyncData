using System.Text;
using System.Globalization;
using G9SyncData.Client.Sqlite.Internal;
using G9SyncData.Client.Storage;
using G9SyncData.Protocol;
using G9SyncData.Protocol.RowBatch;
using G9SyncData.Client.Sqlite.Native;

namespace G9SyncData.Client.Sqlite;

/// <summary>
///     Push side: dirty rows in local change order become one push frame; the result clears exactly the rows that were
///     sent (rows edited meanwhile stay dirty), flags rejections, and applies canonical server rows.
/// </summary>
public sealed partial class G9CSqliteSyncStore
{
    public async Task<G9CPushBatch?> BuildPushBatchAsync(IReadOnlyList<G9DtNegotiatedTable> tables, int maxRows, long maxBytes, CancellationToken cancellationToken)
    {
        // A forgotten in-flight batch is followed by the next one at once (1.5.23): the second call has no in-flight bound.
        var batch = await BuildPushBatchOnceAsync(tables, maxRows, maxBytes, cancellationToken).ConfigureAwait(false);
        return ReferenceEquals(batch, ForgotInflight) ? await BuildPushBatchOnceAsync(tables, maxRows, maxBytes, cancellationToken).ConfigureAwait(false) : batch;
    }

    /// <summary>Returned by <see cref="BuildPushBatchOnceAsync" /> when it forgot an emptied in-flight batch: build again.</summary>
    private static readonly G9CPushBatch ForgotInflight = new() { BatchId = 0, MaxSequence = 0, Frames = [], Tables = [], RowCount = 0 };

    private async Task<G9CPushBatch?> BuildPushBatchOnceAsync(IReadOnlyList<G9DtNegotiatedTable> tables, int maxRows, long maxBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tables);
        EnsureInitialized();

        var uploadable = new Dictionary<long, (LocalTable Table, G9DtNegotiatedTable Negotiated, List<(string Name, G9ESyncColumnType Type, int Local)> Columns)>();
        foreach (var negotiated in tables)
        {
            if (negotiated.Direction == G9ESyncDirection.DownloadOnly) continue;
            var local = FindByServerName(negotiated.Name);
            if (local is null) continue;
            var readOnly = negotiated.ReadOnlyColumns.Concat(negotiated.ComputedColumns).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var columns = negotiated.Columns
                .Where(c => !readOnly.Contains(c.Name) && local.Model.IndexOf(c.Name) >= 0)
                .Select(c => (c.Name, c.Type, local.Model.IndexOf(c.Name)))
                .ToList();
            uploadable[local.Tid] = (local, negotiated, columns);
        }

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            using var transaction = connection.BeginTransaction(deferred: false);
            var inflightBatch = Meta(connection, transaction, "inflight_batch_id");
            var inflightMax = Meta(connection, transaction, "inflight_max_seq");
            var offsetMs = long.TryParse(Meta(connection, transaction, "server_offset_ms"), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var offset) ? offset : 0;

            var rows = new List<(long Tid, string Key, long Dirty, long Mask, long Base, long Seq, long Hlc)>();
            // `+tid`: the unary plus keeps the tid list from driving the plan. Without it SQLite searches the primary key by
            // tid — every row of every uploadable table (486k on a farm device) — and sorts them, instead of walking the
            // partial g9_rows_dirty index, which holds only the pending rows and is already in local_seq order.
            var sql = "SELECT tid, pk, dirty, dirty_mask, " + SqliteSql.PushBase + ", local_seq, coalesce(hlc_ms, 0) FROM g9_rows WHERE dirty <> 0 AND rejected = 0 AND +tid IN (" +
                      string.Join(',', uploadable.Keys.Select(k => k.ToString(CultureInfo.InvariantCulture))) + ")" +
                      (inflightMax is null ? string.Empty : " AND local_seq <= $imax") + " ORDER BY local_seq LIMIT $max";
            var commands = ReadPendingCommands(connection, transaction, inflightBatch, Math.Max(1, maxRows));
            using (var command = Command(connection, transaction, uploadable.Count == 0 ? "SELECT 1 WHERE 0" : sql))
            {
                command.Parameters.AddWithValue("$max", Math.Max(1, maxRows));
                if (inflightMax is not null) command.Parameters.AddWithValue("$imax", long.Parse(inflightMax, CultureInfo.InvariantCulture));
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    rows.Add((reader.GetInt64(0), reader.GetString(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5), reader.GetInt64(6)));
                }
            }

            var seen = new Dictionary<long, long>();
            for (var i = 0; i < rows.Count; i++)
            {
                if (rows[i].Base >= 0) continue;
                if (!seen.TryGetValue(rows[i].Tid, out var highest))
                {
                    highest = Math.Max(0, Convert.ToInt64(Scalar(connection, transaction, "SELECT max(server_ver) FROM g9_rows WHERE tid = $t", ("$t", rows[i].Tid)), CultureInfo.InvariantCulture));
                    seen[rows[i].Tid] = highest;
                }

                rows[i] = rows[i] with { Base = highest };
            }

            if (rows.Count == 0 && commands.Count == 0)
            {
                if (inflightBatch is not null)
                {
                    // Everything the in-flight batch carried has been resolved another way (or moved past its bound by
                    // ResequencePendingAsync); forget it - and build the NEXT batch at once (1.5.23). Returning null here ended the push
                    // of the run with rows still pending: they waited for the next run.
                    Exec(connection, transaction, "DELETE FROM g9_meta WHERE key IN ('inflight_batch_id', 'inflight_max_seq')");
                    transaction.Commit();
                    return ForgotInflight;
                }

                return null;
            }

            // Rows are encoded in local_seq order and the batch ends at the first row that would exceed the byte budget, so the batch is
            // always a PREFIX of the pending changes: "sent" and "still pending" stay exact across retries. One section (frame) per table.
            var sections = new Dictionary<long, PushSection>();
            var included = 0;
            var includedMaxSequence = 0L;
            var budgetUsed = 0L;
            var truncated = false;
            var tooLarge = new List<(long Tid, string Key, long Bytes)>();
            // Merge bases (ADR-0082): one prepared read of g9_merge_base, used only for rows that changed a merge column.
            using var readBases = Command(connection, transaction, "SELECT col, value FROM g9_merge_base WHERE tid = $t AND pk = $pk");
            readBases.Parameters.Add("$t", SqliteType.Integer);
            readBases.Parameters.Add("$pk", SqliteType.Text);
            var pushedBases = new List<(long Tid, string Key, int Local)>();
            var malformed = new List<(long Tid, string Key, string? Column, string Problem)>();
            try
            {
                foreach (var row in rows)
                {
                    var (table, negotiated, columns) = uploadable[row.Tid];
                    if (!sections.TryGetValue(row.Tid, out var section))
                    {
                        section = new PushSection(table, negotiated, columns, MergeIndexes(negotiated, columns), new G9CRowBatchWriter(), Command(connection, transaction,
                            columns.Count == 0
                                ? $"SELECT 1 FROM {table.Quoted} WHERE {table.KeyQuoted} = $k"
                                : $"SELECT {string.Join(", ", columns.Select(c => SqliteSql.Quote(c.Name)))} FROM {table.Quoted} WHERE {table.KeyQuoted} = $k"));
                        section.Select.Parameters.Add("$k", SqliteType.Text);
                        section.Select.Prepare();
                        section.Writer.BeginSection(G9ERowBatchOp.Push, negotiated.TableId, table.Model.KeyType, columns.Select(c => c.Type).ToArray());
                        sections[row.Tid] = section;
                    }

                    var hlc = row.Hlc == 0 ? 0 : row.Hlc + offsetMs;
                    const long RowOverhead = 48;
                    if (row.Dirty == 2)
                    {
                        var deleteBytes = RowOverhead + Encoding.UTF8.GetByteCount(row.Key);
                        if (included > 0 && budgetUsed + deleteBytes > maxBytes)
                        {
                            truncated = true;
                            break;
                        }

                        if (!TryWritePushRow(section.Writer, row, G9EPushRowOp.Delete, 0, hlc, null, malformed)) continue;
                        section.Rows++;
                        (included, includedMaxSequence, budgetUsed) = (included + 1, row.Seq, budgetUsed + deleteBytes);
                        continue;
                    }

                    section.Select.Parameters["$k"].Value = KeyValue(table, row.Key);
                    using var reader = section.Select.ExecuteReader();
                    if (!reader.Read())
                    {
                        if (!TryWritePushRow(section.Writer, row, G9EPushRowOp.Delete, 0, hlc, null, malformed)) continue;
                        section.Rows++;
                        (included, includedMaxSequence, budgetUsed) = (included + 1, row.Seq, budgetUsed + RowOverhead + Encoding.UTF8.GetByteCount(row.Key));
                        continue;
                    }

                    // A value its column type cannot carry (an empty GUID text, a date sqlite-net never wrote) would throw while the frame
                    // is written and fail EVERY push of the device, for ever (LES-0088): that row alone is refused here, the rest goes.
                    if (FindUnencodable(reader, columns) is { } bad)
                    {
                        malformed.Add((row.Tid, row.Key, bad.Column, bad.Problem));
                        continue;
                    }

                    var rowBytes = RowOverhead + Encoding.UTF8.GetByteCount(row.Key);
                    for (var j = 0; j < columns.Count; j++) rowBytes += EstimateEncodedBytes(reader, j, columns[j].Type);
                    var baseRow = ReadMergeBases(readBases, section, row.Tid, row.Key, row.Mask);
                    if (baseRow is not null) rowBytes += RowOverhead + baseRow.Value.Values.Sum(v => 5L + (v is null ? 0 : Encoding.UTF8.GetByteCount(v)));
                    if (rowBytes > maxBytes)
                    {
                        // Can never fit, whatever else the batch carries: reject it here so it does not block every later push.
                        tooLarge.Add((row.Tid, row.Key, rowBytes));
                        continue;
                    }

                    if (included > 0 && budgetUsed + rowBytes > maxBytes)
                    {
                        truncated = true;
                        break;
                    }

                    var pushMask = 0L;
                    for (var j = 0; j < columns.Count; j++)
                    {
                        if ((row.Mask & (1L << columns[j].Local)) != 0) pushMask |= 1L << j;
                    }

                    var values = reader;
                    if (!TryWritePushRow(section.Writer, row, G9EPushRowOp.Upsert, pushMask, hlc, () =>
                        {
                            for (var j = 0; j < columns.Count; j++) WriteLocalValue(section.Writer, values, j, columns[j].Type);
                        }, malformed)) continue;
                    section.Rows++;
                    if (baseRow is not null)
                    {
                        section.Bases.Add((row.Key, baseRow.Value.Mask, baseRow.Value.Values));
                        // The bases this push sends, marked once the batch has its id (ADR-0082).
                        for (var m = 0; m < section.Merges.Count; m++)
                        {
                            if ((baseRow.Value.Mask & (1L << m)) != 0) pushedBases.Add((row.Tid, row.Key, section.Merges[m].Local));
                        }
                    }
                    (included, includedMaxSequence, budgetUsed) = (included + 1, row.Seq, budgetUsed + rowBytes);
                }

                foreach (var (tid, key, bytes) in tooLarge)
                {
                    Exec(connection, transaction, "UPDATE g9_rows SET rejected = 1 WHERE tid = $t AND pk = $pk", ("$t", tid), ("$pk", key));
                    Exec(connection, transaction,
                        "INSERT OR REPLACE INTO g9_rejections (tid, pk, code, message, sql_state, constraint_name, column_name, details, at_utc) " +
                        "VALUES ($t, $pk, $code, $message, NULL, NULL, NULL, NULL, $at)",
                        ("$t", tid), ("$pk", key), ("$code", G9SyncErrorCodes.RejectTooLarge),
                        ("$message", $"The row needs about {bytes} bytes; the server accepts at most {maxBytes} bytes per push."), ("$at", NowMs()));
                }

                foreach (var (tid, key, column, problem) in malformed)
                {
                    Exec(connection, transaction, "UPDATE g9_rows SET rejected = 1 WHERE tid = $t AND pk = $pk", ("$t", tid), ("$pk", key));
                    Exec(connection, transaction,
                        "INSERT OR REPLACE INTO g9_rejections (tid, pk, code, message, sql_state, constraint_name, column_name, details, at_utc) " +
                        "VALUES ($t, $pk, $code, $message, NULL, NULL, $column, NULL, $at)",
                        ("$t", tid), ("$pk", key), ("$code", G9SyncErrorCodes.RejectMalformed),
                        ("$message", column is null ? $"The device cannot write this row for an upload: {problem}" : $"The device holds a value in {column} that its type cannot carry: {problem}"), ("$column", column), ("$at", NowMs()));
                }

                var refusedHere = tooLarge.Count + malformed.Count;
                if (included == 0 && commands.Count == 0)
                {
                    if (refusedHere == 0) return null;
                    transaction.Commit();
                    return new G9CPushBatch { BatchId = 0, MaxSequence = 0, Frames = [], Tables = [], RowCount = 0, RejectedLocally = refusedHere };
                }

                var frames = new List<byte[]>();
                var usedTables = new List<G9DtTableColumns>();
                foreach (var section in sections.Values.Where(section => section.Rows > 0))
                {
                    section.Writer.EndSection();
                    var used = new G9DtTableColumns { TableId = section.Negotiated.TableId, Columns = section.Columns.Select(c => c.Name).ToList() };
                    if (section.Bases.Count > 0)
                    {
                        // The bases ride in an Upsert section of the same frame: key, presence mask (the version field), one String per merge column.
                        section.Writer.BeginSection(G9ERowBatchOp.Upsert, section.Negotiated.TableId, section.Table.Model.KeyType,
                            Enumerable.Repeat(G9ESyncColumnType.String, section.Merges.Count).ToArray());
                        foreach (var (key, mask, values) in section.Bases)
                        {
                            section.Writer.BeginRow(key, mask);
                            foreach (var value in values) section.Writer.WriteString(value);
                            section.Writer.EndRow();
                        }

                        section.Writer.EndSection();
                        used.MergeColumns = section.Merges.Select(m => section.Columns[m.J].Name).ToList();
                    }

                    frames.Add(section.Writer.ToFrame());
                    usedTables.Add(used);
                }

                long batchId;
                long maxSequence;
                if (inflightBatch is not null)
                {
                    batchId = long.Parse(inflightBatch, CultureInfo.InvariantCulture);
                    maxSequence = long.Parse(inflightMax!, CultureInfo.InvariantCulture);
                }
                else
                {
                    batchId = long.Parse(Meta(connection, transaction, "next_batch_id") ?? "1", CultureInfo.InvariantCulture);
                    maxSequence = includedMaxSequence;
                    SetMeta(connection, transaction, "next_batch_id", (batchId + 1).ToString(CultureInfo.InvariantCulture));
                    SetMeta(connection, transaction, "inflight_batch_id", batchId.ToString(CultureInfo.InvariantCulture));
                    SetMeta(connection, transaction, "inflight_max_seq", maxSequence.ToString(CultureInfo.InvariantCulture));
                }

                foreach (var item in commands)
                {
                    Exec(connection, transaction, "UPDATE g9_commands SET batch_id = $b WHERE command_id = $id", ("$b", batchId), ("$id", item.CommandId.ToString("D")));
                }

                if (pushedBases.Count > 0)
                {
                    // One statement marks every base this push sends (pushed_batch = -batch); the merge-base trigger keeps the sent value of a
                    // row edited while the push is in flight (ADR-0082). The TypeScript twin's text.
                    var marked = new StringBuilder("[");
                    foreach (var (tid, key, local) in pushedBases)
                    {
                        if (marked.Length > 1) marked.Append(',');
                        marked.Append('[').Append(tid.ToString(CultureInfo.InvariantCulture)).Append(',').Append(JsonString(key)).Append(',')
                            .Append(local.ToString(CultureInfo.InvariantCulture)).Append(']');
                    }

                    Exec(connection, transaction,
                        "UPDATE g9_merge_base SET pushed = NULL, pushed_batch = -$b WHERE (tid, pk, col) IN " +
                        "(SELECT json_extract(value, '$[0]'), json_extract(value, '$[1]'), json_extract(value, '$[2]') FROM json_each($rows))",
                        ("$b", batchId), ("$rows", marked.Append(']').ToString()));
                }

                transaction.Commit();
                return new G9CPushBatch
                {
                    BatchId = batchId,
                    MaxSequence = maxSequence,
                    Frames = frames,
                    Tables = usedTables,
                    RowCount = included,
                    Truncated = truncated,
                    RejectedLocally = refusedHere,
                    Commands = commands
                };
            }
            finally
            {
                foreach (var section in sections.Values) section.Dispose();
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<int> ForgetUploadedRowsAsync(string localTable, IReadOnlyCollection<string>? keys, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localTable);
        EnsureInitialized();
        var table = _byLocal.GetValueOrDefault(localTable) ?? throw new ArgumentException($"'{localTable}' is not a synced table.", nameof(localTable));
        if (table.Negotiated?.Direction != G9ESyncDirection.UploadOnly)
        {
            throw new InvalidOperationException($"'{localTable}' is not upload-only: deleting its rows locally is a change the server must receive.");
        }

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            using var transaction = connection.BeginTransaction(deferred: false);
            Exec(connection, transaction, "UPDATE g9_ctx SET applying = 1 WHERE id = 1");   // a library write: not captured
            Exec(connection, transaction, "CREATE TEMP TABLE IF NOT EXISTS g9_forget (pk TEXT PRIMARY KEY); DELETE FROM g9_forget");
            if (keys is null)
            {
                Exec(connection, transaction, "INSERT INTO g9_forget (pk) SELECT pk FROM g9_rows WHERE tid = $t AND dirty = 0", ("$t", table.Tid));
            }
            else
            {
                using var add = Command(connection, transaction, "INSERT OR IGNORE INTO g9_forget (pk) SELECT pk FROM g9_rows WHERE tid = $t AND pk = $pk AND dirty = 0");
                add.Parameters.AddWithValue("$t", table.Tid);
                var pk = add.Parameters.Add("$pk", SqliteType.Text);
                foreach (var key in keys)
                {
                    pk.Value = key;
                    add.ExecuteNonQuery();
                }
            }

            var forgotten = Convert.ToInt32(Scalar(connection, transaction, "SELECT count(*) FROM g9_forget"), CultureInfo.InvariantCulture);
            Exec(connection, transaction, $"DELETE FROM {table.Quoted} WHERE CAST({table.KeyQuoted} AS TEXT) IN (SELECT pk FROM g9_forget)");
            Exec(connection, transaction, "DELETE FROM g9_members WHERE tid = $t AND pk IN (SELECT pk FROM g9_forget); DELETE FROM g9_rows WHERE tid = $t AND pk IN (SELECT pk FROM g9_forget); DELETE FROM g9_forget", ("$t", table.Tid));
            Exec(connection, transaction, "UPDATE g9_ctx SET applying = 0 WHERE id = 1");
            transaction.Commit();
            return forgotten;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    // ================================================================ conflicts the device lost (LES-0072)

    /// <summary>
    ///     The conflicts of this push in which the server kept its own values for something the device changed: the whole change
    ///     (<c>G9S-CON-SERVER-WINS</c>, <c>G9S-CON-DELETED</c>, a resolver), or the overlapping columns of a column merge
    ///     (<c>G9S-CON-COLUMNS</c>: the device's changed columns the server also changed since the device's base version). Each with the
    ///     device's row as it was sent. A row edited again after the batch is left out: the apply does not touch it anyway.
    /// </summary>
    private List<LostConflict> ReadLostConflicts(SqliteConnection connection, SqliteTransaction transaction, G9CPushBatch batch, G9DtPushResult result)
    {
        var lost = new List<LostConflict>();
        if (!_options.KeepLostConflicts || result.Conflicts.Count == 0) return lost;
        var pushOrder = batch.Tables.ToDictionary(t => t.TableId, t => t.Columns);
        foreach (var conflict in result.Conflicts)
        {
            if (!_byServerId.TryGetValue(conflict.TableId, out var table)) continue;
            long dirty, mask, subs, version, sequence;
            using (var command = Command(connection, transaction, "SELECT dirty, dirty_mask, subs, server_ver, local_seq FROM g9_rows WHERE tid = $t AND pk = $pk"))
            {
                command.Parameters.AddWithValue("$t", table.Tid);
                command.Parameters.AddWithValue("$pk", conflict.Key);
                using var reader = command.ExecuteReader();
                if (!reader.Read()) continue;
                (dirty, mask, subs, version, sequence) = (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4));
            }

            if (dirty == 0 || sequence > batch.MaxSequence) continue;
            var serverDeleted = string.Equals(conflict.Code, G9SyncErrorCodes.ConflictDeleted, StringComparison.Ordinal);
            if (dirty == 2 && serverDeleted) continue;   // both sides deleted it: nothing was lost

            // Only what this push CARRIED can have been lost (LES-0086): a column the device changed but never sends - read-only on the
            // server, or not negotiated - was not part of the conflict, and the canonical row simply replaces it.
            var lostMask = pushOrder.TryGetValue(conflict.TableId, out var names) ? mask & PushedMask(table, names) : mask;
            if (dirty == 1 && lostMask == 0) continue;
            if (dirty == 1 && conflict.PartiallyApplied && conflict.ServerChangedMask >= 0 &&
                string.Equals(conflict.Code, G9SyncErrorCodes.ConflictColumns, StringComparison.Ordinal) && names is not null)
            {
                // The server's bits are in push column order; the device's are model columns.
                lostMask = 0;
                for (var j = 0; j < names.Count && j < 63; j++)
                {
                    if ((conflict.ServerChangedMask & (1L << j)) == 0) continue;
                    var local = table.Model.IndexOf(names[j]);
                    if (local >= 0 && (mask & (1L << local)) != 0) lostMask |= 1L << local;
                }

                if (lostMask == 0) continue;
            }

            lost.Add(new LostConflict(table, conflict.Key, conflict.Code, dirty, lostMask, subs, ReadLists(connection, transaction, table.Tid, conflict.Key, subs), version, ReadLocalValues(connection, transaction, table, conflict.Key)));
        }

        return lost;
    }

    /// <summary>
    ///     Which lists hold a row whose bit 63 is set (ADR-0113): a canonical delete clears them, and a kept conflict puts them back with the
    ///     bit. Null when none does.
    /// </summary>
    private static (List<string> Slots, List<string> Ephemeral)? ReadLists(SqliteConnection connection, SqliteTransaction transaction, long tid, string key, long subs)
    {
        if (subs >= 0) return null;
        return (Read("SELECT CAST(slot AS TEXT) FROM g9_members WHERE tid = $t AND pk = $pk ORDER BY slot"),
            Read("SELECT sub_key FROM g9_ephemeral_rows WHERE tid = $t AND pk = $pk ORDER BY sub_key"));

        List<string> Read(string sql)
        {
            var values = new List<string>();
            using var command = Command(connection, transaction, sql);
            command.Parameters.AddWithValue("$t", tid);
            command.Parameters.AddWithValue("$pk", key);
            using var reader = command.ExecuteReader();
            while (reader.Read()) values.Add(reader.GetString(0));
            return values;
        }
    }

    /// <summary>
    ///     Writes one push row; what cannot be written is refused as ONE row. A throw here would fail every push of the device, for ever
    ///     (LES-0088, LES-0115).
    /// </summary>
    private static bool TryWritePushRow(G9CRowBatchWriter writer, (long Tid, string Key, long Dirty, long Mask, long Base, long Seq, long Hlc) row, G9EPushRowOp op,
        long mask, long hlc, Action? values, List<(long Tid, string Key, string? Column, string Problem)> refused)
    {
        try
        {
            writer.BeginPushRow(row.Key, op, row.Seq, row.Base, mask, hlc);
            values?.Invoke();
            writer.EndRow();
            return true;
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException or OverflowException or InvalidCastException or InvalidOperationException)
        {
            writer.DiscardRow();
            refused.Add((row.Tid, row.Key, null, exception.Message));
            return false;
        }
    }

    /// <summary>
    ///     The first pushed column of the current row whose stored value cannot be read as its type, with what is wrong; null when every
    ///     value encodes. The same conversions <c>WriteLocalValue</c> makes, so a row that passes cannot throw while it is written.
    /// </summary>
    private (string Column, string Problem)? FindUnencodable(SqliteDataReader reader, List<(string Name, G9ESyncColumnType Type, int Local)> columns)
    {
        for (var j = 0; j < columns.Count; j++)
        {
            if (reader.IsDBNull(j)) continue;
            try
            {
                switch (columns[j].Type)
                {
                    case G9ESyncColumnType.Boolean or G9ESyncColumnType.Int64 or G9ESyncColumnType.TimeSpan:
                        _ = reader.GetInt64(j);
                        break;
                    case G9ESyncColumnType.Double:
                        _ = reader.GetDouble(j);
                        break;
                    case G9ESyncColumnType.Int32:
                        _ = checked((int)reader.GetInt64(j));
                        break;
                    case G9ESyncColumnType.Decimal:
                        _ = reader.GetDecimal(j);
                        break;
                    case G9ESyncColumnType.Guid:
                        _ = reader.GetGuid(j);
                        break;
                    case G9ESyncColumnType.DateTime when !(_options.DateTimeStorage == G9ESqliteDateTimeStorage.Ticks || reader.GetFieldType(j) == typeof(long)):
                        _ = DateTime.Parse(reader.GetString(j), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
                        break;
                    case G9ESyncColumnType.DateTimeOffset:
                        _ = DateTimeOffset.Parse(reader.GetString(j), CultureInfo.InvariantCulture);
                        break;
                }
            }
            catch (Exception exception) when (exception is FormatException or InvalidCastException or OverflowException or ArgumentException)
            {
                var text = reader.GetValue(j)?.ToString() ?? "";
                return (columns[j].Name, $"'{(text.Length > 40 ? text[..40] + "…" : text)}' is not a valid {columns[j].Type}");
            }
        }

        return null;
    }

    /// <summary>The device's column bits of the columns a push sent for this table (push column order → model order).</summary>
    private static long PushedMask(LocalTable table, IReadOnlyList<string> pushed)
    {
        var mask = 0L;
        foreach (var name in pushed)
        {
            var local = table.Model.IndexOf(name);
            if (local is >= 0 and < 63) mask |= 1L << local;
        }

        return mask;
    }

    /// <summary>
    ///     Puts the device's lost values back over the canonical rows just applied and parks them as rejections (LES-0072). Until 1.5.6
    ///     the canonical row simply replaced the device's change and nothing recorded it: a move made on a tablet while the office moved
    ///     the same tree was gone without a word (the reference app on an emulator, 2026-10-22). Now the row keeps the device's values for exactly what was
    ///     lost (everything else is the server's), stays pending with its base at the server's version, and is listed with the conflict's
    ///     code, the lost columns and the server's values for them. The operator decides: <c>RetryRejectedAsync</c> sends it again on top
    ///     of the server's version (no longer a conflict, so the device's values win), <c>RevertRejectedAsync</c> takes the server's.
    /// </summary>
    /// <param name="context">The apply of the push result.</param>
    /// <param name="lost">The conflicts the device may have lost, read before the apply.</param>
    /// <param name="unread">Rows of a replayed answer whose canonical values were not applied (ADR-0092): the device does not know the
    /// server's values, so every lost column is kept and none is reported as the server's.</param>
    private static void KeepLostConflicts(ApplyContext context, List<LostConflict> lost, HashSet<(long Tid, string Key)>? unread)
    {
        var (connection, transaction) = (context.Connection, context.Transaction);
        foreach (var item in lost)
        {
            var table = item.Table;
            var key = KeyValue(table, item.Key);
            var now = ReadLocalValues(connection, transaction, table, item.Key);
            string? columnNames = null;
            string? serverValues = null;
            var lostMask = item.LostMask;
            if (item.Dirty == 2)
            {
                if (now.Count > 0) Exec(connection, transaction, $"DELETE FROM {table.Quoted} WHERE {table.KeyQuoted} = $k", ("$k", key));
            }
            else if (now.Count == 0)
            {
                // The server deleted it: the device's row comes back as it was sent.
                if (item.Values.Count == 0) continue;
                var all = item.Values.Keys.ToArray();
                Exec(connection, transaction,
                    $"INSERT INTO {table.Quoted} ({string.Join(", ", all.Select(SqliteSql.Quote))}) " +
                    $"VALUES ({string.Join(", ", all.Select((_, i) => "$v" + i.ToString(CultureInfo.InvariantCulture)))})",
                    all.Select((c, i) => ("$v" + i.ToString(CultureInfo.InvariantCulture), item.Values[c])).ToArray());
            }
            else
            {
                var lostColumns = table.Model.Columns.Select((c, i) => (c.Name, Index: i))
                    .Where(c => (item.LostMask & (1L << c.Index)) != 0 && item.Values.ContainsKey(c.Name)).ToArray();
                // A column the server already holds with the device's own value lost nothing (the reference app's night lab 2026-10-27: two devices
                // of one user saved the same two observations in the same second; the second got «2 changes refused» for values the
                // server already had). Only the columns whose values differ are kept; when none does, the row is simply in sync.
                var unknown = unread?.Contains((table.Tid, item.Key)) == true;
                var differing = unknown ? lostColumns : lostColumns.Where(c => !SameValue(table.Model.Columns[c.Index].Type, item.Values[c.Name], now.GetValueOrDefault(c.Name))).ToArray();
                if (lostColumns.Length > 0 && differing.Length == 0)
                {
                    context.Report.ConflictsSameValue++;
                    continue;
                }

                lostMask = differing.Length == 0 ? item.LostMask : differing.Aggregate(0L, (m, c) => m | (1L << c.Index));
                var columns = differing.Select(c => c.Name).ToArray();
                if (columns.Length > 0)
                {
                    columnNames = string.Join(',', columns);
                    serverValues = unknown ? null : SerializeValues(columns.ToDictionary(c => c, c => now.GetValueOrDefault(c), StringComparer.OrdinalIgnoreCase));
                    Exec(connection, transaction,
                        $"UPDATE {table.Quoted} SET {string.Join(", ", columns.Select((c, i) => SqliteSql.Quote(c) + " = $v" + i.ToString(CultureInfo.InvariantCulture)))} " +
                        $"WHERE {table.KeyQuoted} = $k",
                        columns.Select((c, i) => ("$v" + i.ToString(CultureInfo.InvariantCulture), item.Values[c])).Append(("$k", key)).ToArray());
                }
            }

            context.Clock++;
            var mask = item.Dirty == 2 ? 0L : lostMask;
            if (item.Lists is { } lists)
            {
                // With the mask below: only for a row the canonical answer left held by nobody.
                const string unheld = "NOT EXISTS (SELECT 1 FROM g9_rows WHERE tid = $t AND pk = $pk AND subs <> 0)";
                foreach (var slot in lists.Slots)
                {
                    Exec(connection, transaction, "INSERT OR IGNORE INTO g9_members (slot, tid, pk) SELECT CAST($s AS INTEGER), $t, $pk WHERE " + unheld,
                        ("$s", slot), ("$t", table.Tid), ("$pk", item.Key));
                }

                foreach (var subscription in lists.Ephemeral)
                {
                    Exec(connection, transaction, "INSERT OR IGNORE INTO g9_ephemeral_rows (sub_key, tid, pk) SELECT $k, $t, $pk WHERE " + unheld,
                        ("$k", subscription), ("$t", table.Tid), ("$pk", item.Key));
                }
            }

            var kept = Exec(connection, transaction,
                "UPDATE g9_rows SET dirty = $d, dirty_mask = $m, rejected = 1, deleted = 0, subs = CASE WHEN subs = 0 THEN $subs ELSE subs END, local_seq = $s " +
                "WHERE tid = $t AND pk = $pk",
                ("$d", item.Dirty), ("$m", mask), ("$subs", item.Subs), ("$s", context.Clock), ("$t", table.Tid), ("$pk", item.Key));
            if (kept == 0)
            {
                Exec(connection, transaction,
                    "INSERT INTO g9_rows (tid, pk, server_ver, local_seq, subs, dirty, dirty_mask, rejected, deleted) VALUES ($t, $pk, $v, $s, $subs, $d, $m, 1, 0)",
                    ("$t", table.Tid), ("$pk", item.Key), ("$v", item.Version), ("$s", context.Clock), ("$subs", item.Subs), ("$d", item.Dirty), ("$m", mask));
            }

            Exec(connection, transaction,
                "INSERT OR REPLACE INTO g9_rejections (tid, pk, code, message, sql_state, constraint_name, column_name, details, at_utc) " +
                "VALUES ($t, $pk, $code, $message, NULL, NULL, $column, $details, $now)",
                ("$t", table.Tid), ("$pk", item.Key), ("$code", item.Code),
                ("$message", item.Dirty == 2
                    ? "The server changed this row after the device last saw it; the device's delete was kept here, not applied."
                    : $"The server changed {columnNames ?? "this row"} after the device last saw it; the device's values were kept here, not applied."),
                ("$column", columnNames), ("$details", serverValues), ("$now", NowMs()));
            context.Report.ConflictsKept++;
            if (context.WantsChangedKey(table.Model.LocalName)) context.AddChanged(table.Model.LocalName, item.Key);
        }
    }

    /// <summary>
    ///     Two SQLite values are the same value (a blob by its bytes). A different storage class counts as different - except a
    ///     timestamp, which is the same INSTANT to the microsecond (LES-0086).
    /// </summary>
    /// <remarks>
    ///     A device clock has 100 ns ticks and the server keeps microseconds (PostgreSQL rounds on the way in), so the device's own
    ///     value comes back as the canonical row one digit shorter - and was reported as a value the server had changed. Text in either
    ///     form the store or the app writes (<c>T</c> or space, 0-7 fraction digits) and integer ticks are all read as instants.
    /// </remarks>
    private static bool SameValue(G9ESyncColumnType type, object? a, object? b)
    {
        if (a is byte[] x && b is byte[] y) return x.AsSpan().SequenceEqual(y);
        if (Equals(a, b)) return true;
        if (type is not (G9ESyncColumnType.DateTime or G9ESyncColumnType.DateTimeOffset) || a is null || b is null) return false;
        return Instant(a) is { } first && Instant(b) is { } second && Math.Abs(first - second) < 10;   // within one microsecond (10 ticks)
    }

    private static long? Instant(object value) => value switch
    {
        long ticks => ticks,
        string text when DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed) => parsed.UtcTicks,
        _ => null
    };

    /// <summary>
    ///     The merge bases after an answer (ADR-0082). A row the server ACCEPTED but the device edited again meanwhile keeps a base - the
    ///     value this push sent, since its next edit was made on that - and every base whose column is no longer pending goes. Two
    ///     statements and a small read; nothing else touches the table.
    /// </summary>
    private void SettleMergeBases(SqliteConnection connection, SqliteTransaction transaction, G9CPushBatch batch, G9DtPushResult result)
    {
        var sent = new List<(long Tid, string Key)>();
        if (batch.Tables.Any(t => t.MergeColumns.Count > 0))
        using (var command = Command(connection, transaction, "SELECT DISTINCT tid, pk FROM g9_merge_base WHERE pushed_batch = $b"))
        {
            command.Parameters.AddWithValue("$b", batch.BatchId);
            using var reader = command.ExecuteReader();
            while (reader.Read()) sent.Add((reader.GetInt64(0), reader.GetString(1)));
        }

        if (sent.Count > 0)
        {
            var accepted = new HashSet<(long, string)>();
            foreach (var rows in result.Accepted)
            {
                if (!_byServerId.TryGetValue(rows.TableId, out var table)) continue;
                foreach (var key in rows.Keys) accepted.Add((table.Tid, key));
            }

            foreach (var refused in result.Rejections.Select(r => (r.TableId, r.Key)).Concat(result.Conflicts.Select(c => (c.TableId, c.Key))))
            {
                if (_byServerId.TryGetValue(refused.TableId, out var table)) accepted.Remove((table.Tid, refused.Key));
            }

            var keep = sent.Where(accepted.Contains).ToList();
            if (keep.Count > 0)
            {
                // One statement for every accepted row (the TypeScript twin's text): the keys as a JSON array of [tid, pk].
                var rows = new StringBuilder("[");
                foreach (var (tid, key) in keep)
                {
                    if (rows.Length > 1) rows.Append(',');
                    rows.Append('[').Append(tid.ToString(CultureInfo.InvariantCulture)).Append(',').Append(JsonString(key)).Append(']');
                }

                Exec(connection, transaction,
                    "UPDATE g9_merge_base SET value = pushed WHERE pushed_batch = $b AND (tid, pk) IN (SELECT json_extract(value, '$[0]'), json_extract(value, '$[1]') FROM json_each($rows))",
                    ("$b", batch.BatchId), ("$rows", rows.Append(']').ToString()));
            }
        }

        Exec(connection, transaction,
            "DELETE FROM g9_merge_base WHERE NOT EXISTS (SELECT 1 FROM g9_rows AS r WHERE r.tid = g9_merge_base.tid AND r.pk = g9_merge_base.pk " +
            "AND r.dirty = 1 AND ((r.dirty_mask >> g9_merge_base.col) & 1) = 1); " +
            "UPDATE g9_merge_base SET pushed = NULL, pushed_batch = NULL WHERE pushed_batch IS NOT NULL");
    }

    /// <summary>A JSON string literal (quoted, escaped) for a key in a <c>json_each</c> argument.</summary>
    private static string JsonString(string value) => "\"" + System.Text.Json.JsonEncodedText.Encode(value).Value + "\"";

    /// <summary>A conflict the device lost, with its row as it was sent.</summary>
    private sealed record LostConflict(LocalTable Table, string Key, string Code, long Dirty, long LostMask, long Subs,
        (List<string> Slots, List<string> Ephemeral)? Lists, long Version, Dictionary<string, object?> Values);

    /// <summary>The pushed columns the server merges (ADR-0082), String columns only: index in the push columns and local model index.</summary>
    private static List<(int J, int Local)> MergeIndexes(G9DtNegotiatedTable negotiated, List<(string Name, G9ESyncColumnType Type, int Local)> columns)
    {
        var merges = new List<(int J, int Local)>();
        if (negotiated.MergeColumns.Count == 0) return merges;
        for (var j = 0; j < columns.Count && merges.Count < 62; j++)
        {
            if (columns[j].Type == G9ESyncColumnType.String && columns[j].Local < 63 &&
                negotiated.MergeColumns.Contains(columns[j].Name, StringComparer.OrdinalIgnoreCase))
            {
                merges.Add((j, columns[j].Local));
            }
        }

        return merges;
    }

    /// <summary>
    ///     The bases this row uploads (ADR-0082): for every merge column it changed and has a base of, the value it had from the server.
    ///     Null when there are none - the common case, which reads nothing.
    /// </summary>
    private static (long Mask, string?[] Values)? ReadMergeBases(SqliteCommand readBases, PushSection section, long tid, string key, long dirtyMask)
    {
        if (section.Merges.Count == 0 || !section.Merges.Any(m => (dirtyMask & (1L << m.Local)) != 0)) return null;
        readBases.Parameters["$t"].Value = tid;
        readBases.Parameters["$pk"].Value = key;
        var mask = 0L;
        var values = new string?[section.Merges.Count];
        using var reader = readBases.ExecuteReader();
        while (reader.Read())
        {
            var local = (int)reader.GetInt64(0);
            var index = section.Merges.FindIndex(m => m.Local == local);
            if (index < 0 || (dirtyMask & (1L << local)) == 0) continue;
            mask |= 1L << index;
            values[index] = reader.IsDBNull(1) ? null : reader.GetValue(1)?.ToString();
        }

        return mask == 0 ? null : (mask, values);
    }

    /// <summary>A conservative upper bound of one value's encoded size in a push frame (before compression).</summary>
    private static long EstimateEncodedBytes(SqliteDataReader reader, int ordinal, G9ESyncColumnType type)
    {
        if (reader.IsDBNull(ordinal)) return 1;
        return type switch
        {
            G9ESyncColumnType.String => 5 + Encoding.UTF8.GetByteCount(reader.GetString(ordinal)),
            G9ESyncColumnType.Bytes => 5 + (reader.GetValue(ordinal) is byte[] blob ? blob.Length : Encoding.UTF8.GetByteCount(reader.GetString(ordinal))),
            G9ESyncColumnType.Decimal or G9ESyncColumnType.Guid => 17,
            _ => 9
        };
    }

    /// <summary>One table's part of a push batch being built.</summary>
    private sealed class PushSection(LocalTable table, G9DtNegotiatedTable negotiated, List<(string Name, G9ESyncColumnType Type, int Local)> columns,
        List<(int J, int Local)> merges, G9CRowBatchWriter writer, SqliteCommand select) : IDisposable
    {
        public LocalTable Table { get; } = table;

        /// <summary>The pushed merge columns (ADR-0082): index in <see cref="Columns" /> and local model index, in base-section order.</summary>
        public List<(int J, int Local)> Merges { get; } = merges;

        /// <summary>The base rows of this section: key, presence mask, one value per merge column.</summary>
        public List<(string Key, long Mask, string?[] Values)> Bases { get; } = [];
        public G9DtNegotiatedTable Negotiated { get; } = negotiated;
        public List<(string Name, G9ESyncColumnType Type, int Local)> Columns { get; } = columns;
        public G9CRowBatchWriter Writer { get; } = writer;
        public SqliteCommand Select { get; } = select;
        public int Rows { get; set; }

        public void Dispose()
        {
            Select.Dispose();
            Writer.Dispose();
        }
    }

    public async Task<G9CApplyReport> ApplyPushResultAsync(G9CPushBatch batch, G9DtPushResult result, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(result);
        EnsureInitialized();
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            using var transaction = connection.BeginTransaction(deferred: false);

            // Before BeginApply: finished commands release their rows, so the canonical rows below replace the optimistic ones.
            var completed = CompleteCommands(connection, transaction, result.CommandResults);
            // Read BEFORE anything below touches the rows: what the device sent for each conflict it may have lost (LES-0072).
            var lost = ReadLostConflicts(connection, transaction, batch, result);
            using var context = BeginApply(connection, transaction, dirtyAfterSequence: batch.MaxSequence, progress: null, backfills: []);
            context.Report.CommandsCompleted = completed;

            using (var accept = Command(connection, transaction,
                       // A row waiting for the server's copy (-1) goes on waiting: its other columns are still old. Only its base moves (ADR-0107).
                       "UPDATE g9_rows SET base_ver = CASE WHEN server_ver < 0 THEN $v ELSE base_ver END, server_ver = CASE WHEN server_ver < 0 AND NOT (local_seq <= $m AND dirty = 2) THEN -1 ELSE $v END, " +
                       "dirty = CASE WHEN local_seq <= $m THEN 0 ELSE dirty END, " +
                       "dirty_mask = CASE WHEN local_seq <= $m THEN 0 ELSE dirty_mask END, " +
                       "deleted = CASE WHEN local_seq <= $m AND dirty = 2 THEN 1 ELSE deleted END, " +
                       "rejected = 0 WHERE tid = $t AND pk = $pk; " +
                       "DELETE FROM g9_rejections WHERE tid = $t AND pk = $pk"))
            {
                accept.Parameters.Add("$v", SqliteType.Integer);
                accept.Parameters.AddWithValue("$m", batch.MaxSequence);
                accept.Parameters.Add("$t", SqliteType.Integer);
                accept.Parameters.Add("$pk", SqliteType.Text);
                foreach (var accepted in result.Accepted)
                {
                    if (!_byServerId.TryGetValue(accepted.TableId, out var table)) continue;
                    for (var i = 0; i < accepted.Keys.Count; i++)
                    {
                        accept.Parameters["$v"].Value = i < accepted.Versions.Count ? accepted.Versions[i] : 0L;
                        accept.Parameters["$t"].Value = table.Tid;
                        accept.Parameters["$pk"].Value = accepted.Keys[i];
                        accept.ExecuteNonQuery();
                        context.Report.Accepted++;
                    }
                }
            }

            using (var reject = Command(connection, transaction,
                       "UPDATE g9_rows SET rejected = 1 WHERE tid = $t AND pk = $pk AND local_seq <= $m; " +
                       "INSERT OR REPLACE INTO g9_rejections (tid, pk, code, message, sql_state, constraint_name, column_name, details, at_utc) " +
                       "VALUES ($t, $pk, $code, $message, $state, $constraint, $column, $details, $now)"))
            {
                reject.Parameters.Add("$t", SqliteType.Integer);
                reject.Parameters.Add("$pk", SqliteType.Text);
                reject.Parameters.AddWithValue("$m", batch.MaxSequence);
                foreach (var name in new[] { "$code", "$message", "$state", "$constraint", "$column", "$details" }) reject.Parameters.Add(name, SqliteType.Text);
                reject.Parameters.AddWithValue("$now", NowMs());
                foreach (var rejection in result.Rejections)
                {
                    if (!_byServerId.TryGetValue(rejection.TableId, out var table)) continue;
                    reject.Parameters["$t"].Value = table.Tid;
                    reject.Parameters["$pk"].Value = rejection.Key;
                    reject.Parameters["$code"].Value = rejection.Code;
                    reject.Parameters["$message"].Value = (object?)rejection.Message ?? DBNull.Value;
                    reject.Parameters["$state"].Value = (object?)rejection.SqlState ?? DBNull.Value;
                    reject.Parameters["$constraint"].Value = (object?)rejection.Constraint ?? DBNull.Value;
                    reject.Parameters["$column"].Value = (object?)rejection.Column ?? DBNull.Value;
                    reject.Parameters["$details"].Value = (object?)rejection.Details ?? DBNull.Value;
                    reject.ExecuteNonQuery();
                    context.Report.Rejected++;
                }
            }

            context.Report.Conflicts = result.Conflicts.Count;
            // A replayed answer (AlreadyApplied) was encoded when the batch was first sent - possibly under an older model. A section whose
            // columns no longer match this negotiation is not applied; its rows are fetched again by key instead (ADR-0092, LES-0103).
            var replay = result.AlreadyApplied ? new ReplayedAnswer(batch.BatchId, batch.MaxSequence) : null;
            foreach (var frame in result.CanonicalFrames) ApplyFrame(context, frame, subscriptionKey: null, replay);
            KeepLostConflicts(context, lost, replay?.Unread);
            SettleMergeBases(connection, transaction, batch, result);

            EndApply(context);
            Exec(connection, transaction, "DELETE FROM g9_meta WHERE key IN ('inflight_batch_id', 'inflight_max_seq')");
            transaction.Commit();
            return context.Report;
        }
        finally
        {
            _writeLock.Release();
        }
    }
}
