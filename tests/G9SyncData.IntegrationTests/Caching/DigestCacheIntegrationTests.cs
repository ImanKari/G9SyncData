using System.Runtime.CompilerServices;
using G9SyncData.Client.Runs;
using G9SyncData.Client.Transport;
using G9SyncData.IntegrationTests.Infrastructure;
using G9SyncData.IntegrationTests.Scopes;
using G9SyncData.Server.Auth;
using G9SyncData.Server.Caching;
using G9SyncData.Protocol;
using G9SyncData.Server.Model;
using G9SyncData.Testing;
using Microsoft.Extensions.DependencyInjection;
using static G9SyncData.IntegrationTests.Infrastructure.TestSchema;

namespace G9SyncData.IntegrationTests.Caching;

/// <summary>
///     The digest cache (ADR-0024) as the one thing it must never be: wrong. Every test changes the data in a way a naive cache
///     would miss, reconciles through the cache, and compares the device with the server.
/// </summary>
public sealed class DigestCacheIntegrationTests(ITestOutputHelper output)
{
    [PostgresFact]
    public async Task Changes_made_since_an_entry_was_valid_are_applied_and_a_second_reconciliation_is_served_from_the_cache()
    {
        await using var harness = await CreateHarnessAsync();
        var north = Guid.NewGuid();
        var south = Guid.NewGuid();
        await harness.InsertSiteAsync(north, "North");
        await harness.InsertSiteAsync(south, "South");
        await harness.InsertPotsAsync(north, 120);
        await using var client = await harness.CreateSubscribedClientAsync(north);
        await client.SyncOkAsync(new G9CSyncRequest { ForceReconcile = true });   // derives and caches both views
        Assert.Equal(2, Statistics(harness).Entries);                              // sites, and this site's pots

        var pots = await harness.PotIdsAsync(north);
        var added = Guid.NewGuid();
        await harness.ExecServerAsync("""UPDATE farm."Pot" SET "Note" = 'edited' WHERE "Id" = $1""", pots[0]);
        await harness.ExecServerAsync("""DELETE FROM farm."Pot" WHERE "Id" = $1""", pots[1]);
        await harness.InsertPotAsync(added, north, "ADDED");
        await harness.ExecServerAsync("""UPDATE farm."Pot" SET "SiteId" = $1 WHERE "Id" = $2""", south, pots[2]);   // leaves the scope
        await harness.ExecServerAsync("""UPDATE farm."Pot" SET "IsDeleted" = true WHERE "Id" = $1""", pots[3]);      // fails When

        // The delta cannot see the pot that left the scope (.agents/skills/g9-syncdata/references/limitations.md); reconciliation must, through the cache.
        await client.SyncOkAsync();
        Assert.True(await client.ExistsAsync("Pot", pots[2]));
        var hitsBefore = Statistics(harness).Hits;
        await client.SyncOkAsync(new G9CSyncRequest { ForceReconcile = true });

        Assert.True(Statistics(harness).Hits > hitsBefore, "The second reconciliation must use the cached entry.");
        await AssertDeviceMatchesServerAsync(harness, client, north);
        Assert.False(await client.ExistsAsync("Pot", pots[2]));
        Assert.True(await client.ExistsAsync("Pot", added));

        // Nothing changed: served from the cache again, and nothing moves.
        var result = await client.SyncOkAsync(new G9CSyncRequest { ForceReconcile = true });
        Assert.Equal(0L, result.Changes.Upserts + result.Changes.Deletes + result.Changes.MoveOuts);
    }

    [PostgresFact]
    public async Task The_reconcile_summary_says_where_the_servers_time_went_and_how_many_digests_the_cache_answered()
    {
        // 1.5.31 (ADR-0089): a 20 s listing on a device could be the server's digests, its pull slots or the network; the summary says.
        await using var harness = await CreateHarnessAsync();
        var north = Guid.NewGuid();
        await harness.InsertSiteAsync(north, "North");
        await harness.InsertPotsAsync(north, 300);
        var summaries = new List<G9DtReconcileSummary>();
        await using var client = await harness.CreateClientAsync(transportFactory: () =>
            new SummaryRecorder(new G9CInMemorySyncTransport(harness.Engine, harness.Notifier), summaries));
        await client.Engine.SubscribeAsync("sites");
        await client.Engine.SubscribeAsync("site-pots", SitePots(north));
        await client.SyncOkAsync();

        await client.SyncOkAsync(new G9CSyncRequest { ForceReconcile = true });   // derives both views
        Assert.Equal(2, summaries.Count);
        Assert.All(summaries, s => Assert.Equal(0, s.CachedTables));
        await client.SyncOkAsync(new G9CSyncRequest { ForceReconcile = true });   // both from the cache
        Assert.Equal(4, summaries.Count);
        Assert.All(summaries.Skip(2), s => Assert.Equal(1, s.CachedTables));
        Assert.All(summaries, s => Assert.True(s.StartMs >= 0 && s.DigestMs >= 0 && s.ListingMs >= 0));
    }

    /// <summary>Writes through to the test's output and keeps every line (the server's log among them).</summary>
    private sealed class RecordingOutput(ITestOutputHelper inner) : ITestOutputHelper
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _lines = new();

        public IReadOnlyCollection<string> Lines => _lines;

        public void WriteLine(string message) { _lines.Enqueue(message); inner.WriteLine(message); }

        public void WriteLine(string format, params object[] args) => WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture, format, args));
    }

    /// <summary>Passes every call through and keeps each reconciliation's summary.</summary>
    private sealed class SummaryRecorder(IG9SyncTransport inner, List<G9DtReconcileSummary> summaries) : IG9SyncTransport
    {
        public bool IsConnected => inner.IsConnected;

        public event Action<G9DtChangesAvailable>? ChangesAvailable
        {
            add => inner.ChangesAvailable += value;
            remove => inner.ChangesAvailable -= value;
        }

        public Task ConnectAsync(CancellationToken cancellationToken) => inner.ConnectAsync(cancellationToken);

        public Task<G9DtHelloResult> HelloAsync(G9DtHelloRequest request, CancellationToken cancellationToken) => inner.HelloAsync(request, cancellationToken);

        public Task<G9DtPushResult> PushAsync(G9DtPushRequest request, IAsyncEnumerable<G9DtSyncChunk> chunks, CancellationToken cancellationToken) =>
            inner.PushAsync(request, chunks, cancellationToken);

        public Task<G9DtPullPlan> PlanPullAsync(G9DtPullRequest request, CancellationToken cancellationToken) => inner.PlanPullAsync(request, cancellationToken);

        public IAsyncEnumerable<G9DtSyncChunk> PullAsync(string token, G9DtPullContinuation? continuation, CancellationToken cancellationToken) =>
            inner.PullAsync(token, continuation, cancellationToken);

        public async IAsyncEnumerable<G9DtSyncChunk> ReconcileAsync(G9DtReconcileRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await foreach (var chunk in inner.ReconcileAsync(request, cancellationToken).WithCancellation(cancellationToken))
            {
                if (chunk.ReconcileSummary is { } summary) summaries.Add(summary);
                yield return chunk;
            }
        }

        public IAsyncEnumerable<G9DtSyncChunk> FetchRowsAsync(G9DtFetchRowsRequest request, CancellationToken cancellationToken) =>
            inner.FetchRowsAsync(request, cancellationToken);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    [PostgresFact]
    public async Task A_change_in_another_table_the_scope_reads_forces_derivation_instead_of_a_stale_answer()
    {
        await using var harness = await CreateHarnessAsync();
        var north = Guid.NewGuid();
        await harness.InsertSiteAsync(north, "North");
        await harness.InsertPotsAsync(north, 40);
        await using var client = await harness.CreateClientAsync();
        await client.Engine.SubscribeAsync("sites");
        await client.Engine.SubscribeAsync("active-site-pots");
        await client.SyncOkAsync();                                               // a first sync pulls; it does not reconcile
        await client.SyncOkAsync(new G9CSyncRequest { ForceReconcile = true });   // caches both views
        Assert.Equal(40, await client.CountAsync("Pot"));
        Assert.Equal(2, Statistics(harness).Entries);
        await client.SyncOkAsync(new G9CSyncRequest { ForceReconcile = true });   // nothing changed: served from the entries

        // No pot changes; the SITE does. A cache that only watched farm.Pot would report "nothing to do".
        await harness.ExecServerAsync("""UPDATE farm."Site" SET "IsActive" = false WHERE "Id" = $1""", north);
        var hitsBefore = Statistics(harness).Hits;
        await client.SyncOkAsync(new G9CSyncRequest { ForceReconcile = true });

        Assert.True(Statistics(harness).Hits > hitsBefore, "The cached entry must have been found - and then refused.");
        Assert.Equal(0, await client.CountAsync("Pot"));

        // 1.5.40: the server's reconcile line (21004) says per table why the cache did not answer - here, which table moved.
        var lines = recorded.Lines.Where(l => l.Contains("Reconciled active-site-pots", StringComparison.Ordinal)).ToList();
        Assert.Contains(lines, l => l.Contains("digest sources: farm.Pot miss (cache started ", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("digest sources: farm.Pot cache", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("digest sources: farm.Pot dependency:farm.Site", StringComparison.Ordinal));
    }

    [PostgresFact]
    public async Task A_delete_whose_tombstone_was_purged_after_the_entry_is_still_removed()
    {
        await using var harness = await CreateHarnessAsync();
        var north = Guid.NewGuid();
        await harness.InsertSiteAsync(north, "North");
        await harness.InsertPotsAsync(north, 30);
        await using var client = await harness.CreateSubscribedClientAsync(north);
        await client.SyncOkAsync(new G9CSyncRequest { ForceReconcile = true });

        var pots = await harness.PotIdsAsync(north);
        await harness.ExecServerAsync("""DELETE FROM farm."Pot" WHERE "Id" = $1""", pots[5]);
        await harness.ExecServerAsync("""UPDATE g9sync."farm__Pot" SET changed_at = now() - interval '1 day' WHERE deleted""");
        Assert.True(await harness.Store.CleanupTombstonesAsync(TimeSpan.FromHours(1), CancellationToken.None) >= 1);

        await client.SyncUntilSettledAsync(new G9CSyncRequest { ForceReconcile = true });

        Assert.False(await client.ExistsAsync("Pot", pots[5]));
        await AssertDeviceMatchesServerAsync(harness, client, north);
    }

    [PostgresFact]
    public async Task More_changes_than_the_incremental_limit_are_derived_and_still_exact()
    {
        await using var harness = await CreateHarnessAsync(o => o.MaxIncrementalKeys = 3);
        var north = Guid.NewGuid();
        await harness.InsertSiteAsync(north, "North");
        await harness.InsertPotsAsync(north, 50);
        await using var client = await harness.CreateSubscribedClientAsync(north);
        await client.SyncOkAsync(new G9CSyncRequest { ForceReconcile = true });

        await harness.ExecServerAsync("""UPDATE farm."Pot" SET "Status" = "Status" + 1 WHERE "Code" <= 'P00020'""");
        await harness.ExecServerAsync("""DELETE FROM farm."Pot" WHERE "Code" > 'P00045'""");
        await client.SyncOkAsync(new G9CSyncRequest { ForceReconcile = true });

        await AssertDeviceMatchesServerAsync(harness, client, north);
    }

    [PostgresFact]
    public async Task A_scope_reading_a_table_that_is_not_synced_is_never_cached_and_stays_correct()
    {
        await using var harness = await CreateHarnessAsync();
        var auth = EfScopeFixture.Auth(harness);
        var north = Guid.NewGuid();
        await harness.InsertSiteAsync(north, "North");
        await harness.InsertPotsAsync(north, 20);
        await harness.ExecServerAsync("""INSERT INTO farm."SiteMember" ("SiteId", "UserId") VALUES ($1, 'tester')""", north);

        await using var client = await harness.CreateClientAsync();
        await client.Engine.SubscribeAsync("sites");
        await client.Engine.SubscribeAsync("ef-member-pots");
        await client.SyncOkAsync();                                               // a first sync pulls; it does not reconcile
        await client.SyncOkAsync(new G9CSyncRequest { ForceReconcile = true });
        Assert.Equal(20, await client.CountAsync("Pot"));
        Assert.Equal(1, Statistics(harness).Entries);                              // "sites" only: the pots' scope reads SiteMember

        await harness.ExecServerAsync("""DELETE FROM farm."SiteMember" WHERE "SiteId" = $1""", north);
        auth.PermissionStamp = "v2";
        await client.SyncOkAsync();
        Assert.Equal(0, await client.CountAsync("Pot"));
    }

    [PostgresFact]
    public async Task A_digest_a_cut_reconciliation_finished_is_kept_so_a_device_that_is_always_cut_still_ends()
    {
        // ADR-0102: entries were given back only after the whole reconciliation, so a phone that dropped during 30 s of digests paid for them
        // again on every retry.
        await using var harness = await CreateHarnessAsync();
        var north = Guid.NewGuid();
        await harness.InsertSiteAsync(north, "North");
        await harness.InsertPotsAsync(north, 40);
        G9DtReconcileRequest Request() => new()
        {
            ClientId = Guid.NewGuid(), Subscription = new G9DtSubscriptionRef { Name = "sites-and-pots" },
            Tables = new[] { "farm.Site", "farm.Pot" }.Select(name => Enumerable.Range(1, 50).First(id => harness.Store.FindTable(id)?.LogicalName == name)).Select(table => new G9DtTableDigest
            {
                TableId = table, Counts = new int[256], Digests = new long[256]
            }).ToList()
        };

        // The pots cannot be read: the reconciliation finishes the sites and waits. The device goes away there.
        await using (var blocker = await harness.DataSource.OpenConnectionAsync())
        await using (var transaction = await blocker.BeginTransactionAsync())
        {
            await using (var command = new Npgsql.NpgsqlCommand("""LOCK TABLE farm."Pot" IN ACCESS EXCLUSIVE MODE""", blocker, transaction)) await command.ExecuteNonQueryAsync();
            using var gone = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await Assert.ThrowsAnyAsync<Exception>(async () =>
            {
                await foreach (var _ in harness.Engine.ReconcileAsync(G9CSyncCaller.Anonymous, Request(), gone.Token)) { }
            });
        }

        Assert.Equal(1, Statistics(harness).Entries);

        // Cut a second time, while the listing is on its way: both are kept now.
        await foreach (var chunk in harness.Engine.ReconcileAsync(G9CSyncCaller.Anonymous, Request()))
        {
            if (chunk.Payload is not null) break;
        }

        Assert.Equal(2, Statistics(harness).Entries);

        // Cut while the cache's entry is being brought forward: it is not lost either.
        await using (var blocker = await harness.DataSource.OpenConnectionAsync())
        await using (var transaction = await blocker.BeginTransactionAsync())
        {
            await using (var command = new Npgsql.NpgsqlCommand("""LOCK TABLE g9sync."farm__Site", g9sync."farm__Pot" IN ACCESS EXCLUSIVE MODE""", blocker, transaction)) await command.ExecuteNonQueryAsync();
            using var gone = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await Assert.ThrowsAnyAsync<Exception>(async () =>
            {
                await foreach (var _ in harness.Engine.ReconcileAsync(G9CSyncCaller.Anonymous, Request(), gone.Token)) { }
            });
        }

        G9DtReconcileSummary? summary = null;
        await foreach (var chunk in harness.Engine.ReconcileAsync(G9CSyncCaller.Anonymous, Request())) summary = chunk.ReconcileSummary ?? summary;
        Assert.Equal(2, summary!.CachedTables);
        Assert.Equal(2, summary.Mismatched.Count);
    }

    // ================================================================ fixture

    private readonly RecordingOutput recorded = new(output);

    private Task<SyncHarness> CreateHarnessAsync(Action<G9CDigestCacheOptions>? cache = null) =>
        EfScopeFixture.CreateHarnessAsync(recorded,
            model: model =>
            {
                EfScopeFixture.Model(model);
                model.Subscription("active-site-pots", s => s
                    .Include("farm.Pot", """EXISTS (SELECT 1 FROM farm."Site" AS s WHERE s."Id" = {row}."SiteId" AND s."IsActive")""",
                        "NOT {row}.\"IsDeleted\"")
                    .DependsOn("sites"));
                model.Subscription("sites-and-pots", s => s.Include("farm.Site", "true").Include("farm.Pot", "true"));
            },
            server: builder => builder.UseDigestCache(cache));

    private static G9CDigestCacheStatistics Statistics(SyncHarness harness) =>
        harness.Services.GetRequiredService<IG9DigestCache>().GetStatistics();

    /// <summary>The device holds exactly the server's visible pots of the site, at the server's versions.</summary>
    private static async Task AssertDeviceMatchesServerAsync(SyncHarness harness, SyncClient client, Guid site)
    {
        var expected = new List<string>();
        foreach (var id in await harness.PotIdsAsync(site))
        {
            if (await harness.ScalarServerAsync<bool>("""SELECT NOT "IsDeleted" FROM farm."Pot" WHERE "Id" = $1""", id)) expected.Add(Key(id));
        }

        foreach (var extra in await ServerKeysAsync(harness, site)) if (!expected.Contains(extra)) expected.Add(extra);
        var actual = await EfCoreScopeTests.PotIdsAsync(client);
        Assert.Equal(expected.Order(StringComparer.Ordinal), actual.Order(StringComparer.Ordinal));
    }

    private static async Task<List<string>> ServerKeysAsync(SyncHarness harness, Guid site)
    {
        var keys = new List<string>();
        await using var command = harness.DataSource.CreateCommand("""SELECT "Id" FROM farm."Pot" WHERE "SiteId" = $1 AND NOT "IsDeleted" """);
        command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = site });
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) keys.Add(Key(reader.GetGuid(0)));
        return keys;
    }
}
