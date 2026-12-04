using G9SyncData.Client.Model;
using G9SyncData.IntegrationTests.Infrastructure;
using G9SyncData.Server.Model;
using G9SyncData.Server.PostgreSql;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static G9SyncData.IntegrationTests.Infrastructure.TestSchema;

namespace G9SyncData.IntegrationTests.Migration;

/// <summary>
///     Retiring the capture of a table that left the server model (ADR-0088): what goes, what stays, what blocks it, and that a table
///     registered again is a new table no device can skip rows of.
/// </summary>
public sealed class RetireTablesOutsideModelTests(ITestOutputHelper output)
{
    private const string Reading = "farm.Reading";

    private static readonly G9CPostgresRetirementOptions DryRun = new() { QuietPeriod = TimeSpan.Zero };
    private static readonly G9CPostgresRetirementOptions Apply = new() { Apply = true, QuietPeriod = TimeSpan.Zero };

    /// <summary>The model of the deployment that still syncs readings (a download-only table, like the reference app's).</summary>
    private static void WithReadings(G9CSyncModelBuilder model)
    {
        ConfigureServer(model);
        model.Table("farm", "Reading", t => t
                .Key("Id")
                .Column("SiteId", G9ESyncColumnType.Guid, nullable: false)
                .Column("Value", G9ESyncColumnType.Int32, nullable: false)
                .Direction(G9ESyncDirection.DownloadOnly))
            .Subscription("site-readings", s => s
                .Parameter("SiteId", G9ESyncColumnType.Guid)
                .Include("farm.Reading", "{row}.\"SiteId\" = @SiteId"));
    }

    private static readonly G9CSyncClientModel ClientWithReadings = new G9CSyncClientModelBuilder()
        .Table("farm.Site", "Site", t => t
            .Key("Id")
            .Column("Name", G9ESyncColumnType.String, nullable: false)
            .Column("IsActive", G9ESyncColumnType.Boolean, nullable: false))
        .Table("farm.Pot", "Pot", t => t
            .Key("Id")
            .Column("SiteId", G9ESyncColumnType.Guid, nullable: false)
            .Column("Code", G9ESyncColumnType.String, nullable: false)
            .Column("Status", G9ESyncColumnType.Int32, nullable: false)
            .Column("Weight", G9ESyncColumnType.Decimal)
            .Column("PlantedAt", G9ESyncColumnType.DateTime)
            .Column("Note", G9ESyncColumnType.String)
            .Column("IsDeleted", G9ESyncColumnType.Boolean, nullable: false))
        .Table("farm.Reading", "Reading", t => t
            .Key("Id")
            .Column("SiteId", G9ESyncColumnType.Guid, nullable: false)
            .Column("Value", G9ESyncColumnType.Int32, nullable: false))
        .Build();

    private Task<SyncHarness> CreateAsync(bool? walCapture = false) =>
        SyncHarness.CreateAsync(output, model: WithReadings, walCapture: walCapture, seedBeforeCapture: async dataSource =>
        {
            await using var command = dataSource.CreateCommand("""
                CREATE TABLE farm."Reading" ("Id" uuid NOT NULL PRIMARY KEY, "SiteId" uuid NOT NULL, "Value" integer NOT NULL);
                """);
            await command.ExecuteNonQueryAsync();
        });

    [PostgresFact]
    public async Task A_dry_run_reports_what_it_would_do_and_changes_nothing()
    {
        await using var harness = await CreateAsync();
        var site = Guid.NewGuid();
        await InsertReadingsAsync(harness, site, 3);
        var next = await harness.StartServerAsync(model: ConfigureServer);
        var before = await CaptureObjectsAsync(harness);

        var result = await next.Store.RetireTablesOutsideModelAsync(DryRun);

        var table = Assert.Single(result.Tables);
        Assert.False(result.Applied);
        Assert.Equal(Reading, table.Table);
        Assert.Equal(G9EPostgresRetirementOutcome.WouldRetire, table.Outcome);
        Assert.True(table.BaseTableExists);
        Assert.Equal(4, table.Statements.Count(s => s.StartsWith("DROP TRIGGER", StringComparison.Ordinal)));
        Assert.Equal(4, table.Statements.Count(s => s.StartsWith("DROP FUNCTION", StringComparison.Ordinal)));
        Assert.Equal(2, table.Statements.Count(s => s.StartsWith("DROP TABLE", StringComparison.Ordinal)));
        Assert.DoesNotContain(table.Statements, s => s.Contains("\"farm\".\"Reading\"", StringComparison.Ordinal) && !s.StartsWith("DROP TRIGGER", StringComparison.Ordinal));
        Assert.Contains("WouldRetire", result.Describe(), StringComparison.Ordinal);
        Assert.Equal(before, await CaptureObjectsAsync(harness));
        Assert.Equal(new CaptureObjects(true, true, 4, 4, true, 0), before);
    }

    [PostgresFact]
    public async Task A_retirement_drops_only_the_capture_and_the_base_table_stays_writable()
    {
        await using var harness = await CreateAsync();
        var site = Guid.NewGuid();
        await InsertReadingsAsync(harness, site, 5);
        var next = await harness.StartServerAsync(model: ConfigureServer);
        var oldId = await RegisteredIdAsync(harness);

        var result = await next.Store.RetireTablesOutsideModelAsync(Apply);

        var table = Assert.Single(result.Tables);
        Assert.Equal(G9EPostgresRetirementOutcome.Retired, table.Outcome);
        Assert.Equal(oldId, table.TableId);
        Assert.True(table.BaseTableExists);
        Assert.Equal(new CaptureObjects(false, false, 0, 0, false, 1), await CaptureObjectsAsync(harness));
        Assert.Equal(5L, await ScalarAsync(harness, """SELECT count(*) FROM farm."Reading" """));

        // Every kind of write still works, and nothing of the library fires for it.
        await harness.ExecServerAsync("""INSERT INTO farm."Reading" ("Id", "SiteId", "Value") VALUES ($1, $2, 7)""", Guid.NewGuid(), site);
        await harness.ExecServerAsync("""UPDATE farm."Reading" SET "Value" = "Value" + 1""");
        await harness.ExecServerAsync("""DELETE FROM farm."Reading" WHERE "Value" = 8""");
        Assert.Equal(5L, await ScalarAsync(harness, """SELECT count(*) FROM farm."Reading" """));
        await harness.ExecServerAsync("""TRUNCATE farm."Reading" """);

        // The tables of the model keep their capture.
        await harness.InsertSiteAsync(site, "North");
        var pot = Guid.NewGuid();
        await harness.InsertPotAsync(pot, site, "R1");
        Assert.NotNull(await harness.PotTrackingVersionAsync(pot));

        // Idempotent: nothing is left to retire.
        Assert.Empty((await next.Store.RetireTablesOutsideModelAsync(Apply)).Tables);
    }

    [PostgresFact]
    public async Task A_table_whose_base_table_was_dropped_is_retired_too()
    {
        await using var harness = await CreateAsync();
        var next = await harness.StartServerAsync(model: ConfigureServer);
        await harness.ExecServerAsync("""DROP TABLE farm."Reading" """);

        var table = Assert.Single((await next.Store.RetireTablesOutsideModelAsync(Apply)).Tables);

        Assert.Equal(G9EPostgresRetirementOutcome.Retired, table.Outcome);
        Assert.False(table.BaseTableExists);
        Assert.DoesNotContain(table.Statements, s => s.StartsWith("DROP TRIGGER", StringComparison.Ordinal));
        Assert.Equal(new CaptureObjects(false, false, 0, 0, false, 1), await CaptureObjectsAsync(harness));
    }

    [PostgresFact]
    public async Task Queued_upload_effects_keep_the_table_until_they_are_gone()
    {
        await using var harness = await CreateAsync();
        var next = await harness.StartServerAsync(model: ConfigureServer);
        var id = await RegisteredIdAsync(harness);
        await harness.ExecServerAsync("INSERT INTO g9sync.effects (effect_id, table_id, client_id, batch_id) VALUES (gen_random_uuid(), $1, gen_random_uuid(), 1)", id);
        var before = await CaptureObjectsAsync(harness);

        var kept = Assert.Single((await next.Store.RetireTablesOutsideModelAsync(Apply)).Tables);

        Assert.Equal(G9EPostgresRetirementOutcome.SkippedPendingWork, kept.Outcome);
        Assert.Equal(1, kept.PendingEffects);
        Assert.Equal(before, await CaptureObjectsAsync(harness));
        Assert.Equal(1L, await ScalarAsync(harness, "SELECT count(*) FROM g9sync.effects"));

        await harness.ExecServerAsync("DELETE FROM g9sync.effects");
        Assert.Equal(G9EPostgresRetirementOutcome.Retired, Assert.Single((await next.Store.RetireTablesOutsideModelAsync(Apply)).Tables).Outcome);
    }

    [PostgresFact]
    public async Task A_lock_it_cannot_get_in_time_skips_the_table_and_changes_nothing()
    {
        await using var harness = await CreateAsync();
        var next = await harness.StartServerAsync(model: ConfigureServer);
        var before = await CaptureObjectsAsync(harness);

        await using (var holder = await harness.DataSource.OpenConnectionAsync())
        {
            await using var transaction = await holder.BeginTransactionAsync();
            await using (var lockTable = new NpgsqlCommand("""LOCK TABLE farm."Reading" IN ACCESS SHARE MODE""", holder, transaction))
            {
                await lockTable.ExecuteNonQueryAsync();
            }

            var started = System.Diagnostics.Stopwatch.StartNew();
            var kept = Assert.Single((await next.Store.RetireTablesOutsideModelAsync(new G9CPostgresRetirementOptions
            {
                Apply = true, QuietPeriod = TimeSpan.Zero, LockTimeout = TimeSpan.FromMilliseconds(300)
            })).Tables);

            Assert.Equal(G9EPostgresRetirementOutcome.SkippedLockTimeout, kept.Outcome);
            Assert.True(started.Elapsed < TimeSpan.FromSeconds(10), $"The retirement waited {started.Elapsed}.");
            Assert.Equal(before, await CaptureObjectsAsync(harness));
            await transaction.RollbackAsync();
        }

        Assert.Equal(G9EPostgresRetirementOutcome.Retired, Assert.Single((await next.Store.RetireTablesOutsideModelAsync(Apply)).Tables).Outcome);
    }

    [PostgresFact]
    public async Task A_node_whose_model_still_has_the_table_keeps_it_and_keeps_working()
    {
        await using var harness = await CreateAsync();
        var site = Guid.NewGuid();
        await harness.InsertSiteAsync(site, "North");
        await InsertReadingsAsync(harness, site, 2);
        await using var client = await harness.CreateClientAsync(clientModel: ClientWithReadings);
        await client.Engine.SubscribeAsync("site-readings", SitePots(site));
        await client.SyncOkAsync();
        Assert.Equal(2, await client.CountAsync("Reading"));

        // The next deployment runs beside the old node (which recorded its model at startup) and is asked to retire with the defaults.
        var next = await harness.StartServerAsync(model: ConfigureServer);
        var dryRun = Assert.Single((await next.Store.RetireTablesOutsideModelAsync()).Tables);
        var applied = Assert.Single((await next.Store.RetireTablesOutsideModelAsync(new G9CPostgresRetirementOptions { Apply = true })).Tables);

        Assert.Equal(G9EPostgresRetirementOutcome.SkippedRecentlySeen, dryRun.Outcome);
        Assert.Equal(G9EPostgresRetirementOutcome.SkippedRecentlySeen, applied.Outcome);
        Assert.NotNull(applied.LastSeenUtc);
        Assert.Equal(new CaptureObjects(true, true, 4, 4, true, 0), await CaptureObjectsAsync(harness));

        // The old node still captures and serves the table.
        await InsertReadingsAsync(harness, site, 1, first: 100);
        await client.SyncOkAsync();
        Assert.Equal(3, await client.CountAsync("Reading"));
    }

    /// <summary>In the suite's capture mode (<c>G9SYNC_TEST_CAPTURE</c>): the WAL run proves the re-registration is seeded and published too.</summary>
    [PostgresFact]
    public async Task A_table_registered_again_is_a_new_table_and_a_device_gets_every_row()
    {
        await using var harness = await CreateAsync(walCapture: null);
        var wal = harness.UsesWal;
        var site = Guid.NewGuid();
        await harness.InsertSiteAsync(site, "North");
        await InsertReadingsAsync(harness, site, 5);
        await harness.WaitForCaptureAsync();
        await using var client = await harness.CreateClientAsync(clientModel: ClientWithReadings);
        await client.Engine.SubscribeAsync("site-readings", SitePots(site));
        await client.SyncOkAsync();
        Assert.Equal(5, await client.CountAsync("Reading"));
        var oldId = await RegisteredIdAsync(harness);

        // The next deployment leaves readings out; the old node is gone; its capture is retired.
        if (wal) await harness.StopCaptureAsync();
        var next = await harness.StartServerAsync(model: ConfigureServer);
        Assert.Equal(G9EPostgresRetirementOutcome.Retired, Assert.Single((await next.Store.RetireTablesOutsideModelAsync(Apply)).Tables).Outcome);

        // Written while nothing captures the table: none of this is tracked.
        for (var i = 0; i < 3; i++) await next.ExecAsync("""INSERT INTO farm."Reading" ("Id", "SiteId", "Value") VALUES ($1, $2, $3)""", Guid.NewGuid(), site, 50 + i);
        await next.ExecAsync("""UPDATE farm."Reading" SET "Value" = 999 WHERE "Value" = 1""");
        await next.ExecAsync("""DELETE FROM farm."Reading" WHERE "Value" = 2""");
        if (wal) await next.StopCaptureAsync();

        // A later deployment syncs readings again: a NEW registration, with a removal horizon.
        var readded = await harness.StartServerAsync(model: WithReadings);
        var newId = await RegisteredIdAsync(harness);
        Assert.NotEqual(oldId, newId);
        Assert.Equal(true, await ScalarAsync(harness, "SELECT max_removed_xid IS NOT NULL FROM g9sync.tables WHERE table_name = 'Reading'"));

        // The device still holds its old cursor and the same definition: it must not take a delta that skips the writes above.
        client.InMemory.Engine = readded.Engine;
        await client.SyncUntilSettledAsync();

        var server = await ReadingsAsync(harness);
        Assert.Equal(7, server.Count);
        Assert.Equal(server.Count, await client.CountAsync("Reading"));
        foreach (var (id, value) in server)
        {
            Assert.Equal((long)value, await client.ScalarAsync("SELECT Value FROM Reading WHERE Id = $p0", Key(id)));
        }
    }

    [PostgresFact]
    public async Task The_reviewed_install_script_registers_a_retired_table_again_as_a_new_table()
    {
        await using var harness = await CreateAsync();
        var oldId = await RegisteredIdAsync(harness);
        var next = await harness.StartServerAsync(model: ConfigureServer);
        Assert.Equal(G9EPostgresRetirementOutcome.Retired, Assert.Single((await next.Store.RetireTablesOutsideModelAsync(Apply)).Tables).Outcome);

        // AutoInstall off: the DBA applies the script of the model that has the table again.
        var script = await harness.Services.GetRequiredService<G9CPostgresSyncStore>().GenerateInstallScriptAsync();
        await harness.ExecServerAsync(script);

        Assert.NotEqual(oldId, await RegisteredIdAsync(harness));
        Assert.Equal(true, await ScalarAsync(harness, "SELECT max_removed_xid IS NOT NULL FROM g9sync.tables WHERE table_name = 'Reading'"));
        Assert.Equal(false, await ScalarAsync(harness, "SELECT max_removed_xid IS NOT NULL FROM g9sync.tables WHERE table_name = 'Pot'"));
        Assert.Equal(new CaptureObjects(true, true, 4, 4, true, 1), await CaptureObjectsAsync(harness));
    }

    // ================================================================ helpers

    private sealed record CaptureObjects(bool Tracking, bool KeySet, long Functions, long Triggers, bool Registered, long RetiredRows);

    private static async Task<CaptureObjects> CaptureObjectsAsync(SyncHarness harness) => new(
        (bool)(await ScalarAsync(harness, """SELECT to_regclass('g9sync."farm__Reading"') IS NOT NULL"""))!,
        (bool)(await ScalarAsync(harness, """SELECT to_regclass('g9sync."farm__Reading_keys"') IS NOT NULL"""))!,
        (long)(await ScalarAsync(harness, """SELECT count(*) FROM pg_proc WHERE proname LIKE 'farm\_\_Reading\_\_%'"""))!,
        (long)(await ScalarAsync(harness,
            """SELECT count(*) FROM pg_trigger WHERE NOT tgisinternal AND tgrelid = coalesce(to_regclass('farm."Reading"'), 0::oid)"""))!,
        (bool)(await ScalarAsync(harness, "SELECT EXISTS (SELECT 1 FROM g9sync.tables WHERE schema_name = 'farm' AND table_name = 'Reading')"))!,
        (long)(await ScalarAsync(harness, "SELECT count(*) FROM g9sync.retired_tables"))!);

    private static async Task<int> RegisteredIdAsync(SyncHarness harness) =>
        (int)(await ScalarAsync(harness, "SELECT table_id FROM g9sync.tables WHERE schema_name = 'farm' AND table_name = 'Reading'"))!;

    private static async Task<object?> ScalarAsync(SyncHarness harness, string sql)
    {
        await using var command = harness.DataSource.CreateCommand(sql);
        return await command.ExecuteScalarAsync();
    }

    private static async Task InsertReadingsAsync(SyncHarness harness, Guid site, int count, int first = 1)
    {
        for (var i = 0; i < count; i++)
        {
            await harness.ExecServerAsync("""INSERT INTO farm."Reading" ("Id", "SiteId", "Value") VALUES ($1, $2, $3)""", Guid.NewGuid(), site, first + i);
        }

        await harness.WaitForCaptureAsync();
    }

    private static async Task<List<(Guid Id, int Value)>> ReadingsAsync(SyncHarness harness)
    {
        var rows = new List<(Guid, int)>();
        await using var command = harness.DataSource.CreateCommand("""SELECT "Id", "Value" FROM farm."Reading" ORDER BY "Value" """);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) rows.Add((reader.GetGuid(0), reader.GetInt32(1)));
        return rows;
    }
}
