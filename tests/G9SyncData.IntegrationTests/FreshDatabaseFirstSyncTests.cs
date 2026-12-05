using G9SyncData.Client.Runs;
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
///     download, each row exactly once (LES-0100). The field report this answers (1.5.31: a fresh database downloaded three tables a
///     second time) was the app's own <c>refetchRows</c> after the download; the last two tests pin the two app-side choices that DO
///     cost a reconciliation on a fresh database, so such a report can be read against them. The TypeScript twin:
///     <c>js/packages/syncdata/test/interop/freshDatabase.test.ts</c>.
/// </summary>
public sealed class FreshDatabaseFirstSyncTests(ITestOutputHelper output)
{
    private const int Pots = 3_000;

    [PostgresFact]
    public async Task A_fresh_database_followed_by_its_first_sync_performs_no_reconcile_and_no_fetch()
    {
        await using var harness = await SeededAsync();
        var (client, recorder) = await SubscribedAsync(harness);
        await using var _ = client;

        var run = await client.SyncOkAsync();

        AssertOnePlanNoRepair(recorder, "rows");
        Assert.Equal(Pots + 1, run.Downloaded);   // every pot and the site, once
        Assert.Equal(Pots, await DevicePotsAsync(client));
    }

    [PostgresFact]
    public async Task A_fresh_database_taking_a_snapshot_file_then_syncing_performs_no_reconcile_and_no_fetch()
    {
        var directory = Path.Combine(Path.GetTempPath(), "g9-fresh-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var harness = await SeededAsync(s => s.UseSnapshotFiles(o =>
            {
                o.Directory = directory;
                o.MinRows = 100;
                o.SegmentBytes = 64 * 1024;
            }));
            var (client, recorder) = await SubscribedAsync(harness, files: true);
            await using var _ = client;

            var run = await client.SyncOkAsync();

            AssertOnePlanNoRepair(recorder, "snapshot file");
            Assert.Equal(1, run.Changes.Diagnostics.SnapshotFiles);   // the file path really ran
            Assert.Equal(Pots, run.Changes.Diagnostics.FileRows);
            Assert.Equal(Pots + 1, run.Downloaded);
            Assert.Equal(Pots, await DevicePotsAsync(client));
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch (IOException) { }
        }
    }

    [PostgresFact]
    public async Task AdoptExistingRows_on_a_fresh_database_costs_a_reconcile_per_subscription_but_downloads_each_row_once()
    {
        await using var harness = await SeededAsync();
        var (client, recorder) = await SubscribedAsync(harness, new G9CSubscriptionOptions { AdoptExistingRows = true });
        await using var _ = client;

        var run = await client.SyncOkAsync();

        foreach (var (operation, count) in recorder.Calls) output.WriteLine($"adopt: {operation} x{count}");
        // Every subscription starts NeedsReconcile. The large one is handed over to the pull of the same run (ADR-0083), the one-row one
        // is fetched instead of pulled: two reconciliations and a fetch more than the default, the rows still once.
        Assert.Equal(2, recorder.Calls.GetValueOrDefault("reconcile"));
        Assert.Equal(Pots + 1, run.Changes.Upserts);
        Assert.Equal(Pots, await DevicePotsAsync(client));
    }

    [PostgresFact]
    public async Task RefetchRows_is_free_before_the_first_download_and_downloads_the_rows_again_after_it()
    {
        await using var harness = await SeededAsync();
        var (client, recorder) = await SubscribedAsync(harness);
        await using var _ = client;

        // Before any row is held there is nothing to mark: the first sync is the default one.
        Assert.Equal(0, await client.Engine.RefetchRowsAsync("Pot"));
        await client.SyncOkAsync();
        AssertOnePlanNoRepair(recorder, "refetch before");

        // After the download every held pot is marked, and the next sync reconciles and downloads them all again.
        Assert.Equal(Pots, await client.Engine.RefetchRowsAsync("Pot"));
        recorder.Calls.Clear();
        var again = await client.SyncOkAsync();
        Assert.Equal(1, recorder.Calls.GetValueOrDefault("reconcile"));
        Assert.Equal(Pots, again.Downloaded);
    }

    private async Task<SyncHarness> SeededAsync(Action<G9CSyncServerBuilder>? server = null)
    {
        var harness = await SyncHarness.CreateAsync(output, transport: SyncTransportKind.SignalR, server: server);
        await harness.InsertSiteAsync(Site, "North");
        await harness.InsertPotsAsync(Site, Pots);
        return harness;
    }

    private readonly Guid Site = Guid.NewGuid();

    private async Task<(SyncClient Client, CallRecorder Recorder)> SubscribedAsync(SyncHarness harness, G9CSubscriptionOptions? options = null, bool files = false)
    {
        var recorder = new CallRecorder(new G9CSignalRSyncTransport(new G9CSignalRSyncTransportOptions { Url = harness.HubUrl! }));
        var client = await harness.CreateClientAsync(store: o =>
        {
            o.AcceptSnapshotFiles = files;
            o.SnapshotFileCheckpointBytes = 128 * 1024;
        }, transportFactory: () => recorder);
        await client.Engine.SubscribeAsync("sites", options: options);
        await client.Engine.SubscribeAsync("site-pots", SitePots(Site), options);
        return (client, recorder);
    }

    private static async Task<long> DevicePotsAsync(SyncClient client) => (long)(await client.ScalarAsync("SELECT count(*) FROM Pot WHERE IsDeleted = 0"))!;

    private void AssertOnePlanNoRepair(CallRecorder recorder, string how)
    {
        foreach (var (operation, count) in recorder.Calls) output.WriteLine($"{how}: {operation} x{count}");
        Assert.Equal(1, recorder.Calls.GetValueOrDefault("plan"));
        Assert.Equal(0, recorder.Calls.GetValueOrDefault("reconcile"));
        Assert.Equal(0, recorder.Calls.GetValueOrDefault("fetch"));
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
