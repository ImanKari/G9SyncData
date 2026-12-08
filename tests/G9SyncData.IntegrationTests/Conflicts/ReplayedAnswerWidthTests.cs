using G9SyncData.Client.Model;
using G9SyncData.Client.Runs;
using G9SyncData.IntegrationTests.Infrastructure;
using G9SyncData.Protocol;
using G9SyncData.Server.Model;
using G9SyncData.Testing;
using Microsoft.Data.Sqlite;
using static G9SyncData.IntegrationTests.Infrastructure.TestSchema;

namespace G9SyncData.IntegrationTests.Conflicts;

/// <summary>
///     ADR-0092 (1.5.34): a device pushed a batch under an OLDER model and lost the answer; the app was updated (a synced column added)
///     and kept its database and client id. The server replays the batch's stored answer - its canonical rows in the old width - and the
///     device failed every sync with "Pot: the frame has 6 columns, 7 were negotiated", its pending rows stuck for good (a field report:
///     the upgrade of an app from one client to another, 26 rows). Now such a section is not applied: its rows are fetched again by key in
///     the same run. The store twins: <c>SqliteSyncStoreTests</c>, <c>js/packages/syncdata/test/replayedAnswerWidth.test.ts</c>.
/// </summary>
public sealed class ReplayedAnswerWidthTests(ITestOutputHelper output)
{
    /// <summary><see cref="TestSchema.Client" /> before Weight was added.</summary>
    private static readonly G9CSyncClientModel OldModel = new G9CSyncClientModelBuilder()
        .Table("farm.Site", "Site", t => t
            .Key("Id")
            .Column("Name", G9ESyncColumnType.String, nullable: false)
            .Column("IsActive", G9ESyncColumnType.Boolean, nullable: false))
        .Table("farm.Pot", "Pot", t => t
            .Key("Id")
            .Column("SiteId", G9ESyncColumnType.Guid, nullable: false)
            .Column("Code", G9ESyncColumnType.String, nullable: false)
            .Column("Status", G9ESyncColumnType.Int32, nullable: false)
            .Column("PlantedAt", G9ESyncColumnType.DateTime)
            .Column("Note", G9ESyncColumnType.String)
            .Column("IsDeleted", G9ESyncColumnType.Boolean, nullable: false)
            .Index(null, false, "SiteId"))
        .Build();

    [PostgresFact]
    public async Task A_lost_answer_replayed_after_an_app_update_that_added_a_column_does_not_stick_the_device()
    {
        await using var harness = await SyncHarness.CreateAsync(output, model: m => ConfigureServer(m, new ServerModelOptions(G9EConflictPolicy.ServerWins)));
        var site = Guid.NewGuid();
        await harness.InsertSiteAsync(site, "North");
        await harness.InsertPotsAsync(site, 5);
        var ids = await harness.PotIdsAsync(site);
        var (conflicted, edited) = (ids[0], ids[1]);
        await harness.ExecServerAsync("""UPDATE farm."Pot" SET "Weight" = 7.5 WHERE "Id" = ANY($1)""", new[] { conflicted, edited });

        var before = await harness.CreateClientAsync(clientModel: OldModel);
        await before.Engine.SubscribeAsync("sites");
        await before.Engine.SubscribeAsync("site-pots", SitePots(site));
        await before.SyncOkAsync();

        // A conflict the server wins (so the answer carries a canonical row) and a plain edit; the answer to the push is lost every time.
        await harness.ExecServerAsync("""UPDATE farm."Pot" SET "Note" = 'office' WHERE "Id" = $1""", conflicted);
        await before.ExecAsync("UPDATE Pot SET Note = 'field' WHERE Id = $p0", Key(conflicted));
        await before.ExecAsync("UPDATE Pot SET Status = 4 WHERE Id = $p0", Key(edited));
        before.InMemory.Faults.FailAfter(G9ETransportOperation.Push, 100);
        var lost = await before.SyncAsync();
        Assert.NotEqual(G9ESyncOutcome.Succeeded, lost.Outcome);
        Assert.Equal(4, await harness.ScalarServerAsync<int>("""SELECT "Status" FROM farm."Pot" WHERE "Id" = $1""", edited));
        var clientId = await before.ScalarAsync("SELECT value FROM g9_meta WHERE key = 'client_id'");

        // The update: the same database file and client id, a model with one more synced column.
        await using var after = await harness.CreateClientAsync(clientModel: TestSchema.Client, prepareDatabase: async path =>
        {
            await using var source = new SqliteConnection("Data Source=" + before.DatabasePath);
            await using var target = new SqliteConnection("Data Source=" + path);
            await source.OpenAsync();
            await target.OpenAsync();
            source.BackupDatabase(target);
        });
        await before.DisposeAsync();
        Assert.Equal(clientId, await after.ScalarAsync("SELECT value FROM g9_meta WHERE key = 'client_id'"));

        var replayed = await after.SyncAsync();
        Assert.True(replayed.Outcome == G9ESyncOutcome.Succeeded, SyncClient.Describe(replayed));
        Assert.Equal(1, after.InMemory.CallCount(G9ETransportOperation.Push));
        Assert.Equal(1, after.InMemory.CallCount(G9ETransportOperation.FetchRows));
        Assert.Equal("office", await after.ScalarAsync("SELECT Note FROM Pot WHERE Id = $p0", Key(conflicted)));
        Assert.Equal(7.5, Convert.ToDouble(await after.ScalarAsync("SELECT Weight FROM Pot WHERE Id = $p0", Key(conflicted))));
        Assert.Equal(4L, await after.ScalarAsync("SELECT Status FROM Pot WHERE Id = $p0", Key(edited)));
        Assert.Equal(0L, await after.ScalarAsync("SELECT count(*) FROM g9_rows WHERE server_ver = -1 OR dirty <> 0"));
        Assert.Equal(0, (await after.Engine.GetPendingSummaryAsync()).TotalRows);
        Assert.Empty(await after.Engine.GetRejectionsAsync());

        // And the device stays well: the next run is ordinary.
        await after.SyncOkAsync();
    }
}
