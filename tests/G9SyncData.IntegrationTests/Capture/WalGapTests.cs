using G9SyncData.IntegrationTests.Infrastructure;
using G9SyncData.Server.Model;
using G9SyncData.Server.PostgreSql;
using Npgsql;
using static G9SyncData.IntegrationTests.Capture.WalTransitionTests;
using static G9SyncData.IntegrationTests.Infrastructure.TestSchema;

namespace G9SyncData.IntegrationTests.Capture;

/// <summary>
///     The places between two states of WAL capture (ADR-0118): an old build still reads the slot, the publication is gone, a gap is pending
///     when the mode changes. As in <see cref="WalTransitionTests" />, a committed server change must reach every device.
/// </summary>
public sealed class WalGapTests(ITestOutputHelper output)
{
    // ================================================================ an older build still reads the slot

    /// <summary>A rolling deployment: the new build has started, the old one still holds the slot and does not know the table or the column.</summary>
    [PostgresLogicalTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task What_a_new_build_added_is_captured_while_the_old_build_still_reads_the_slot(bool newTable)
    {
        await using var harness = await SyncHarness.CreateAsync(output, walCapture: true,
            model: newTable ? SitesOnly : m => ConfigureServer(m, new ServerModelOptions(IncludePotNote: false)));
        var site = Guid.NewGuid();
        await harness.InsertSiteAsync(site, "North");
        await harness.InsertPotsAsync(site, 2);
        var pots = await harness.PotIdsAsync(site);

        var next = await harness.StartServerAsync(model: ConfigureServer);
        await using var client = await harness.CreateClientAsync();
        client.InMemory.Engine = next.Engine;
        await client.Engine.SubscribeAsync("sites");
        await client.Engine.SubscribeAsync("site-pots", SitePots(site));
        await client.SyncOkAsync();

        // The same row twice, then a row the old build knows: with that one it confirms the slot past all of them.
        await RawAsync(harness, """UPDATE farm."Pot" SET "Note" = 'first' WHERE "Id" = $1""", pots[0]);
        await harness.WaitForCaptureAsync();
        await client.SyncOkAsync();
        await RawAsync(harness, """UPDATE farm."Pot" SET "Note" = 'overlap' WHERE "Id" = $1""", pots[0]);
        await RawAsync(harness, """UPDATE farm."Site" SET "Name" = 'South' WHERE "Id" = $1""", site);
        await harness.WaitForCaptureAsync();
        await harness.StopCaptureAsync();
        await next.WaitForCaptureAsync();
        await client.SyncOkAsync();
        Assert.Equal("overlap", await client.ScalarAsync("SELECT Note FROM Pot WHERE Id = $p0", Key(pots[0])));

        // The old build is gone: the new one reads the slot and leaves the table to it.
        await UntilAsync(() => GuardedAsync(harness));
        await next.ExecAsync("""UPDATE farm."Pot" SET "Note" = 'after' WHERE "Id" = $1""", pots[1]);
        await client.SyncOkAsync();
        Assert.Equal("after", await client.ScalarAsync("SELECT Note FROM Pot WHERE Id = $p0", Key(pots[1])));

        // What the old build wrote about the row meanwhile is no conflict for a device's next edit of it.
        await client.ExecAsync("UPDATE Pot SET Status = 9 WHERE Id = $p0", Key(pots[0]));
        Assert.Equal(0, (await client.SyncOkAsync()).Conflicts);
        Assert.Equal(9, await harness.ScalarServerAsync<int>("""SELECT "Status" FROM farm."Pot" WHERE "Id" = $1""", pots[0]));
    }

    /// <summary>The old build is started again (a crash, a restart) while the new one reads the slot.</summary>
    [PostgresLogicalFact]
    public async Task An_old_build_that_starts_beside_the_new_one_takes_no_table_away_from_it()
    {
        await using var harness = await SyncHarness.CreateAsync(output, walCapture: true);
        var (_, client, pots) = await DeviceAsync(harness, 2);
        await using var __ = client;
        await harness.StartServerAsync(model: SitesOnly);
        await harness.ExecServerAsync("""UPDATE farm."Pot" SET "Status" = 6 WHERE "Id" = $1""", pots[0]);
        await client.SyncOkAsync();
        Assert.Equal(6L, await client.ScalarAsync("SELECT Status FROM Pot WHERE Id = $p0", Key(pots[0])));
    }

    /// <summary>Devices go on pushing through both nodes while the columns of the table differ between them.</summary>
    [PostgresLogicalTheory]
    [InlineData(G9EConflictPolicy.ServerWins)]
    [InlineData(G9EConflictPolicy.ColumnMerge)]
    public async Task A_push_through_either_build_during_the_overlap_is_no_conflict(G9EConflictPolicy policy)
    {
        await using var harness = await SyncHarness.CreateAsync(output, walCapture: true, model: m => ConfigureServer(m, new ServerModelOptions(policy, IncludePotNote: false)));
        var (_, client, pots) = await DeviceAsync(harness, 3);
        await using var __ = client;
        var next = await harness.StartServerAsync(model: m => ConfigureServer(m, new ServerModelOptions(policy)));
        var status = 20;
        foreach (var (engine, pot) in new[] { (harness.Engine, pots[0]), (next.Engine, pots[0]), (next.Engine, pots[1]), (harness.Engine, pots[1]) })
        {
            client.InMemory.Engine = engine;
            await client.ExecAsync("UPDATE Pot SET Status = $p0 WHERE Id = $p1", ++status, Key(pot));
            var result = await client.SyncOkAsync();
            Assert.True(result.Conflicts == 0, $"{status}: {SyncClient.Describe(result)}");
            Assert.Equal(status, await harness.ScalarServerAsync<int>("""SELECT "Status" FROM farm."Pot" WHERE "Id" = $1""", pot));
        }

        // An office edit is still a conflict, on both.
        client.InMemory.Engine = next.Engine;
        await harness.ExecServerAsync("""UPDATE farm."Pot" SET "Status" = 1 WHERE "Id" = $1""", pots[2]);
        await client.ExecAsync("UPDATE Pot SET Status = 30 WHERE Id = $p0", Key(pots[2]));
        Assert.Equal(1, (await client.SyncAsync()).Conflicts);
    }

    /// <summary>
    ///     The old build's stream broke and it is about to come back: in that moment nobody reads the slot. Whether the new build only started
    ///     or had already taken the slot and lost it again, nothing the old one reads past is lost - also when the mode changes next.
    /// </summary>
    [PostgresLogicalTheory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    public async Task An_old_build_that_comes_back_to_the_slot_drops_nothing_the_new_build_added(bool newTable, bool newBuildHadTheSlot, bool backToTriggers)
    {
        await using var harness = await SyncHarness.CreateAsync(output, walCapture: true,
            model: newTable ? SitesOnly : m => ConfigureServer(m, new ServerModelOptions(IncludePotNote: false)));
        var site = Guid.NewGuid();
        await harness.InsertSiteAsync(site, "North");
        await harness.InsertPotsAsync(site, 1);
        var pot = (await harness.PotIdsAsync(site))[0];

        await harness.StopCaptureAsync();
        var next = await harness.StartServerAsync(model: ConfigureServer, consume: newBuildHadTheSlot);
        if (newBuildHadTheSlot)
        {
            await UntilAsync(() => GuardedAsync(harness));
            await next.StopCaptureAsync();
        }

        await using var client = await harness.CreateClientAsync();
        client.InMemory.Engine = next.Engine;
        await client.Engine.SubscribeAsync("sites");
        await client.Engine.SubscribeAsync("site-pots", SitePots(site));
        await client.SyncOkAsync();

        await harness.StartCaptureAsync();
        foreach (var note in new[] { "first", "overlap" })
        {
            await RawAsync(harness, """UPDATE farm."Pot" SET "Note" = $2 WHERE "Id" = $1""", pot, note);
            await RawAsync(harness, """UPDATE farm."Site" SET "Name" = $2 WHERE "Id" = $1""", site, note);
            await Task.Delay(700);   // the old build reads it, or stands by
            await client.SyncOkAsync();
        }

        await harness.StopCaptureAsync();
        if (backToTriggers) client.InMemory.Engine = (await harness.StartServerAsync(model: ConfigureServer, walCapture: false)).Engine;
        else await next.StartCaptureAsync();
        await next.WaitForCaptureAsync();
        await client.SyncOkAsync();
        Assert.Equal("overlap", await client.ScalarAsync("SELECT Note FROM Pot WHERE Id = $p0", Key(pot)));
        Assert.Equal("overlap", await client.ScalarAsync("SELECT Name FROM Site WHERE Id = $p0", Key(site)));
    }

    /// <summary>
    ///     Both builds at once, for as long as a deployment hangs: they take the slot from each other in any order, the old one is started again,
    ///     the slot is lost, and other writers never stop. Once the new build is alone its devices hold exactly the server's rows.
    ///     <c>G9SYNC_WAL_SEED</c> replays one order, <c>G9SYNC_WAL_ROUNDS</c> makes it longer.
    /// </summary>
    [PostgresLogicalTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Two_builds_that_take_the_slot_from_each_other_in_any_order_lose_nothing(bool newTable)
    {
        var seed = int.TryParse(Environment.GetEnvironmentVariable("G9SYNC_WAL_SEED"), out var given) ? given : Random.Shared.Next(1_000_000);
        var rounds = int.TryParse(Environment.GetEnvironmentVariable("G9SYNC_WAL_ROUNDS"), out var wanted) ? wanted : 12;
        output.WriteLine($"G9SYNC_WAL_SEED={seed}");
        var order = new Random(seed);
        Action<G9CSyncModelBuilder> old = newTable ? SitesOnly : m => ConfigureServer(m, new ServerModelOptions(IncludePotNote: false));
        await using var harness = await SyncHarness.CreateAsync(output, walCapture: true, model: old);
        var site = Guid.NewGuid();
        await harness.InsertSiteAsync(site, "North");
        await harness.InsertPotsAsync(site, 30);
        var next = await harness.StartServerAsync(model: ConfigureServer);
        await using var client = await harness.CreateClientAsync();
        client.InMemory.Engine = next.Engine;
        await client.Engine.SubscribeAsync("sites");
        await client.Engine.SubscribeAsync("site-pots", SitePots(site));
        await client.SyncOkAsync();

        using var stop = new CancellationTokenSource();
        var writer = Task.Run(async () =>
        {
            var random = new Random(seed + 1);
            while (!stop.IsCancellationRequested)
            {
                var pot = """(SELECT "Id" FROM farm."Pot" ORDER BY random() LIMIT 1)""";
                await RawAsync(harness, random.Next(12) switch
                {
                    0 => $"""DELETE FROM farm."Pot" WHERE "Id" = {pot} AND (SELECT count(*) FROM farm."Pot") > 5""",   // never empty: the end compares rows
                    1 => $"""INSERT INTO farm."Pot" ("Id", "SiteId", "Code", "Status") VALUES (gen_random_uuid(), '{site}', gen_random_uuid()::text, 1)""",
                    2 => $"""UPDATE farm."Site" SET "Name" = '{random.Next()}'""",
                    3 or 4 => $"""UPDATE farm."Pot" SET "Status" = {random.Next(1000)} WHERE "Id" = {pot}""",
                    _ => $"""UPDATE farm."Pot" SET "Note" = '{random.Next()}' WHERE "Id" = {pot}"""
                });
                await Task.Delay(random.Next(12));
            }
        });

        bool oldReads = true, newReads = true;
        for (var round = 0; round < rounds; round++)
        {
            switch (order.Next(newTable ? 8 : 6))
            {
                case 0 or 1:
                    await (oldReads ? harness.StopCaptureAsync() : harness.StartCaptureAsync());
                    oldReads = !oldReads;
                    break;
                case 2 or 3:
                    await (newReads ? next.StopCaptureAsync() : next.StartCaptureAsync());
                    newReads = !newReads;
                    break;
                case 4:
                    await client.SyncAsync();
                    break;
                case 5 when !oldReads && !newReads:
                    await RawAsync(harness, "SELECT pg_drop_replication_slot(slot_name) FROM pg_replication_slots WHERE slot_name = $1 AND NOT active", harness.SlotName);
                    break;
                case 6 or 7:
                    await harness.StartServerAsync(model: SitesOnly, consume: false);   // with other columns it would put its own triggers back
                    break;
            }

            await Task.Delay(order.Next(20, 500));
            await client.SyncAsync();
        }

        if (oldReads) await harness.StopCaptureAsync();
        if (!newReads) await next.StartCaptureAsync();
        await UntilAsync(async () => (await next.Store.GetCaptureStatusAsync()).IsReady);
        await UntilAsync(() => GuardedAsync(harness));
        await Task.Delay(200);
        await stop.CancelAsync();
        await writer;
        await next.WaitForCaptureAsync();
        await client.SyncOkAsync();
        Assert.Equal(await harness.ScalarServerAsync<long>("""SELECT count(*) FROM farm."Pot" """), await client.CountAsync("Pot"));
        var expected = await harness.ScalarServerAsync<string>("""SELECT string_agg("Id"::text || '=' || "Status" || '=' || coalesce("Note", ''), ',' ORDER BY "Id"::text COLLATE "C") FROM farm."Pot" """);
        var actual = (string)(await client.ScalarAsync("SELECT group_concat(lower(Id) || '=' || Status || '=' || coalesce(Note, '')) FROM Pot"))!;
        Assert.Equal(expected!.Split(','), actual.Split(',').Order(StringComparer.Ordinal));
        Assert.Equal(await harness.ScalarServerAsync<string>("""SELECT "Name" FROM farm."Site" """), await client.ScalarAsync("SELECT Name FROM Site"));
    }

    // ================================================================ a gap that is pending when something else changes

    [PostgresLogicalFact]
    public async Task A_gap_survives_a_process_that_died_before_it_read_the_slot_and_the_way_back_to_triggers()
    {
        await using var harness = await SyncHarness.CreateAsync(output, walCapture: true);
        var (_, client, pots) = await DeviceAsync(harness, 4);
        await using var __ = client;
        await harness.StopCaptureAsync();
        await RawAsync(harness, "SELECT pg_drop_replication_slot($1)", harness.SlotName);
        await RawAsync(harness, """UPDATE farm."Pot" SET "Status" = 6 WHERE "Id" = $1""", pots[0]);

        // Another capture script, and a process that dies after the baselines: nobody read the slot, no table was guarded, the rescan never ran.
        await harness.StartServerAsync(consume: false, postgres: o => o.NotificationChannel = "renamed");
        Assert.True(await harness.ScalarServerAsync<bool>("SELECT wal_rescan_pending AND (SELECT bool_and(wal_seeded) FROM g9sync.tables) FROM g9sync.install"));

        var server = await harness.StartServerAsync(walCapture: false);
        client.InMemory.Engine = server.Engine;
        var result = await client.SyncOkAsync();
        Assert.Equal(6L, await client.ScalarAsync("SELECT Status FROM Pot WHERE Id = $p0", Key(pots[0])));
        Assert.True(result.Downloaded <= 1, SyncClient.Describe(result));
    }

    // ================================================================ the publication

    [PostgresLogicalFact]
    public async Task A_publication_somebody_dropped_is_made_again_and_capture_goes_on()
    {
        await using var harness = await SyncHarness.CreateAsync(output, walCapture: true);
        var (_, client, pots) = await DeviceAsync(harness, 3);
        await using var __ = client;
        await harness.StopCaptureAsync();
        await RawAsync(harness, $"DROP PUBLICATION \"{harness.SlotName}\"");
        await RawAsync(harness, """UPDATE farm."Pot" SET "Status" = 6 WHERE "Id" = $1""", pots[0]);

        var server = await harness.StartServerAsync();
        client.InMemory.Engine = server.Engine;
        await client.SyncOkAsync();
        Assert.Equal(6L, await client.ScalarAsync("SELECT Status FROM Pot WHERE Id = $p0", Key(pots[0])));
        await server.ExecAsync("""UPDATE farm."Pot" SET "Status" = 7 WHERE "Id" = $1""", pots[1]);
        await client.SyncOkAsync();
        Assert.Equal(7L, await client.ScalarAsync("SELECT Status FROM Pot WHERE Id = $p0", Key(pots[1])));
    }

    [PostgresLogicalFact]
    public async Task A_publication_of_all_tables_is_read_by_a_role_that_may_not_enter_every_schema()
    {
        await using var harness = await SyncHarness.CreateAsync(output, walCapture: false);
        await RawAsync(harness, "CREATE SCHEMA hidden; CREATE TABLE hidden.secret (id int PRIMARY KEY)");
        await RawAsync(harness, $"CREATE PUBLICATION \"{harness.SlotName}\" FOR ALL TABLES");
        await using var app = await AppRole.CreateAsync(harness);
        var server = await harness.StartServerAsync(walCapture: true, user: app.Name);
        Assert.True((await server.Store.GetCaptureStatusAsync()).IsReady);
    }

    // ================================================================ the slot and the installation

    [PostgresLogicalFact]
    public async Task A_slot_of_another_installation_in_the_same_database_is_refused_before_anything_changes()
    {
        await using var harness = await SyncHarness.CreateAsync(output, walCapture: true);
        var failure = await Assert.ThrowsAsync<G9CSyncException>(() => harness.StartServerAsync(consume: false, postgres: o => o.Schema = "second"));
        Assert.Contains("g9sync", failure.Message, StringComparison.Ordinal);
        Assert.False(await harness.ScalarServerAsync<bool>("SELECT to_regnamespace('second') IS NOT NULL"));
    }

    [PostgresLogicalFact]
    public async Task The_last_consumer_error_is_gone_once_the_slot_is_read_again_even_when_nobody_writes()
    {
        await using var harness = await SyncHarness.CreateAsync(output, walCapture: true);
        await harness.StopCaptureAsync();
        await RawAsync(harness, "SELECT pg_replication_slot_advance($1, pg_current_wal_lsn())", harness.SlotName);   // nothing is left to read
        var holder = await HoldSlotAsync(harness);
        await harness.StartCaptureAsync();
        var store = (G9CPostgresSyncStore)harness.Store;
        await UntilAsync(async () => (await store.GetCaptureStatusAsync()).LastConsumerError is not null);
        await holder.DisposeAsync();
        await UntilAsync(async () => await store.GetCaptureStatusAsync() is { IsReady: true, LastConsumerError: null });
    }

    // ================================================================ the first install beside the application

    [PostgresFact]
    public async Task The_first_install_does_not_wait_for_somebody_who_only_reads()
    {
        await using var harness = await SyncHarness.CreateAsync(output, walCapture: false);
        await RawAsync(harness, "DROP SCHEMA g9sync CASCADE");
        await using var report = await harness.DataSource.OpenConnectionAsync();   // a long report, or pg_dump
        await using var transaction = await report.BeginTransactionAsync();
        await OnAsync(report, transaction, """SELECT count(*) FROM farm."Pot" """);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await harness.StartServerAsync(walCapture: false, cancellationToken: limit.Token);
    }

    // ================================================================ helpers

    private static void SitesOnly(G9CSyncModelBuilder model) => model
        .Table("farm", "Site", t => t
            .Key("Id")
            .Column("Name", G9ESyncColumnType.String, nullable: false)
            .Column("IsActive", G9ESyncColumnType.Boolean, nullable: false))
        .Subscription("sites", s => s.Include("farm.Site", "true", "{row}.\"IsActive\""));

    private static Task<bool> GuardedAsync(SyncHarness harness) =>
        harness.ScalarServerAsync<bool>("SELECT bool_and(tgqual IS NOT NULL) AND count(*) = 2 FROM pg_trigger WHERE tgname = 'g9sync_upd'");

    /// <summary>A login that owns the synced tables and the library's objects, and nothing else.</summary>
    private sealed class AppRole(SyncHarness harness, string name) : IAsyncDisposable
    {
        public string Name => name;

        public static async Task<AppRole> CreateAsync(SyncHarness harness)
        {
            var app = harness.SlotName + "_app";
            await RawAsync(harness, $"""
                CREATE ROLE {app} LOGIN; GRANT CREATE, CONNECT ON DATABASE {harness.SlotName} TO {app};
                ALTER SCHEMA farm OWNER TO {app}; ALTER TABLE farm."Site" OWNER TO {app}; ALTER TABLE farm."Pot" OWNER TO {app};
                DROP SCHEMA g9sync CASCADE
                """);
            return new AppRole(harness, app);
        }

        public async ValueTask DisposeAsync() => await RawAsync(harness, $"REASSIGN OWNED BY {name} TO CURRENT_USER; DROP OWNED BY {name}; DROP ROLE {name}");
    }
}
