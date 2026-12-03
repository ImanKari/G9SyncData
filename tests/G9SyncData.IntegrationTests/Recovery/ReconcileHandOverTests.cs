using G9SyncData.Client.Runs;
using G9SyncData.IntegrationTests.Infrastructure;
using G9SyncData.Testing;
using Xunit.Abstractions;
using static G9SyncData.IntegrationTests.Infrastructure.TestSchema;

namespace G9SyncData.IntegrationTests.Recovery;

/// <summary>
///     A reconciliation the server judges a download (ADR-0083): it lists no key, the device marks its rows unconfirmed, the snapshot
///     pull of the same run confirms what the server still has and the sweep moves out the rest. And a repair cut short keeps the
///     bucket groups it already applied.
/// </summary>
public sealed class ReconcileHandOverTests(ITestOutputHelper output)
{
    /// <summary>Removes rows behind the library's back: no tombstone, no metadata - the device simply no longer has them.</summary>
    private const string LoseRows =
        "UPDATE g9_ctx SET applying = 1; " +
        "DELETE FROM g9_rows WHERE pk IN (SELECT Id FROM Pot WHERE Code >= $p0); DELETE FROM Pot WHERE Code >= $p0; " +
        "UPDATE g9_ctx SET applying = 0";

    /// <summary>A member row the server never had (a row of another database): metadata copied from a real one, applied unseen.</summary>
    private const string AddStranger =
        "UPDATE g9_ctx SET applying = 1; " +
        "INSERT INTO Pot (Id, SiteId, Code, Status, IsDeleted) VALUES ($p0, $p1, $p2, 0, 0); " +
        "INSERT INTO g9_rows (tid, pk, server_ver, subs) SELECT tid, $p0, server_ver, subs FROM g9_rows WHERE pk = (SELECT Id FROM Pot WHERE Code = 'P00001'); " +
        "UPDATE g9_ctx SET applying = 0";

    [PostgresFact]
    public async Task A_large_difference_is_handed_over_to_a_snapshot_and_rows_the_server_lacks_are_swept()
    {
        await using var harness = await SyncHarness.CreateAsync(output, o => o.ReconcileHandOverMinRows = 0);
        var site = Guid.NewGuid();
        await harness.InsertSiteAsync(site, "North");
        await harness.InsertPotsAsync(site, 23);
        await using var client = await harness.CreateSubscribedClientAsync(site);
        var strangers = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        for (var i = 0; i < strangers.Length; i++) await client.ExecAsync(AddStranger, Key(strangers[i]), Key(site), "A" + i);
        await client.ExecAsync(LoseRows, "P00005");
        Assert.Equal(4 + strangers.Length, await client.CountAsync("Pot"));

        // A pending change of a row the server has: pushed first, never lost to the hand-over.
        await client.ExecAsync("UPDATE Pot SET Note = 'kept' WHERE Code = 'P00002'");

        var fetches = client.InMemory.CallCount(G9ETransportOperation.FetchRows);
        await client.SyncOkAsync(new G9CSyncRequest { ForceReconcile = true });

        Assert.Equal(fetches, client.InMemory.CallCount(G9ETransportOperation.FetchRows));
        Assert.Equal(23, await client.CountAsync("Pot"));
        foreach (var stranger in strangers) Assert.False(await client.ExistsAsync("Pot", stranger));
        Assert.Equal(0L, await client.ScalarAsync("SELECT count(*) FROM g9_rows WHERE unconfirmed <> 0"));
        Assert.Equal("kept", await harness.ScalarServerAsync<string>("""SELECT "Note" FROM farm."Pot" WHERE "Code" = 'P00002' AND "SiteId" = $1""", site));
        Assert.Equal("kept", await client.ScalarAsync("SELECT Note FROM Pot WHERE Code = 'P00002'"));
        var subscription = (await client.Store.GetSubscriptionsAsync(CancellationToken.None)).Single(s => s.Name == "site-pots");
        Assert.NotNull(subscription.Cursor);

        var again = await client.SyncOkAsync(new G9CSyncRequest { ForceReconcile = true });
        Assert.Equal(0, again.Changes.Total);
    }

    [PostgresFact]
    public async Task A_small_difference_is_still_repaired_key_by_key()
    {
        await using var harness = await SyncHarness.CreateAsync(output, o => o.ReconcileHandOverMinRows = 0);
        var site = Guid.NewGuid();
        await harness.InsertSiteAsync(site, "North");
        await harness.InsertPotsAsync(site, 23);
        await using var client = await harness.CreateSubscribedClientAsync(site);
        await client.ExecAsync(LoseRows, "P00023");

        var fetches = client.InMemory.CallCount(G9ETransportOperation.FetchRows);
        var result = await client.SyncOkAsync(new G9CSyncRequest { ForceReconcile = true });

        Assert.True(client.InMemory.CallCount(G9ETransportOperation.FetchRows) > fetches, "one row of 23 is a repair, not a download");
        Assert.Equal(1, result.Changes.Upserts);
        Assert.Equal(23, await client.CountAsync("Pot"));
    }

    [PostgresFact]
    public async Task A_repair_cut_short_keeps_the_groups_it_applied()
    {
        await using var harness = await SyncHarness.CreateAsync(output);
        var site = Guid.NewGuid();
        await harness.InsertSiteAsync(site, "North");
        await harness.InsertPotsAsync(site, 23);
        await using var client = await harness.CreateSubscribedClientAsync(site, o =>
        {
            o.FetchKeysPerRequest = 5;
            o.ReconcileApplyRows = 5;
            o.MaxRetries = 0;
        });
        await client.ExecAsync(LoseRows, "P00004");
        var before = await client.CountAsync("Pot");

        // The first fetch completes, every later one breaks at once.
        client.InMemory.Faults.BreakStreamAfter(G9ETransportOperation.FetchRows, int.MaxValue).BreakStreamAfter(G9ETransportOperation.FetchRows, 0, times: 8);
        var broken = await client.SyncAsync(new G9CSyncRequest { ForceReconcile = true });
        Assert.NotEqual(G9ESyncOutcome.Succeeded, broken.Outcome);
        var kept = await client.CountAsync("Pot");
        Assert.True(kept > before, $"the first group stays applied: {before} -> {kept}");
        Assert.True(kept < 23, "the test needs an interrupted repair");

        client.InMemory.Faults.Clear();
        await client.SyncOkAsync(new G9CSyncRequest { ForceReconcile = true });
        Assert.Equal(23, await client.CountAsync("Pot"));
    }
}
