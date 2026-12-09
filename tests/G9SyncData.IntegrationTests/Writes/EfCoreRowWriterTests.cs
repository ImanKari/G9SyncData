using System.Data.Common;
using G9SyncData.Client.Runs;
using G9SyncData.Client.Storage;
using G9SyncData.IntegrationTests.Infrastructure;
using G9SyncData.IntegrationTests.Scopes;
using G9SyncData.Server;
using G9SyncData.Server.EfCore;
using G9SyncData.Server.Pipeline;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using static G9SyncData.IntegrationTests.Infrastructure.TestSchema;

namespace G9SyncData.IntegrationTests.Writes;

/// <summary>
///     Uploads written through the application's DbContext (ADR-0025 row path): the application's own SaveChanges logic runs for
///     device writes, application rejections and database errors are isolated per row, and the conflict policy still decides
///     which columns are written.
/// </summary>
public sealed class EfCoreRowWriterTests(ITestOutputHelper output)
{
    [PostgresFact]
    public async Task Uploads_go_through_SaveChanges_so_the_application_stamps_them_and_the_device_receives_the_stamped_row()
    {
        await using var harness = await CreateHarnessAsync();
        var site = Guid.NewGuid();
        await harness.InsertSiteAsync(site, "North");
        await harness.InsertPotsAsync(site, 2);
        await using var client = await harness.CreateSubscribedClientAsync(site);
        var pots = await harness.PotIdsAsync(site);

        var created = Guid.NewGuid();
        await client.ExecAsync("INSERT INTO Pot (Id, SiteId, Code, Status, IsDeleted) VALUES ($p0, $p1, 'NEW-1', 1, 0)", Key(created), Key(site));
        await client.ExecAsync("UPDATE Pot SET Status = 4 WHERE Id = $p0", Key(pots[0]));
        await client.SyncOkAsync();

        Assert.Equal("audited:NEW-1", await harness.ScalarServerAsync<string>("""SELECT "Note" FROM farm."Pot" WHERE "Id" = $1""", created));
        Assert.Equal(4, await harness.ScalarServerAsync<int>("""SELECT "Status" FROM farm."Pot" WHERE "Id" = $1""", pots[0]));
        Assert.Equal("audited:P00001", await harness.ScalarServerAsync<string>("""SELECT "Note" FROM farm."Pot" WHERE "Id" = $1""", pots[0]));

        // The device holds what the SERVER wrote, not what it uploaded.
        Assert.Equal("audited:NEW-1", await client.ScalarAsync("SELECT Note FROM Pot WHERE Id = $p0", Key(created)));
        Assert.Equal("audited:P00001", await client.ScalarAsync("SELECT Note FROM Pot WHERE Id = $p0", Key(pots[0])));
        Assert.Equal(0, (await client.Engine.GetPendingSummaryAsync()).TotalRows);
    }

    [PostgresFact]
    public async Task A_row_the_application_rejects_is_isolated_while_the_others_are_written()
    {
        await using var harness = await CreateHarnessAsync();
        var site = Guid.NewGuid();
        await harness.InsertSiteAsync(site, "North");
        await using var client = await harness.CreateSubscribedClientAsync(site);

        var good1 = Guid.NewGuid();
        var bad = Guid.NewGuid();
        var good2 = Guid.NewGuid();
        const string insert = "INSERT INTO Pot (Id, SiteId, Code, Status, IsDeleted) VALUES ($p0, $p1, $p2, 0, 0)";
        await client.ExecAsync(insert, Key(good1), Key(site), "OK-1");
        await client.ExecAsync(insert, Key(bad), Key(site), "BAD-1");
        await client.ExecAsync(insert, Key(good2), Key(site), "OK-2");

        var result = await client.SyncAsync();
        Assert.True(result.Outcome == G9ESyncOutcome.CompletedWithRejections, SyncClient.Describe(result));
        Assert.Equal(2L, await harness.ScalarServerAsync<long>("""SELECT count(*) FROM farm."Pot" WHERE "Id" = ANY($1)""", new[] { good1, good2 }));
        Assert.Equal(0L, await harness.ScalarServerAsync<long>("""SELECT count(*) FROM farm."Pot" WHERE "Id" = $1""", bad));

        var rejection = Assert.Single(await client.Engine.GetRejectionsAsync());
        Assert.Equal(Key(bad), rejection.Key);
        Assert.Equal("APP-BAD-CODE", rejection.Code);
        Assert.Contains("BAD-1", rejection.Message, StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task Reverting_a_rejection_takes_the_servers_copy_and_uploads_nothing()
    {
        // LES-0070: a rejected row used to stay parked silently - the device kept values the server never accepted. Reverting gives
        // up the local change: a row the server never had is removed locally, an edited one is fetched again by the next sync.
        // The pot has NO tracking row on the server, so the server reports it at version 0 - as for every row unchanged since a real
        // server's tracking began. The first version of revert "forgot" the version (0): the hash stayed equal and the device kept
        // BAD-EDIT for good (found on the emulator, 2026-10-22). Now it is -1 and the subscription is marked NeedsReconcile.
        await using var harness = await CreateHarnessAsync();
        var site = Guid.NewGuid();
        await harness.InsertSiteAsync(site, "North");
        await harness.InsertPotsAsync(site, 1);
        var existing = (await harness.PotIdsAsync(site))[0];

        // Version 0 exists only in trigger mode. WAL mode seeds every row into tracking at install (ADR-0028), and a tracking row
        // deleted by hand is re-recorded by the push's pre-check as a server change - a conflict, not the rejection under test.
        if (!harness.UsesWal)
        {
            await harness.ExecServerAsync("DELETE FROM g9sync." + G9SyncData.Server.PostgreSql.Internal.PgNames.Quote(G9SyncData.Server.PostgreSql.Internal.PgNames.TrackingBare("farm", "Pot")) + " WHERE \"Id\" = $1", existing);
        }

        await using var client = await harness.CreateSubscribedClientAsync(site);
        var serverVersion = Convert.ToInt64(await client.ScalarAsync("SELECT server_ver FROM g9_rows WHERE pk = $p0", Key(existing)), System.Globalization.CultureInfo.InvariantCulture);
        if (!harness.UsesWal) Assert.Equal(0L, serverVersion);
        var inserted = Guid.NewGuid();

        await client.ExecAsync("UPDATE Pot SET Code = 'BAD-EDIT' WHERE Id = $p0", Key(existing));
        await client.ExecAsync("INSERT INTO Pot (Id, SiteId, Code, Status, IsDeleted) VALUES ($p0, $p1, 'BAD-NEW', 0, 0)", Key(inserted), Key(site));
        var result = await client.SyncAsync();
        Assert.True(result.Outcome == G9ESyncOutcome.CompletedWithRejections, SyncClient.Describe(result));
        Assert.Equal(2, (await client.Engine.GetRejectionsAsync()).Count);
        Assert.Equal((2, 0, 2), (result.Pushed, result.Accepted, result.Rejected));   // sent, but nothing taken

        Assert.Equal(2, await client.Engine.RevertRejectedAsync());
        Assert.Empty(await client.Engine.GetRejectionsAsync());
        Assert.Equal(0, (await client.Engine.GetPendingSummaryAsync()).TotalRows);
        Assert.Equal(0L, Convert.ToInt64(await client.ScalarAsync("SELECT COUNT(*) FROM Pot WHERE Id = $p0", Key(inserted)), System.Globalization.CultureInfo.InvariantCulture));

        Assert.Equal(-1L, Convert.ToInt64(await client.ScalarAsync("SELECT server_ver FROM g9_rows WHERE pk = $p0", Key(existing)), System.Globalization.CultureInfo.InvariantCulture));
        // Fetched by key by the next pulling run (ADR-0090): no subscription waits for a reconcile.
        Assert.DoesNotContain(await client.Engine.GetSubscriptionsAsync(), s => s.State == G9ESubscriptionState.NeedsReconcile);

        // An ordinary sync - not a forced one: the mark (version -1) survives being offline until the next run.
        await client.SyncOkAsync();
        Assert.Equal("P00001", await client.ScalarAsync("SELECT Code FROM Pot WHERE Id = $p0", Key(existing)));
        Assert.Equal(serverVersion, Convert.ToInt64(await client.ScalarAsync("SELECT server_ver FROM g9_rows WHERE pk = $p0", Key(existing)), System.Globalization.CultureInfo.InvariantCulture));
        Assert.DoesNotContain(await client.Engine.GetSubscriptionsAsync(), s => s.State == G9ESubscriptionState.NeedsReconcile);
        Assert.Equal(0, (await client.Engine.GetPendingSummaryAsync()).TotalRows);
        Assert.Equal("P00001", await harness.ScalarServerAsync<string>("""SELECT "Code" FROM farm."Pot" WHERE "Id" = $1""", existing));
        Assert.Equal(0L, await harness.ScalarServerAsync<long>("""SELECT count(*) FROM farm."Pot" WHERE "Id" = $1""", inserted));
    }

    [PostgresFact]
    public async Task A_database_error_inside_SaveChanges_is_isolated_with_its_real_sqlstate()
    {
        await using var harness = await CreateHarnessAsync();
        var site = Guid.NewGuid();
        await harness.InsertSiteAsync(site, "North");
        await harness.InsertPotsAsync(site, 1);
        await using var client = await harness.CreateSubscribedClientAsync(site);

        var duplicate = Guid.NewGuid();
        var fine = Guid.NewGuid();
        const string insert = "INSERT INTO Pot (Id, SiteId, Code, Status, IsDeleted) VALUES ($p0, $p1, $p2, 0, 0)";
        await client.ExecAsync(insert, Key(duplicate), Key(site), "P00001");   // partial unique index (SiteId, Code) WHERE NOT IsDeleted
        await client.ExecAsync(insert, Key(fine), Key(site), "FINE-1");

        var result = await client.SyncAsync();
        Assert.True(result.Outcome == G9ESyncOutcome.CompletedWithRejections, SyncClient.Describe(result));
        var rejection = Assert.Single(await client.Engine.GetRejectionsAsync());
        Assert.Equal((2, 1, 1), (result.Pushed, result.Accepted, result.Rejected));
        Assert.Equal(Key(duplicate), rejection.Key);
        Assert.Equal("23505", rejection.SqlState);
        Assert.Equal("UX_Pot_SiteId_Code", rejection.Constraint);
        Assert.Equal(1L, await harness.ScalarServerAsync<long>("""SELECT count(*) FROM farm."Pot" WHERE "Id" = $1""", fine));
    }

    [PostgresFact]
    public async Task Only_the_columns_the_policy_applies_are_written_so_a_concurrent_server_edit_survives()
    {
        await using var harness = await CreateHarnessAsync();
        var site = Guid.NewGuid();
        await harness.InsertSiteAsync(site, "North");
        await harness.InsertPotsAsync(site, 1);
        await using var client = await harness.CreateSubscribedClientAsync(site);
        var pot = (await harness.PotIdsAsync(site))[0];

        await harness.ExecServerAsync("""UPDATE farm."Pot" SET "Weight" = 12.5 WHERE "Id" = $1""", pot);   // server edit the device has not seen
        await client.ExecAsync("UPDATE Pot SET Status = 3 WHERE Id = $p0", Key(pot));                  // device edit of another column
        await client.SyncOkAsync();

        Assert.Equal(12.5m, await harness.ScalarServerAsync<decimal>("""SELECT "Weight" FROM farm."Pot" WHERE "Id" = $1""", pot));
        Assert.Equal(3, await harness.ScalarServerAsync<int>("""SELECT "Status" FROM farm."Pot" WHERE "Id" = $1""", pot));
        Assert.Equal(12.5, Convert.ToDouble(await client.ScalarAsync("SELECT Weight FROM Pot WHERE Id = $p0", Key(pot)), System.Globalization.CultureInfo.InvariantCulture));
    }

    [PostgresFact]
    public async Task An_ordered_table_is_written_in_device_order_so_a_release_and_its_claim_never_fail_first()
    {
        // farm."Pot" has a partial unique index beyond its key, so it is applied in device order (OrderedApply). Through EF the
        // batch used to be ONE SaveChanges, and EF orders a table's updates by PRIMARY KEY, not by the order they were made: a
        // claim whose key sorts first ran before the release it depended on - 23505, rescued only by bisection, and an error in
        // the server log every time (the reference app Placement, 2026-10-21). Here the claim's key is the lower one on purpose.
        await using var harness = await CreateHarnessAsync();
        var site = Guid.NewGuid();
        await harness.InsertSiteAsync(site, "North");
        await harness.InsertPotsAsync(site, 2);
        await using var client = await harness.CreateSubscribedClientAsync(site);
        var pots = await harness.PotIdsAsync(site);
        var claimer = pots.Min();
        var releaser = pots.Max();
        var code = await harness.ScalarServerAsync<string>("""SELECT "Code" FROM farm."Pot" WHERE "Id" = $1""", releaser);

        await client.ExecAsync("UPDATE Pot SET Code = 'FREED' WHERE Id = $p0", Key(releaser));
        await client.ExecAsync("UPDATE Pot SET Code = $p1 WHERE Id = $p0", Key(claimer), code);
        await client.SyncOkAsync();

        Assert.Equal("FREED", await harness.ScalarServerAsync<string>("""SELECT "Code" FROM farm."Pot" WHERE "Id" = $1""", releaser));
        Assert.Equal(code, await harness.ScalarServerAsync<string>("""SELECT "Code" FROM farm."Pot" WHERE "Id" = $1""", claimer));
        Assert.Equal(0, FailureCounter.Seen(harness));
    }

    [PostgresFact]
    public async Task Many_new_rows_of_an_ordered_table_are_written_together_not_one_SaveChanges_per_row()
    {
        // Until 1.5.22 an ordered table (a unique index beyond the key) was written with one SaveChanges PER ROW: a round trip each,
        // and DetectChanges plus the application's SaveChanges logic over every row tracked so far - O(n²). The reference app's bulk planting
        // of one block sent 1,243 placements that way. Rows claiming distinct values commute, so they are one unit of work (ADR-0079).
        await using var harness = await CreateHarnessAsync();
        var site = Guid.NewGuid();
        await harness.InsertSiteAsync(site, "North");
        await using var client = await harness.CreateSubscribedClientAsync(site);

        const int count = 300;
        for (var i = 0; i < count; i++)
        {
            await client.ExecAsync("INSERT INTO Pot (Id, SiteId, Code, Status, IsDeleted) VALUES ($p0, $p1, $p2, 0, 0)", Key(Guid.NewGuid()), Key(site), $"BULK-{i:000}");
        }

        var saves = AuditInterceptor.SavesSeen(harness);
        await client.SyncOkAsync();

        Assert.Equal((long)count, await harness.ScalarServerAsync<long>("""SELECT count(*) FROM farm."Pot" WHERE "SiteId" = $1""", site));
        Assert.Equal("audited:BULK-299", await harness.ScalarServerAsync<string>("""SELECT "Note" FROM farm."Pot" WHERE "Code" = 'BULK-299'"""));
        Assert.True(AuditInterceptor.SavesSeen(harness) - saves <= 2, $"{AuditInterceptor.SavesSeen(harness) - saves} SaveChanges for {count} rows");
        Assert.Equal(0, FailureCounter.Seen(harness));
    }

    [PostgresFact]
    public async Task Rows_written_alone_save_only_themselves_not_every_row_loaded_or_written_before_them()
    {
        // A replant: every update repoints an indexed column, so each is written ALONE (ADR-0079), one SaveChanges per row. Until 1.5.36
        // the writer loaded every existing row of the call into ONE change tracker up front and kept every written row in it, so each
        // SaveChanges ran DetectChanges and the application's save logic (stamps, the audit trail's scan) over all of them: O(n²),
        // 20-40 ms a row in the reference app's 2,000-row pushes. Now a row is tracked only while its own run is written (ADR-0095).
        await using var harness = await CreateHarnessAsync();
        var site = Guid.NewGuid();
        await harness.InsertSiteAsync(site, "North");
        const int count = 400;
        await harness.InsertPotsAsync(site, count);
        await using var client = await harness.CreateSubscribedClientAsync(site);
        var pots = await harness.PotIdsAsync(site);
        for (var i = 0; i < count; i++) await client.ExecAsync("UPDATE Pot SET Code = $p1 WHERE Id = $p0", Key(pots[i]), $"MOVED-{i:000}");

        AuditInterceptor.ResetTracked(harness);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await client.SyncOkAsync();
        output.WriteLine($"{count} updates written alone: {watch.ElapsedMilliseconds} ms, at most {AuditInterceptor.MaxTracked(harness)} rows tracked by one SaveChanges");

        Assert.Equal("audited:MOVED-399", await harness.ScalarServerAsync<string>("""SELECT "Note" FROM farm."Pot" WHERE "Id" = $1""", pots[count - 1]));
        Assert.Equal((long)count, await harness.ScalarServerAsync<long>("""SELECT count(*) FROM farm."Pot" WHERE "SiteId" = $1 AND "Code" LIKE 'MOVED-%'""", site));
        Assert.Equal(1, AuditInterceptor.MaxTracked(harness));
        Assert.Equal(0, FailureCounter.Seen(harness));
    }

    [PostgresFact]
    public async Task Rows_claiming_a_value_the_server_already_holds_fail_alone_without_bisecting_the_push()
    {
        // A field push: 1,063 placements, 4 claiming a pot already taken - bisection rewrote the good halves again and again,
        // 27 failed SaveChanges and 42 s. Since 1.5.35 (ADR-0094) such rows are found before the write and written alone, in their
        // place: one failed statement each, the runs between them one SaveChanges each.
        await using var harness = await CreateHarnessAsync();
        var site = Guid.NewGuid();
        await harness.InsertSiteAsync(site, "North");
        await harness.InsertPotsAsync(site, 3);
        var released = Guid.NewGuid();
        await harness.InsertPotAsync(released, site, "GONE", isDeleted: true);   // outside the partial index: claims nothing
        await using var client = await harness.CreateSubscribedClientAsync(site);

        const int count = 300;
        var taken = new List<Guid>();
        const string insert = "INSERT INTO Pot (Id, SiteId, Code, Status, IsDeleted) VALUES ($p0, $p1, $p2, 0, 0)";
        for (var i = 0; i < count; i++)
        {
            var id = Guid.NewGuid();
            var code = i switch { 40 => "P00001", 150 => "P00002", 260 => "P00003", 200 => "GONE", _ => $"NEW-{i:000}" };
            if (code.StartsWith('P')) taken.Add(id);
            await client.ExecAsync(insert, Key(id), Key(site), code);
        }

        var saves = AuditInterceptor.SavesSeen(harness);
        var result = await client.SyncAsync();

        Assert.True(result.Outcome == G9ESyncOutcome.CompletedWithRejections, SyncClient.Describe(result));
        var rejections = await client.Engine.GetRejectionsAsync();
        Assert.Equal(taken.Select(Key).Order(), rejections.Select(r => r.Key).Order());
        Assert.All(rejections, r => Assert.Equal(("23505", "UX_Pot_SiteId_Code"), (r.SqlState, r.Constraint)));
        Assert.Equal((long)count - 3 + 4, await harness.ScalarServerAsync<long>("""SELECT count(*) FROM farm."Pot" WHERE "SiteId" = $1""", site));
        Assert.Equal(3, FailureCounter.Seen(harness));
        Assert.True(AuditInterceptor.SavesSeen(harness) - saves <= 8, $"{AuditInterceptor.SavesSeen(harness) - saves} SaveChanges");
    }

    [PostgresFact]
    public async Task Two_new_rows_claiming_one_value_are_written_apart_so_only_the_second_is_refused()
    {
        // Rows that claim the SAME value of a unique index never share a unit of work: the first is written, the second fails alone.
        await using var harness = await CreateHarnessAsync();
        var site = Guid.NewGuid();
        await harness.InsertSiteAsync(site, "North");
        await using var client = await harness.CreateSubscribedClientAsync(site);

        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        const string insert = "INSERT INTO Pot (Id, SiteId, Code, Status, IsDeleted) VALUES ($p0, $p1, $p2, 0, 0)";
        await client.ExecAsync(insert, Key(Guid.NewGuid()), Key(site), "A-1");
        await client.ExecAsync(insert, Key(first), Key(site), "SAME");
        await client.ExecAsync(insert, Key(Guid.NewGuid()), Key(site), "A-2");
        await client.ExecAsync(insert, Key(second), Key(site), "SAME");
        await client.ExecAsync(insert, Key(Guid.NewGuid()), Key(site), "A-3");

        var result = await client.SyncAsync();
        Assert.True(result.Outcome == G9ESyncOutcome.CompletedWithRejections, SyncClient.Describe(result));
        var rejection = Assert.Single(await client.Engine.GetRejectionsAsync());
        Assert.Equal(Key(second), rejection.Key);
        Assert.Equal("23505", rejection.SqlState);
        Assert.Equal(first, await harness.ScalarServerAsync<Guid>("""SELECT "Id" FROM farm."Pot" WHERE "Code" = 'SAME'"""));
        Assert.Equal(4L, await harness.ScalarServerAsync<long>("""SELECT count(*) FROM farm."Pot" WHERE "SiteId" = $1""", site));
    }

    [PostgresFact]
    public async Task A_release_and_its_claim_inside_a_bulk_upload_still_keep_their_device_order()
    {
        // The release is an UPDATE of an indexed column - the writer cannot see the value it frees - so it is written alone, in its
        // place; the bulk around it still goes together.
        await using var harness = await CreateHarnessAsync();
        var site = Guid.NewGuid();
        await harness.InsertSiteAsync(site, "North");
        await harness.InsertPotsAsync(site, 2);
        await using var client = await harness.CreateSubscribedClientAsync(site);
        var pots = await harness.PotIdsAsync(site);
        var claimer = pots.Min();
        var releaser = pots.Max();
        var code = await harness.ScalarServerAsync<string>("""SELECT "Code" FROM farm."Pot" WHERE "Id" = $1""", releaser);

        const string insert = "INSERT INTO Pot (Id, SiteId, Code, Status, IsDeleted) VALUES ($p0, $p1, $p2, 0, 0)";
        for (var i = 0; i < 20; i++) await client.ExecAsync(insert, Key(Guid.NewGuid()), Key(site), $"PRE-{i}");
        await client.ExecAsync("UPDATE Pot SET Code = 'FREED' WHERE Id = $p0", Key(releaser));
        var newcomer = Guid.NewGuid();
        await client.ExecAsync(insert, Key(newcomer), Key(site), code);   // claims the freed value as a NEW row
        for (var i = 0; i < 20; i++) await client.ExecAsync(insert, Key(Guid.NewGuid()), Key(site), $"POST-{i}");
        await client.ExecAsync("UPDATE Pot SET Code = 'CLAIMER' WHERE Id = $p0", Key(claimer));

        await client.SyncOkAsync();
        Assert.Equal("FREED", await harness.ScalarServerAsync<string>("""SELECT "Code" FROM farm."Pot" WHERE "Id" = $1""", releaser));
        Assert.Equal(code, await harness.ScalarServerAsync<string>("""SELECT "Code" FROM farm."Pot" WHERE "Id" = $1""", newcomer));
        Assert.Equal(43L, await harness.ScalarServerAsync<long>("""SELECT count(*) FROM farm."Pot" WHERE "SiteId" = $1""", site));
        Assert.Equal(0, FailureCounter.Seen(harness));
    }

    [PostgresFact]
    public async Task Rows_whose_parent_is_missing_are_refused_together_before_any_statement_fails()
    {
        // ADR-0081: a missing parent (23503) used to surface only when the write FAILED, and bisection then isolated the refused rows
        // under savepoints - a few round trips PER row, and an error in the server log for every failed statement. Now one statement
        // per foreign key refuses them all before the write; nothing fails, and the good rows land in the same push.
        await using var harness = await CreateHarnessAsync();
        var site = Guid.NewGuid();
        await harness.InsertSiteAsync(site, "North");
        await using var client = await harness.CreateSubscribedClientAsync(site);

        var gone = Guid.NewGuid();   // a site the server never had
        const string insert = "INSERT INTO Pot (Id, SiteId, Code, Status, IsDeleted) VALUES ($p0, $p1, $p2, 0, 0)";
        var orphans = new List<Guid>();
        for (var i = 0; i < 40; i++)
        {
            var pot = Guid.NewGuid();
            orphans.Add(pot);
            await client.ExecAsync(insert, Key(pot), Key(gone), $"ORPHAN-{i}");
        }

        var good = Guid.NewGuid();
        await client.ExecAsync(insert, Key(good), Key(site), "GOOD-1");

        var result = await client.SyncAsync();
        Assert.True(result.Outcome == G9ESyncOutcome.CompletedWithRejections, SyncClient.Describe(result));
        var rejections = await client.Engine.GetRejectionsAsync();
        Assert.Equal(40, rejections.Count);
        Assert.All(rejections, r =>
        {
            Assert.Equal("23503", r.SqlState);
            Assert.Equal(G9SyncErrorCodes.RejectConstraint, r.Code);
            Assert.False(string.IsNullOrEmpty(r.Constraint));
        });
        Assert.Equal(1L, await harness.ScalarServerAsync<long>("""SELECT count(*) FROM farm."Pot" WHERE "Id" = $1""", good));
        Assert.Equal(0, FailureCounter.Seen(harness));
    }

    [PostgresFact]
    public async Task Deletes_go_through_the_context()
    {
        await using var harness = await CreateHarnessAsync();
        var site = Guid.NewGuid();
        await harness.InsertSiteAsync(site, "North");
        await harness.InsertPotsAsync(site, 3);
        await using var client = await harness.CreateSubscribedClientAsync(site);
        var pots = await harness.PotIdsAsync(site);

        await client.ExecAsync("DELETE FROM Pot WHERE Id = $p0", Key(pots[1]));
        await client.SyncOkAsync();

        Assert.Equal(0L, await harness.ScalarServerAsync<long>("""SELECT count(*) FROM farm."Pot" WHERE "Id" = $1""", pots[1]));
        Assert.Equal(1, AuditInterceptor.DeletesSeen(harness));
        Assert.Equal(2, await client.CountAsync("Pot"));
    }

    [PostgresFact]
    public async Task A_writer_for_an_entity_that_maps_to_no_synced_table_stops_the_server_at_startup()
    {
        SyncHarness? started = null;
        var exception = await Assert.ThrowsAsync<G9CSyncException>(async () => started = await SyncHarness.CreateAsync(output, server: builder =>
        {
            RegisterContext(builder);
            builder.WriteThroughEfCore<FarmDbContext>(ef => ef.Entity<FarmSiteMember>());
        }));
        if (started is not null) await started.DisposeAsync();

        output.WriteLine(exception.Message);
        Assert.Equal(G9SyncErrorCodes.ModelInvalid, exception.Code);
        Assert.Contains("applies to no synced table", exception.Message, StringComparison.Ordinal);
    }

    // ================================================================ fixture

    private Task<SyncHarness> CreateHarnessAsync() => SyncHarness.CreateAsync(output, server: builder =>
    {
        RegisterContext(builder);
        builder.WriteThroughEfCore<FarmDbContext>(ef => ef.Entity<FarmPot>());
    });

    private static void RegisterContext(G9CSyncServerBuilder builder)
    {
        builder.Services.AddSingleton<AuditInterceptor>();
        builder.Services.AddSingleton<FailureCounter>();
        builder.Services.AddDbContext<FarmDbContext>((services, options) =>
            options.UseNpgsql(EfScopeFixture.NeverOpened).AddInterceptors(
                services.GetRequiredService<AuditInterceptor>(),
                services.GetRequiredService<FailureCounter>()));
    }

    /// <summary>Counts the statements the database refused, including the ones a later bisection made good.</summary>
    private sealed class FailureCounter : DbCommandInterceptor
    {
        private int _failed;

        public static int Seen(SyncHarness harness) => harness.Services.GetRequiredService<FailureCounter>()._failed;

        public override Task CommandFailedAsync(DbCommand command, CommandErrorEventData eventData, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _failed);
            return base.CommandFailedAsync(command, eventData, cancellationToken);
        }
    }

    /// <summary>What an application's SaveChanges logic does: stamps rows, rejects some with its own code, sees deletes.</summary>
    private sealed class AuditInterceptor : SaveChangesInterceptor
    {
        private int _deletes;
        private int _saves;
        private int _maxTracked;

        /// <summary>The most rows one SaveChanges saw in its change tracker since <see cref="ResetTracked" />.</summary>
        public static int MaxTracked(SyncHarness harness) => harness.Services.GetRequiredService<AuditInterceptor>()._maxTracked;

        public static void ResetTracked(SyncHarness harness) => harness.Services.GetRequiredService<AuditInterceptor>()._maxTracked = 0;

        public static int DeletesSeen(SyncHarness harness) => harness.Services.GetRequiredService<AuditInterceptor>()._deletes;

        /// <summary>SaveChanges calls that wrote at least one row: a round trip each, plus the application's save logic.</summary>
        public static int SavesSeen(SyncHarness harness) => harness.Services.GetRequiredService<AuditInterceptor>()._saves;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<FarmPot>().Any(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted))
            {
                Interlocked.Increment(ref _saves);
            }

            var tracked = eventData.Context!.ChangeTracker.Entries<FarmPot>().Count();
            if (tracked > _maxTracked) _maxTracked = tracked;

            foreach (var entry in eventData.Context!.ChangeTracker.Entries<FarmPot>())
            {
                switch (entry.State)
                {
                    case EntityState.Added or EntityState.Modified:
                        if (entry.Entity.Code.StartsWith("BAD", StringComparison.Ordinal))
                        {
                            throw new G9CRowRejectedException("APP-BAD-CODE", $"Code {entry.Entity.Code} is not allowed.");
                        }

                        entry.Entity.Note = "audited:" + entry.Entity.Code;
                        break;
                    case EntityState.Deleted:
                        Interlocked.Increment(ref _deletes);
                        break;
                }
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }
}
