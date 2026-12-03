using G9SyncData.Protocol;
using G9SyncData.Server.Storage;

namespace G9SyncData.Server.Engine;

/// <summary>
///     How many rows of a reconciliation really differ, and whether it is a download rather than a repair (ADR-0083).
/// </summary>
/// <remarks>
///     A bucket of a 300,000-row table holds ~1,170 rows and mismatches when any ONE of them differs, so the share of mismatched buckets
///     says little: 2,000 scattered differences mismatch nearly every bucket. Each observation - a bucket, or one of the 256 cells of a
///     bucket the device sampled (<see cref="G9CSyncDigest.SampleBuckets" />) - holding n rows mismatches with probability
///     1 - (1 - p)^n when each row differs with probability p; p is the value whose expected count of mismatched observations equals the
///     count seen (method of moments, solved by bisection - the expectation rises with p). Cells of ~5 rows resolve p where the
///     buckets have long saturated. Estimated differing rows = p × rows, never fewer than the mismatched buckets.
/// </remarks>
internal static class G9CReconcileEstimate
{
    public sealed record Decision(bool HandOver, long Differing, long Rows, List<G9DtTableDifference> Differences);

    /// <summary>The estimate for every table that differs, and the hand-over decision for the whole subscription.</summary>
    public static Decision Decide(IReadOnlyList<G9DtTableDigest> device, IReadOnlyList<G9CStoreTableDigest> server, bool resync, G9CSyncServerOptions options)
    {
        var differences = new List<G9DtTableDifference>();
        long rows = 0;
        long differing = 0;
        foreach (var digest in device)
        {
            var other = server.FirstOrDefault(s => s.TableId == digest.TableId);
            if (other is null)
            {
                rows += digest.Counts.Sum(c => (long)c);
                continue;
            }

            var difference = Estimate(digest, other);
            differences.Add(difference);
            rows += difference.Rows;
            differing += difference.Differing;
        }

        var handOver = differing > 0 && differing >= options.ReconcileHandOverMinRows
                       && (resync
                           || (options.ReconcileHandOverRatio > 0 && differing >= options.ReconcileHandOverRatio * rows)
                           || (options.ReconcileHandOverRows > 0 && differing >= options.ReconcileHandOverRows));
        return new Decision(handOver, differing, rows, differences);
    }

    /// <summary>One table's estimate from the device's digest and the server's.</summary>
    public static G9DtTableDifference Estimate(G9DtTableDigest device, G9CStoreTableDigest server)
    {
        var sampled = new int[G9CSyncDigest.BucketCount];
        Array.Fill(sampled, -1);
        var sampleUsable = device.SampleBuckets.Count > 0 && server.SampleCounts.Length == device.SampleBuckets.Count * G9CSyncDigest.BucketCount
                                                          && device.SampleCounts.Length == server.SampleCounts.Length
                                                          && device.SampleDigests.Length == server.SampleDigests.Length;
        if (sampleUsable)
        {
            for (var i = 0; i < device.SampleBuckets.Count; i++) sampled[device.SampleBuckets[i]] = i;
        }

        var observations = new List<int>(G9CSyncDigest.BucketCount * 2);
        var mismatchedObservations = 0;
        var mismatchedBuckets = 0;
        long rows = 0;
        for (var bucket = 0; bucket < G9CSyncDigest.BucketCount; bucket++)
        {
            var n = Math.Max(device.Counts[bucket], server.Counts[bucket]);
            rows += n;
            var mismatch = device.Counts[bucket] != server.Counts[bucket] || device.Digests[bucket] != server.Digests[bucket];
            if (mismatch) mismatchedBuckets++;
            if (sampled[bucket] >= 0)
            {
                // A sampled bucket is observed through its cells instead.
                var first = sampled[bucket] * G9CSyncDigest.BucketCount;
                for (var cell = first; cell < first + G9CSyncDigest.BucketCount; cell++)
                {
                    var m = Math.Max(device.SampleCounts[cell], server.SampleCounts[cell]);
                    if (m == 0) continue;
                    observations.Add(m);
                    if (device.SampleCounts[cell] != server.SampleCounts[cell] || device.SampleDigests[cell] != server.SampleDigests[cell]) mismatchedObservations++;
                }

                continue;
            }

            if (n == 0) continue;
            observations.Add(n);
            if (mismatch) mismatchedObservations++;
        }

        var p = Solve(observations, mismatchedObservations);
        var estimate = (long)Math.Round(p * rows);
        return new G9DtTableDifference
        {
            TableId = device.TableId, Rows = rows, Differing = Math.Min(rows, Math.Max(estimate, mismatchedBuckets)), Buckets = mismatchedBuckets
        };
    }

    /// <summary>The per-row probability p with Σ (1 - (1 - p)^n) = mismatched.</summary>
    internal static double Solve(IReadOnlyList<int> observations, int mismatched)
    {
        if (mismatched <= 0 || observations.Count == 0) return 0;
        if (mismatched >= observations.Count) return 1;
        double low = 0, high = 1;
        for (var iteration = 0; iteration < 60; iteration++)
        {
            var p = (low + high) / 2;
            double expected = 0;
            foreach (var n in observations) expected += 1 - Math.Pow(1 - p, n);
            if (expected < mismatched) low = p;
            else high = p;
        }

        return (low + high) / 2;
    }
}
