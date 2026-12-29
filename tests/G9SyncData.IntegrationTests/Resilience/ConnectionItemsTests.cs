using System.Collections.Concurrent;
using G9SyncData.Client.Progress;
using G9SyncData.Client.Runs;
using G9SyncData.Client.SignalR;
using G9SyncData.IntegrationTests.Infrastructure;
using G9SyncData.Protocol;
using G9SyncData.Server.Auth;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;

namespace G9SyncData.IntegrationTests.Resilience;

/// <summary>1.9.0: what a connection carried reaches the host's gate, on a reconnect too; and the total of a download ends at the real number.</summary>
public sealed class ConnectionItemsTests(ITestOutputHelper output)
{
    [PostgresFact]
    public async Task A_gate_reads_the_headers_and_query_values_of_the_connection_on_a_reconnect_too_and_never_a_credential()
    {
        var seen = new ItemsRecorder();
        await using var harness = await SyncHarness.CreateAsync(output, transport: SyncTransportKind.SignalR, server: s => s.Services.AddSingleton<IG9SyncConnectGate>(seen));
        var options = new G9CSignalRSyncTransportOptions
        {
            Url = harness.HubUrl!, AccessTokenProvider = () => Task.FromResult<string?>("secret-token"),
            Headers = { ["X-App-Platform"] = "android", ["X-Both"] = "header" }, Query = { ["build"] = "7 & 8", ["x-both"] = "query" }
        };
        await using var client = await harness.CreateClientAsync(transportFactory: () => new G9CSignalRSyncTransport(options));
        await client.Engine.SubscribeAsync("sites");
        await client.SyncOkAsync();
        Assert.True(harness.Wire!.AbortAll() > 0);
        await Task.Delay(200);
        await client.SyncOkAsync();

        var connections = seen.Items.DistinctBy(i => i.Connection).ToList();
        Assert.True(connections.Count >= 2, "the second connection was never seen");
        foreach (var (_, items) in connections)
        {
            Assert.Equal("android", items["x-app-platform"]);
            Assert.Equal("7 & 8", items["build"]);
            Assert.Equal("header", items["X-Both"]);
            Assert.False(items.ContainsKey("X-Not-Sent"));
            Assert.False(items.ContainsKey("Authorization") || items.ContainsKey("access_token") || items.ContainsKey("Cookie"));
            Assert.DoesNotContain(items.Values, v => v.Contains("secret-token", StringComparison.Ordinal));
        }
    }

    [PostgresFact]
    public async Task A_client_that_sends_nothing_of_its_own_is_served_as_before()
    {
        var seen = new ItemsRecorder();
        await using var harness = await SyncHarness.CreateAsync(output, transport: SyncTransportKind.SignalR, server: s => s.Services.AddSingleton<IG9SyncConnectGate>(seen));
        await using var client = await harness.CreateClientAsync();
        await client.Engine.SubscribeAsync("sites");
        await client.SyncOkAsync();
        Assert.False(seen.Items.First().Items.ContainsKey("X-App-Platform"));
    }

    [PostgresFact]
    public async Task The_total_of_a_download_ends_at_the_rows_that_came_when_the_plan_counted_rows_the_filter_leaves_out()
    {
        await using var harness = await SyncHarness.CreateAsync(output);
        var site = Guid.NewGuid();
        await harness.InsertSiteAsync(site, "North");
        await harness.InsertPotsAsync(site, 6000);
        await harness.ExecServerAsync("""UPDATE farm."Pot" SET "IsDeleted" = true WHERE "SiteId" = $1 AND substr("Id"::text, 1, 1) IN ('0', '1', '2', '3')""", site);
        await using var client = await harness.CreateClientAsync(o => o.ProgressMaxHz = 0);
        await client.Engine.SubscribeAsync("sites");
        await client.Engine.SubscribeAsync("site-pots", TestSchema.SitePots(site));
        var progress = new RecordingProgress();
        var result = await client.SyncOkAsync(new G9CSyncRequest { Progress = progress });

        var samples = progress.Items.Where(p => p.Phase == G9ESyncPhase.Downloading).ToList();
        Assert.True(samples[0].RowsTotal > result.Downloaded, "the plan has to count more than comes for this test to say anything");
        Assert.Equal((result.Downloaded, result.Downloaded), ((int)samples[^1].RowsDone, (int)samples[^1].RowsTotal));
        Assert.All(samples, s => Assert.True(s.RowsDone <= s.RowsTotal));
        Assert.All(progress.Items.Zip(progress.Items.Skip(1)), pair => Assert.True(pair.Second.Overall >= pair.First.Overall));
        Assert.All(progress.Items, s => Assert.InRange(s.Overall, 0, 1));
    }

    private sealed class ItemsRecorder : IG9SyncConnectGate
    {
        private readonly ConcurrentQueue<(string? Connection, IReadOnlyDictionary<string, string> Items)> _items = new();
        public IReadOnlyCollection<(string? Connection, IReadOnlyDictionary<string, string> Items)> Items => _items;

        public ValueTask<G9DtSyncError?> CheckAsync(G9CSyncCaller caller, G9DtHelloRequest request, CancellationToken cancellationToken)
        {
            _items.Enqueue((caller.ConnectionId, caller.Items));
            return ValueTask.FromResult<G9DtSyncError?>(null);
        }
    }
}
