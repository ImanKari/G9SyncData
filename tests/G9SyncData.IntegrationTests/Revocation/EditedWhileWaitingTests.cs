using G9SyncData.Client.Runs;
using G9SyncData.IntegrationTests.Infrastructure;
using G9SyncData.Protocol;
using static G9SyncData.IntegrationTests.Infrastructure.TestSchema;

namespace G9SyncData.IntegrationTests.Revocation;

/// <summary>
///     A row marked for the server's copy (<c>server_ver = -1</c>) and edited before the copy came (ADR-0107, LES-0115). The mark used to
///     erase the version the edit is based on, and writing -1 into the push threw: every later run of the device failed, whatever it was for.
/// </summary>
public sealed class EditedWhileWaitingTests(ITestOutputHelper output)
{
    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]   // marked by a version that kept no base: a phone in the field that is stuck now
    public async Task An_edit_and_a_delete_of_waiting_rows_go_up_and_the_offices_values_come_down(bool markedByAnOlderVersion)
    {
        await using var harness = await SyncHarness.CreateAsync(output);
        var site = Guid.NewGuid();
        await harness.InsertSiteAsync(site, "North");
        await harness.InsertPotsAsync(site, 5);
        await using var client = await harness.CreateSubscribedClientAsync(site);
        var pots = await harness.PotIdsAsync(site);

        Assert.Equal(5, await client.Engine.RefetchRowsAsync("Pot"));
        if (markedByAnOlderVersion) await client.ExecAsync("UPDATE g9_rows SET base_ver = NULL");
        await harness.ExecServerAsync("""UPDATE farm."Pot" SET "Note" = 'office' WHERE "Id" = $1""", pots[0]);
        await client.ExecAsync("UPDATE Pot SET Status = 7 WHERE Id = $p0", Key(pots[0]));   // another column than the office's
        await client.ExecAsync("UPDATE Pot SET Status = 8 WHERE Id = $p0", Key(pots[1]));
        await client.ExecAsync("DELETE FROM Pot WHERE Id = $p0", Key(pots[2]));

        await client.SyncOkAsync();
        await client.SyncOkAsync();

        Assert.Equal("office", await client.ScalarAsync("SELECT Note FROM Pot WHERE Id = $p0", Key(pots[0])));
        Assert.Equal(0L, await client.ScalarAsync("SELECT count(*) FROM g9_rows WHERE server_ver < 0 AND deleted = 0"));
        if (markedByAnOlderVersion) return;   // it syncs again; which edits win is decided on the best base there is (TypeScript asks the server)
        Assert.Empty(await client.Engine.GetRejectionsAsync());
        Assert.Equal(0, (await client.Engine.GetPendingSummaryAsync()).TotalRows);
        Assert.Equal(7, await harness.ScalarServerAsync<int>("""SELECT "Status" FROM farm."Pot" WHERE "Id" = $1""", pots[0]));
        Assert.Equal("office", await harness.ScalarServerAsync<string>("""SELECT "Note" FROM farm."Pot" WHERE "Id" = $1""", pots[0]));
        Assert.Equal(8, await harness.ScalarServerAsync<int>("""SELECT "Status" FROM farm."Pot" WHERE "Id" = $1""", pots[1]));
        Assert.Equal(4L, await harness.ScalarServerAsync<long>("""SELECT count(*) FROM farm."Pot" """));
        Assert.Equal("office", await client.ScalarAsync("SELECT Note FROM Pot WHERE Id = $p0", Key(pots[0])));
        Assert.Equal(7L, await client.ScalarAsync("SELECT Status FROM Pot WHERE Id = $p0", Key(pots[0])));
        Assert.Equal(0L, await client.ScalarAsync("SELECT count(*) FROM g9_rows WHERE server_ver < 0 AND deleted = 0"));
    }

    [PostgresFact]
    public async Task An_accepted_edit_does_not_end_the_wait_for_the_other_columns()
    {
        await using var harness = await SyncHarness.CreateAsync(output);
        var site = Guid.NewGuid();
        await harness.InsertSiteAsync(site, "North");
        await harness.InsertPotsAsync(site, 1);
        await harness.ExecServerAsync("""UPDATE farm."Pot" SET "Note" = 'served' """);
        await using var client = await harness.CreateSubscribedClientAsync(site);

        // The device's Note is not the server's and no version says so: exactly what a refetch is for.
        await client.ExecAsync("UPDATE g9_ctx SET applying = 1; UPDATE Pot SET Note = 'stale'; UPDATE g9_ctx SET applying = 0");
        await client.Engine.RefetchRowsAsync("Pot");
        await client.ExecAsync("UPDATE Pot SET Status = 3");
        await client.SyncOkAsync(new G9CSyncRequest { Pull = false });

        Assert.Equal(3, await harness.ScalarServerAsync<int>("""SELECT "Status" FROM farm."Pot" """));
        Assert.Equal(-1L, await client.ScalarAsync("SELECT server_ver FROM g9_rows WHERE tid = (SELECT tid FROM g9_tables WHERE local_name = 'Pot')"));
        await client.SyncOkAsync();
        Assert.Equal("served", await client.ScalarAsync("SELECT Note FROM Pot"));
        Assert.Equal(3L, await client.ScalarAsync("SELECT Status FROM Pot"));
    }

    [PostgresFact]
    public async Task A_refusal_given_up_offline_and_edited_again_goes_up()
    {
        await using var harness = await SyncHarness.CreateAsync(output);
        var site = Guid.NewGuid();
        await harness.InsertSiteAsync(site, "North");
        await harness.InsertPotsAsync(site, 2);
        await using var client = await harness.CreateSubscribedClientAsync(site);
        var pots = await harness.PotIdsAsync(site);
        await client.ExecAsync("UPDATE Pot SET Status = 5 WHERE Id = $p0", Key(pots[0]));
        await client.ExecAsync("UPDATE g9_rows SET rejected = 1 WHERE pk = $p0", Key(pots[0]));

        Assert.Equal(1, await client.Engine.RevertRejectedAsync("Pot", Key(pots[0])));
        await client.ExecAsync("UPDATE Pot SET Status = 6 WHERE Id = $p0", Key(pots[0]));
        await client.SyncOkAsync();

        Assert.Empty(await client.Engine.GetRejectionsAsync());
        Assert.Equal(6, await harness.ScalarServerAsync<int>("""SELECT "Status" FROM farm."Pot" WHERE "Id" = $1""", pots[0]));
    }

    [PostgresFact]
    public async Task A_row_that_cannot_be_written_is_refused_alone_and_the_others_go_up()
    {
        await using var harness = await SyncHarness.CreateAsync(output);
        var site = Guid.NewGuid();
        await harness.InsertSiteAsync(site, "North");
        await harness.InsertPotsAsync(site, 3);
        await using var client = await harness.CreateSubscribedClientAsync(site);
        var pots = await harness.PotIdsAsync(site);
        await client.ExecAsync("UPDATE Pot SET Status = 1 WHERE Id = $p0", Key(pots[0]));
        await client.ExecAsync("INSERT INTO Pot (Id, SiteId, Code, Status) VALUES ('not-a-guid', $p0, 'BAD', 0)", Key(site));
        await client.ExecAsync("DELETE FROM Pot WHERE Id = $p0", Key(pots[1]));
        await client.ExecAsync("UPDATE Pot SET Status = 2 WHERE Id = $p0", Key(pots[2]));

        Assert.Equal(G9ESyncOutcome.CompletedWithRejections, (await client.Engine.SyncAsync(new G9CSyncRequest())).Outcome);

        var refused = Assert.Single(await client.Engine.GetRejectionsAsync());
        Assert.Equal("not-a-guid", refused.Key);
        Assert.Equal(G9SyncErrorCodes.RejectMalformed, refused.Code);
        Assert.Equal(1, await harness.ScalarServerAsync<int>("""SELECT "Status" FROM farm."Pot" WHERE "Id" = $1""", pots[0]));
        Assert.Equal(2, await harness.ScalarServerAsync<int>("""SELECT "Status" FROM farm."Pot" WHERE "Id" = $1""", pots[2]));
        Assert.Equal(2L, await harness.ScalarServerAsync<long>("""SELECT count(*) FROM farm."Pot" """));
    }
}
