using G9SyncData.Client.Runs;
using G9SyncData.Client.SignalR;
using G9SyncData.Client.Storage;
using G9SyncData.IntegrationTests.Infrastructure;
using G9SyncData.Server.Model;
using static G9SyncData.IntegrationTests.Infrastructure.TestSchema;

namespace G9SyncData.IntegrationTests.Conflicts;

/// <summary>
///     ADR-0090 (1.5.32): giving ONE refused row up for the server's copy costs that row, not its subscriptions. A field report measured
///     <c>revertRejected</c> on one row of a large farm: five subscriptions were marked NeedsReconcile and the sync that followed applied
///     145,542 rows in 11 minutes - the reconciliations run before the pull, so they fetched key by key every row the server had changed
///     since the device's cursor. Now the row waits at version -1 and the next pulling run fetches it BY KEY: no digest, no listing, no
///     reconcile call, cursors untouched. The TypeScript twin: <c>js/packages/syncdata/test/interop/revertByKey.test.ts</c>.
/// </summary>
public sealed class RevertByKeyTests(ITestOutputHelper output)
{
    private const int Pots = 2_000;

    [PostgresFact]
    public async Task Reverting_one_refused_row_fetches_it_by_key_without_reconciling_and_the_pull_still_brings_server_changes()
    {
        await using var harness = await SyncHarness.CreateAsync(output, transport: SyncTransportKind.SignalR,
            model: m => ConfigureServer(m, new ServerModelOptions(G9EConflictPolicy.ServerWins)));
        var site = Guid.NewGuid();
        await harness.InsertSiteAsync(site, "North");
        await harness.InsertPotsAsync(site, Pots);
        var recorder = new CallRecorder(new G9CSignalRSyncTransport(new G9CSignalRSyncTransportOptions { Url = harness.HubUrl! }));
        await using var client = await harness.CreateClientAsync(store: s => s.KeepLostConflicts = true, transportFactory: () => recorder);
        await client.Engine.SubscribeAsync("sites");
        await client.Engine.SubscribeAsync("site-pots", SitePots(site));
        await client.SyncOkAsync();
        var ids = await harness.PotIdsAsync(site);
        var (pot, other) = (ids[0], ids[1]);

        // A refused edit: ServerWins against a server-side change of the same row.
        await harness.ExecServerAsync("""UPDATE farm."Pot" SET "Note" = 'office' WHERE "Id" = $1""", pot);
        await client.ExecAsync("UPDATE Pot SET Note = 'field' WHERE Id = $p0", Key(pot));
        var refused = await client.SyncAsync();
        Assert.True(refused.Outcome == G9ESyncOutcome.CompletedWithRejections, SyncClient.Describe(refused));
        Assert.Equal("field", await client.ScalarAsync("SELECT Note FROM Pot WHERE Id = $p0", Key(pot)));
        // Meanwhile the server changes another row of the subscription: the pull, not the revert, brings it.
        await harness.ExecServerAsync("""UPDATE farm."Pot" SET "Note" = 'changed on the server' WHERE "Id" = $1""", other);

        Assert.Equal(1, await client.Engine.RevertRejectedAsync("Pot", Key(pot)));
        Assert.DoesNotContain(await client.Engine.GetSubscriptionsAsync(), s => s.State == G9ESubscriptionState.NeedsReconcile);

        // The app's «server's version»: a run that pulls, with no subscription selected.
        recorder.Calls.Clear();
        var revert = await client.Engine.SyncAsync(new G9CSyncRequest { Push = false, Subscriptions = [] });
        foreach (var (operation, count) in recorder.Calls) output.WriteLine($"revert: {operation} x{count}");
        Assert.True(revert.Outcome == G9ESyncOutcome.Succeeded, SyncClient.Describe(revert));
        Assert.Equal(0, recorder.Calls.GetValueOrDefault("reconcile"));
        Assert.Equal(1, recorder.Calls.GetValueOrDefault("fetch"));
        Assert.Equal(1, revert.Changes.Upserts);
        Assert.Equal("office", await client.ScalarAsync("SELECT Note FROM Pot WHERE Id = $p0", Key(pot)));
        Assert.Equal(0L, await client.ScalarAsync("SELECT count(*) FROM g9_rows WHERE server_ver = -1"));
        Assert.Empty(await client.Engine.GetRejectionsAsync());

        // Nothing left to fetch; the next ordinary sync is a delta that brings the server's change, still without a reconciliation.
        recorder.Calls.Clear();
        var next = await client.SyncOkAsync();
        Assert.Equal(0, recorder.Calls.GetValueOrDefault("reconcile"));
        Assert.Equal(0, recorder.Calls.GetValueOrDefault("fetch"));
        Assert.True(next.Downloaded >= 1);
        Assert.Equal("changed on the server", await client.ScalarAsync("SELECT Note FROM Pot WHERE Id = $p0", Key(other)));
    }
}
