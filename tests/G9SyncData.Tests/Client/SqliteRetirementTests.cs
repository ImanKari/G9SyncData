using G9SyncData.Client.Model;
using G9SyncData.Client.Sqlite;
using G9SyncData.Client.Sqlite.Internal;
using G9SyncData.Client.Storage;
using G9SyncData.Protocol;
using G9SyncData.Protocol.RowBatch;
using Microsoft.Extensions.Logging;
using AppConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace G9SyncData.Tests.Client;

/// <summary>
///     Retiring what the device store keeps for a table and subscriptions the model no longer has (ADR-0088). The database is prepared the
///     way a device reaches it: an app version synced Reading, the next one's model leaves it out.
/// </summary>
public sealed class SqliteRetirementTests : IAsyncLifetime
{
    private static readonly G9CSyncClientModel Current = new G9CSyncClientModelBuilder()
        .Table("farm.Pot", "Pot", t => t
            .Key("Id")
            .Column("Code", G9ESyncColumnType.String, nullable: false)
            .Column("Status", G9ESyncColumnType.Int32, nullable: false)
            .Column("Note", G9ESyncColumnType.String))
        .Build();

    private static readonly G9CSyncClientModel Previous = new G9CSyncClientModelBuilder()
        .Table("farm.Pot", "Pot", t => t
            .Key("Id")
            .Column("Code", G9ESyncColumnType.String, nullable: false)
            .Column("Status", G9ESyncColumnType.Int32, nullable: false)
            .Column("Note", G9ESyncColumnType.String))
        .Table("farm.Reading", "Reading", t => t
            .Key("Id")
            .Column("Value", G9ESyncColumnType.Int32, nullable: false))
        .Build();

    private readonly string _path = Path.Combine(Path.GetTempPath(), "g9sync-tests", Guid.NewGuid().ToString("N") + ".db");
    private readonly List<int> _events = [];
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
    public async Task A_dry_run_reports_the_table_and_the_triggers_it_would_free_and_changes_nothing()
    {
        await PrepareAsync(dirtyReading: false);
        var store = await OpenAsync(Current);
        var schema = await NamesAsync("SELECT type || ':' || name FROM sqlite_master ORDER BY 1");
        var foreign = await store.GetForeignTriggersAsync();
        Assert.Equal(6, foreign.Count);   // capture + command triggers of Reading: the slow path today
        _events.Clear();

        var result = await store.RetireOutsideModelAsync();

        var table = Assert.Single(result.Tables);
        Assert.False(result.Applied);
        Assert.Equal(G9ESqliteRetirementOutcome.WouldRetire, table.Outcome);
        Assert.Equal("Reading", table.LocalName);
        Assert.Equal(3, table.TrackedRows);
        Assert.Equal(foreign.Order(StringComparer.Ordinal), table.Triggers.Order(StringComparer.Ordinal));
        Assert.Equal(foreign, result.ForeignTriggersBefore);
        Assert.Empty(result.ForeignTriggersAfter);
        Assert.Contains(20128, _events);
        Assert.DoesNotContain(20125, _events);
        Assert.Equal(schema, await NamesAsync("SELECT type || ':' || name FROM sqlite_master ORDER BY 1"));
        Assert.Equal(5L, await ScalarAsync("SELECT count(*) FROM g9_rows"));
        Assert.Equal(2L, await ScalarAsync("SELECT count(*) FROM g9_tables"));
    }

    [Fact]
    public async Task Applied_it_removes_the_records_and_triggers_keeps_the_rows_and_restores_the_fast_path()
    {
        await PrepareAsync(dirtyReading: false);
        var store = await OpenAsync(Current);
        var hello = Hello();
        await store.SaveHelloAsync(hello, CancellationToken.None);
        await ApplyPotAsync(store, hello, "0a000000-0000-4000-8000-000000000000");
        Assert.Contains(20110, _events);   // before: Reading's leftover triggers are foreign, downloads take the slow path

        var result = await store.RetireOutsideModelAsync(new G9CSqliteRetirementOptions { Apply = true });

        var table = Assert.Single(result.Tables);
        Assert.Equal(G9ESqliteRetirementOutcome.Retired, table.Outcome);
        Assert.False(table.LocalTableDropped);
        Assert.Empty(result.ForeignTriggersAfter);
        Assert.Empty(await store.GetForeignTriggersAsync());
        Assert.Contains(20125, _events);
        Assert.Equal(0L, await ScalarAsync("SELECT count(*) FROM g9_tables WHERE local_name = 'Reading'"));
        Assert.Equal(0L, await ScalarAsync("SELECT count(*) FROM sqlite_master WHERE type = 'trigger' AND name LIKE 'g9\\_Reading\\_%' ESCAPE '\\'"));
        foreach (var tidTable in SqliteSql.TidTables)
        {
            Assert.Equal(0L, await ScalarAsync($"SELECT count(*) FROM {tidTable} WHERE tid = {table.Tid}"));
        }

        // The local table and its rows stay, and the app writes to it freely; the model's table keeps its capture.
        Assert.Equal(3L, await ScalarAsync("SELECT count(*) FROM Reading"));
        await ExecAsync("INSERT INTO Reading (Id, Value) VALUES ('r9', 9)");
        Assert.Equal(0L, await ScalarAsync($"SELECT count(*) FROM g9_rows WHERE tid = {table.Tid}"));
        await ExecAsync("UPDATE Pot SET Note = 'edited' WHERE Id = 'p1'");
        Assert.Equal(1L, await ScalarAsync("SELECT dirty FROM g9_rows WHERE pk = 'p1'"));

        // After: a fresh store applies downloads on the fast path; running again does nothing.
        await store.DisposeAsync();
        _events.Clear();
        store = await OpenAsync(Current);
        await ApplyPotAsync(store, hello, "0b000000-0000-4000-8000-000000000000");
        Assert.DoesNotContain(20110, _events);
        var again = await store.RetireOutsideModelAsync(new G9CSqliteRetirementOptions { Apply = true });
        Assert.Empty(again.Tables);
        Assert.Empty(again.Subscriptions);
    }

    [Fact]
    public async Task A_table_with_pending_changes_is_kept_whole()
    {
        await PrepareAsync(dirtyReading: true);
        var store = await OpenAsync(Current);
        var schema = await NamesAsync("SELECT type || ':' || name FROM sqlite_master ORDER BY 1");

        var result = await store.RetireOutsideModelAsync(new G9CSqliteRetirementOptions { Apply = true, DropLocalTables = true });

        var table = Assert.Single(result.Tables);
        Assert.Equal(G9ESqliteRetirementOutcome.KeptPendingChanges, table.Outcome);
        Assert.Equal(1, table.DirtyRows);
        Assert.Contains(20126, _events);
        Assert.Equal(schema, await NamesAsync("SELECT type || ':' || name FROM sqlite_master ORDER BY 1"));
        Assert.Equal(3L, await ScalarAsync("SELECT count(*) FROM g9_rows WHERE tid = " + table.Tid));
        Assert.Equal(result.ForeignTriggersBefore, result.ForeignTriggersAfter);
    }

    [Fact]
    public async Task DropLocalTables_drops_the_local_table_too()
    {
        await PrepareAsync(dirtyReading: false);
        var store = await OpenAsync(Current);

        var table = Assert.Single((await store.RetireOutsideModelAsync(new G9CSqliteRetirementOptions { Apply = true, DropLocalTables = true })).Tables);

        Assert.True(table.LocalTableDropped);
        Assert.Equal(0L, await ScalarAsync("SELECT count(*) FROM sqlite_master WHERE name = 'Reading'"));
        Assert.Equal(2L, await ScalarAsync("SELECT count(*) FROM Pot"));
    }

    [Fact]
    public async Task Only_a_subscription_the_server_answered_unknown_and_no_longer_defines_is_removed_and_its_rows_stay()
    {
        await PrepareAsync(dirtyReading: false);
        var store = await OpenAsync(Current);
        await store.SaveHelloAsync(Hello(), CancellationToken.None);   // defines "pots" only: "other-pots" is forbidden, not unknown
        var stale = await store.EnsureSubscriptionAsync("site-readings", new G9CSyncParameters(), false, null, false, CancellationToken.None);
        var forbidden = await store.EnsureSubscriptionAsync("other-pots", new G9CSyncParameters(), false, null, false, CancellationToken.None);
        var pots = await store.EnsureSubscriptionAsync("pots", new G9CSyncParameters(), false, null, false, CancellationToken.None);
        await store.UpdateSubscriptionAsync(stale.Key, new G9CSubscriptionUpdate { State = G9ESubscriptionState.Failed, ErrorCode = G9SyncErrorCodes.UnknownSubscription }, CancellationToken.None);
        await store.UpdateSubscriptionAsync(forbidden.Key, new G9CSubscriptionUpdate { State = G9ESubscriptionState.Failed, ErrorCode = G9SyncErrorCodes.SubscriptionForbidden }, CancellationToken.None);
        await store.UpdateSubscriptionAsync(pots.Key, new G9CSubscriptionUpdate { State = G9ESubscriptionState.Failed, ErrorCode = G9SyncErrorCodes.UnknownSubscription }, CancellationToken.None);
        await ExecAsync($"UPDATE g9_rows SET subs = subs | {1L << stale.Slot} WHERE pk = 'p1'");

        var dryRun = await store.RetireOutsideModelAsync(new G9CSqliteRetirementOptions { Tables = [] });
        Assert.Equal(G9ESqliteRetirementOutcome.WouldRetire, Assert.Single(dryRun.Subscriptions).Outcome);
        Assert.Equal(3, (await store.GetSubscriptionsAsync(CancellationToken.None)).Count);

        var result = await store.RetireOutsideModelAsync(new G9CSqliteRetirementOptions { Apply = true, Tables = [] });

        var removed = Assert.Single(result.Subscriptions);
        Assert.Equal(stale.Key, removed.Key);
        Assert.Equal(G9ESqliteRetirementOutcome.Retired, removed.Outcome);
        Assert.Contains(20127, _events);
        Assert.Equal(new[] { "other-pots", "pots" }, (await store.GetSubscriptionsAsync(CancellationToken.None)).Select(s => s.Name).Order(StringComparer.Ordinal));
        Assert.Equal(2L, await ScalarAsync("SELECT count(*) FROM Pot"));   // Keep: the rows it held are still there
        Assert.Empty(result.Tables);   // Tables = []: no table considered
    }

    [Fact]
    public async Task The_list_of_metadata_tables_per_table_id_is_complete()
    {
        await PrepareAsync(dirtyReading: false);
        await OpenAsync(Current);

        var withTid = await NamesAsync(
            "SELECT m.name FROM sqlite_master AS m WHERE m.type = 'table' AND m.name LIKE 'g9\\_%' ESCAPE '\\' " +
            "AND m.name <> 'g9_tables' AND EXISTS (SELECT 1 FROM pragma_table_info(m.name) AS p WHERE p.name = 'tid') ORDER BY m.name");

        Assert.Equal(withTid, SqliteSql.TidTables.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_table_the_model_gains_again_gets_a_new_id_and_adopts_its_rows()
    {
        await PrepareAsync(dirtyReading: false);
        var store = await OpenAsync(Current);
        var old = Assert.Single((await store.RetireOutsideModelAsync(new G9CSqliteRetirementOptions { Apply = true })).Tables);
        await store.DisposeAsync();

        store = await OpenAsync(Previous);

        var tid = (long)(await ScalarAsync("SELECT tid FROM g9_tables WHERE local_name = 'Reading'"))!;
        Assert.True(tid > old.Tid);
        Assert.Equal(3L, await ScalarAsync($"SELECT count(*) FROM g9_rows WHERE tid = {tid} AND dirty = 0"));
        Assert.Empty(await store.GetForeignTriggersAsync());
    }

    // ================================================================ helpers

    /// <summary>The previous app version synced Pot and Reading: rows downloaded (clean), optionally one Reading edited offline.</summary>
    private async Task PrepareAsync(bool dirtyReading)
    {
        var store = await OpenAsync(Previous);
        await ExecAsync("INSERT INTO Pot (Id, Code, Status) VALUES ('p1', 'P1', 0), ('p2', 'P2', 0)");
        await ExecAsync("INSERT INTO Reading (Id, Value) VALUES ('r1', 1), ('r2', 2), ('r3', 3)");
        await ExecAsync("UPDATE g9_rows SET dirty = 0, dirty_mask = 0, server_ver = 1");
        if (dirtyReading) await ExecAsync("UPDATE Reading SET Value = 10 WHERE Id = 'r1'");
        await store.DisposeAsync();
        _store = null;
        _events.Clear();
    }

    private async Task<G9CSqliteSyncStore> OpenAsync(G9CSyncClientModel model)
    {
        using (var helper = new AppConnection("Data Source=" + _path)) AppConnection.ClearPool(helper);
        _store = new G9CSqliteSyncStore(new G9CSqliteSyncStoreOptions { DatabasePath = _path }, new RecordingLogger(_events));
        await _store.InitializeAsync(model, CancellationToken.None);
        return _store;
    }

    private static async Task ApplyPotAsync(G9CSqliteSyncStore store, G9DtHelloResult hello, string key)
    {
        using var writer = new G9CRowBatchWriter();
        writer.BeginSection(G9ERowBatchOp.Upsert, 1, G9ESyncColumnType.Guid, [G9ESyncColumnType.String, G9ESyncColumnType.String, G9ESyncColumnType.Int32]);
        writer.BeginRow(Guid.Parse(key), 3);
        writer.WriteString("downloaded");
        writer.WriteString("D");
        writer.WriteInt32(2);
        writer.EndRow();
        writer.EndSection();
        var subscription = await store.EnsureSubscriptionAsync("pots", new G9CSyncParameters(), false, null, false, CancellationToken.None);
        await store.ApplyReconcileAsync(subscription.Key, hello.Tables[0], [writer.ToFrame()], [], [], G9EMoveOutPolicy.Delete, CancellationToken.None);
    }

    private static G9DtHelloResult Hello() => new()
    {
        Epoch = Guid.NewGuid(),
        ServerTimeUtc = DateTime.UtcNow,
        Definitions = [new G9DtSubscriptionDefinition { Name = "pots" }],
        Tables =
        [
            new G9DtNegotiatedTable
            {
                TableId = 1, Name = "farm.Pot", KeyColumn = "Id", KeyType = G9ESyncColumnType.Guid, Direction = G9ESyncDirection.Bidirectional,
                Columns =
                [
                    new G9DtColumnModel { Name = "Note", Type = G9ESyncColumnType.String, Nullable = true },
                    new G9DtColumnModel { Name = "Code", Type = G9ESyncColumnType.String },
                    new G9DtColumnModel { Name = "Status", Type = G9ESyncColumnType.Int32 }
                ]
            }
        ]
    };

    private async Task ExecAsync(string sql)
    {
        await using var connection = new AppConnection("Data Source=" + _path);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private async Task<object?> ScalarAsync(string sql)
    {
        await using var connection = new AppConnection("Data Source=" + _path);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync();
    }

    private async Task<List<string>> NamesAsync(string sql)
    {
        await using var connection = new AppConnection("Data Source=" + _path);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync();
        var names = new List<string>();
        while (await reader.ReadAsync()) names.Add(reader.GetString(0));
        return names;
    }

    private sealed class RecordingLogger(List<int> events) : ILogger<G9CSqliteSyncStore>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (events) events.Add(eventId.Id);
        }
    }
}
