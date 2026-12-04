using G9SyncData.Client.Progress;
using G9SyncData.Client.Runs;
using G9SyncData.IntegrationTests.Infrastructure;
using G9SyncData.Testing;

namespace G9SyncData.IntegrationTests.Resilience;

/// <summary>
///     1.5.27: the progress says how the link to the server is doing - Slow, Retrying (with the reason, the attempt and the backoff counting
///     down), Ok again - and a run that failed on a time limit says so in <see cref="G9CSyncException.TimedOut" />. The TypeScript twin:
///     <c>test/link.test.ts</c>.
/// </summary>
public sealed class LinkStateTests(ITestOutputHelper output)
{
    [PostgresFact]
    public async Task A_run_without_faults_publishes_the_link_in_every_sample_always_ok()
    {
        await using var harness = await SyncHarness.CreateAsync(output);
        var site = Guid.NewGuid();
        await harness.InsertSiteAsync(site, "North");
        await harness.InsertPotsAsync(site, 200);
        await using var client = await harness.CreateClientAsync(o => o.MaxRetries = 5);
        await client.Engine.SubscribeAsync("site-pots", TestSchema.SitePots(site));

        var progress = new RecordingProgress();
        await client.SyncOkAsync(new G9CSyncRequest { Progress = progress });

        Assert.True(progress.Items.Count > 2);
        Assert.All(progress.Items, p => Assert.Equal(new G9DtSyncLink(G9ESyncLinkState.Ok, G9ESyncLinkReason.None, 0, 5, null, p.Link!.Since), p.Link));
    }

    [PostgresFact]
    public async Task A_stream_that_stalls_past_the_threshold_is_slow_then_ok_on_its_next_chunk()
    {
        await using var harness = await SyncHarness.CreateAsync(output);
        var site = Guid.NewGuid();
        await harness.InsertSiteAsync(site, "North");
        await harness.InsertPotsAsync(site, 200);
        await using var client = await harness.CreateClientAsync(o => o.LinkSlowAfter = TimeSpan.FromMilliseconds(300));
        await client.Engine.SubscribeAsync("site-pots", TestSchema.SitePots(site));
        client.InMemory.Faults.StallStreamAfter(G9ETransportOperation.Pull, 0, TimeSpan.FromMilliseconds(1200));

        var progress = new RecordingProgress();
        await client.SyncOkAsync(new G9CSyncRequest { Progress = progress });

        Assert.Equal(["Ok", "Slow", "Ok"], States(progress.Items));
        Assert.Equal(G9ESyncLinkReason.NoAnswer, progress.Items.First(p => p.Link!.State == G9ESyncLinkState.Slow).Link!.Reason);
    }

    [PostgresFact]
    public async Task A_pull_broken_twice_is_retrying_1_then_2_with_the_backoff_counting_down_then_ok_and_completes_from_its_resume_point()
    {
        await using var harness = await SyncHarness.CreateAsync(output);
        var site = Guid.NewGuid();
        await harness.InsertSiteAsync(site, "North");
        await harness.InsertPotsAsync(site, 300);
        await using var client = await harness.CreateClientAsync(o =>
        {
            o.MaxRetries = 5;
            o.RetryBaseDelay = TimeSpan.FromMilliseconds(1100);
        });
        await client.Engine.SubscribeAsync("site-pots", TestSchema.SitePots(site));
        client.InMemory.Faults.BreakStreamAfter(G9ETransportOperation.Pull, 0, times: 2);

        var progress = new RecordingProgress();
        var result = await client.SyncOkAsync(new G9CSyncRequest { Progress = progress });

        Assert.True(result.Applied >= 300);
        Assert.Equal(["Ok", "Retrying ConnectionLost 1", "Retrying ConnectionLost 2", "Ok"], States(progress.Items));
        var first = progress.Items.Select(p => p.Link!).Where(l => l is { State: G9ESyncLinkState.Retrying, Attempt: 1 }).ToList();
        var counting = first.Where(l => l.RetryIn is not null).Select(l => l.RetryIn!.Value).ToList();
        Assert.True(counting.Count >= 2, $"Published {counting.Count} countdown samples.");
        for (var i = 1; i < counting.Count; i++) Assert.True(counting[i] < counting[i - 1], "The backoff counts down.");
        Assert.Contains(first, l => l.RetryIn is null); // the attempt runs: no countdown, still retrying
        Assert.All(first, l => Assert.Equal(5, l.MaxAttempts));
        Assert.Equal(3, client.InMemory.CallCount(G9ETransportOperation.Pull));
    }

    [PostgresFact]
    public async Task Retries_that_run_out_on_a_time_limit_fail_the_run_with_TimedOut_and_the_link_said_timeout()
    {
        await using var harness = await SyncHarness.CreateAsync(output);
        await using var client = await harness.CreateClientAsync(o =>
        {
            o.MaxRetries = 2;
            o.RetryBaseDelay = TimeSpan.FromMilliseconds(1);
        });
        client.InMemory.Faults.TimeOut(G9ETransportOperation.Hello, 3);

        var progress = new RecordingProgress();
        var result = await client.SyncAsync(new G9CSyncRequest { Progress = progress });

        Assert.Equal(G9ESyncOutcome.Failed, result.Outcome);
        Assert.Equal(G9SyncErrorCodes.NetworkFailure, result.Error!.Code);
        Assert.True(result.Error.TimedOut);
        Assert.Equal(["Ok", "Retrying Timeout 1", "Retrying Timeout 2"], States(progress.Items));
    }

    [PostgresFact]
    public async Task Retries_that_run_out_on_a_broken_connection_fail_the_run_not_TimedOut()
    {
        await using var harness = await SyncHarness.CreateAsync(output);
        await using var client = await harness.CreateClientAsync(o =>
        {
            o.MaxRetries = 2;
            o.RetryBaseDelay = TimeSpan.FromMilliseconds(1);
        });
        client.InMemory.Faults.FailBefore(G9ETransportOperation.Hello, 3);

        var progress = new RecordingProgress();
        var result = await client.SyncAsync(new G9CSyncRequest { Progress = progress });

        Assert.Equal(G9ESyncOutcome.Failed, result.Outcome);
        Assert.False(result.Error!.TimedOut);
        Assert.Equal(["Ok", "Retrying ConnectionLost 1", "Retrying ConnectionLost 2"], States(progress.Items));
    }

    /// <summary>The link states in order, repeats collapsed.</summary>
    private static List<string> States(IReadOnlyList<G9DtSyncProgress> items)
    {
        var states = new List<string>();
        foreach (var link in items.Select(p => p.Link!))
        {
            var state = link.State == G9ESyncLinkState.Retrying ? $"Retrying {link.Reason} {link.Attempt}" : link.State.ToString();
            if (states.Count == 0 || states[^1] != state) states.Add(state);
        }

        return states;
    }
}
