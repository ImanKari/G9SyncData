namespace G9SyncData.Client;

/// <summary>
///     What a download and an apply cost on this device (1.5.35, ADR-0093): a FIXED part per run plus a RATE per 1,000 rows, learned
///     apart. Until 1.5.34 one number per phase - ms / rows of every run from 500 rows - was mostly the fixed part of small runs: a
///     field device learned an apply of 3,552 ms per 1,000 rows from 5,737 rows in 21.3 s, while its 477,512-row snapshot applied at
///     about 185; the repair-or-download rule (ADR-0091) then predicted ~1,165 s for a download that took ~114 s and repaired key by key.
///     A run of <see cref="BulkRunRows" /> rows or more teaches the rate (what it took beyond the learned fixed part); a smaller run
///     teaches the fixed part (what it took beyond its rows at the learned rate). The keys are new, so what the old rule learned is
///     not read.
/// </summary>
public sealed partial class G9CSyncEngine
{
    /// <summary>Rows from which a run's time is mostly per row and teaches the rate.</summary>
    internal const long BulkRunRows = 20_000;

    private const string StatDownloadFixed = "DownloadFixedMs";
    private const string StatDownloadRate = "DownloadRatePerKRow";
    private const string StatApplyFixed = "ApplyFixedMs";
    private const string StatApplyRate = "ApplyRatePerKRow";

    private static readonly PhaseCost DownloadCost = new(StatDownloadFixed, 300, StatDownloadRate, 350);
    private static readonly PhaseCost ApplyCost = new(StatApplyFixed, 200, StatApplyRate, 250);

    /// <summary>One phase's learned cost: <c>fixed + rows / 1000 × rate</c>.</summary>
    internal sealed record PhaseCost(string FixedKey, double FixedDefault, string RateKey, double RateDefault)
    {
        public double Fixed(IReadOnlyDictionary<string, double> history) =>
            history.TryGetValue(FixedKey, out var value) && value >= 0 ? value : FixedDefault;

        public double Rate(IReadOnlyDictionary<string, double> history) =>
            history.TryGetValue(RateKey, out var value) && value > 0 ? value : RateDefault;

        public double Expected(IReadOnlyDictionary<string, double> history, long rows) => Fixed(history) + rows / 1000d * Rate(history);

        /// <summary>
        ///     What one run teaches: from <see cref="BulkRunRows" /> rows the rate (its time beyond the fixed part, at least a tenth of
        ///     its time), below that the fixed part (its time beyond its rows at the learned rate, never negative).
        /// </summary>
        public void Sample(IDictionary<string, double> samples, IReadOnlyDictionary<string, double> history, long rows, double ms)
        {
            if (rows <= 0 || ms < 0) return;
            if (rows >= BulkRunRows) samples[RateKey] = Math.Max(ms * 0.1, ms - Fixed(history)) / (rows / 1000d);
            else samples[FixedKey] = Math.Max(0, ms - rows / 1000d * Rate(history));
        }
    }
}
