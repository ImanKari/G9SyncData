using G9SyncData.Client.Progress;

namespace G9SyncData.Tests.Client;

/// <summary>
///     1.5.26: after a hand-over the sweep ran with the bar frozen at 99 %. The Applying span keeps a tail for moving out, and MovingOut
///     reports its own counts while filling it (the twin of the TypeScript test in <c>test/reconcileHandOver.test.ts</c>).
/// </summary>
public sealed class ApplyStepProgressTests
{
    [Fact]
    public void After_a_hand_over_the_Applying_bar_keeps_a_tail_for_moving_out_and_MovingOut_fills_it()
    {
        var samples = new List<G9DtSyncProgress>();
        using var tracker = new G9CSyncProgressTracker(Guid.NewGuid(), samples.Add, () => 0, 0);
        tracker.Plan(G9ESyncPhase.Applying, 1000);
        tracker.ReserveApplyTail(0.1);
        tracker.Enter(G9ESyncPhase.Applying, 1000);
        tracker.Report(1000);
        var rowsDone = samples[^1];
        Assert.Equal(0.9, rowsDone.PhaseFraction, 5);
        Assert.Equal(G9EApplyStep.Rows, rowsDone.ApplyStep);

        tracker.ReportApplyStep(G9EApplyStep.MovingOut, 0, 30_000, null);
        tracker.ReportApplyStep(G9EApplyStep.MovingOut, 15_000, 30_000, "Pot");
        var half = samples[^1];
        Assert.Equal((G9EApplyStep.MovingOut, 15_000L, 30_000L, "Pot"), (half.ApplyStep, half.RowsDone, half.RowsTotal, half.Table));
        Assert.Equal(0.95, half.PhaseFraction, 5);
        Assert.True(half.Overall > rowsDone.Overall);

        tracker.Report(1000);
        var back = samples[^1];
        Assert.Equal((G9EApplyStep.Rows, 1000L), (back.ApplyStep, back.RowsTotal));
        Assert.True(back.Overall >= half.Overall);
    }
}
