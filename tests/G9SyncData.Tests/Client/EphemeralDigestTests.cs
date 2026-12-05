using G9SyncData.Client.Model;
using G9SyncData.Client.Sqlite;
using G9SyncData.Client.Sqlite.Internal;
using G9SyncData.Protocol;
using AppConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace G9SyncData.Tests.Client;

/// <summary>
///     1.5.31 (ADR-0089): an ephemeral subscription's rows are read FROM its membership list. A site of 1,700 rows in a farm table of
///     120,000 made every digest query scan the table and probe the list per row (700-830 ms a query on a mid-range Android phone). The
///     TypeScript twin: test/ephemeralDigest.test.ts.
/// </summary>
public sealed class EphemeralDigestTests : IAsyncLifetime
{
    private static readonly G9CSyncClientModel Model = new G9CSyncClientModelBuilder()
        .Table("farm.Tree", "Tree", t => t.Key("Id").Column("Code", G9ESyncColumnType.String))
        .Build();

    private static readonly G9DtNegotiatedTable Tree = new()
    {
        TableId = 1, Name = "farm.Tree", KeyColumn = "Id", KeyType = G9ESyncColumnType.String, Direction = G9ESyncDirection.Bidirectional,
        Columns = [new G9DtColumnModel { Name = "Code", Type = G9ESyncColumnType.String, Nullable = true }]
    };

    private readonly string _path = Path.Combine(Path.GetTempPath(), "g9sync-tests", Guid.NewGuid().ToString("N") + ".db");
    private G9CSqliteSyncStore? _store;

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_store is not null) await _store.DisposeAsync();
        using (var helper = new AppConnection("Data Source=" + _path)) AppConnection.ClearPool(helper);
        foreach (var file in new[] { _path, _path + "-wal", _path + "-shm" })
        {
            if (File.Exists(file)) File.Delete(file);
        }
    }

    [Fact]
    public async Task Digest_and_local_entries_are_exactly_its_member_rows_and_SQLite_looks_each_up_by_key()
    {
        _store = new G9CSqliteSyncStore(new G9CSqliteSyncStoreOptions { DatabasePath = _path });
        await _store.InitializeAsync(Model, CancellationToken.None);
        var site = await _store.EnsureSubscriptionAsync("site", new G9CSyncParameters().Set("site", "a"), true, TimeSpan.FromHours(1), false, CancellationToken.None);
        var other = await _store.EnsureSubscriptionAsync("site", new G9CSyncParameters().Set("site", "b"), true, TimeSpan.FromHours(1), false, CancellationToken.None);

        // 6,000 tracked rows; every 20th belongs to site a, every 7th to site b. One member of a is deleted and one is a local insert
        // (dirty 2): neither counts, exactly as before.
        await ExecAsync("WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < 5999) " +
                        "INSERT INTO g9_rows (tid, pk, server_ver, deleted, dirty) SELECT 1, 'tree-' || i, i + 1, i = 40, CASE WHEN i = 60 THEN 2 ELSE 0 END FROM n");
        await ExecAsync("WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 20 FROM n WHERE i < 5980) " +
                        "INSERT INTO g9_ephemeral_rows (sub_key, tid, pk) SELECT $k, 1, 'tree-' || i FROM n", ("$k", site.Key));
        await ExecAsync("WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 7 FROM n WHERE i < 5992) " +
                        "INSERT INTO g9_ephemeral_rows (sub_key, tid, pk) SELECT $k, 1, 'tree-' || i FROM n", ("$k", other.Key));

        var expected = new Dictionary<string, long>(StringComparer.Ordinal);
        for (var i = 0; i < 6000; i += 20)
        {
            if (i is not 40 and not 60) expected["tree-" + i] = i + 1;
        }

        var counts = new int[256];
        var digests = new long[256];
        foreach (var (key, version) in expected)
        {
            var bucket = G9CSyncDigest.GetBucket(key);
            counts[bucket]++;
            digests[bucket] ^= G9CSyncDigest.GetRowHash(key, version);
        }

        var digest = await _store.ComputeDigestAsync(site.Key, Tree, CancellationToken.None);
        Assert.Equal(counts, digest.Counts);
        Assert.Equal(digests, digest.Digests);

        var entries = await _store.ReadLocalEntriesAsync(site.Key, Tree, Enumerable.Range(0, 256).ToHashSet(), [], CancellationToken.None);
        Assert.Equal(expected.Keys.Order(StringComparer.Ordinal), entries.Select(e => e.Key).Order(StringComparer.Ordinal));
        Assert.All(entries, e => Assert.True(e.Member));

        var plan = string.Join(" | ", await QueryPlanAsync($"SELECT count(*) FROM g9_rows r WHERE r.tid = $tid AND {SqliteSql.EphemeralMember}", site.Key));
        Assert.Matches(@"SEARCH r USING PRIMARY KEY \(tid=\? AND pk=\?\)", plan);
        Assert.DoesNotContain("SCAN r", plan, StringComparison.Ordinal);
    }

    private async Task ExecAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new AppConnection("Data Source=" + _path);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<List<string>> QueryPlanAsync(string sql, string subscriptionKey)
    {
        await using var connection = new AppConnection("Data Source=" + _path);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "EXPLAIN QUERY PLAN " + sql;
        command.Parameters.AddWithValue("$tid", 1);
        command.Parameters.AddWithValue("$sub", subscriptionKey);
        var details = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) details.Add(reader.GetString(3));
        return details;
    }
}
