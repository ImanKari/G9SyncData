using System.Data;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using G9SyncData.Protocol;
using G9SyncData.Protocol.RowBatch;
using G9SyncData.Server.Model;
using G9SyncData.Server.PostgreSql.Internal;
using G9SyncData.Server.Storage;
using Npgsql;
using NpgsqlTypes;

namespace G9SyncData.Server.PostgreSql;

/// <summary>
///     Reconciliation (D-07). Runs in one REPEATABLE READ transaction so the digests, the key listings and the returned
///     snapshot all describe the same state. The hash is defined in <see cref="G9CSyncDigest" /> and reproduced here in SQL.
/// </summary>
public sealed partial class G9CPostgresSyncStore
{
    public async IAsyncEnumerable<G9CStoreReconcileItem> ReconcileAsync(G9CStoreReconcileRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        EnsureInitialized();
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken).ConfigureAwait(false);
        var snapshot = await ScalarAsync<string>(connection, transaction, "SELECT pg_current_snapshot()::text", cancellationToken).ConfigureAwait(false);

        // Phase 1: every table's digest, so a hand-over is decided on the whole subscription before a single key is listed (ADR-0083).
        var mismatched = new List<G9DtTableBuckets>();
        await using var held = new HeldDigestEntries(DigestCache);
        var differing = new List<(int Index, PgTable Table, PgScope Scope, G9SyncData.Server.Caching.G9CDigestCacheEntry? Entry, List<int> Buckets)>();
        var serverDigests = new List<G9CStoreTableDigest>();
        var cached = new StrongBox<int>(0);
        var sources = new List<string>(request.Tables.Count);
        for (var index = 0; index < request.Tables.Count; index++)
        {
            var item = request.Tables[index];
            var table = Get(item.Table);
            var scope = await ResolveScopeAsync(item.Include, request.Subscription, cancellationToken).ConfigureAwait(false);

            // The digest cache (ADR-0024) answers only with an entry proven exact at this snapshot; otherwise the database does.
            var entry = await GetExactDigestEntryAsync(connection, transaction, table, request, item, scope, snapshot, cached, sources, cancellationToken).ConfigureAwait(false);
            if (entry is not null) held.Add(entry);
            var digest = entry is not null
                ? DigestFromEntry(entry, item.Digest)
                : await ReadServerDigestAsync(connection, transaction, table, request.Subscription, item, scope, cancellationToken).ConfigureAwait(false);
            var buckets = MismatchedBuckets(digest, item.Digest);
            if (buckets.Count == 0)
            {
                // Nothing to list from it: other devices may use it while this reconciliation reads its next tables.
                if (entry is not null) held.Return(entry);
                continue;
            }

            mismatched.Add(new G9DtTableBuckets { TableId = table.TableId, Buckets = buckets });
            differing.Add((index, table, scope, entry, buckets));
            serverDigests.Add(digest);
        }

        var digestMs = (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var handedOver = differing.Count > 0 && request.HandOver?.Invoke(serverDigests) == true;

        if (handedOver) held.ReturnAll();

        // Phase 2: the keys of the mismatched buckets - none when the difference went to a snapshot.
        foreach (var (index, table, scope, entry, buckets) in differing)
        {
            if (handedOver) break;
            var item = request.Tables[index];
            if (entry is not null)
            {
                foreach (var (frame, rows) in KeyVersionPagesFromEntry(table, entry, buckets, request.PageRows, request.FrameVersion))
                {
                    yield return new G9CStoreReconcileItem { Frame = frame, RowCount = rows };
                }

                held.Return(entry);
                continue;
            }

            // Keys are materialised only when something differs: a device in step (the common case) pays for the digests alone.
            var keyTable = UsesKeyTable(scope)
                ? await MaterializeReconcileKeysAsync(connection, transaction, table, request.Subscription, scope, index, cancellationToken).ConfigureAwait(false)
                : null;

            string? after = null;
            while (true)
            {
                var (frame, rows, keysRead, lastKey) = await ReadKeyVersionsPageAsync(connection, transaction, table, request, item, scope, keyTable, buckets,
                        after, cancellationToken)
                    .ConfigureAwait(false);
                if (rows > 0) yield return new G9CStoreReconcileItem { Frame = frame, RowCount = rows };
                if (keysRead < request.PageRows) break;
                after = lastKey;
            }
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        yield return new G9CStoreReconcileItem
        {
            IsFinal = true, Snapshot = snapshot, Mismatched = mismatched, HandedOver = handedOver, DigestMilliseconds = digestMs, CachedTables = cached.Value,
            DigestSources = string.Join(", ", sources)
        };
    }

    /// <summary>
    ///     The digest entries this reconciliation holds, given back to the cache as soon as it is done with each - and all of them when it
    ///     ends in any way (1.6.0, ADR-0102). A device that goes away disposes the stream or cancels the next query: until 1.5.46 every
    ///     digest it had paid for (32 s for a large farm) went with it, and its retry began at zero. An entry needs no commit to be exact:
    ///     the transaction is REPEATABLE READ and only reads, so what it read is the committed state at its snapshot.
    /// </summary>
    private sealed class HeldDigestEntries(G9SyncData.Server.Caching.IG9DigestCache cache) : IAsyncDisposable
    {
        private readonly List<G9SyncData.Server.Caching.G9CDigestCacheEntry> _entries = [];

        public void Add(G9SyncData.Server.Caching.G9CDigestCacheEntry entry) => _entries.Add(entry);

        /// <summary>The caller must not read the entry after this: another reconciliation may bring it forward.</summary>
        public void Return(G9SyncData.Server.Caching.G9CDigestCacheEntry entry)
        {
            if (_entries.Remove(entry)) cache.CheckIn(entry);
        }

        public void ReturnAll()
        {
            foreach (var entry in _entries) cache.CheckIn(entry);
            _entries.Clear();
        }

        public ValueTask DisposeAsync()
        {
            ReturnAll();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    ///     A provider scope's keys, materialised once in this reconciliation's own transaction (so they describe exactly its
    ///     snapshot) and dropped at commit. Digests and key pages then join it by primary key: without it every key page
    ///     re-evaluates the provider's query (ADR-0030).
    /// </summary>
    private async Task<string> MaterializeReconcileKeysAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, PgTable table,
        G9CResolvedSubscription subscription, PgScope scope, int index, CancellationToken ct)
    {
        var name = "g9_rk_" + index.ToString(CultureInfo.InvariantCulture);
        await using (var command = Command(connection, transaction,
                         $"CREATE TEMP TABLE {name} (key {table.KeyStagingType} PRIMARY KEY) ON COMMIT DROP; " +
                         $"INSERT INTO {name} (key) SELECT DISTINCT g9s.g9k FROM ({ScopeKeysSql(table, scope, subscription.Definition, "p_")}) AS g9s(g9k) " +
                         $"WHERE g9s.g9k IS NOT NULL; ANALYZE {name}"))
        {
            BindSubscription(command.Parameters, subscription, "p_");
            BindScopeParameters(command.Parameters, scope, "p_");
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        return name;
    }

    private static List<int> MismatchedBuckets(G9CStoreTableDigest server, G9DtTableDigest device)
    {
        var mismatched = new List<int>();
        for (var bucket = 0; bucket < G9CSyncDigest.BucketCount; bucket++)
        {
            if (server.Counts[bucket] != device.Counts[bucket] || server.Digests[bucket] != device.Digests[bucket]) mismatched.Add(bucket);
        }

        return mismatched;
    }

    /// <summary>The buckets the device sampled, when it sent a well-formed sample (256 cells each); otherwise none (ADR-0083).</summary>
    private static int[] SampleOf(G9DtTableDigest device)
    {
        var buckets = device.SampleBuckets;
        if (buckets is not { Count: > 0 } || buckets.Count > 16 || buckets.Any(b => b is < 0 or >= G9CSyncDigest.BucketCount)) return [];
        if (buckets.Distinct().Count() != buckets.Count) return [];
        var cells = buckets.Count * G9CSyncDigest.BucketCount;
        return device.SampleCounts?.Length == cells && device.SampleDigests?.Length == cells ? buckets.ToArray() : [];
    }

    /// <summary>The server's digest from an exact cache entry; the sampled cells are hashed from its keys (ADR-0083).</summary>
    private static G9CStoreTableDigest DigestFromEntry(G9SyncData.Server.Caching.G9CDigestCacheEntry entry, G9DtTableDigest device)
    {
        var sample = SampleOf(device);
        var counts = new int[sample.Length * G9CSyncDigest.BucketCount];
        var digests = new long[counts.Length];
        if (sample.Length > 0)
        {
            var position = SamplePositions(sample);
            foreach (var (key, version) in entry.Keys.Enumerate())
            {
                var both = G9CSyncDigest.GetBucketAndCell(key);
                var at = position[both >> 8];
                if (at < 0) continue;
                var cell = at * G9CSyncDigest.BucketCount + (both & 0xFF);
                counts[cell]++;
                digests[cell] ^= G9CSyncDigest.GetRowHash(key, version);
            }
        }

        return new G9CStoreTableDigest
        {
            TableId = device.TableId, Counts = entry.Counts.ToArray(), Digests = entry.Digests.ToArray(), SampleCounts = counts, SampleDigests = digests
        };
    }

    private static int[] SamplePositions(int[] sample)
    {
        var position = new int[G9CSyncDigest.BucketCount];
        Array.Fill(position, -1);
        for (var i = 0; i < sample.Length; i++) position[sample[i]] = i;
        return position;
    }

    /// <summary>
    ///     The server's bucket digests of one table - and the cells of the buckets the device sampled - in ONE pass over the scope
    ///     (ADR-0083).
    /// </summary>
    private async Task<G9CStoreTableDigest> ReadServerDigestAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, PgTable table,
        G9CResolvedSubscription subscription, G9CStoreReconcileTable item, PgScope scope, CancellationToken ct)
    {
        var definition = subscription.Definition;
        var keyText = PgTypes.KeyText(table.Model.KeyType, "t." + table.Key.Quoted);
        var when = item.Include.WhenSql is null ? "true" : Bind(item.Include.WhenSql, "t", definition);
        var sample = SampleOf(item.Digest);
        var position = SamplePositions(sample);
        var counts = new int[G9CSyncDigest.BucketCount];
        var digests = new long[G9CSyncDigest.BucketCount];
        var sampleCounts = new int[sample.Length * G9CSyncDigest.BucketCount];
        var sampleDigests = new long[sampleCounts.Length];

        // One pass over the scope, so the planner should see the scope as a plain condition: in a WHERE clause NULL already
        // rejects a row, and coalesce would hide an EXISTS from the join planner (ADR-0030). The v1 shape is kept for scopes
        // that do not use key tables.
        var predicate = UsesKeyTable(scope)
            ? $"({BindScope(scope, "t", definition, "p_")}) AND ({when})"
            : $"coalesce(({BindScope(scope, "t", definition, "p_")}), false) AND coalesce(({when}), false)";
        var source = $"FROM {table.BaseName} AS t LEFT JOIN {table.TrackingName} AS k ON k.{table.Key.Quoted} = t.{table.Key.Quoted} WHERE {predicate}";
        var sql = sample.Length == 0
            ? $"SELECT get_byte(decode(md5({keyText}), 'hex'), 0) AS bucket, -1, count(*)::int, bit_xor({RowHashSql(table, item.ComputedColumns)}) " +
              source + " GROUP BY 1"
            : "SELECT get_byte(g9m, 0), CASE WHEN get_byte(g9m, 0) = ANY(@g9_sample) THEN get_byte(g9m, 1) ELSE -1 END, count(*)::int, bit_xor(g9h) " +
              $"FROM (SELECT decode(md5({keyText}), 'hex') AS g9m, {RowHashSql(table, item.ComputedColumns)} AS g9h {source}) AS g9d GROUP BY 1, 2";
        await using (var command = Command(connection, transaction, sql))
        {
            BindSubscription(command.Parameters, subscription, "p_");
            BindScopeParameters(command.Parameters, scope, "p_");
            if (sample.Length > 0) command.Parameters.Add(P("g9_sample", NpgsqlDbType.Array | NpgsqlDbType.Integer, sample));
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var bucket = reader.GetInt32(0);
                var cell = reader.GetInt32(1);
                var count = reader.GetInt32(2);
                var digest = reader.GetInt64(3);
                counts[bucket] += count;
                digests[bucket] ^= digest;
                if (cell < 0 || position[bucket] < 0) continue;
                var at = position[bucket] * G9CSyncDigest.BucketCount + cell;
                sampleCounts[at] = count;
                sampleDigests[at] = digest;
            }
        }

        return new G9CStoreTableDigest
        {
            TableId = table.TableId, Counts = counts, Digests = digests, SampleCounts = sampleCounts, SampleDigests = sampleDigests
        };
    }

    private async Task<(byte[]? Frame, int Rows, int KeysRead, string? LastKey)> ReadKeyVersionsPageAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        PgTable table, G9CStoreReconcileRequest request, G9CStoreReconcileTable item, PgScope scope, string? keyTable, List<int> buckets, string? after,
        CancellationToken ct)
    {
        var definition = request.Subscription.Definition;
        var key = table.Key.Quoted;
        var keyText = PgTypes.KeyText(table.Model.KeyType, "t." + key);
        var when = item.Include.WhenSql is null ? "true" : Bind(item.Include.WhenSql, "t", definition);
        var sql = new StringBuilder();
        if (keyTable is null)
        {
            sql.Append($"SELECT {keyText}, true, coalesce(k.ver, 0), {RowHashSql(table, item.ComputedColumns)} ")
                .Append($"FROM {table.BaseName} AS t LEFT JOIN {table.TrackingName} AS k ON k.{key} = t.{key} ")
                .Append(after is null ? string.Empty : $"AND k.{key} > @g9_after ")   // bounds the merge join's tracking scan (LES-0037)
                .Append($"WHERE coalesce(({BindScope(scope, "t", definition, "p_")}), false) AND coalesce(({when}), false) ")
                .Append($"AND get_byte(decode(md5({keyText}), 'hex'), 0) = ANY(@g9_buckets)");
            if (after is not null) sql.Append($" AND t.{key} > @g9_after");
            sql.Append($" ORDER BY t.{key} LIMIT @g9_limit");
        }
        else
        {
            // The page's keys are chosen first from the key table's primary key, then joined: bounded by the page size (ADR-0030).
            var innerKeyText = PgTypes.KeyText(table.Model.KeyType, "key");
            sql.Append($"SELECT {PgTypes.KeyText(table.Model.KeyType, "r.key")}, (t.{key} IS NOT NULL AND coalesce(({when}), false)), ")
                .Append($"coalesce(k.ver, 0), {RowHashSql(table, item.ComputedColumns)} ")
                .Append($"FROM (SELECT key FROM {keyTable} WHERE get_byte(decode(md5({innerKeyText}), 'hex'), 0) = ANY(@g9_buckets)")
                .Append(after is null ? string.Empty : " AND key > @g9_after")
                .Append(" ORDER BY key LIMIT @g9_limit) AS r ")
                .Append($"LEFT JOIN {table.BaseName} AS t ON t.{key} = r.key ")
                .Append($"LEFT JOIN {table.TrackingName} AS k ON k.{key} = t.{key} ")
                .Append("ORDER BY r.key");
        }

        await using var command = Command(connection, transaction, sql.ToString());
        BindSubscription(command.Parameters, request.Subscription, "p_");
        if (keyTable is null) BindScopeParameters(command.Parameters, scope, "p_");
        command.Parameters.Add(P("g9_buckets", NpgsqlDbType.Array | NpgsqlDbType.Integer, buckets.ToArray()));
        command.Parameters.Add(P("g9_limit", NpgsqlDbType.Integer, request.PageRows));
        if (after is not null) command.Parameters.Add(KeyParameter("g9_after", table, after));

        using var writer = new G9CRowBatchWriter();
        var rows = 0;
        var keysRead = 0;
        string? lastKey = null;
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                keysRead++;
                lastKey = reader.GetString(0);
                if (!reader.GetBoolean(1)) continue;
                if (rows++ == 0) writer.BeginSection(G9ERowBatchOp.KeyVersions, table.TableId, table.Model.KeyType, []);
                writer.AddKeyVersion(lastKey, reader.GetInt64(2), reader.GetInt64(3));
            }
        }

        if (rows == 0) return (null, 0, keysRead, lastKey);
        writer.EndSection();
        return (writer.ToFrame(version: request.FrameVersion), rows, keysRead, lastKey);
    }

    /// <summary><c>('x' || left(md5(key || ':' || ver [|| ':' || computed…]), 16))::bit(64)::bigint</c> — see <see cref="G9CSyncDigest" />.</summary>
    private static string RowHashSql(PgTable table, IReadOnlyList<G9CSyncServerColumn> computedColumns)
    {
        var input = new StringBuilder(PgTypes.KeyText(table.Model.KeyType, "t." + table.Key.Quoted)).Append(" || ':' || coalesce(k.ver, 0)::text");
        foreach (var column in computedColumns)
        {
            input.Append(" || ':' || coalesce(").Append(PgTypes.CanonicalText(column.Type, ReadExpression(table, column, "t"))).Append(", '')");
        }

        return $"('x' || left(md5({input}), 16))::bit(64)::bigint";
    }
}
