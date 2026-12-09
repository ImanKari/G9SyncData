using G9SyncData.Client;

namespace G9SyncData.Tests.Client;

/// <summary>
///     ADR-0093 (1.5.35): a download's and an apply's cost is a fixed part plus a rate, learned apart, so the repair-or-download rule
///     (ADR-0091) hands over when the device really downloads faster. A field device learned one number per phase from small
///     runs - an apply of 3,552 ms per 1,000 rows - while its 477,512-row snapshot applied at about 185, and kept repairing key by key.
///     The TypeScript twin: <c>js/packages/syncdata/test/phaseCost.test.ts</c>.
/// </summary>
public sealed class PhaseCostTests
{
    private static readonly G9CSyncEngine.PhaseCost Download = new("DownloadFixedMs", 300, "DownloadRatePerKRow", 350);
    private static readonly G9CSyncEngine.PhaseCost Apply = new("ApplyFixedMs", 200, "ApplyRatePerKRow", 250);

    [Fact]
    public void A_small_run_teaches_the_fixed_part_and_a_bulk_run_the_rate()
    {
        var history = new Dictionary<string, double>();
        var samples = new Dictionary<string, double>();
        Apply.Sample(samples, history, 5_737, 21_300);
        Assert.Equal(["ApplyFixedMs"], samples.Keys);
        Assert.Equal(21_300 - 5.737 * 250, samples["ApplyFixedMs"], 3);
        Learn(history, samples);

        samples.Clear();
        Apply.Sample(samples, history, 477_512, 88_500);
        Assert.Equal(["ApplyRatePerKRow"], samples.Keys);
        Assert.Equal((88_500 - history["ApplyFixedMs"]) / 477.512, samples["ApplyRatePerKRow"], 3);

        // Never negative, never below a tenth of the run.
        samples.Clear();
        Apply.Sample(samples, new Dictionary<string, double> { ["ApplyRatePerKRow"] = 10_000 }, 1_000, 500);
        Assert.Equal(0, samples["ApplyFixedMs"]);
        samples.Clear();
        Apply.Sample(samples, new Dictionary<string, double> { ["ApplyFixedMs"] = 1_000_000 }, 20_000, 10_000);
        Assert.Equal(50, samples["ApplyRatePerKRow"], 3);
    }

    [Fact]
    public void The_field_devices_runs_hand_a_large_repair_over_where_the_old_rule_repaired()
    {
        // The field device's runs, in order: small pulls, then the 477,512-row snapshot (downloaded in 25 s, applied in 88.5 s).
        var history = new Dictionary<string, double>
        {
            // What 1.5.33 learned and kept: not read any more.
            ["DownloadPerKRow"] = 799,
            ["ApplyPerKRow"] = 3_552,
            // Its measured repair: 1,431-1,466 ms per 1,000 rows over 22,684 rows.
            ["ReconcileFetchPerKRow"] = 1_450
        };
        Run(history, 5_737, 2_000, 21_300);
        Run(history, 3_854, 1_500, 19_900);
        Run(history, 477_512, 25_000, 88_500);

        // A subscription of 200,000 rows that differs in 60,000 (under the 100,000-row threshold): ~87 s to repair.
        var (handOver, repairMs, downloadMs) = G9CSyncEngine.DecideHandOver(100_000, 60_000, 200_000, history);
        Assert.Equal(87_000, repairMs, 0);
        Assert.InRange(downloadMs, 40_000, 70_000);
        Assert.True(handOver, $"repair {repairMs:N0} ms, download {downloadMs:N0} ms");

        // The old rule on the old numbers: 200 x (799 + 3,552) = 870 s against 87 s - it repaired.
        Assert.True(200 * (799 + 3_552) > repairMs);

        // A small difference is still repaired: 5,000 rows ~7 s.
        Assert.False(G9CSyncEngine.DecideHandOver(100_000, 5_000, 200_000, history).HandOver);
    }

    /// <summary>One successful pull's samples, merged as the stores merge them (EWMA 0.7 / 0.3, the first sample as is).</summary>
    private static void Run(Dictionary<string, double> history, long rows, double downloadMs, double applyMs)
    {
        var samples = new Dictionary<string, double>();
        Download.Sample(samples, history, rows, downloadMs);
        Apply.Sample(samples, history, rows, applyMs);
        Learn(history, samples);
    }

    private static void Learn(Dictionary<string, double> history, Dictionary<string, double> samples)
    {
        foreach (var (key, value) in samples) history[key] = history.TryGetValue(key, out var old) ? old * 0.7 + value * 0.3 : value;
    }
}
