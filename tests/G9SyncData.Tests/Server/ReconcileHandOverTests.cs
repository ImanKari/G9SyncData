using System.Runtime.CompilerServices;
using G9SyncData.Protocol;
using G9SyncData.Server;
using G9SyncData.Server.Engine;
using G9SyncData.Server.Storage;

namespace G9SyncData.Tests.Server;

/// <summary>
///     The server's hand-over decision (ADR-0083): the estimate of differing rows from bucket and sampled-cell digests, the
///     decision under the options, and the heartbeats on a stream whose next chunk is slow.
/// </summary>
public sealed class ReconcileHandOverTests
{
    private const int Rows = 300_000;

    [Theory]
    [InlineData(1.0)]
    [InlineData(0.5)]
    [InlineData(0.1)]
    [InlineData(0.01)]
    [InlineData(0.001)]
    public void The_estimate_tracks_the_real_share_of_differing_rows(double share)
    {
        var (device, server, differing) = Digests(Rows, share, sample: true);
        var estimate = G9CReconcileEstimate.Estimate(device, server);
        Assert.Equal(Rows, estimate.Rows);
        // The two sampled buckets hold ~2,300 rows, so a 1 % share is seen through ~23 differing rows: within 40 % of the truth (or
        // 30 rows) - a repair is told from a download by a factor of 30, not by the last row.
        Assert.InRange(estimate.Differing, Math.Min(differing * 0.6, differing - 30), Math.Max(differing * 1.4, differing + 30));
    }

    [Fact]
    public void Without_a_sample_a_saturated_table_still_counts_every_mismatched_bucket()
    {
        var (device, server, differing) = Digests(Rows, 0.01, sample: false);
        var estimate = G9CReconcileEstimate.Estimate(device, server);
        // 3,000 scattered rows mismatch all 256 buckets: without cells the estimate is "everything", never fewer than the buckets.
        Assert.Equal(256, estimate.Buckets);
        Assert.True(estimate.Differing >= 256);
        Assert.True(differing > 0);
    }

    [Fact]
    public void Nothing_differs_nothing_is_estimated()
    {
        var (device, server, _) = Digests(Rows, 0, sample: true);
        var estimate = G9CReconcileEstimate.Estimate(device, server);
        Assert.Equal(0, estimate.Differing);
        Assert.Equal(0, estimate.Buckets);
    }

    [Fact]
    public void Decide_hands_over_a_large_share_and_repairs_a_small_one()
    {
        var options = new G9CSyncServerOptions();
        var (allDevice, allServer, _) = Digests(Rows, 1, sample: true);
        Assert.True(G9CReconcileEstimate.Decide([allDevice], [allServer], resync: false, options).HandOver);

        var (fewDevice, fewServer, _) = Digests(Rows, 0.01, sample: true);
        var few = G9CReconcileEstimate.Decide([fewDevice], [fewServer], resync: false, options);
        Assert.False(few.HandOver);
        Assert.Equal(Rows, few.Rows);

        // A resync hands over whatever differs above the floor; an absolute threshold does too.
        Assert.True(G9CReconcileEstimate.Decide([fewDevice], [fewServer], resync: true, options).HandOver);
        Assert.True(G9CReconcileEstimate.Decide([fewDevice], [fewServer], resync: false, new G9CSyncServerOptions { ReconcileHandOverRows = 1000 }).HandOver);

        // Below the floor, nothing hands over, resync or not.
        var (smallDevice, smallServer, _) = Digests(1500, 1, sample: true);
        Assert.False(G9CReconcileEstimate.Decide([smallDevice], [smallServer], resync: true, options).HandOver);

        // A ratio of 0 turns the share rule off.
        Assert.False(G9CReconcileEstimate.Decide([allDevice], [allServer], resync: false, new G9CSyncServerOptions { ReconcileHandOverRatio = 0 }).HandOver);
    }

    [Fact]
    public async Task Heartbeats_leave_while_the_next_chunk_is_slow_and_the_chunks_arrive_in_order()
    {
        var chunks = new List<G9DtSyncChunk>();
        await foreach (var chunk in G9CStreamHeartbeats.With(Slow, TimeSpan.FromMilliseconds(40), CancellationToken.None)) chunks.Add(chunk);
        var real = chunks.Where(c => c.Sequence >= 0).Select(c => c.Sequence).ToList();
        Assert.Equal([0, 1, 2], real);
        Assert.Contains(chunks, c => c.Sequence == -1);
        Assert.All(chunks.Where(c => c.Sequence == -1), c => Assert.False(c.IsFinal));
        Assert.True(chunks[^1].IsFinal);

        static async IAsyncEnumerable<G9DtSyncChunk> Slow([EnumeratorCancellation] CancellationToken ct)
        {
            for (var i = 0; i < 3; i++)
            {
                await Task.Delay(150, ct);
                yield return new G9DtSyncChunk { Sequence = i, IsFinal = i == 2 };
            }
        }
    }

    [Fact]
    public async Task A_cancelled_heartbeat_stream_stops_the_inner_stream()
    {
        using var cts = new CancellationTokenSource();
        var stopped = new TaskCompletionSource();
        var seen = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in G9CStreamHeartbeats.With(Endless, TimeSpan.FromMilliseconds(20), cts.Token))
            {
                if (++seen == 3) await cts.CancelAsync();
            }
        });
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));

        async IAsyncEnumerable<G9DtSyncChunk> Endless([EnumeratorCancellation] CancellationToken ct)
        {
            try
            {
                while (true)
                {
                    await Task.Delay(Timeout.Infinite, ct);
                    yield return new G9DtSyncChunk();
                }
            }
            finally
            {
                stopped.TrySetResult();
            }
        }
    }

    /// <summary>A device and a server digest of <paramref name="rows" /> keys where <paramref name="share" /> of the versions differ.</summary>
    private static (G9DtTableDigest Device, G9CStoreTableDigest Server, long Differing) Digests(int rows, double share, bool sample)
    {
        var device = new G9DtTableDigest { TableId = 7 };
        var counts = new int[G9CSyncDigest.BucketCount];
        var digests = new long[G9CSyncDigest.BucketCount];
        var cells = G9CSyncDigest.SampleBuckets.Count * G9CSyncDigest.BucketCount;
        var deviceSampleCounts = new int[cells];
        var deviceSampleDigests = new long[cells];
        var serverSampleCounts = new int[cells];
        var serverSampleDigests = new long[cells];
        var random = new Random(20261203);
        long differing = 0;
        for (var i = 0; i < rows; i++)
        {
            var key = G9CSyncKey.FromGuid(new Guid(i, (short)(i >> 16), 7, new byte[8]));
            var differs = random.NextDouble() < share;
            if (differs) differing++;
            var deviceHash = G9CSyncDigest.GetRowHash(key, 1);
            var serverHash = G9CSyncDigest.GetRowHash(key, differs ? 2 : 1);
            var both = G9CSyncDigest.GetBucketAndCell(key);
            var bucket = both >> 8;
            device.Counts[bucket]++;
            device.Digests[bucket] ^= deviceHash;
            counts[bucket]++;
            digests[bucket] ^= serverHash;
            for (var s = 0; s < G9CSyncDigest.SampleBuckets.Count; s++)
            {
                if (G9CSyncDigest.SampleBuckets[s] != bucket) continue;
                var cell = s * G9CSyncDigest.BucketCount + (both & 255);
                deviceSampleCounts[cell]++;
                deviceSampleDigests[cell] ^= deviceHash;
                serverSampleCounts[cell]++;
                serverSampleDigests[cell] ^= serverHash;
            }
        }

        if (sample)
        {
            device.SampleBuckets = [.. G9CSyncDigest.SampleBuckets];
            device.SampleCounts = deviceSampleCounts;
            device.SampleDigests = deviceSampleDigests;
        }

        var server = sample
            ? new G9CStoreTableDigest { TableId = 7, Counts = counts, Digests = digests, SampleCounts = serverSampleCounts, SampleDigests = serverSampleDigests }
            : new G9CStoreTableDigest { TableId = 7, Counts = counts, Digests = digests };
        return (device, server, differing);
    }
}
