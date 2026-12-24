using System.Globalization;
using G9SyncData.IntegrationTests.Infrastructure;
using G9SyncData.Protocol;
using G9SyncData.Protocol.RowBatch;
using G9SyncData.Server.PostgreSql;
using G9SyncData.Server.Storage;
using static G9SyncData.IntegrationTests.Infrastructure.TestSchema;

namespace G9SyncData.IntegrationTests.Scopes;

/// <summary>
///     A delta's keys are found once, by the plan (ADR-0106). A site's delta used to be paid by the changes of every other site, twice:
///     6-11 s to count and 6-8 s to read 0 rows in a field report. The rows must stay exactly what the one-statement delta sends, so that
///     statement (still used for template scopes with <see cref="G9EKeySetScopes.ProviderScopes" />) is the reference here.
/// </summary>
public sealed class DeltaKeysTests(ITestOutputHelper output)
{
    [PostgresTheory]
    [InlineData(12)]    // in the token
    [InlineData(700)]   // a key set, several pages
    public async Task A_delta_sends_exactly_what_the_single_statement_sent(int pots)
    {
        G9CPostgresSyncOptions options = null!;
        await using var harness = await SyncHarness.CreateAsync(output, postgres: o => options = o);
        var (north, south, previous) = await SeedAsync(harness, pots);

        // Every kind of change, on both sites: edits, deletes, inserts, a row moved in and one moved out, a delete nobody recorded.
        await harness.ExecServerAsync("""UPDATE farm."Pot" SET "Note" = 'edited' WHERE right("Code", 1) IN ('1', '2', '3')""");
        await harness.ExecServerAsync("""DELETE FROM farm."Pot" WHERE right("Code", 1) = '4'""");
        await harness.InsertPotsAsync(north, 5, "N");
        await harness.InsertPotsAsync(south, 5, "T");
        await harness.ExecServerAsync("""UPDATE farm."Pot" SET "SiteId" = $1, "Code" = 'IN' WHERE "Code" = 'S00005' """, north);
        await harness.ExecServerAsync("""UPDATE farm."Pot" SET "SiteId" = $1, "Code" = 'OUT' WHERE "Code" = 'P00005' """, south);
        await harness.WaitForCaptureAsync();
        await harness.ExecServerAsync("""SET session_replication_role = replica; DELETE FROM farm."Pot" WHERE "Code" = 'P00001'; SET session_replication_role = DEFAULT""");
        var request = Part(harness, north, previous, await harness.Store.GetCurrentSnapshotAsync(CancellationToken.None));

        options.KeySets.Scopes = G9EKeySetScopes.ProviderScopes;
        var expected = await ReadAsync(harness, request);
        var expectedRows = (await harness.Store.EstimatePartAsync(request, CancellationToken.None)).Rows;
        options.KeySets.Scopes = G9EKeySetScopes.All;
        var estimate = await harness.Store.EstimatePartAsync(request, CancellationToken.None);
        var planned = With(request, estimate.DeltaKeys);
        var actual = await ReadAsync(harness, planned);

        Assert.Equal(expectedRows, estimate.Rows);
        Assert.Equal(expected.Count, estimate.Rows);
        Assert.Equal(pots <= 12, estimate.DeltaKeys is not null);
        Assert.Equal(expected, actual);
        Assert.Equal(expected, await ReadAsync(harness, request));                       // the set was released: built again from the window
        Assert.Contains(expected, r => r.StartsWith("Tombstone", StringComparison.Ordinal));
        for (var cut = 1; cut < expected.Count; cut += Math.Max(1, expected.Count / 7))   // resumed anywhere
        {
            var ordered = expected.OrderBy(KeyOf, StringComparer.Ordinal).ToList();
            Assert.Equal(ordered[cut..].Order(StringComparer.Ordinal), (await ReadAsync(harness, planned, KeyOf(ordered[cut - 1]))).Order(StringComparer.Ordinal));
        }
    }

    [PostgresFact]
    public async Task A_row_changed_after_the_plan_is_left_to_the_next_delta()
    {
        await using var harness = await SyncHarness.CreateAsync(output);
        foreach (var pots in new[] { 5, 200 })
        {
            var (north, _, previous) = await SeedAsync(harness, pots);
            await harness.ExecServerAsync("""UPDATE farm."Pot" SET "Note" = 'edited' WHERE "SiteId" = $1""", north);
            await harness.WaitForCaptureAsync();
            var request = Part(harness, north, previous, await harness.Store.GetCurrentSnapshotAsync(CancellationToken.None));
            var estimate = await harness.Store.EstimatePartAsync(request, CancellationToken.None);
            var late = (await harness.PotIdsAsync(north))[0];
            await harness.ExecServerAsync("""UPDATE farm."Pot" SET "Note" = 'later' WHERE "Id" = $1""", late);
            await harness.WaitForCaptureAsync();

            var rows = await ReadAsync(harness, With(request, estimate.DeltaKeys));

            Assert.Equal(pots - 1, rows.Count);
            Assert.DoesNotContain(rows, r => KeyOf(r) == Key(late));
            await harness.ExecServerAsync("""DELETE FROM farm."Pot"; DELETE FROM farm."Site" """);
        }
    }

    [PostgresFact]
    public async Task Changes_of_other_sites_plan_no_part_and_the_cursor_still_advances()
    {
        await using var harness = await SyncHarness.CreateAsync(output);
        var north = Guid.NewGuid();
        var south = Guid.NewGuid();
        await harness.InsertSiteAsync(north, "North");
        await harness.InsertSiteAsync(south, "South");
        await harness.InsertPotsAsync(north, 3);
        await harness.InsertPotsAsync(south, 400, "S");
        await using var client = await harness.CreateSubscribedClientAsync(north);
        await harness.ExecServerAsync("""UPDATE farm."Pot" SET "Note" = 'import' WHERE "SiteId" = $1""", south);

        var plan = await client.InMemory.Engine.PlanPullAsync(client.InMemory.Caller, await PullRequestAsync(harness, client), CancellationToken.None);

        Assert.Empty(plan.Parts);
        Assert.NotEmpty(plan.Cursors);
        Assert.Equal(0, (await client.SyncOkAsync()).Downloaded);
        await harness.ExecServerAsync("""UPDATE farm."Pot" SET "Note" = 'mine' WHERE "SiteId" = $1""", north);
        Assert.Equal(3, (await client.SyncOkAsync()).Downloaded);
        Assert.Equal(3L, await client.ScalarAsync("SELECT count(*) FROM Pot WHERE Note = 'mine'"));
    }

    // ================================================================ helpers

    private static async Task<(Guid North, Guid South, string Previous)> SeedAsync(SyncHarness harness, int pots)
    {
        var north = Guid.NewGuid();
        var south = Guid.NewGuid();
        await harness.InsertSiteAsync(north, "North");
        await harness.InsertSiteAsync(south, "South");
        await harness.InsertPotsAsync(north, pots);
        await harness.InsertPotsAsync(south, pots * 2, "S");
        await harness.WaitForCaptureAsync();
        return (north, south, await harness.Store.GetCurrentSnapshotAsync(CancellationToken.None));
    }

    private static async Task<G9DtPullRequest> PullRequestAsync(SyncHarness harness, SyncClient client)
    {
        var subscriptions = await client.Engine.GetSubscriptionsAsync();
        var model = client.InMemory.Engine.Model;
        return new G9DtPullRequest
        {
            ClientId = Guid.NewGuid(),
            Subscriptions = subscriptions.Select(s => s.ToReference()).ToList(),
            Tables = model.Tables.Select(t => new G9DtTableColumns
            {
                TableId = harness.Store.GetTableId(t), Columns = t.Columns.Select(c => c.Name).ToList()
            }).ToList()
        };
    }

    private static string KeyOf(string row) => row.Split(' ')[1];

    /// <summary>What the part sent, one line per row: operation, key, version. In the order sent within each operation.</summary>
    private static async Task<List<string>> ReadAsync(SyncHarness harness, G9CStorePartRequest request, string? after = null)
    {
        var rows = new List<string>();
        await foreach (var page in harness.Store.ReadPartAsync(With(request, request.DeltaKeys, after), CancellationToken.None))
        {
            var count = 0;
            var reader = G9CRowBatchReader.Open(page.Frame);
            while (reader.NextSection())
            {
                while (reader.ReadRow())
                {
                    rows.Add(string.Create(CultureInfo.InvariantCulture, $"{reader.Op} {reader.Key} {reader.Version}"));
                    count++;
                }
            }

            Assert.Equal(page.RowCount, count);
        }

        return rows.OrderBy(r => r, StringComparer.Ordinal).ToList();
    }

    private static G9CStorePartRequest With(G9CStorePartRequest r, IReadOnlyList<string>? keys, string? after = null) => new()
    {
        Table = r.Table, Include = r.Include, Kind = r.Kind, Columns = r.Columns, PageRows = r.PageRows, NewSnapshot = r.NewSnapshot,
        PreviousSnapshot = r.PreviousSnapshot, Subscription = r.Subscription, DeltaKeys = keys, AfterKey = after
    };

    private static G9CStorePartRequest Part(SyncHarness harness, Guid site, string previous, string snapshot)
    {
        var definition = harness.Engine.Model.FindSubscription("site-pots")!;
        var include = definition.Tables.Single();
        var parameters = SitePots(site);
        return new G9CStorePartRequest
        {
            Table = include.Table, Include = include, Kind = G9EPullPartKind.Delta, Columns = include.Table.Columns, PageRows = 50,
            NewSnapshot = snapshot, PreviousSnapshot = previous,
            Subscription = new G9CResolvedSubscription
            {
                Definition = definition,
                Key = G9CSyncParameters.BuildSubscriptionKey("site-pots", parameters),
                Parameters = parameters,
                Values = new Dictionary<string, object?>(StringComparer.Ordinal) { ["SiteId"] = site },
                AuthHash = string.Empty
            }
        };
    }
}
