using G9SyncData.Client.Runs;
using G9SyncData.IntegrationTests.Infrastructure;
using G9SyncData.Protocol;
using G9SyncData.Server.Model;
using G9SyncData.Testing;
using static G9SyncData.IntegrationTests.Infrastructure.TestSchema;

namespace G9SyncData.IntegrationTests.Writes;

/// <summary>
///     A row whose writable scope runs through a row of a LATER table in the same push (the reference app: a new Tree is in the farm only
///     through the Placement planted with it). Post-write authorisation is judged once the whole push is applied (LES-0062);
///     deletes go child-first, before the upserts, and are authorised by the scope the row had before the push (LES-0063).
/// </summary>
public sealed class CrossTableWriteScopeTests(ITestOutputHelper output)
{
    [PostgresFact]
    public async Task A_new_parent_whose_scope_runs_through_a_child_in_the_same_push_is_accepted()
    {
        await using var harness = await CreateHarnessAsync();
        await using var client = await harness.CreateClientAsync();
        await client.Engine.SubscribeAsync("owned");
        await client.SyncOkAsync();

        var site = Guid.NewGuid();
        var pot = Guid.NewGuid();
        await client.ExecAsync("INSERT INTO Site (Id, Name, IsActive) VALUES ($p0, 'New', 1)", Key(site));
        await client.ExecAsync("INSERT INTO Pot (Id, SiteId, Code, Status, IsDeleted) VALUES ($p0, $p1, 'OWN-1', 0, 0)", Key(pot), Key(site));

        var result = await client.SyncOkAsync();
        Assert.Equal(2, result.Pushed);
        Assert.Empty(await client.Engine.GetRejectionsAsync());
        Assert.Equal(0, (await client.Engine.GetPendingSummaryAsync()).TotalRows);
        Assert.Equal(1L, await harness.ScalarServerAsync<long>("""SELECT count(*) FROM farm."Site" WHERE "Id" = $1""", site));
        Assert.Equal(1L, await harness.ScalarServerAsync<long>("""SELECT count(*) FROM farm."Pot" WHERE "Id" = $1""", pot));
    }

    [PostgresFact]
    public async Task A_parent_that_still_ends_outside_is_rejected_with_its_child_and_the_rest_of_the_push_lands()
    {
        await using var harness = await CreateHarnessAsync();
        await using var client = await harness.CreateClientAsync();
        await client.Engine.SubscribeAsync("owned");
        await client.SyncOkAsync();

        var ownSite = Guid.NewGuid();
        var ownPot = Guid.NewGuid();
        var otherSite = Guid.NewGuid();
        var otherPot = Guid.NewGuid();
        const string site = "INSERT INTO Site (Id, Name, IsActive) VALUES ($p0, $p1, 1)";
        const string pot = "INSERT INTO Pot (Id, SiteId, Code, Status, IsDeleted) VALUES ($p0, $p1, $p2, 0, 0)";
        await client.ExecAsync(site, Key(ownSite), "Own");
        await client.ExecAsync(site, Key(otherSite), "Other");
        await client.ExecAsync(pot, Key(ownPot), Key(ownSite), "OWN-1");
        await client.ExecAsync(pot, Key(otherPot), Key(otherSite), "OTHER-1");   // outside: so its site ends outside too

        var result = await client.SyncAsync();
        Assert.Equal(G9ESyncOutcome.CompletedWithRejections, result.Outcome);
        var rejected = (await client.Engine.GetRejectionsAsync()).ToDictionary(r => r.Key, r => r.Code);
        Assert.Equal(new[] { Key(otherSite), Key(otherPot) }.Order(StringComparer.Ordinal), rejected.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(G9SyncErrorCodes.RejectLeavesScope, rejected[Key(otherSite)]);

        Assert.Equal(1L, await harness.ScalarServerAsync<long>("""SELECT count(*) FROM farm."Site" WHERE "Id" = $1""", ownSite));
        Assert.Equal(1L, await harness.ScalarServerAsync<long>("""SELECT count(*) FROM farm."Pot" WHERE "Id" = $1""", ownPot));
        Assert.Equal(0L, await harness.ScalarServerAsync<long>("""SELECT count(*) FROM farm."Site" WHERE "Id" = $1""", otherSite));
        Assert.Equal(0L, await harness.ScalarServerAsync<long>("""SELECT count(*) FROM farm."Pot" WHERE "Id" = $1""", otherPot));
    }

    [PostgresFact]
    public async Task A_parent_written_inside_its_scope_stays_accepted_when_a_later_row_takes_the_scope_away()
    {
        await using var harness = await CreateHarnessAsync();
        var old = Guid.NewGuid();
        var other = Guid.NewGuid();
        var pot = Guid.NewGuid();
        await harness.InsertSiteAsync(old, "Old");
        await harness.InsertSiteAsync(other, "Other");
        await harness.InsertPotAsync(pot, old, "OWN-1");
        await harness.InsertPotAsync(Guid.NewGuid(), other, "OWN-2");
        await using var client = await harness.CreateClientAsync();
        await client.Engine.SubscribeAsync("owned");
        await client.SyncOkAsync();

        // The reference app\'s replant: the old tree is updated (it died) and its placement now holds the new tree. The old tree was inside
        // its scope when written; the placement that moved is checked on its own.
        await client.ExecAsync("UPDATE Site SET Name = 'Old, retired' WHERE Id = $p0", Key(old));
        await client.ExecAsync("UPDATE Pot SET SiteId = $p0 WHERE Id = $p1", Key(other), Key(pot));

        await client.SyncOkAsync();
        Assert.Empty(await client.Engine.GetRejectionsAsync());
        Assert.Equal("Old, retired", await harness.ScalarServerAsync<string>("""SELECT "Name" FROM farm."Site" WHERE "Id" = $1""", old));
        Assert.Equal(other, await harness.ScalarServerAsync<Guid>("""SELECT "SiteId" FROM farm."Pot" WHERE "Id" = $1""", pot));
    }

    [PostgresFact]
    public async Task A_parent_deleted_with_its_children_in_one_push_is_deleted_children_first()
    {
        await using var harness = await CreateHarnessAsync();
        var site = Guid.NewGuid();
        await harness.InsertSiteAsync(site, "North");
        await harness.InsertPotsAsync(site, 3);
        await using var client = await harness.CreateSubscribedClientAsync(site);

        // Pot references Site without ON DELETE: applied parent-first, the site's DELETE fails while its pots still stand.
        await client.ExecAsync("DELETE FROM Pot WHERE SiteId = $p0", Key(site));
        await client.ExecAsync("DELETE FROM Site WHERE Id = $p0", Key(site));

        var result = await client.SyncOkAsync();
        Assert.Equal(4, result.Pushed);
        Assert.Empty(await client.Engine.GetRejectionsAsync());
        Assert.Equal(0L, await harness.ScalarServerAsync<long>("""SELECT count(*) FROM farm."Site" WHERE "Id" = $1""", site));
        Assert.Equal(0L, await harness.ScalarServerAsync<long>("""SELECT count(*) FROM farm."Pot" WHERE "SiteId" = $1""", site));
    }

    [PostgresFact]
    public async Task A_delete_is_authorised_by_the_scope_the_row_had_before_the_push_even_when_its_children_leave_with_it()
    {
        await using var harness = await CreateHarnessAsync();
        var site = Guid.NewGuid();
        var pot = Guid.NewGuid();
        await harness.InsertSiteAsync(site, "Own");
        await harness.InsertPotAsync(pot, site, "OWN-1");
        await using var client = await harness.CreateClientAsync();
        await client.Engine.SubscribeAsync("owned");
        await client.SyncOkAsync();
        Assert.True(await client.ExistsAsync("Site", site));

        // The site is writable only through the pot that is deleted with it (the reference app: a tree and its placement).
        await client.ExecAsync("DELETE FROM Pot WHERE Id = $p0", Key(pot));
        await client.ExecAsync("DELETE FROM Site WHERE Id = $p0", Key(site));

        await client.SyncOkAsync();
        Assert.Empty(await client.Engine.GetRejectionsAsync());
        Assert.Equal(0L, await harness.ScalarServerAsync<long>("""SELECT count(*) FROM farm."Site" WHERE "Id" = $1""", site));
        Assert.Equal(0L, await harness.ScalarServerAsync<long>("""SELECT count(*) FROM farm."Pot" WHERE "Id" = $1""", pot));
    }

    [PostgresFact]
    public async Task Parents_queued_before_all_their_children_and_cut_apart_by_the_batch_size_all_land_in_one_run()
    {
        // The reference app\'s bulk planting (2026-11-15): every new tree was written before every placement, so a batch - a PREFIX of the queue -
        // carried trees whose placements came in the next one. Alone, such a tree is outside every scope (LEAVES-SCOPE) and its
        // placement then lacks its parent (23503): both were parked for ever. ADR-0080: refusals a later row may cure go once more.
        await using var harness = await CreateHarnessAsync();
        await using var client = await harness.CreateClientAsync(o => o.PushBatchRows = 7);
        await client.Engine.SubscribeAsync("owned");
        await client.SyncOkAsync();

        var sites = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var site in sites) await client.ExecAsync("INSERT INTO Site (Id, Name, IsActive) VALUES ($p0, 'New', 1)", Key(site));
        for (var i = 0; i < sites.Length; i++)
        {
            await client.ExecAsync("INSERT INTO Pot (Id, SiteId, Code, Status, IsDeleted) VALUES ($p0, $p1, $p2, 0, 0)", Key(Guid.NewGuid()), Key(sites[i]), $"OWN-{i}");
        }

        var result = await client.SyncOkAsync();
        Assert.Empty(await client.Engine.GetRejectionsAsync());
        Assert.Equal(0, result.Rejected);
        Assert.Equal(0, (await client.Engine.GetPendingSummaryAsync()).TotalRows);
        Assert.Equal(5L, await harness.ScalarServerAsync<long>("""SELECT count(*) FROM farm."Site" WHERE "Id" = ANY($1)""", sites));
        Assert.Equal(5L, await harness.ScalarServerAsync<long>("""SELECT count(*) FROM farm."Pot" WHERE "SiteId" = ANY($1)""", sites));
    }

    [PostgresFact]
    public async Task More_parents_alone_than_one_push_may_reject_are_named_parked_at_once_and_land_with_their_children()
    {
        // Over the rejection cap the server rolls the push back AND names the refused rows (ADR-0078): the device parks them in one
        // round trip instead of halving its batch, the rest of the batch goes at once, and the second round lands the parked parents
        // with their children (ADR-0080). With 12 parents, 12 children and batches of 16 the old halving parked 3 rows per 2 pushes.
        await using var harness = await CreateHarnessAsync(o => o.MaxRejectionsPerPush = 2);
        await using var client = await harness.CreateClientAsync(o => o.PushBatchRows = 16);
        await client.Engine.SubscribeAsync("owned");
        await client.SyncOkAsync();

        var sites = Enumerable.Range(0, 12).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var site in sites) await client.ExecAsync("INSERT INTO Site (Id, Name, IsActive) VALUES ($p0, 'New', 1)", Key(site));
        for (var i = 0; i < sites.Length; i++)
        {
            await client.ExecAsync("INSERT INTO Pot (Id, SiteId, Code, Status, IsDeleted) VALUES ($p0, $p1, $p2, 0, 0)", Key(Guid.NewGuid()), Key(sites[i]), $"OWN-{i}");
        }

        var pushes = client.InMemory.CallCount(G9ETransportOperation.Push);
        var result = await client.SyncOkAsync();
        Assert.Empty(await client.Engine.GetRejectionsAsync());
        Assert.Equal(0, result.Rejected);
        Assert.Equal(12L, await harness.ScalarServerAsync<long>("""SELECT count(*) FROM farm."Site" WHERE "Id" = ANY($1)""", sites));
        Assert.Equal(12L, await harness.ScalarServerAsync<long>("""SELECT count(*) FROM farm."Pot" WHERE "SiteId" = ANY($1)""", sites));

        // 16 rows: 4 parents with children land, 8 alone are named (rolled back) → the 8 sent again land; 8 children lack their parent
        // (named, rolled back, parked); the second round: 8 parents + 8 children in one push. Halving would have needed ~20 pushes.
        Assert.True(client.InMemory.CallCount(G9ETransportOperation.Push) - pushes <= 6,
            $"{client.InMemory.CallCount(G9ETransportOperation.Push) - pushes} pushes");
    }

    [PostgresFact]
    public async Task Parents_resequenced_next_to_their_children_go_in_the_same_batches_and_need_no_second_round()
    {
        // ResequencePendingAsync (1.5.22): what an application does with a queue an older version wrote parents-first - each pair
        // side by side - so every batch carries a parent with its child, whatever the batch size, against any server version.
        await using var harness = await CreateHarnessAsync();
        await using var client = await harness.CreateClientAsync(o => o.PushBatchRows = 2);
        await client.Engine.SubscribeAsync("owned");
        await client.SyncOkAsync();

        var sites = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToArray();
        var pots = sites.Select(_ => Guid.NewGuid()).ToArray();
        foreach (var site in sites) await client.ExecAsync("INSERT INTO Site (Id, Name, IsActive) VALUES ($p0, 'New', 1)", Key(site));
        for (var i = 0; i < sites.Length; i++)
        {
            await client.ExecAsync("INSERT INTO Pot (Id, SiteId, Code, Status, IsDeleted) VALUES ($p0, $p1, $p2, 0, 0)", Key(pots[i]), Key(sites[i]), $"OWN-{i}");
        }

        var order = sites.Zip(pots).SelectMany(p => new[] { ("Site", Key(p.First)), ("Pot", Key(p.Second)) }).ToList();
        order.Add(("Pot", Key(Guid.NewGuid())));   // an unknown key is skipped
        Assert.Equal(8, await client.Engine.ResequencePendingAsync(order));

        var pushes = client.InMemory.CallCount(G9ETransportOperation.Push);
        var result = await client.SyncOkAsync();
        Assert.Equal(0, result.Rejected);
        Assert.Empty(await client.Engine.GetRejectionsAsync());
        Assert.Equal(4, client.InMemory.CallCount(G9ETransportOperation.Push) - pushes);   // 8 rows in batches of 2, nothing refused
        Assert.Equal(4L, await harness.ScalarServerAsync<long>("""SELECT count(*) FROM farm."Pot" WHERE "Id" = ANY($1)""", pots));
    }

    [PostgresFact]
    public async Task A_queue_resequenced_while_a_push_is_in_flight_lands_against_a_server_that_does_not_name_its_refusals()
    {
        // The Galaxy Tab A9 upgrade (2026-11-15): the old app was in the middle of a push when 1.5.22 was installed. The repair skipped
        // every row of the batch in flight - all the parents - so they stayed in front, alone, and an older server's rejection cap
        // made the device halve again. Since 1.5.23 the in-flight rows move too: the very first batch carries pairs.
        await using var harness = await CreateHarnessAsync(o => o.MaxRejectionsPerPush = 2);
        await using var client = await harness.CreateClientAsync(o => { o.PushBatchRows = 8; o.MaxRetries = 0; });
        await client.Engine.SubscribeAsync("owned");
        await client.SyncOkAsync();
        client.InMemory.PushResultFilter = r => r.Error is { Code: G9SyncErrorCodes.RejectTooMany } ? new() { BatchId = r.BatchId, Error = r.Error } : r;

        var sites = Enumerable.Range(0, 6).Select(_ => Guid.NewGuid()).ToArray();
        var pots = sites.Select(_ => Guid.NewGuid()).ToArray();
        foreach (var site in sites) await client.ExecAsync("INSERT INTO Site (Id, Name, IsActive) VALUES ($p0, 'New', 1)", Key(site));
        for (var i = 0; i < sites.Length; i++)
        {
            await client.ExecAsync("INSERT INTO Pot (Id, SiteId, Code, Status, IsDeleted) VALUES ($p0, $p1, $p2, 0, 0)", Key(pots[i]), Key(sites[i]), $"OWN-{i}");
        }

        // A push that never reached the server: the batch stays in flight (inflight_batch_id / inflight_max_seq).
        client.InMemory.Faults.FailBefore(G9ETransportOperation.Push, times: 10);
        Assert.NotEqual(G9ESyncOutcome.Succeeded, (await client.SyncAsync()).Outcome);
        client.InMemory.Faults.Clear();
        Assert.NotNull(await client.ScalarAsync("SELECT value FROM g9_meta WHERE key = 'inflight_max_seq'"));

        var order = sites.Zip(pots).SelectMany(p => new[] { ("Site", Key(p.First)), ("Pot", Key(p.Second)) }).ToList();
        Assert.Equal(12, await client.Engine.ResequencePendingAsync(order));

        var result = await client.SyncOkAsync();
        Assert.Equal(0, result.Rejected);
        Assert.Empty(await client.Engine.GetRejectionsAsync());
        Assert.Equal(6L, await harness.ScalarServerAsync<long>("""SELECT count(*) FROM farm."Pot" WHERE "Id" = ANY($1)""", pots));
    }

    [PostgresFact]
    public async Task A_parent_that_no_later_row_can_bring_into_scope_stays_parked_after_its_one_more_push()
    {
        // The second push is once per run and only for refusals a later row may cure: a row truly outside is refused again, parked,
        // and NOT sent in the next run (it is no longer pending), so a bad row costs one extra push once, never one per run.
        await using var harness = await CreateHarnessAsync();
        await using var client = await harness.CreateClientAsync(o => o.PushBatchRows = 2);
        await client.Engine.SubscribeAsync("owned");
        await client.SyncOkAsync();

        var outside = Guid.NewGuid();
        await client.ExecAsync("INSERT INTO Site (Id, Name, IsActive) VALUES ($p0, 'Outside', 1)", Key(outside));
        var own = Guid.NewGuid();
        await client.ExecAsync("INSERT INTO Site (Id, Name, IsActive) VALUES ($p0, 'Own', 1)", Key(own));
        await client.ExecAsync("INSERT INTO Pot (Id, SiteId, Code, Status, IsDeleted) VALUES ($p0, $p1, 'OWN-1', 0, 0)", Key(Guid.NewGuid()), Key(own));

        var result = await client.SyncAsync();
        Assert.Equal(G9ESyncOutcome.CompletedWithRejections, result.Outcome);
        var refused = Assert.Single(await client.Engine.GetRejectionsAsync());
        Assert.Equal(Key(outside), refused.Key);
        Assert.Equal(G9SyncErrorCodes.RejectLeavesScope, refused.Code);
        Assert.Equal(1L, await harness.ScalarServerAsync<long>("""SELECT count(*) FROM farm."Site" WHERE "Id" = $1""", own));

        var pushes = client.InMemory.CallCount(G9ETransportOperation.Push);
        await client.SyncAsync();
        Assert.Equal(pushes, client.InMemory.CallCount(G9ETransportOperation.Push));
    }

    private Task<SyncHarness> CreateHarnessAsync(Action<G9SyncData.Server.G9CSyncServerOptions>? configure = null) => SyncHarness.CreateAsync(output, configure, model: model =>
    {
        ConfigureServer(model);
        model.Subscription("owned", s => s
            .Include("farm.Site", """EXISTS (SELECT 1 FROM farm."Pot" AS p WHERE p."SiteId" = {row}."Id" AND p."Code" LIKE 'OWN-%')""")
            .Include("farm.Pot", """{row}."Code" LIKE 'OWN-%'"""));
    });
}
