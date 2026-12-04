using G9SyncData.Client.Progress;

namespace G9SyncData.Tests.Client;

/// <summary>
///     1.5.27: a link change is published at once even when the throttle would drop the sample and the bar did not move; a wait longer than
///     the threshold turns Slow, data turns it Ok (the twin of the tracker test in <c>test/link.test.ts</c>).
/// </summary>
public sealed class LinkProgressTests
{
    [Fact]
    public async Task A_link_change_is_published_through_the_throttle_slow_after_the_threshold_ok_on_data()
    {
        var samples = new List<G9DtSyncProgress>();
        using var tracker = new G9CSyncProgressTracker(Guid.NewGuid(), s =>
        {
            lock (samples) samples.Add(s);
        }, () => 0, maxHz: 0.01, slowAfter: TimeSpan.FromMilliseconds(150), maxAttempts: 4);
        tracker.Enter(G9ESyncPhase.Downloading, 100);
        tracker.Report(50);
        tracker.LinkWait();
        await Task.Delay(700);
        tracker.LinkData();

        List<G9DtSyncLink> links;
        lock (samples) links = samples.Select(s => s.Link!).ToList();
        Assert.Contains(links, l => l is { State: G9ESyncLinkState.Slow, Reason: G9ESyncLinkReason.NoAnswer, MaxAttempts: 4 });
        Assert.Equal(G9ESyncLinkState.Ok, links[^1].State);
        Assert.Equal(G9ESyncLinkState.Ok, tracker.LinkState);
    }

    [Fact]
    public void Retrying_publishes_the_attempt_and_the_wait_then_no_wait_while_the_attempt_runs()
    {
        var samples = new List<G9DtSyncProgress>();
        using var tracker = new G9CSyncProgressTracker(Guid.NewGuid(), samples.Add, () => 0, maxHz: 0.01, maxAttempts: 5);
        tracker.Enter(G9ESyncPhase.Planning);
        tracker.LinkRetrying(G9ESyncLinkReason.Timeout, 1, TimeSpan.FromSeconds(3));
        var waiting = samples[^1].Link!;
        Assert.Equal((G9ESyncLinkState.Retrying, G9ESyncLinkReason.Timeout, 1, 5), (waiting.State, waiting.Reason, waiting.Attempt, waiting.MaxAttempts));
        Assert.InRange(waiting.RetryIn!.Value.TotalMilliseconds, 2500, 3000);
        tracker.LinkAttempt();
        Assert.Null(samples[^1].Link!.RetryIn);
        Assert.Equal(G9ESyncLinkState.Retrying, samples[^1].Link!.State);
        tracker.LinkData();
        Assert.Equal(G9ESyncLinkState.Ok, samples[^1].Link!.State);
    }
}
