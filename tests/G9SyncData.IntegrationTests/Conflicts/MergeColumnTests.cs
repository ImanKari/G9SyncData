using System.Diagnostics;
using System.Text.Json.Nodes;
using G9SyncData.Client.Model;
using G9SyncData.Client.Transport;
using G9SyncData.IntegrationTests.Infrastructure;
using G9SyncData.Protocol;
using G9SyncData.Server.Model;
using Npgsql;
using static G9SyncData.IntegrationTests.Infrastructure.TestSchema;

namespace G9SyncData.IntegrationTests.Conflicts;

/// <summary>
///     ADR-0082: a declared merge of a JSON or array column. The office (a direct SQL write here, as the web app's EF write would be) and a
///     device change the same column of the same row in one interval; the device uploads its base, the server merges three-way in one
///     statement per column, the merged row is applied, validators see it, and the device receives it back - no conflict, no refusal.
/// </summary>
public sealed class MergeColumnTests(ITestOutputHelper output)
{
    private const string TaskSchema = """
        CREATE TABLE farm."Task" (
            "Id" uuid NOT NULL PRIMARY KEY,
            "Title" text NOT NULL,
            "Status" integer NOT NULL DEFAULT 0,
            "CheckList" jsonb NULL,
            "Assignees" uuid[] NULL,
            "Feature" jsonb NULL,
            "Views" text NULL);
        """;

    private static readonly G9CSyncClientModel ClientModel = new G9CSyncClientModelBuilder()
        .Table("farm.Site", "Site", t => t.Key("Id").Column("Name", G9ESyncColumnType.String, nullable: false).Column("IsActive", G9ESyncColumnType.Boolean, nullable: false))
        .Table("farm.Task", "Task", t => t
            .Key("Id")
            .Column("Title", G9ESyncColumnType.String, nullable: false)
            .Column("Status", G9ESyncColumnType.Int32, nullable: false)
            .Column("CheckList", G9ESyncColumnType.String)
            .Column("Assignees", G9ESyncColumnType.String)
            .Column("Feature", G9ESyncColumnType.String)
            .Column("Views", G9ESyncColumnType.String))
        .Build();

    private static void Model(G9CSyncModelBuilder model, G9EConflictPolicy policy = G9EConflictPolicy.ColumnMerge, bool merges = true) => model
        .Table("farm", "Site", t => t.Key("Id").Column("Name", G9ESyncColumnType.String, nullable: false).Column("IsActive", G9ESyncColumnType.Boolean, nullable: false))
        .Table("farm", "Task", t => t
            .Key("Id")
            .Column("Title", G9ESyncColumnType.String, nullable: false)
            .Column("Status", G9ESyncColumnType.Int32, nullable: false)
            .Column("CheckList", G9ESyncColumnType.String, configure: c => { if (merges) c.Merge(G9CSyncMerge.ListByKey("Id", "Title")); })
            .Column("Assignees", G9ESyncColumnType.String, configure: c =>
            {
                c.ReadAs("{row}.\"Assignees\"::text").WriteAs("{value}::uuid[]");
                if (merges) c.Merge(G9CSyncMerge.Set());
            })
            .Column("Feature", G9ESyncColumnType.String, configure: c => { if (merges) c.Merge(G9CSyncMerge.Object()); })
            .Column("Views", G9ESyncColumnType.String, configure: c => { if (merges) c.Merge(G9CSyncMerge.MapByKey("UserId", ["ViewTime"], ["LastViewTime"])); })
            .Conflicts(policy))
        .Subscription("tasks", s => s.Include("farm.Task"));

    private static readonly Guid A = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid B = Guid.Parse("00000000-0000-0000-0000-00000000000b");
    private static readonly Guid C = Guid.Parse("00000000-0000-0000-0000-00000000000c");
    private static readonly Guid D = Guid.Parse("00000000-0000-0000-0000-00000000000d");

    private const string FourItems = """[{"Id":"a","Title":"A","Done":false},{"Id":"b","Title":"B","Done":true},{"Id":"c","Title":"C","Done":false},{"Id":"d","Title":"D","Done":false}]""";

    /// <summary>The owner's example: the office ticked A and B (B was already ticked on the device); the device ticked D and unticked B → A and D, not B.</summary>
    [PostgresTheory]
    [InlineData(G9EConflictPolicy.ColumnMerge)]
    [InlineData(G9EConflictPolicy.ServerWins)]
    public async Task A_checklist_ticked_on_both_sides_merges_item_by_item(G9EConflictPolicy policy)
    {
        await using var harness = await CreateAsync(m => Model(m, policy));
        var (client, task) = await OneTaskAsync(harness, checkList: FourItems);
        await using var _ = client;

        await harness.ExecServerAsync("""UPDATE farm."Task" SET "CheckList" = jsonb_set("CheckList", '{0,Done}', 'true') WHERE "Id" = $1""", task);
        await client.ExecAsync("""UPDATE Task SET CheckList = '[{"Id":"a","Title":"A","Done":false},{"Id":"b","Title":"B","Done":false},{"Id":"c","Title":"C","Done":false},{"Id":"d","Title":"D","Done":true}]' WHERE Id = $p0""", Key(task));
        var result = await client.SyncAsync();

        Assert.True(result.Outcome == Client.Runs.G9ESyncOutcome.Succeeded, SyncClient.Describe(result));
        Assert.Equal(0, result.Conflicts);
        Assert.Empty(await client.Engine.GetRejectionsAsync());
        var expected = """[{"Id":"a","Done":true,"Title":"A"},{"Id":"b","Done":false,"Title":"B"},{"Id":"c","Done":false,"Title":"C"},{"Id":"d","Done":true,"Title":"D"}]""";
        AssertJson(expected, await harness.ScalarServerAsync<string>("""SELECT "CheckList"::text FROM farm."Task" WHERE "Id" = $1""", task));
        AssertJson(expected, (string?)await client.ScalarAsync("SELECT CheckList FROM Task WHERE Id = $p0", Key(task)));   // the canonical row came back
        Assert.Equal(0, (await client.Engine.GetPendingSummaryAsync()).TotalRows);
        Assert.Equal(0L, (long)(await client.ScalarAsync("SELECT count(*) FROM g9_merge_base"))!);   // the base is gone with the acknowledgement
    }

    /// <summary>Add and remove on both sides of a list, the device adding an item without an id (an old row's item, keyed by its title).</summary>
    [PostgresFact]
    public async Task Additions_and_removals_of_both_sides_are_kept_and_old_items_are_keyed_by_title()
    {
        await using var harness = await CreateAsync(m => Model(m));
        var (client, task) = await OneTaskAsync(harness, checkList: """[{"Title":"Water"},{"Title":"Prune"},{"Title":"Water"}]""");
        await using var _ = client;

        await harness.ExecServerAsync("""UPDATE farm."Task" SET "CheckList" = '[{"Title":"Water"},{"Title":"Prune"},{"Title":"Water"},{"Id":"n1","Title":"Spray"}]' WHERE "Id" = $1""", task);
        await client.ExecAsync("""UPDATE Task SET CheckList = '[{"Title":"Water"},{"Title":"Water","Done":true},{"Title":"Harvest"}]' WHERE Id = $p0""", Key(task));
        await client.SyncOkAsync();

        AssertJson("""[{"Title":"Water"},{"Title":"Water","Done":true},{"Id":"n1","Title":"Spray"},{"Title":"Harvest"}]""",
            await harness.ScalarServerAsync<string>("""SELECT "CheckList"::text FROM farm."Task" WHERE "Id" = $1""", task));
    }

    /// <summary>A uuid[] set: the office assigns C, the device assigns D and unassigns A → {B, C, D}; the validator sees the merged value.</summary>
    [PostgresFact]
    public async Task An_array_column_merges_as_a_set()
    {
        await using var harness = await CreateAsync(m => Model(m));
        var (client, task) = await OneTaskAsync(harness, assignees: [A, B]);
        await using var _ = client;

        await harness.ExecServerAsync("""UPDATE farm."Task" SET "Assignees" = ARRAY[$2, $3, $4]::uuid[] WHERE "Id" = $1""", task, A, B, C);
        await client.ExecAsync("UPDATE Task SET Assignees = $p1 WHERE Id = $p0", Key(task), $"{{{B},{D}}}");
        await client.SyncOkAsync();

        var stored = await harness.ScalarServerAsync<Guid[]>("""SELECT "Assignees" FROM farm."Task" WHERE "Id" = $1""", task);
        Assert.Equal([B, C, D], stored!);
        Assert.Equal($"{{{B},{C},{D}}}", (string?)await client.ScalarAsync("SELECT Assignees FROM Task WHERE Id = $p0", Key(task)));
    }

    /// <summary>A GeoJSON Feature: the office moved the geometry, the device edited the properties → both.</summary>
    [PostgresFact]
    public async Task A_json_object_merges_per_top_level_property()
    {
        await using var harness = await CreateAsync(m => Model(m));
        var (client, task) = await OneTaskAsync(harness, feature: """{"type":"Feature","geometry":{"type":"Point","coordinates":[1,1]},"properties":{"n":1}}""");
        await using var _ = client;

        await harness.ExecServerAsync("""UPDATE farm."Task" SET "Feature" = '{"type":"Feature","geometry":{"type":"Point","coordinates":[2,2]},"properties":{"n":1}}' WHERE "Id" = $1""", task);
        await client.ExecAsync("""UPDATE Task SET Feature = '{"type":"Feature","geometry":{"type":"Point","coordinates":[1,1]},"properties":{"n":2}}' WHERE Id = $p0""", Key(task));
        await client.SyncOkAsync();

        AssertJson("""{"type":"Feature","geometry":{"type":"Point","coordinates":[2,2]},"properties":{"n":2}}""",
            await harness.ScalarServerAsync<string>("""SELECT "Feature"::text FROM farm."Task" WHERE "Id" = $1""", task));
    }

    /// <summary>The «seen by» case in a text column: one entry per user, the earliest first view and the latest last view of both.</summary>
    [PostgresFact]
    public async Task A_map_of_views_combines_entries_both_sides_changed()
    {
        await using var harness = await CreateAsync(m => Model(m));
        var (client, task) = await OneTaskAsync(harness, views: """[{"UserId":"u1","ViewTime":"2026-12-01T08:00:00Z","LastViewTime":"2026-12-01T08:00:00Z"}]""");
        await using var _ = client;

        await harness.ExecServerAsync("""UPDATE farm."Task" SET "Views" = '[{"UserId":"u1","ViewTime":"2026-12-01T08:00:00Z","LastViewTime":"2026-12-03T09:00:00Z"},{"UserId":"u2","ViewTime":"2026-12-02T10:00:00Z","LastViewTime":"2026-12-02T10:00:00Z"}]' WHERE "Id" = $1""", task);
        await client.ExecAsync("""UPDATE Task SET Views = '[{"UserId":"u1","ViewTime":"2026-12-01T08:00:00Z","LastViewTime":"2026-12-02T12:00:00Z"},{"UserId":"u3","ViewTime":"2026-12-02T11:00:00Z","LastViewTime":"2026-12-02T11:00:00Z"}]' WHERE Id = $p0""", Key(task));
        await client.SyncOkAsync();

        var views = JsonNode.Parse((await harness.ScalarServerAsync<string>("""SELECT "Views" FROM farm."Task" WHERE "Id" = $1""", task))!)!.AsArray();
        Assert.Equal(["u1", "u2", "u3"], views.Select(v => (string)v!["UserId"]!).Order());
        Assert.Equal("2026-12-03T09:00:00Z", (string)views.First(v => (string)v!["UserId"]! == "u1")!["LastViewTime"]!);
    }

    /// <summary>No base (a device older than the merge, or a change made before it), malformed JSON: no merge - the conflict as before, never a failure.</summary>
    [PostgresTheory]
    [InlineData("no-base")]
    [InlineData("malformed-device")]
    public async Task Without_a_usable_base_the_column_conflicts_as_before(string variant)
    {
        await using var harness = await CreateAsync(m => Model(m));
        var (client, task) = await OneTaskAsync(harness, checkList: FourItems);
        await using var _ = client;

        await harness.ExecServerAsync("""UPDATE farm."Task" SET "CheckList" = jsonb_set("CheckList", '{0,Done}', 'true'), "Title" = 'office' WHERE "Id" = $1""", task);
        var value = variant == "malformed-device" ? "[{\"Id\":\"a\"" : """[{"Id":"a","Title":"A","Done":false}]""";
        await client.ExecAsync("UPDATE Task SET CheckList = $p1, Status = 5 WHERE Id = $p0", Key(task), value);
        if (variant == "no-base") await client.ExecAsync("DELETE FROM g9_merge_base");
        var result = await client.SyncAsync();

        Assert.True(result.Outcome == Client.Runs.G9ESyncOutcome.CompletedWithRejections, SyncClient.Describe(result));   // the kept conflict
        Assert.Equal(1, result.Conflicts);
        var rejection = Assert.Single(await client.Engine.GetRejectionsAsync());
        Assert.Equal(G9SyncErrorCodes.ConflictColumns, rejection.Code);
        Assert.Equal("CheckList", rejection.Column);
        Assert.Equal(5, await harness.ScalarServerAsync<int>("""SELECT "Status" FROM farm."Task" WHERE "Id" = $1""", task));   // the rest merged as columns
        Assert.Equal("true", await harness.ScalarServerAsync<string>("""SELECT "CheckList" -> 0 ->> 'Done' FROM farm."Task" WHERE "Id" = $1""", task));
    }

    /// <summary>Malformed JSON stored on the SERVER (a text column) is not merged either - and the other rows of the push still are.</summary>
    [PostgresFact]
    public async Task A_malformed_server_value_skips_only_its_row()
    {
        await using var harness = await CreateAsync(m => Model(m));
        var site = Guid.NewGuid();
        var good = Guid.NewGuid();
        var bad = Guid.NewGuid();
        await InsertTaskAsync(harness, good, views: """[{"UserId":"u1","ViewTime":"1"}]""");
        await InsertTaskAsync(harness, bad, views: """[{"UserId":"u1","ViewTime":"1"}]""");
        await using var client = await SubscribedClientAsync(harness);

        await harness.ExecServerAsync("""UPDATE farm."Task" SET "Views" = '[{"UserId":"u2","ViewTime":"2"},{"UserId":"u1","ViewTime":"1"}]' WHERE "Id" = $1""", good);
        await harness.ExecServerAsync("""UPDATE farm."Task" SET "Views" = '[not json' WHERE "Id" = $1""", bad);
        await client.ExecAsync("""UPDATE Task SET Views = '[{"UserId":"u1","ViewTime":"1"},{"UserId":"u3","ViewTime":"3"}]'""");
        var result = await client.SyncAsync();

        Assert.True(result.Outcome == Client.Runs.G9ESyncOutcome.CompletedWithRejections, SyncClient.Describe(result));
        Assert.Equal(3, JsonNode.Parse((await harness.ScalarServerAsync<string>("""SELECT "Views" FROM farm."Task" WHERE "Id" = $1""", good))!)!.AsArray().Count);
        Assert.Equal("[not json", await harness.ScalarServerAsync<string>("""SELECT "Views" FROM farm."Task" WHERE "Id" = $1""", bad));
        Assert.Equal(Key(bad), Assert.Single(await client.Engine.GetRejectionsAsync()).Key);
        _ = site;
    }

    /// <summary>The answer is lost after the server committed: the device sends the same batch again and gets the same merged row.</summary>
    [PostgresFact]
    public async Task A_resend_after_a_lost_answer_gives_the_same_merged_row()
    {
        await using var harness = await CreateAsync(m => Model(m));
        await InsertTaskAsync(harness, Guid.NewGuid(), checkList: FourItems);
        LosingTransport? losing = null;
        await using var client = await SubscribedClientAsync(harness,
            () => losing = new LosingTransport(new G9SyncData.Testing.G9CInMemorySyncTransport(harness.Engine, harness.Notifier)));
        var task = await harness.ScalarServerAsync<Guid>("""SELECT "Id" FROM farm."Task" """);

        await harness.ExecServerAsync("""UPDATE farm."Task" SET "CheckList" = jsonb_set("CheckList", '{0,Done}', 'true') WHERE "Id" = $1""", task);
        await client.ExecAsync("""UPDATE Task SET CheckList = '[{"Id":"a","Title":"A","Done":false},{"Id":"b","Title":"B","Done":false},{"Id":"c","Title":"C","Done":false},{"Id":"d","Title":"D","Done":true}]' WHERE Id = $p0""", Key(task));
        losing!.LoseNextAnswer = true;
        await client.SyncUntilSettledAsync();

        Assert.True(losing.Lost);
        Assert.Contains(losing.Results, r => r.AlreadyApplied);
        var expected = """[{"Id":"a","Done":true,"Title":"A"},{"Id":"b","Done":false,"Title":"B"},{"Id":"c","Done":false,"Title":"C"},{"Id":"d","Done":true,"Title":"D"}]""";
        AssertJson(expected, await harness.ScalarServerAsync<string>("""SELECT "CheckList"::text FROM farm."Task" WHERE "Id" = $1""", task));
        AssertJson(expected, (string?)await client.ScalarAsync("SELECT CheckList FROM Task WHERE Id = $p0", Key(task)));
        Assert.Empty(await client.Engine.GetRejectionsAsync());
    }

    /// <summary>The device's second edit of the same list writes no second base; a restart keeps the base; a server without merges keeps none.</summary>
    [PostgresFact]
    public async Task The_base_is_kept_once_per_row_and_column_and_survives_a_restart()
    {
        await using var harness = await CreateAsync(m => Model(m));
        var (client, task) = await OneTaskAsync(harness, checkList: FourItems);
        await using var _ = client;

        await client.ExecAsync("""UPDATE Task SET CheckList = '[]', Title = 'x' WHERE Id = $p0""", Key(task));
        await client.ExecAsync("""UPDATE Task SET CheckList = '[{"Id":"z"}]' WHERE Id = $p0""", Key(task));
        await client.ExecAsync("""UPDATE Task SET Title = 'y' WHERE Id = $p0""", Key(task));
        Assert.Equal(1L, (long)(await client.ScalarAsync("SELECT count(*) FROM g9_merge_base"))!);
        AssertJson(FourItems, (string?)await client.ScalarAsync("SELECT value FROM g9_merge_base"));

        // the store is opened again on the same file: the base is there, and the push still merges with it
        await using var reopened = await harness.CreateClientAsync(clientModel: ClientModel, prepareDatabase: path => client.ExecAsync("VACUUM INTO $p0", path));
        Assert.Equal(1L, (long)(await reopened.ScalarAsync("SELECT count(*) FROM g9_merge_base"))!);
        await harness.ExecServerAsync("""UPDATE farm."Task" SET "CheckList" = "CheckList" || '[{"Id":"office"}]' WHERE "Id" = $1""", task);
        await reopened.SyncOkAsync();
        AssertJson("""[{"Id":"office"},{"Id":"z"}]""", await harness.ScalarServerAsync<string>("""SELECT "CheckList"::text FROM farm."Task" WHERE "Id" = $1""", task));
        Assert.Equal(0L, (long)(await reopened.ScalarAsync("SELECT count(*) FROM g9_merge_base"))!);
    }

    [PostgresFact]
    public async Task A_server_without_merges_makes_the_device_keep_no_base()
    {
        await using var harness = await CreateAsync(m => Model(m, merges: false));
        var (client, task) = await OneTaskAsync(harness, checkList: FourItems);
        await using var _ = client;
        await client.ExecAsync("""UPDATE Task SET CheckList = '[]' WHERE Id = $p0""", Key(task));
        Assert.Equal(0L, (long)(await client.ScalarAsync("SELECT count(*) FROM g9_merge_base"))!);
        Assert.Equal(0L, (long)(await client.ScalarAsync("SELECT count(*) FROM sqlite_master WHERE name = 'g9_Task_mb'"))!);
    }

    /// <summary>
    ///     1.5.26: the merge-base trigger is the library's own. 1.5.24/25 did not count its kind, so a model with a merge column held a
    ///     "foreign" trigger: every apply kept the capture triggers on (and logged a false warning), and the TypeScript store moved every
    ///     row out one by one (~10 minutes for 30,000 rows on a phone).
    /// </summary>
    [PostgresFact]
    public async Task The_merge_base_trigger_is_the_librarys_own_so_applies_skip_the_triggers()
    {
        await using var harness = await CreateAsync(m => Model(m));
        var (client, _) = await OneTaskAsync(harness, checkList: FourItems);
        await using var __ = client;
        Assert.Equal(1L, (long)(await client.ScalarAsync("SELECT count(*) FROM sqlite_master WHERE name = 'g9_Task_mb'"))!);
        Assert.Empty(await client.Store.GetForeignTriggersAsync());

        await harness.ExecServerAsync("""INSERT INTO farm."Task" ("Id", "Title") SELECT gen_random_uuid(), 'T' || i FROM generate_series(1, 50) i""");
        var result = await client.SyncOkAsync();
        Assert.Empty(result.Changes.Diagnostics.ForeignTriggers);
        Assert.True(result.Changes.Diagnostics.TriggersSkipped, "the library's own triggers are off during an apply");
        Assert.Equal(1L, (long)(await client.ScalarAsync("SELECT count(*) FROM sqlite_master WHERE name = 'g9_Task_mb'"))!);
    }

    /// <summary>The set-based statement over a whole 2,000-row push: every row overlaps, every row is merged, one push.</summary>
    [PostgresFact]
    public async Task A_two_thousand_row_push_merges_every_overlapping_row_in_one_push()
    {
        const int rows = 2000;
        await using var harness = await CreateAsync(m => Model(m));
        await harness.ExecServerAsync($"""
            INSERT INTO farm."Task" ("Id", "Title", "CheckList")
            SELECT gen_random_uuid(), 'T' || i, (SELECT jsonb_agg(jsonb_build_object('Id', 'i' || j, 'Title', 'item ' || j, 'Done', false)) FROM generate_series(1, 20) j)
              FROM generate_series(1, {rows}) i
            """);
        await using var client = await SubscribedClientAsync(harness);

        await harness.ExecServerAsync("""UPDATE farm."Task" SET "CheckList" = jsonb_set("CheckList", '{0,Done}', 'true')""");
        await client.ExecAsync("""UPDATE Task SET CheckList = json_set(CheckList, '$[19].Done', json('true'))""");
        var watch = Stopwatch.StartNew();
        var result = await client.SyncAsync();
        output.WriteLine($"2,000 overlapping rows pushed and merged in {watch.ElapsedMilliseconds} ms");

        Assert.True(result.Outcome == Client.Runs.G9ESyncOutcome.Succeeded, SyncClient.Describe(result));
        Assert.Equal(0, result.Conflicts);
        Assert.Equal((long)rows, await harness.ScalarServerAsync<long>(
            """SELECT count(*) FROM farm."Task" WHERE "CheckList" -> 0 ->> 'Done' = 'true' AND "CheckList" -> 19 ->> 'Done' = 'true'"""));
        Assert.Equal((long)rows, (long)(await client.ScalarAsync("SELECT count(*) FROM Task WHERE json_extract(CheckList, '$[0].Done') = 1"))!);
    }

    // ---------------------------------------------------------------- helpers

    private Task<SyncHarness> CreateAsync(Action<G9CSyncModelBuilder> model) => SyncHarness.CreateAsync(output, model: model,
        seedBeforeCapture: async source =>
        {
            await using var command = source.CreateCommand(TaskSchema);
            await command.ExecuteNonQueryAsync();
        });

    private static Task InsertTaskAsync(SyncHarness harness, Guid id, string? checkList = null, Guid[]? assignees = null, string? feature = null, string? views = null) =>
        harness.ExecServerAsync("""INSERT INTO farm."Task" ("Id", "Title", "CheckList", "Assignees", "Feature", "Views") VALUES ($1, 'Task', $2::jsonb, $3, $4::jsonb, $5)""",
            id, (object?)checkList ?? DBNull.Value, (object?)assignees ?? DBNull.Value, (object?)feature ?? DBNull.Value, (object?)views ?? DBNull.Value);

    private static async Task<SyncClient> SubscribedClientAsync(SyncHarness harness, Func<IG9SyncTransport>? transport = null)
    {
        var client = await harness.CreateClientAsync(clientModel: ClientModel, transportFactory: transport, store: s => s.KeepLostConflicts = true);
        await client.Engine.SubscribeAsync("tasks");
        await client.SyncOkAsync();
        return client;
    }

    private static async Task<(SyncClient Client, Guid Task)> OneTaskAsync(SyncHarness harness, string? checkList = null, Guid[]? assignees = null,
        string? feature = null, string? views = null)
    {
        var task = Guid.NewGuid();
        await InsertTaskAsync(harness, task, checkList, assignees, feature, views);
        return (await SubscribedClientAsync(harness), task);
    }

    private static void AssertJson(string expected, string? actual)
    {
        Assert.NotNull(actual);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), JsonNode.Parse(actual!)), $"expected {expected}\nactual   {actual}");
    }

    /// <summary>Loses the answer of one push AFTER the server applied it, as a dropped connection would.</summary>
    private sealed class LosingTransport(IG9SyncTransport inner) : IG9SyncTransport
    {
        public bool LoseNextAnswer { get; set; }
        public bool Lost { get; private set; }
        public List<G9DtPushResult> Results { get; } = [];
        public bool IsConnected => inner.IsConnected;

        public event Action<G9DtChangesAvailable>? ChangesAvailable
        {
            add => inner.ChangesAvailable += value;
            remove => inner.ChangesAvailable -= value;
        }

        public Task ConnectAsync(CancellationToken cancellationToken) => inner.ConnectAsync(cancellationToken);
        public Task<G9DtHelloResult> HelloAsync(G9DtHelloRequest request, CancellationToken cancellationToken) => inner.HelloAsync(request, cancellationToken);

        public async Task<G9DtPushResult> PushAsync(G9DtPushRequest request, IAsyncEnumerable<G9DtSyncChunk> chunks, CancellationToken cancellationToken)
        {
            var result = await inner.PushAsync(request, chunks, cancellationToken);
            Results.Add(result);
            if (!LoseNextAnswer) return result;
            LoseNextAnswer = false;
            Lost = true;
            throw new G9CSyncException(G9SyncErrorCodes.NetworkFailure, "The answer was lost.");
        }

        public Task<G9DtPullPlan> PlanPullAsync(G9DtPullRequest request, CancellationToken cancellationToken) => inner.PlanPullAsync(request, cancellationToken);
        public IAsyncEnumerable<G9DtSyncChunk> PullAsync(string token, G9DtPullContinuation? continuation, CancellationToken cancellationToken) =>
            inner.PullAsync(token, continuation, cancellationToken);
        public IAsyncEnumerable<G9DtSyncChunk> ReconcileAsync(G9DtReconcileRequest request, CancellationToken cancellationToken) => inner.ReconcileAsync(request, cancellationToken);
        public IAsyncEnumerable<G9DtSyncChunk> FetchRowsAsync(G9DtFetchRowsRequest request, CancellationToken cancellationToken) => inner.FetchRowsAsync(request, cancellationToken);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
