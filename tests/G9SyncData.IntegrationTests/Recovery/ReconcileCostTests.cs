using G9SyncData.Client.Progress;
using G9SyncData.Client.Runs;
using G9SyncData.IntegrationTests.Infrastructure;
using G9SyncData.Testing;
using static G9SyncData.IntegrationTests.Infrastructure.TestSchema;

namespace G9SyncData.IntegrationTests.Recovery;

/// <summary>
///     ADR-0091 (1.5.33): repair or download is the device's call on its own measured costs, for the WHOLE subscription. A field report:
///     145,542 rows repaired key by key on a tablet in 11 minutes, no table reaching the 100,000-row per-table threshold. And the bar
///     moves inside a repair group's one transaction (rows applied every 1,000), not only between groups. The TypeScript twin:
///     <c>js/packages/syncdata/test/interop/reconcileCost.test.ts</c>.
/// </summary>
public sealed class ReconcileCostTests(ITestOutputHelper output)
{
    private const int Pots = 12_000;

    /// <summary>The last 2,400 pots (20 %: under the server's 30 % hand-over share, at the 2,000-row floor) vanish behind the library's back.</summary>
    private const string LoseRows =
        "UPDATE g9_ctx SET applying = 1; " +
        "DELETE FROM g9_rows WHERE pk IN (SELECT Id FROM Pot WHERE Code > 'P09600'); DELETE FROM Pot WHERE Code > 'P09600'; " +
        "UPDATE g9_ctx SET applying = 0";

    [PostgresFact]
    public async Task A_device_whose_repairs_are_slow_downloads_the_subscription_instead()
    {
        await using var harness = await SeededAsync();
        await using var client = await harness.CreateSubscribedClientAsync(Site);
        await client.SyncOkAsync();
        // This device measured 50 ms a repaired row: 2,400 rows ≈ 120 s, against ≈ 7 s to download all 12,000.
        await client.Store.RecordPhaseStatisticsAsync(new Dictionary<string, double> { ["ReconcileFetchPerKRow"] = 50_000 }, CancellationToken.None);
        await client.ExecAsync(LoseRows);
        Assert.Equal(Pots - 2_400, await client.CountAsync("Pot"));

        var fetches = client.InMemory.CallCount(G9ETransportOperation.FetchRows);
        var result = await client.SyncOkAsync(new G9CSyncRequest { ForceReconcile = true });

        Assert.Equal(fetches, client.InMemory.CallCount(G9ETransportOperation.FetchRows));   // not one key fetched
        Assert.True(result.Downloaded >= Pots, $"downloaded {result.Downloaded}");
        Assert.Equal(Pots, await client.CountAsync("Pot"));
        var again = await client.SyncOkAsync(new G9CSyncRequest { ForceReconcile = true });
        Assert.Equal(0, again.Changes.Total);
    }

    [PostgresFact]
    public async Task A_device_whose_repairs_are_cheap_repairs_and_the_bar_moves_inside_the_group()
    {
        await using var harness = await SeededAsync();
        await using var client = await harness.CreateSubscribedClientAsync(Site, o => o.ProgressMaxHz = 100_000);
        await client.SyncOkAsync();
        await client.Store.RecordPhaseStatisticsAsync(new Dictionary<string, double> { ["ReconcileFetchPerKRow"] = 10 }, CancellationToken.None);
        await client.ExecAsync(LoseRows);

        var samples = new List<G9DtSyncProgress>();
        var fetches = client.InMemory.CallCount(G9ETransportOperation.FetchRows);
        var result = await client.SyncOkAsync(new G9CSyncRequest
        {
            ForceReconcile = true,
            Progress = new SyncProgress(p =>
            {
                lock (samples) samples.Add(p);
            })
        });

        Assert.True(client.InMemory.CallCount(G9ETransportOperation.FetchRows) > fetches, "repaired key by key");
        Assert.Equal(0, result.Downloaded);
        Assert.Equal(2_400, result.Changes.Upserts);
        Assert.Equal(Pots, await client.CountAsync("Pot"));
        // One group (ReconcileApplyRows 20,000) of 2,400 rows: samples inside its transaction, not only 0 and 2,400.
        List<long> inside;
        lock (samples)
        {
            inside = samples.Where(p => p.ReconcileStep == G9EReconcileStep.Applying && p.RowsDone > 0 && p.RowsDone < 2_400)
                .Select(p => p.RowsDone).Distinct().ToList();
        }

        output.WriteLine("applying samples inside the group: " + string.Join(", ", inside));
        Assert.NotEmpty(inside);
    }

    [PostgresFact]
    public async Task Small_pulls_teach_the_fixed_part_and_a_by_key_fetch_teaches_the_repair_cost()
    {
        // ADR-0093 (1.5.35): runs under 20,000 rows teach only a phase's fixed part, never its rate, and the old per-row keys are
        // not written any more; a by-key fetch of reverted rows (ADR-0090) records what a repaired row costs, as a repair does.
        await using var harness = await SeededAsync();
        await using var client = await harness.CreateSubscribedClientAsync(Site);
        await client.SyncOkAsync();
        var learned = await client.Store.GetPhaseStatisticsAsync(CancellationToken.None);
        Assert.Contains("DownloadFixedMs", learned.Keys);
        Assert.Contains("ApplyFixedMs", learned.Keys);
        Assert.DoesNotContain(learned.Keys, k => k is "DownloadRatePerKRow" or "ApplyRatePerKRow" or "DownloadPerKRow" or "ApplyPerKRow");

        await client.Store.RecordPhaseStatisticsAsync(new Dictionary<string, double> { ["ReconcileFetchPerKRow"] = 50_000 }, CancellationToken.None);
        await client.ExecAsync("UPDATE g9_rows SET server_ver = -1 WHERE pk IN (SELECT Id FROM Pot WHERE Code > 'P09600')");
        var fetches = client.InMemory.CallCount(G9ETransportOperation.FetchRows);
        var revert = await client.SyncOkAsync(new G9CSyncRequest { Push = false });

        Assert.True(client.InMemory.CallCount(G9ETransportOperation.FetchRows) > fetches, "fetched by key");
        Assert.Equal(2_400, revert.Changes.Upserts);
        var after = (await client.Store.GetPhaseStatisticsAsync(CancellationToken.None))["ReconcileFetchPerKRow"];
        output.WriteLine($"ReconcileFetchPerKRow after the by-key fetch: {after:N0}");
        Assert.True(after < 50_000 * 0.71, $"{after}");
    }

    private readonly Guid Site = Guid.NewGuid();

    private async Task<SyncHarness> SeededAsync()
    {
        var harness = await SyncHarness.CreateAsync(output);
        await harness.InsertSiteAsync(Site, "North");
        await harness.InsertPotsAsync(Site, Pots);
        return harness;
    }

    /// <summary>Synchronous: <see cref="Progress{T}" /> posts to the thread pool, so a sample could arrive after the run.</summary>
    private sealed class SyncProgress(Action<G9DtSyncProgress> handler) : IProgress<G9DtSyncProgress>
    {
        public void Report(G9DtSyncProgress value) => handler(value);
    }
}
