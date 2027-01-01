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
    }

    // ================================================================ a gap that is pending when something else changes

    [PostgresLogicalFact]
    public async Task A_gap_survives_a_process_killed_before_the_guard_and_the_way_back_to_triggers()
    {
        await using var harness = await SyncHarness.CreateAsync(output, walCapture: true);
        var (_, client, pots) = await DeviceAsync(harness, 4);
        await using var __ = client;
        await harness.StopCaptureAsync();
        await RawAsync(harness, "SELECT pg_drop_replication_slot($1)", harness.SlotName);
        await RawAsync(harness, """UPDATE farm."Pot" SET "Status" = 6 WHERE "Id" = $1""", pots[0]);

        // Another capture script, and a process that dies after the baselines and before the first guard: the rescan never ran.
        await RawAsync(harness, "CREATE FUNCTION public.g9_hold() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN PERFORM pg_advisory_xact_lock_shared(4712); RETURN NEW; END $$");
        await RawAsync(harness, "CREATE TRIGGER g9_hold BEFORE UPDATE OF capture_hash ON g9sync.tables FOR EACH ROW WHEN (OLD.wal_seeded) EXECUTE FUNCTION public.g9_hold()");
        await using (var holder = await harness.DataSource.OpenConnectionAsync())
        {
            await OnAsync(holder, null, "SELECT pg_advisory_lock(4712)");
            using var kill = new CancellationTokenSource();
            var starting = harness.StartServerAsync(consume: false, postgres: o => o.NotificationChannel = "renamed", cancellationToken: kill.Token);
            await UntilAsync(() => harness.ScalarServerAsync<bool>("SELECT EXISTS (SELECT 1 FROM pg_locks WHERE locktype = 'advisory' AND objid = 4712 AND NOT granted)"));
            await kill.CancelAsync();
            await Assert.ThrowsAnyAsync<Exception>(() => starting);
            await OnAsync(holder, null, "SELECT pg_advisory_unlock(4712)");
        }

        await RawAsync(harness, "DROP TRIGGER g9_hold ON g9sync.tables");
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
