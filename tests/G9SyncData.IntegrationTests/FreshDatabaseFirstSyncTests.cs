using G9SyncData.Client.SignalR;
using G9SyncData.Client.Transport;
using G9SyncData.IntegrationTests.Infrastructure;
using G9SyncData.Protocol;
using G9SyncData.Server.SnapshotFiles;
using Microsoft.Extensions.DependencyInjection;
using static G9SyncData.IntegrationTests.Infrastructure.TestSchema;

namespace G9SyncData.IntegrationTests;

/// <summary>
///     A database created a moment ago has nothing to refetch: no subscription holds rows, so the first sync is one plan and one
///     download. A reconcile or fetch here would download the rows again for nothing (1.5.31 field report: the Person, User and
///     Company rows of a fresh database were fetched a second time).
/// </summary>
public sealed class FreshDatabaseFirstSyncTests(ITestOutputHelper output)
{
    [PostgresFact]
    public async Task A_fresh_database_followed_by_its_first_sync_performs_no_reconcile_and_no_fetch()
    {
        await using var harness = await SyncHarness.CreateAsync(output, transport: SyncTransportKind.SignalR);
        var site = Guid.NewGuid();
        await harness.InsertSiteAsync(site, "North");
        await harness.InsertPotsAsync(site, 2_000);

        var recorder = new CallRecorder(new G9CSignalRSyncTransport(new G9CSignalRSyncTransportOptions { Url = harness.HubUrl! }));
        await using var client = await harness.CreateClientAsync(transportFactory: () => recorder);
        await client.Engine.SubscribeAsync("sites");
        await client.Engine.SubscribeAsync("site-pots", SitePots(site));

        await client.SyncOkAsync();

        AssertDownloadedOnce(recorder, "rows");
        await AssertSameRowsAsync(harness, client, site);
    }

    [PostgresFact]
    public async Task A_fresh_database_taking_a_snapshot_file_then_syncing_performs_no_reconcile_and_no_fetch()
    {
        var directory = Path.Combine(Path.GetTempPath(), "g9-fresh-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var harness = await SyncHarness.CreateAsync(output, transport: SyncTransportKind.SignalR,
                server: s => s.UseSnapshotFiles(o =>
                {
                    o.Directory = directory;
                    o.MinRows = 100;
                    o.SegmentBytes = 64 * 1024;
                }));
            var site = Guid.NewGuid();
            await harness.InsertSiteAsync(site, "North");
            await harness.InsertPotsAsync(site, 3_000);

            var recorder = new CallRecorder(new G9CSignalRSyncTransport(new G9CSignalRSyncTransportOptions { Url = harness.HubUrl! }));
            await using var client = await harness.CreateClientAsync(store: o =>
            {
                o.AcceptSnapshotFiles = true;
                o.SnapshotFileCheckpointBytes = 128 * 1024;
            }, transportFactory: () => recorder);
            await client.Engine.SubscribeAsync("sites");
            await client.Engine.SubscribeAsync("site-pots", SitePots(site));

            await client.SyncOkAsync();

            AssertDownloadedOnce(recorder, "snapshot file");
            await AssertSameRowsAsync(harness, client, site);
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch (IOException) { }
        }
    }

    private void AssertDownloadedOnce(CallRecorder recorder, string how)
    {
        foreach (var (operation, count) in recorder.Calls) output.WriteLine($"{how}: {operation} x{count}");
        Assert.Equal(1, recorder.Calls.GetValueOrDefault("plan"));
        Assert.Equal(0, recorder.Calls.GetValueOrDefault("reconcile"));
        Assert.Equal(0, recorder.Calls.GetValueOrDefault("fetch"));
    }

    private static async Task AssertSameRowsAsync(SyncHarness harness, SyncClient client, Guid site)
    {
        var server = await harness.ScalarServerAsync<long>("""SELECT count(*) FROM farm."Pot" WHERE "SiteId" = $1 AND NOT "IsDeleted" """, site);
        var device = (long)(await client.ScalarAsync("SELECT count(*) FROM Pot WHERE IsDeleted = 0"))!;
        Assert.Equal(server, device);
    }

    /// <summary>Passes every call through and counts it by operation.</summary>
    private sealed class CallRecorder(IG9SyncTransport inner) : IG9SyncTransport
    {
        public Dictionary<string, int> Calls { get; } = [];

        public bool IsConnected => inner.IsConnected;

        public event Action<G9DtChangesAvailable>? ChangesAvailable
        {
            add => inner.ChangesAvailable += value;
            remove => inner.ChangesAvailable -= value;
        }

        public Task ConnectAsync(CancellationToken cancellationToken) => inner.ConnectAsync(cancellationToken);

        public Task<G9DtHelloResult> HelloAsync(G9DtHelloRequest request, CancellationToken cancellationToken)
        {
            Count("hello");
            return inner.HelloAsync(request, cancellationToken);
        }

        public Task<G9DtPushResult> PushAsync(G9DtPushRequest request, IAsyncEnumerable<G9DtSyncChunk> chunks, CancellationToken cancellationToken)
        {
            Count("push");
            return inner.PushAsync(request, chunks, cancellationToken);
        }

        public Task<G9DtPullPlan> PlanPullAsync(G9DtPullRequest request, CancellationToken cancellationToken)
        {
            Count("plan");
            return inner.PlanPullAsync(request, cancellationToken);
        }

        public IAsyncEnumerable<G9DtSyncChunk> PullAsync(string token, G9DtPullContinuation? continuation, CancellationToken cancellationToken)
        {
            Count("pull");
            return inner.PullAsync(token, continuation, cancellationToken);
        }

        public IAsyncEnumerable<G9DtSyncChunk> ReconcileAsync(G9DtReconcileRequest request, CancellationToken cancellationToken)
        {
            Count("reconcile");
            return inner.ReconcileAsync(request, cancellationToken);
        }

        public IAsyncEnumerable<G9DtSyncChunk> FetchRowsAsync(G9DtFetchRowsRequest request, CancellationToken cancellationToken)
        {
            Count("fetch");
            return inner.FetchRowsAsync(request, cancellationToken);
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();

        private void Count(string operation)
        {
            lock (Calls) Calls[operation] = Calls.GetValueOrDefault(operation) + 1;
        }
    }
}
