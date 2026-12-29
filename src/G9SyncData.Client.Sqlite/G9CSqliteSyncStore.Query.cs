using System.Globalization;
using System.Text.Json;
using G9SyncData.Client.Sqlite.Internal;
using G9SyncData.Client.Storage;
using G9SyncData.Protocol;
using G9SyncData.Client.Sqlite.Native;

namespace G9SyncData.Client.Sqlite;

/// <summary>Staging, reconciliation reads, pending counts, change feed, rejections, run reports and statistics.</summary>
public sealed partial class G9CSqliteSyncStore
{
    // ================================================================ staging

    public async Task<G9CStagedPull?> GetStagedPullAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var runId = Scalar(connection, null, "SELECT run_id FROM g9_stage_runs ORDER BY created_utc DESC LIMIT 1") as string;
        return runId is null ? null : ReadStagedRun(connection, runId);
    }

    public async Task<G9CStagedPull?> GetStagedPullAsync(string generation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(generation);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var runId = Scalar(connection, null, "SELECT run_id FROM g9_stage_runs WHERE generation = $g ORDER BY created_utc DESC LIMIT 1", ("$g", generation)) as string;
        return runId is null ? null : ReadStagedRun(connection, runId);
    }

    public async Task<int> PruneStagedPullsAsync(DateTime olderThanUtc, long maxBytes, string? keepGeneration, CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            using var transaction = connection.BeginTransaction(deferred: false);
            var doomed = new List<string>();
            using (var command = Command(connection, transaction, "SELECT run_id FROM g9_stage_runs WHERE created_utc < $c"))
            {
                command.Parameters.AddWithValue("$c", ToUnixMs(olderThanUtc));
                using var reader = command.ExecuteReader();
                while (reader.Read()) doomed.Add(reader.GetString(0));
            }

            // The byte cap is for the stages nobody is about to resume: newest first, and everything past the cap goes. The generation
            // being resumed never counts and never goes - a first sync larger than the cap has to stay resumable (ADR-0060).
            long kept = 0;
            using (var command = Command(connection, transaction,
                       "SELECT r.run_id, (SELECT coalesce(sum(length(payload)), 0) FROM g9_stage s WHERE s.run_id = r.run_id) " +
                       "+ (SELECT coalesce(sum(bytes_received), 0) FROM g9_stage_files f WHERE f.run_id = r.run_id) FROM g9_stage_runs r " +
                       "WHERE r.created_utc >= $c AND (r.generation IS NULL OR r.generation <> $g) ORDER BY r.created_utc DESC"))
            {
                command.Parameters.AddWithValue("$c", ToUnixMs(olderThanUtc));
                command.Parameters.AddWithValue("$g", keepGeneration ?? string.Empty);
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    kept += reader.GetInt64(1);
                    if (kept > Math.Max(0, maxBytes)) doomed.Add(reader.GetString(0));
                }
            }

            var files = new List<string>();
            foreach (var runId in doomed)
            {
                files.AddRange(TakeStagedFiles(connection, transaction, "$r", ("$r", runId)));
                Exec(connection, transaction, "DELETE FROM g9_stage WHERE run_id = $r; DELETE FROM g9_stage_runs WHERE run_id = $r", ("$r", runId));
            }

            transaction.Commit();
            DeleteFiles(files);
            return doomed.Count;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<int> DiscardAllStagedPullsAsync(CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            using var transaction = connection.BeginTransaction(deferred: false);
            var count = Convert.ToInt32(Scalar(connection, transaction, "SELECT count(*) FROM g9_stage_runs"), CultureInfo.InvariantCulture);
            var files = TakeStagedFiles(connection, transaction, "SELECT run_id FROM g9_stage_files");
            Exec(connection, transaction, "DELETE FROM g9_stage; DELETE FROM g9_stage_runs;");
            transaction.Commit();
            DeleteFiles(files);
            _pendingSegments.Clear();
            return count;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task BeginStagedPullAsync(G9CStagedPull pull, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pull);
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            using var transaction = connection.BeginTransaction(deferred: false);

            // Only the stage this one replaces goes: the same generation, or - for a caller that stamps none - the unstamped ones. A
            // stage of another generation is another subscription set's interrupted download, and the app that syncs one scope per run
            // would otherwise throw a half-downloaded site away the moment any other scope synced (ADR-0060).
            var replacedFiles = TakeStagedFiles(connection, transaction, "SELECT run_id FROM g9_stage_runs WHERE generation IS $g", ("$g", pull.Generation));
            Exec(connection, transaction,
                "DELETE FROM g9_stage WHERE run_id IN (SELECT run_id FROM g9_stage_runs WHERE generation IS $g); DELETE FROM g9_stage_runs WHERE generation IS $g",
                ("$g", pull.Generation));

            // Read inside the transaction that inserts the run: rows written after this point are newer than anything the stage will
            // carry, and the apply must not roll them back (ADR-0046).
            var stageSequence = Convert.ToInt64(Scalar(connection, transaction, "SELECT seq FROM g9_clock WHERE id = 1"), CultureInfo.InvariantCulture);
            Exec(connection, transaction,
                "INSERT INTO g9_stage_runs (run_id, plan_json, backfills_json, created_utc, complete, generation, stage_seq, from_cursors_json) " +
                "VALUES ($r, $p, $b, $c, 0, $g, $s, $f)",
                ("$r", pull.RunId), ("$p", JsonSerializer.Serialize(pull.Plan, G9SyncJsonContext.Default.G9DtPullPlan)),
                ("$b", JsonSerializer.Serialize(pull.Backfills.ToList(), G9SyncJsonContext.Default.ListG9DtBackfillRequest)), ("$c", ToUnixMs(pull.CreatedUtc)),
                ("$g", pull.Generation), ("$s", stageSequence),
                ("$f", JsonSerializer.Serialize(pull.PlannedFromCursors.ToDictionary(pair => pair.Key, pair => pair.Value!, StringComparer.Ordinal),
                    G9SyncClientJsonContext.Default.DictionaryStringString)));
            transaction.Commit();
            DeleteFiles(replacedFiles);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task StageChunkAsync(string runId, G9DtSyncChunk chunk, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(chunk);
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            using var durability = DownloadDurability(connection);
            if (chunk.File is not null)
            {
                // A snapshot-file segment goes to its place in the staged file, not into g9_stage (ADR-0072).
                StageFileSegment(connection, runId, chunk);
                return;
            }

            using var transaction = connection.BeginTransaction(deferred: false);
            Exec(connection, transaction,
                "INSERT OR REPLACE INTO g9_stage (run_id, seq, subscription_key, row_count, continuation_json, payload) VALUES ($r, $s, $k, $n, $c, $p)",
                ("$r", runId), ("$s", chunk.Sequence), ("$k", chunk.SubscriptionKey), ("$n", chunk.RowCount),
                ("$c", chunk.Continuation is null ? null : JsonSerializer.Serialize(chunk.Continuation, G9SyncJsonContext.Default.G9DtPullContinuation)),
                ("$p", chunk.Payload));
            if (chunk.IsFinal) Exec(connection, transaction, "UPDATE g9_stage_runs SET complete = 1 WHERE run_id = $r", ("$r", runId));
            transaction.Commit();
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<G9CResumePoint> GetResumePointAsync(string runId, CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            using var transaction = connection.BeginTransaction(deferred: false);
            var complete = Scalar(connection, transaction, "SELECT complete FROM g9_stage_runs WHERE run_id = $r", ("$r", runId)) is long flag && flag != 0;

            // A resumed stream starts at the last durable checkpoint of a snapshot file; segments written after it are written again.
            ForgetPendingSegments(runId);

            G9DtPullContinuation? continuation = null;
            long lastSequence = -1;
            if (!complete)
            {
                using (var command = Command(connection, transaction,
                           "SELECT seq, continuation_json FROM g9_stage WHERE run_id = $r AND continuation_json IS NOT NULL ORDER BY seq DESC LIMIT 1"))
                {
                    command.Parameters.AddWithValue("$r", runId);
                    using var reader = command.ExecuteReader();
                    if (reader.Read())
                    {
                        lastSequence = reader.GetInt64(0);
                        continuation = JsonSerializer.Deserialize(reader.GetString(1), G9SyncJsonContext.Default.G9DtPullContinuation);
                    }
                }

                Exec(connection, transaction, "DELETE FROM g9_stage WHERE run_id = $r AND seq > $s", ("$r", runId), ("$s", lastSequence));
            }

            long rows = 0;
            long bytes = 0;
            using (var command = Command(connection, transaction,
                       "SELECT coalesce(sum(row_count), 0), coalesce(sum(length(payload)), 0) + " +
                       "(SELECT coalesce(sum(bytes_received), 0) FROM g9_stage_files WHERE run_id = $r) FROM g9_stage WHERE run_id = $r"))
            {
                command.Parameters.AddWithValue("$r", runId);
                using var reader = command.ExecuteReader();
                if (reader.Read())
                {
                    rows = reader.GetInt64(0);
                    bytes = reader.GetInt64(1);
                }
            }

            transaction.Commit();
            return new G9CResumePoint(continuation, rows, bytes, complete);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task DiscardStagedPullAsync(string runId, CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            using var transaction = connection.BeginTransaction(deferred: false);
            var files = TakeStagedFiles(connection, transaction, "$r", ("$r", runId));
            Exec(connection, transaction, "DELETE FROM g9_stage WHERE run_id = $r; DELETE FROM g9_stage_runs WHERE run_id = $r", ("$r", runId));
            transaction.Commit();
            DeleteFiles(files);
            ForgetPendingSegments(runId);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static G9CStagedPull? ReadStagedRun(SqliteConnection connection, string runId)
    {
        using var command = Command(connection, null,
            "SELECT plan_json, backfills_json, created_utc, generation, stage_seq, from_cursors_json FROM g9_stage_runs WHERE run_id = $r");
        command.Parameters.AddWithValue("$r", runId);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        return new G9CStagedPull
        {
            PlannedFromCursors = reader.IsDBNull(5)
                ? new Dictionary<string, string?>(StringComparer.Ordinal)
                : new Dictionary<string, string?>(
                    JsonSerializer.Deserialize(reader.GetString(5), G9SyncClientJsonContext.Default.DictionaryStringString) ?? [], StringComparer.Ordinal)!,
            RunId = runId,
            Plan = JsonSerializer.Deserialize(reader.GetString(0), G9SyncJsonContext.Default.G9DtPullPlan) ?? new G9DtPullPlan(),
            Backfills = reader.IsDBNull(1) ? [] : JsonSerializer.Deserialize(reader.GetString(1), G9SyncJsonContext.Default.ListG9DtBackfillRequest) ?? [],
            CreatedUtc = FromUnixMs(reader.GetInt64(2)),
            Generation = reader.IsDBNull(3) ? null : reader.GetString(3),
            StageSequence = reader.GetInt64(4)
        };
    }

    // ================================================================ reconciliation reads

    public async Task<G9DtTableDigest> ComputeDigestAsync(string subscriptionKey, G9DtNegotiatedTable table, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(table);
        EnsureInitialized();
        var local = FindByServerName(table.Name) ?? throw new ArgumentException($"'{table.Name}' is not a synced table.", nameof(table));
        var digest = new G9DtTableDigest { TableId = table.TableId, ComputedColumns = ComputedColumns(local, table) };

        // The cells of the sampled buckets ride along, so the server can estimate how many rows really differ (ADR-0083).
        var sample = new DigestSample();
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        if (digest.ComputedColumns.Count == 0)
        {
            // The common case streams: bucket and hash straight from SQLite's bytes, nothing per row on the managed heap (a 500 k-row
            // reconciliation allocated 227 MB on Android before).
            using var members = MemberStatement(connection, local, subscriptionKey);
            while (members?.Read() == true)
            {
                var key = members.ColumnBytes(0);
                var both = G9CSyncDigest.GetBucketAndCell(key);
                var bucket = both >> 8;
                var hash = G9CSyncDigest.GetRowHash(key, members.ColumnInt64(1));
                digest.Counts[bucket]++;
                digest.Digests[bucket] ^= hash;
                sample.Add(both, hash);
            }

            sample.AttachTo(digest);
            return digest;
        }

        foreach (var entry in ReadMemberEntries(connection, local, table, subscriptionKey, digest.ComputedColumns))
        {
            digest.Counts[entry.Bucket]++;
            digest.Digests[entry.Bucket] ^= entry.Hash;
            if (sample.Samples(entry.Bucket)) sample.Add(G9CSyncDigest.GetBucketAndCell(entry.Key), entry.Hash);
        }

        sample.AttachTo(digest);

        return digest;
    }

    /// <summary>Key, version and dirty flag of every member row of a subscription, as a streaming statement; null for an unknown subscription.</summary>
    private static SqliteRowStatement? MemberStatement(SqliteConnection connection, LocalTable local, string subscriptionKey)
    {
        var records = ReadSubscriptions(connection, null, subscriptionKey);
        if (records.Count == 0) return null;
        var record = records[0];
        // An ephemeral subscription's rows are found FROM its membership list (ADR-0089); $tid is parameter 1 and $sub 2.
        var list = SqliteSql.IsListSlot(record.Slot);
        var statement = new SqliteRowStatement(connection, list
            ? "SELECT r.pk, r.server_ver, r.dirty FROM g9_rows r WHERE r.tid = $tid AND r.deleted = 0 AND r.dirty <> 2 AND " + SqliteSql.ListMember
            : record.Ephemeral
            ? "SELECT r.pk, r.server_ver, r.dirty FROM g9_rows r WHERE r.tid = $tid AND r.deleted = 0 AND r.dirty <> 2 AND " + SqliteSql.EphemeralMember
            : "SELECT r.pk, r.server_ver, r.dirty FROM g9_rows r WHERE r.tid = ?1 AND r.deleted = 0 AND r.dirty <> 2 AND (r.subs & ?2) <> 0");
        statement.BindInt64(1, local.Tid);
        if (list) statement.BindInt64(2, record.Slot);
        else if (record.Ephemeral) statement.BindText(2, subscriptionKey);
        else statement.BindInt64(2, SqliteSql.Bit(record.Slot));
        return statement;
    }

    public async Task<IReadOnlyList<G9CLocalRowEntry>> ReadLocalEntriesAsync(string subscriptionKey, G9DtNegotiatedTable table, IReadOnlyCollection<int> buckets,
        IReadOnlyCollection<string> serverKeys, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(buckets);
        ArgumentNullException.ThrowIfNull(serverKeys);
        EnsureInitialized();
        var local = FindByServerName(table.Name) ?? throw new ArgumentException($"'{table.Name}' is not a synced table.", nameof(table));
        var computed = ComputedColumns(local, table);
        var bucketSet = buckets as ISet<int> ?? buckets.ToHashSet();
        var entries = new Dictionary<string, G9CLocalRowEntry>(StringComparer.Ordinal);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        if (computed.Count == 0)
        {
            // Only rows of the mismatched buckets become entries; the rest are hashed from SQLite's bytes and dropped.
            using var members = MemberStatement(connection, local, subscriptionKey);
            while (members?.Read() == true)
            {
                var keyBytes = members.ColumnBytes(0);
                var bucket = G9CSyncDigest.GetBucket(keyBytes);
                if (!bucketSet.Contains(bucket)) continue;
                var version = members.ColumnInt64(1);
                var key = System.Text.Encoding.UTF8.GetString(keyBytes);
                entries[key] = new G9CLocalRowEntry(key, bucket, version, G9CSyncDigest.GetRowHash(keyBytes, version), Member: true, Dirty: members.ColumnInt64(2) != 0);
            }
        }
        else
        {
            foreach (var entry in ReadMemberEntries(connection, local, table, subscriptionKey, computed))
            {
                if (bucketSet.Contains(entry.Bucket)) entries[entry.Key] = entry;
            }
        }

        var missing = serverKeys.Where(k => !entries.ContainsKey(k)).ToList();
        foreach (var chunk in missing.Chunk(5000))
        {
            var json = JsonSerializer.Serialize(chunk.ToList(), G9SyncClientJsonContext.Default.ListString);
            foreach (var entry in ReadEntries(connection, local, computed,
                         "r.deleted = 0 AND r.pk IN (SELECT value FROM json_each($keys))", member: false, ("$keys", json)))
            {
                entries[entry.Key] = entry;
            }
        }

        return entries.Values.ToList();
    }

    private IEnumerable<G9CLocalRowEntry> ReadMemberEntries(SqliteConnection connection, LocalTable local, G9DtNegotiatedTable table, string subscriptionKey,
        IReadOnlyList<string> computed)
    {
        var records = ReadSubscriptions(connection, null, subscriptionKey);
        if (records.Count == 0) return [];
        var record = records[0];
        if (SqliteSql.IsListSlot(record.Slot))
        {
            return ReadEntries(connection, local, computed, "r.deleted = 0 AND r.dirty <> 2 AND " + SqliteSql.ListMember, member: true, ("$slot", record.Slot));
        }

        return record.Ephemeral
            ? ReadEntries(connection, local, computed,
                "r.deleted = 0 AND r.dirty <> 2 AND " + SqliteSql.EphemeralMember,
                member: true, ("$sub", subscriptionKey))
            : ReadEntries(connection, local, computed, "r.deleted = 0 AND r.dirty <> 2 AND (r.subs & $bit) <> 0", member: true, ("$bit", SqliteSql.Bit(record.Slot)));
    }

    private static List<G9CLocalRowEntry> ReadEntries(SqliteConnection connection, LocalTable local, IReadOnlyList<string> computed, string where, bool member,
        params (string Name, object? Value)[] parameters)
    {
        var computedIndexes = computed.Select(name => local.Model.IndexOf(name)).ToArray();
        var select = "SELECT r.pk, r.server_ver, r.dirty" + string.Concat(computed.Select(c => ", b." + SqliteSql.Quote(c))) + " FROM g9_rows r" +
                     (computed.Count == 0 ? string.Empty : $" LEFT JOIN {local.Quoted} b ON b.{local.KeyQuoted} = r.pk") +
                     " WHERE r.tid = $tid AND " + where;
        var entries = new List<G9CLocalRowEntry>();
        using var command = Command(connection, null, select);
        command.Parameters.AddWithValue("$tid", local.Tid);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        using var reader = command.ExecuteReader();
        var values = new string?[computed.Count];
        while (reader.Read())
        {
            var key = reader.GetString(0);
            var version = reader.GetInt64(1);
            for (var i = 0; i < computed.Count; i++)
            {
                values[i] = reader.IsDBNull(3 + i) ? null : G9CSyncDigest.CanonicalText(local.Model.Columns[computedIndexes[i]].Type, reader.GetValue(3 + i));
            }

            entries.Add(new G9CLocalRowEntry(key, G9CSyncDigest.GetBucket(key), version, G9CSyncDigest.GetRowHash(key, version, values), member,
                reader.GetInt64(2) != 0));
        }

        return entries;
    }

    /// <summary>The second-level cells of <see cref="G9CSyncDigest.SampleBuckets" /> (ADR-0083), attached only to a table large enough to need them.</summary>
    private sealed class DigestSample
    {
        private readonly int[] _position = Positions();
        private readonly int[] _counts = new int[G9CSyncDigest.SampleBuckets.Count * G9CSyncDigest.BucketCount];
        private readonly long[] _digests = new long[G9CSyncDigest.SampleBuckets.Count * G9CSyncDigest.BucketCount];

        public bool Samples(int bucket) => _position[bucket] >= 0;

        public void Add(int bucketAndCell, long hash)
        {
            var at = _position[bucketAndCell >> 8];
            if (at < 0) return;
            var cell = at * G9CSyncDigest.BucketCount + (bucketAndCell & 0xFF);
            _counts[cell]++;
            _digests[cell] ^= hash;
        }

        public void AttachTo(G9DtTableDigest digest)
        {
            if (digest.Counts.Sum(c => (long)c) < G9CSyncDigest.SampleMinRows) return;
            digest.SampleBuckets = [.. G9CSyncDigest.SampleBuckets];
            digest.SampleCounts = _counts;
            digest.SampleDigests = _digests;
        }

        private static int[] Positions()
        {
            var position = new int[G9CSyncDigest.BucketCount];
            Array.Fill(position, -1);
            for (var i = 0; i < G9CSyncDigest.SampleBuckets.Count; i++) position[G9CSyncDigest.SampleBuckets[i]] = i;
            return position;
        }
    }

    private static List<string> ComputedColumns(LocalTable local, G9DtNegotiatedTable table) =>
        table.ComputedColumns.Where(c => local.Model.IndexOf(c) >= 0).ToList();

    // ================================================================ queries

    /// <summary>
    ///     What a subscription still has to settle (1.9.0): rows it holds with an unsent edit, an unsent delete, or refused by the server;
    ///     null for a subscription this device does not have. For every subscription, whatever its slot - do not read <c>g9_rows.subs</c>.
    ///     Served by the few rows with a pending change, never by the subscription's rows.
    /// </summary>
    public async Task<G9CSubscriptionPending?> GetSubscriptionPendingAsync(string subscriptionKey, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subscriptionKey);
        EnsureInitialized();
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var records = ReadSubscriptions(connection, null, subscriptionKey);
        if (records.Count == 0) return null;
        var (held, value) = HeldCondition(records[0]);
        using var command = Command(connection, null,
            "SELECT coalesce(sum(r.rejected = 0 AND r.dirty <> 2), 0), coalesce(sum(r.rejected = 0 AND r.dirty = 2), 0), coalesce(sum(r.rejected <> 0), 0) " +
            "FROM g9_rows AS r INDEXED BY g9_rows_dirty WHERE r.dirty <> 0 AND " + held);
        command.Parameters.AddWithValue("$held", value);
        using var reader = command.ExecuteReader();
        return reader.Read() ? new G9CSubscriptionPending(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2)) : null;
    }

    /// <summary>
    ///     Which of <paramref name="keys" /> (rows of <paramref name="localTable" />, in any spelling of the key) the subscription holds, as
    ///     given and in their order (1.9.0). A row waiting to be deleted is still held.
    /// </summary>
    public async Task<IReadOnlyList<string>> GetHeldKeysAsync(string subscriptionKey, string localTable, IReadOnlyCollection<string> keys,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subscriptionKey);
        ArgumentNullException.ThrowIfNull(keys);
        EnsureInitialized();
        var table = GetLocal(localTable);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var records = ReadSubscriptions(connection, null, subscriptionKey);
        if (records.Count == 0 || keys.Count == 0) return [];
        var (held, value) = HeldCondition(records[0]);
        var canonical = keys.Select(k => (Given: k, Key: G9CSyncKey.TryNormalize(table.Model.KeyType, k, out var c) ? c : k)).ToList();
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var chunk in canonical.Chunk(5000))
        {
            using var command = Command(connection, null,
                "SELECT r.pk FROM g9_rows AS r WHERE r.tid = $t AND r.pk IN (SELECT value FROM json_each($keys)) AND r.deleted = 0 AND " + held);
            command.Parameters.AddWithValue("$t", table.Tid);
            command.Parameters.AddWithValue("$keys", JsonSerializer.Serialize(chunk.Select(k => k.Key).ToList(), G9SyncClientJsonContext.Default.ListString));
            command.Parameters.AddWithValue("$held", value);
            using var reader = command.ExecuteReader();
            while (reader.Read()) found.Add(reader.GetString(0));
        }

        return canonical.Where(k => found.Contains(k.Key)).Select(k => k.Given).ToList();
    }

    /// <summary>The member condition on alias <c>r</c> for rows met one by one, in any table: the bit, or a lookup in the list.</summary>
    private static (string Sql, object Value) HeldCondition(G9CSyncSubscriptionRecord record) =>
        record.Ephemeral ? ("EXISTS (SELECT 1 FROM g9_ephemeral_rows e WHERE e.sub_key = $held AND e.tid = r.tid AND e.pk = r.pk)", record.Key)
        : SqliteSql.IsListSlot(record.Slot) ? ("EXISTS (SELECT 1 FROM g9_members e WHERE e.slot = $held AND e.tid = r.tid AND e.pk = r.pk)", (long)record.Slot)
        : ("(r.subs & $held) <> 0", SqliteSql.Bit(record.Slot));

    public async Task<G9CPendingSummary> GetPendingSummaryAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var tables = new List<G9CPendingTable>();
        using var command = Command(connection, null,
            "SELECT t.local_name, " +
            "sum(CASE WHEN r.dirty = 1 AND r.rejected = 0 THEN 1 ELSE 0 END), " +
            "sum(CASE WHEN r.dirty = 2 AND r.rejected = 0 THEN 1 ELSE 0 END), " +
            "sum(CASE WHEN r.rejected = 1 THEN 1 ELSE 0 END) " +
            "FROM g9_rows r JOIN g9_tables t ON t.tid = r.tid WHERE r.dirty <> 0 GROUP BY t.local_name ORDER BY t.local_name");
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read()) tables.Add(new G9CPendingTable(reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3)));
        }

        var pendingCommands = Convert.ToInt32(Scalar(connection, null, "SELECT count(*) FROM g9_commands WHERE state = 0"), CultureInfo.InvariantCulture);
        return new G9CPendingSummary
        {
            Tables = tables,
            TotalRows = tables.Sum(t => t.Upserts + t.Deletes),
            RejectedRows = tables.Sum(t => t.Rejected),
            PendingCommands = pendingCommands
        };
    }

    public async Task<IReadOnlyList<G9CChangeFeedEntry>> ReadChangeFeedAsync(string localTable, long afterSequence, int limit, CancellationToken cancellationToken)
    {
        EnsureInitialized();
        var table = GetLocal(localTable);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var entries = new List<G9CChangeFeedEntry>();
        using var command = Command(connection, null,
            "SELECT local_seq, pk, (deleted = 1 OR dirty = 2), dirty <> 0 FROM g9_rows WHERE tid = $t AND local_seq > $a ORDER BY local_seq LIMIT $l");
        command.Parameters.AddWithValue("$t", table.Tid);
        command.Parameters.AddWithValue("$a", afterSequence);
        command.Parameters.AddWithValue("$l", Math.Max(1, limit));
        using var reader = command.ExecuteReader();
        while (reader.Read()) entries.Add(new G9CChangeFeedEntry(reader.GetInt64(0), reader.GetString(1), reader.GetInt64(2) != 0, reader.GetInt64(3) != 0));
        return entries;
    }

    public async Task<IReadOnlyList<G9CChangeFeedEntry>> ReadChangeFeedAsync(string localTable, long afterSequence, int limit,
        G9CChangeFeedKeyFilter keyFilter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(keyFilter);
        keyFilter.Validate();
        EnsureInitialized();
        var table = GetLocal(localTable);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var entries = new List<G9CChangeFeedEntry>();

        // The key query is evaluated once per read (SQLite materialises an IN subquery), so the cost is one pass over the
        // table's feed range with a set lookup per entry - nothing leaves the database for an entry of another site. Deletions
        // pass whatever the query says: their rows are gone, so no query can place them.
        using var command = Command(connection, null,
            "SELECT local_seq, pk, (deleted = 1 OR dirty = 2), dirty <> 0 FROM g9_rows " +
            $"WHERE tid = $g9t AND local_seq > $g9a AND (deleted = 1 OR dirty = 2 OR pk IN ({keyFilter.KeySql.Trim()})) " +
            "ORDER BY local_seq LIMIT $g9l");
        command.Parameters.AddWithValue("$g9t", table.Tid);
        command.Parameters.AddWithValue("$g9a", afterSequence);
        command.Parameters.AddWithValue("$g9l", Math.Max(1, limit));
        foreach (var (name, value) in keyFilter.Parameters ?? new Dictionary<string, object?>())
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        using var reader = command.ExecuteReader();
        while (reader.Read()) entries.Add(new G9CChangeFeedEntry(reader.GetInt64(0), reader.GetString(1), reader.GetInt64(2) != 0, reader.GetInt64(3) != 0));
        return entries;
    }

    public async Task<long> GetChangeSequenceAsync(CancellationToken cancellationToken)
    {
        EnsureInitialized();
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt64(Scalar(connection, null, "SELECT seq FROM g9_clock WHERE id = 1"), CultureInfo.InvariantCulture);
    }

    public async Task<IReadOnlyList<G9CSyncRejection>> GetRejectionsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var rejections = new List<G9CSyncRejection>();
        using var command = Command(connection, null,
            "SELECT t.local_name, j.pk, j.code, j.message, j.sql_state, j.constraint_name, j.column_name, j.details, j.at_utc " +
            "FROM g9_rejections j JOIN g9_tables t ON t.tid = j.tid JOIN g9_rows r ON r.tid = j.tid AND r.pk = j.pk WHERE r.rejected = 1 ORDER BY j.at_utc");
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            rejections.Add(new G9CSyncRejection
            {
                LocalTable = reader.GetString(0),
                Key = reader.GetString(1),
                Code = reader.GetString(2),
                Message = reader.IsDBNull(3) ? null : reader.GetString(3),
                SqlState = reader.IsDBNull(4) ? null : reader.GetString(4),
                Constraint = reader.IsDBNull(5) ? null : reader.GetString(5),
                Column = reader.IsDBNull(6) ? null : reader.GetString(6),
                Details = reader.IsDBNull(7) ? null : reader.GetString(7),
                AtUtc = FromUnixMs(reader.GetInt64(8))
            });
        }

        return rejections;
    }

    public async Task<int> ResequencePendingAsync(IReadOnlyList<(string LocalTable, string Key)> rows, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rows);
        EnsureInitialized();
        if (rows.Count == 0) return 0;
        var resolved = rows.Select(r =>
        {
            var table = GetLocal(r.LocalTable);
            return (table.Tid, Key: G9CSyncKey.TryNormalize(table.Model.KeyType, r.Key, out var canonical) ? canonical : r.Key);
        }).ToList();

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            using var transaction = connection.BeginTransaction(deferred: false);
            // ⛔ Rows of the batch in flight move too (1.5.23). The retry of that batch is the prefix up to its sequence bound, so a
            // moved row simply leaves it: if the server had applied the batch, the replayed answer acknowledges the row by key and its
            // later resend is a no-op (an identical row, ADR-0077); if it had not (the usual case - a push rolled back), nothing is
            // lost. 1.5.22 skipped them: a tablet upgraded in the middle of a push kept its trees in front and crawled on.
            var first = Convert.ToInt64(Scalar(connection, transaction, "SELECT seq FROM g9_clock WHERE id = 1"), CultureInfo.InvariantCulture);
            using var command = Command(connection, transaction, "UPDATE g9_rows SET local_seq = $s WHERE tid = $t AND pk = $pk AND dirty <> 0");
            command.Parameters.Add("$s", SqliteType.Integer);
            command.Parameters.Add("$t", SqliteType.Integer);
            command.Parameters.Add("$pk", SqliteType.Text);
            var moved = 0;
            foreach (var (tid, key) in resolved)
            {
                command.Parameters["$s"].Value = first + moved + 1;
                command.Parameters["$t"].Value = tid;
                command.Parameters["$pk"].Value = key;
                if (command.ExecuteNonQuery() > 0) moved++;
            }

            if (moved > 0) Exec(connection, transaction, "UPDATE g9_clock SET seq = seq + $n WHERE id = 1", ("$n", moved));
            transaction.Commit();
            return moved;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<int> RetryRejectedRowsAsync(IReadOnlyCollection<(int TableId, string Key)> rows, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rows);
        EnsureInitialized();
        if (rows.Count == 0) return 0;
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            using var transaction = connection.BeginTransaction(deferred: false);
            using var command = Command(connection, transaction, "UPDATE g9_rows SET rejected = 0 WHERE tid = $t AND pk = $pk AND rejected = 1");
            command.Parameters.Add("$t", SqliteType.Integer);
            command.Parameters.Add("$pk", SqliteType.Text);
            using var forget = Command(connection, transaction, "DELETE FROM g9_rejections WHERE tid = $t AND pk = $pk");
            forget.Parameters.Add("$t", SqliteType.Integer);
            forget.Parameters.Add("$pk", SqliteType.Text);
            var count = 0;
            foreach (var (tableId, key) in rows)
            {
                if (!_byServerId.TryGetValue(tableId, out var table)) continue;
                command.Parameters["$t"].Value = table.Tid;
                command.Parameters["$pk"].Value = key;
                if (command.ExecuteNonQuery() == 0) continue;
                forget.Parameters["$t"].Value = table.Tid;
                forget.Parameters["$pk"].Value = key;
                forget.ExecuteNonQuery();
                count++;
            }

            transaction.Commit();
            return count;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<int> RetryRejectedAsync(string? localTable, string? key, CancellationToken cancellationToken)
    {
        EnsureInitialized();
        var where = "rejected = 1";
        var parameters = new List<(string, object?)>();
        if (localTable is not null)
        {
            where += " AND tid = $t";
            parameters.Add(("$t", GetLocal(localTable).Tid));
        }

        if (key is not null)
        {
            where += " AND pk = $pk";
            parameters.Add(("$pk", key));
        }

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            using var transaction = connection.BeginTransaction(deferred: false);
            Exec(connection, transaction, "DELETE FROM g9_rejections WHERE (tid, pk) IN (SELECT tid, pk FROM g9_rows WHERE " + where + ")", parameters.ToArray());
            var count = Exec(connection, transaction, "UPDATE g9_rows SET rejected = 0 WHERE " + where, parameters.ToArray());
            transaction.Commit();
            return count;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    ///     The rows waiting for the server's copy (1.5.32, ADR-0090): clean (no pending change, no refusal; a reverted local delete is
    ///     included, it comes back) at <c>server_ver = -1</c>, once per PERSISTENT subscription holding each, in slot order, with the
    ///     table's server name. Served by the partial index <c>g9_rows_waiting</c>.
    /// </summary>
    public async Task<IReadOnlyList<(string SubscriptionKey, string Table, string Key)>> ReadRevertedRowsAsync(CancellationToken cancellationToken)
    {
        EnsureInitialized();
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = Command(connection, null,
            "SELECT s.key, r.tid, r.pk, s.slot FROM g9_rows AS r JOIN g9_subscriptions AS s ON ((r.subs >> s.slot) & 1) = 1 " +
            "WHERE r.server_ver = -1 AND r.dirty = 0 AND r.rejected = 0 AND s.ephemeral = 0 AND s.slot < 63 " +
            "UNION ALL SELECT s.key, r.tid, r.pk, s.slot FROM g9_rows AS r JOIN g9_members AS m ON m.tid = r.tid AND m.pk = r.pk JOIN g9_subscriptions AS s ON s.slot = m.slot " +
            "WHERE r.server_ver = -1 AND r.dirty = 0 AND r.rejected = 0 AND r.subs < 0 AND s.ephemeral = 0 ORDER BY 2, 3, 4");
        using var reader = command.ExecuteReader();
        var rows = new List<(string, string, string)>();
        while (reader.Read())
        {
            var tid = reader.GetInt64(1);
            var table = _byLocal.Values.FirstOrDefault(t => t.Tid == tid);
            if (table is not null) rows.Add((reader.GetString(0), table.Model.ServerName, reader.GetString(2)));
        }

        return rows;
    }

    public async Task<int> RevertRejectedAsync(string? localTable, string? key, CancellationToken cancellationToken)
    {
        EnsureInitialized();
        var where = "rejected = 1";
        var parameters = new List<(string, object?)>();
        if (localTable is not null)
        {
            where += " AND tid = $t";
            parameters.Add(("$t", GetLocal(localTable).Tid));
        }

        if (key is not null)
        {
            where += " AND pk = $pk";
            parameters.Add(("$pk", key));
        }

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            using var transaction = connection.BeginTransaction(deferred: false);
            var rows = new List<(long Tid, string Key, long ServerVersion, long Subs)>();
            using (var command = Command(connection, transaction, "SELECT tid, pk, server_ver, subs FROM g9_rows WHERE " + where))
            {
                foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
                using var reader = command.ExecuteReader();
                while (reader.Read()) rows.Add((reader.GetInt64(0), reader.GetString(1), reader.GetInt64(2), reader.GetInt64(3)));
            }

            if (rows.Count == 0) return 0;

            // A library write, not the app's: capture stays silent, so nothing of this is uploaded.
            Exec(connection, transaction, "UPDATE g9_ctx SET applying = 1 WHERE id = 1");
            var sequence = Convert.ToInt64(Scalar(connection, transaction, "SELECT seq FROM g9_clock WHERE id = 1"), CultureInfo.InvariantCulture);
            foreach (var (tid, rowKey, serverVersion, subs) in rows)
            {
                var table = _byLocal.Values.FirstOrDefault(t => t.Tid == tid);
                if (table is null) continue;
                if (serverVersion == 0 && subs == 0)
                {
                    // Never downloaded and held by no subscription (the store's own "the server never had it" rule): there is no
                    // server copy to take, only a local row to give up.
                    RemoveLocalRow(connection, transaction, table, rowKey, ++sequence);
                    continue;
                }

                // The digest hashes (key, server_ver), not the values, and a server reports version 0 for every row unchanged
                // since its tracking began — so "forget the version" (0) would leave the hash EQUAL and the local values in place
                // for good (LES-0070, found on the emulator). -1 is a version no server issues. Since 1.5.32 (ADR-0090) a row a
                // persistent subscription holds is fetched BY KEY by the next pulling run (ReadRevertedRowsAsync) and its holders are
                // NOT reconciled - a reconcile of a large farm cost minutes for one row. Only a row nothing but an ephemeral
                // subscription holds (a shared bit, no subscription to fetch it through) still marks its holders NeedsReconcile.
                Exec(connection, transaction,
                    "DELETE FROM g9_rejections WHERE tid = $t AND pk = $pk; " +
                    "UPDATE g9_rows SET dirty = 0, dirty_mask = 0, rejected = 0, " + SqliteSql.MarkWaiting + " WHERE tid = $t AND pk = $pk; " +
                    SqliteSql.MarkListWaiting("tid = $t AND pk = $pk") + "; " +
                    $"UPDATE g9_subscriptions SET state = $needs WHERE ephemeral = 1 AND $subs < 0 AND NOT {SqliteSql.HeldByPersistent("$subs", "$t", "$pk")}",
                    ("$t", tid), ("$pk", rowKey), ("$subs", subs), ("$needs", (int)G9ESubscriptionState.NeedsReconcile));
            }

            Exec(connection, transaction, "UPDATE g9_clock SET seq = $s WHERE id = 1; UPDATE g9_ctx SET applying = 0 WHERE id = 1", ("$s", sequence));
            transaction.Commit();
            return rows.Count;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<int> RefetchRowsAsync(string localTable, IReadOnlyCollection<string>? keys, CancellationToken cancellationToken)
    {
        EnsureInitialized();
        var table = GetLocal(localTable);
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            using var transaction = connection.BeginTransaction(deferred: false);
            const string clean = "tid = $t AND dirty = 0 AND rejected = 0 AND deleted = 0 AND subs <> 0";
            var marked = 0;
            long holders = 0;
            IEnumerable<string[]?> chunks = keys is null
                ? new string[]?[] { null }
                : keys.Select(k => G9CSyncKey.TryNormalize(table.Model.KeyType, k, out var canonical) ? canonical : k).Chunk(5000).Select(c => (string[]?)c);
            foreach (var chunk in chunks)
            {
                var where = clean + (chunk is null ? string.Empty : " AND pk IN (SELECT value FROM json_each($keys))");
                var json = chunk is null ? null : JsonSerializer.Serialize(chunk.ToList(), G9SyncClientJsonContext.Default.ListString);
                (string, object?)[] parameters = json is null ? [("$t", table.Tid)] : [("$t", table.Tid), ("$keys", json)];
                using (var command = Command(connection, transaction, "SELECT DISTINCT subs FROM g9_rows WHERE " + where))
                {
                    foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
                    using var reader = command.ExecuteReader();
                    while (reader.Read()) holders |= reader.GetInt64(0);
                }

                // The subscriptions holding them in a list (ADR-0113), exactly: bit 63 of the mask only says that there is one.
                if (holders < 0)
                {
                    var ofList = "tid = $t" + (chunk is null ? string.Empty : " AND pk IN (SELECT value FROM json_each($keys))") +
                                 " AND EXISTS (SELECT 1 FROM g9_rows AS r WHERE r.tid = g9_members.tid AND r.pk = g9_members.pk AND r.dirty = 0 AND r.rejected = 0 AND r.deleted = 0)";
                    Exec(connection, transaction, SqliteSql.MarkListWaiting(ofList), parameters);
                    Exec(connection, transaction,
                        "UPDATE g9_subscriptions SET state = $needs WHERE (ephemeral = 0 AND slot > 63 AND slot IN (SELECT slot FROM g9_members WHERE " + ofList + ")) " +
                        "OR (ephemeral = 1 AND key IN (SELECT sub_key FROM g9_ephemeral_rows WHERE " + ofList.Replace("g9_members", "g9_ephemeral_rows", StringComparison.Ordinal) + "))",
                        [.. parameters, ("$needs", (int)G9ESubscriptionState.NeedsReconcile)]);
                }

                marked += Exec(connection, transaction, "UPDATE g9_rows SET " + SqliteSql.MarkWaiting + " WHERE " + where, parameters);
            }

            if (holders != 0)
            {
                Exec(connection, transaction, "UPDATE g9_subscriptions SET state = $needs WHERE slot < 63 AND ((($subs >> slot) & 1) = 1)",
                    ("$subs", holders), ("$needs", (int)G9ESubscriptionState.NeedsReconcile));
            }

            transaction.Commit();
            return marked;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<int> MarkDirtyAsync(string localTable, IReadOnlyCollection<string> keys, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(keys);
        EnsureInitialized();
        var table = GetLocal(localTable);
        var normalized = keys.Select(k => G9CSyncKey.TryNormalize(table.Model.KeyType, k, out var canonical) ? canonical : k).ToList();
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            using var transaction = connection.BeginTransaction(deferred: false);
            var marked = 0;
            foreach (var chunk in normalized.Chunk(5000))
            {
                var json = JsonSerializer.Serialize(chunk.ToList(), G9SyncClientJsonContext.Default.ListString);
                marked += MarkPending(connection, transaction, table, "SELECT value AS pk FROM json_each($keys)", [("$keys", json)],
                    "dirty = 1, dirty_mask = " + SqliteSql.Literal(SqliteSql.AllColumnsMask(table.Model.Columns.Count)));
            }

            transaction.Commit();
            return marked;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    ///     Marks the rows <paramref name="keysSql" /> selects (one column named <c>pk</c>, canonical keys) as pending with <paramref name="set" />,
    ///     giving EACH its own local sequence: a push stages rows by sequence, and rows that shared one failed the whole push with 23505
    ///     (LES-0039). Keys unknown to the store get metadata first.
    /// </summary>
    private static int MarkPending(SqliteConnection connection, SqliteTransaction transaction, LocalTable table, string keysSql,
        (string Name, object? Value)[] parameters, string set)
    {
        Exec(connection, transaction, "CREATE TEMP TABLE IF NOT EXISTS g9_mark (pk TEXT NOT NULL PRIMARY KEY, n INTEGER NOT NULL); DELETE FROM temp.g9_mark;");
        var count = Exec(connection, transaction,
            $"INSERT INTO temp.g9_mark (pk, n) SELECT pk, row_number() OVER (ORDER BY pk) FROM (SELECT DISTINCT pk FROM ({keysSql}) WHERE pk IS NOT NULL)", parameters);
        if (count == 0) return 0;

        var first = Convert.ToInt64(Scalar(connection, transaction, "SELECT seq FROM g9_clock WHERE id = 1"), CultureInfo.InvariantCulture);
        Exec(connection, transaction, "INSERT OR IGNORE INTO g9_rows (tid, pk) SELECT $t, pk FROM temp.g9_mark", ("$t", table.Tid));
        var marked = Exec(connection, transaction,
            $"UPDATE g9_rows SET {set}, local_seq = $first + m.n, hlc_ms = {SqliteSql.NowMs}, rejected = 0, deleted = 0 " +
            "FROM temp.g9_mark AS m WHERE g9_rows.tid = $t AND g9_rows.pk = m.pk",
            ("$first", first), ("$t", table.Tid));
        Exec(connection, transaction, "UPDATE g9_clock SET seq = seq + $n WHERE id = 1; DELETE FROM temp.g9_mark;", ("$n", count));
        return marked;
    }

    public async Task<int> AdoptExistingRowsAsync(CancellationToken cancellationToken)
    {
        EnsureInitialized();
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            using var transaction = connection.BeginTransaction(deferred: false);
            var adopted = 0;
            foreach (var table in _byLocal.Values)
            {
                adopted += Exec(connection, transaction,
                    $"INSERT OR IGNORE INTO g9_rows (tid, pk) SELECT $t, {SqliteSql.KeyExpression(table.Model, "b")} FROM {table.Quoted} AS b", ("$t", table.Tid));
            }

            transaction.Commit();
            return adopted;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    // ================================================================ reports and statistics

    public async Task SaveRunReportAsync(G9CSyncRunReport report, int keep, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(report);
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            using var transaction = connection.BeginTransaction(deferred: false);
            Exec(connection, transaction, "INSERT OR REPLACE INTO g9_runs (run_id, started_utc, report_json) VALUES ($r, $s, $j)",
                ("$r", report.RunId.ToString("N")), ("$s", ToUnixMs(report.StartedUtc)), ("$j", JsonSerializer.Serialize(report, G9SyncClientJsonContext.Default.G9CSyncRunReport)));
            Exec(connection, transaction, "DELETE FROM g9_runs WHERE run_id NOT IN (SELECT run_id FROM g9_runs ORDER BY started_utc DESC LIMIT $k)",
                ("$k", Math.Max(1, keep)));
            transaction.Commit();
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<IReadOnlyList<G9CSyncRunReport>> GetRecentRunReportsAsync(int count, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var reports = new List<G9CSyncRunReport>();
        using var command = Command(connection, null, "SELECT report_json FROM g9_runs ORDER BY started_utc DESC LIMIT $c");
        command.Parameters.AddWithValue("$c", Math.Max(1, count));
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var report = JsonSerializer.Deserialize(reader.GetString(0), G9SyncClientJsonContext.Default.G9CSyncRunReport);
            if (report is not null) reports.Add(report);
        }

        return reports;
    }

    public async Task<IReadOnlyDictionary<string, double>> GetPhaseStatisticsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var statistics = new Dictionary<string, double>(StringComparer.Ordinal);
        using var command = Command(connection, null, "SELECT key, value FROM g9_stats");
        using var reader = command.ExecuteReader();
        while (reader.Read()) statistics[reader.GetString(0)] = reader.GetDouble(1);
        return statistics;
    }

    public async Task RecordPhaseStatisticsAsync(IReadOnlyDictionary<string, double> samples, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(samples);
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            using var transaction = connection.BeginTransaction(deferred: false);
            foreach (var (key, value) in samples)
            {
                if (double.IsNaN(value) || double.IsInfinity(value) || value < 0) continue;
                Exec(connection, transaction,
                    "INSERT INTO g9_stats (key, value, samples) VALUES ($k, $v, 1) ON CONFLICT(key) DO UPDATE SET value = value * 0.7 + excluded.value * 0.3, samples = samples + 1",
                    ("$k", key), ("$v", value));
            }

            transaction.Commit();
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<int> PurgeDeletedFeedAsync(int keep, CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);

            // Every read here is served by g9_rows_deleted (local_seq) WHERE deleted = 1 - a partial index only tombstones touch.
            // Before it existed this was a full scan plus a sort for the threshold and a second full scan for the DELETE, under the
            // write lock, after EVERY run that applied a row (ADR-0058).
            if (Scalar(connection, null, "SELECT local_seq FROM g9_rows WHERE deleted = 1 ORDER BY local_seq DESC LIMIT 1 OFFSET $k", ("$k", Math.Max(0, keep)))
                is not long threshold)
            {
                return 0;
            }

            using var transaction = connection.BeginTransaction(deferred: false);

            // The floor is the highest sequence this store has ever dropped from the feed (ADR-0059). It moves in the same
            // transaction as the purge, so a consumer can never read a floor that is behind what was actually removed.
            if (Scalar(connection, transaction, "SELECT max(local_seq) FROM g9_rows WHERE deleted = 1 AND dirty = 0 AND local_seq < $x", ("$x", threshold)) is not long purgedUpTo)
            {
                return 0;
            }

            // An accepted local delete leaves its row in the lists that held it, as it leaves its bits: both go with the metadata (ADR-0113).
            foreach (var list in new[] { "g9_members", "g9_ephemeral_rows" })
            {
                if (Scalar(connection, transaction, $"SELECT 1 FROM {list} LIMIT 1") is null) continue;
                Exec(connection, transaction, $"DELETE FROM {list} WHERE (tid, pk) IN (SELECT tid, pk FROM g9_rows WHERE deleted = 1 AND dirty = 0 AND local_seq < $x)", ("$x", threshold));
            }

            var purged = Exec(connection, transaction, "DELETE FROM g9_rows WHERE deleted = 1 AND dirty = 0 AND local_seq < $x", ("$x", threshold));
            Exec(connection, transaction,
                "INSERT INTO g9_meta (key, value) VALUES ('feed_floor_seq', $f) ON CONFLICT(key) DO UPDATE SET value = excluded.value " +
                "WHERE CAST(value AS INTEGER) < CAST(excluded.value AS INTEGER)",
                ("$f", Invariant(purgedUpTo)));
            transaction.Commit();
            return purged;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<long> GetChangeFeedFloorAsync(CancellationToken cancellationToken)
    {
        EnsureInitialized();
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return Scalar(connection, null, "SELECT value FROM g9_meta WHERE key = 'feed_floor_seq'") is string text
               && long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var floor)
            ? floor
            : 0;
    }

    internal static string Invariant(long value) => value.ToString(CultureInfo.InvariantCulture);
}
