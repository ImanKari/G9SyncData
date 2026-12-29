using System.Diagnostics;

namespace G9SyncData.Client.Progress;

/// <summary>
///     Turns phase transitions and row/byte counts into monotonic progress (.agents/skills/g9-syncdata/references/progress.md).
/// </summary>
/// <remarks>
///     <para>
///         The run is planned as a list of phases with EXPECTED durations (learned per device from past runs, or defaults).
///         Entering a phase allocates it a span of the REMAINING bar proportional to its expected share of the remaining
///         work; the part of the bar already covered is frozen. Monotonicity therefore holds by construction, even when
///         expectations change mid-run (e.g. once the pull plan reveals the row count).
///     </para>
///     <para>
///         Inside a phase, real counts drive the fraction; a phase with no signal yet (connect, plan) creeps toward 90% of its
///         span along an exponential curve scaled by its expected duration. A phase never reports its span complete until the
///         next phase starts, so 100% means finished.
///     </para>
/// </remarks>
internal sealed class G9CSyncProgressTracker : IDisposable
{
    private readonly object _lock = new();
    private readonly Guid _runId;
    private readonly Action<G9DtSyncProgress> _publish;
    private readonly Func<int> _queuedBehind;
    private readonly long _minIntervalTicks;
    private readonly List<PlanEntry> _plan = [];
    private readonly Dictionary<string, double> _durations = new(StringComparer.Ordinal);
    private readonly Stopwatch _runClock = Stopwatch.StartNew();
    private readonly Stopwatch _phaseClock = new();
    private readonly Timer _timer;

    private G9ESyncPhase _phase = G9ESyncPhase.Queued;
    private string? _postStep;
    private string? _table;
    private string? _subscription;
    private double _base;
    private double _span;
    private double _overall;
    private double _fraction;
    private double _phaseExpectedMs;
    private long _rowsDone;
    private long _rowsTotal;
    private long _bytesDone;
    private long _bytesTotal;
    private long _lastPublish;
    private bool _realSignal;
    private G9EReconcileStep _reconcileStep;
    private G9EApplyStep _applyStep;
    private long _phaseRowsTotal;
    private double _applyTail;
    private double _stepBase;
    private bool _terminal;
    private bool _cancelPending;
    private bool _disposed;

    private readonly Lock _publishLock = new();
    private G9DtSyncProgress? _lastPublished;
    private long _sequence;
    private bool _timerRunning;

    private readonly TimeSpan _slowAfter;
    private readonly int _maxAttempts;
    private G9ESyncLinkState _linkState;
    private G9ESyncLinkReason _linkReason;
    private int _linkAttempt;
    private long _linkSince = Stopwatch.GetTimestamp();

    /// <summary>When the next attempt starts (Stopwatch ticks, backoff), or null.</summary>
    private long? _retryAt;

    /// <summary>The whole seconds of RetryIn last published.</summary>
    private long _retrySeconds = -1;

    /// <summary>Since when a call or stream has waited for data (Stopwatch ticks), or null.</summary>
    private long? _waitSince;

    public G9CSyncProgressTracker(Guid runId, Action<G9DtSyncProgress> publish, Func<int> queuedBehind, double maxHz, TimeSpan? slowAfter = null,
        int maxAttempts = 5)
    {
        _runId = runId;
        _publish = publish;
        _queuedBehind = queuedBehind;
        _minIntervalTicks = maxHz <= 0 ? 0 : (long)(Stopwatch.Frequency / maxHz);
        _slowAfter = slowAfter is { } value && value > TimeSpan.Zero ? value : TimeSpan.FromSeconds(8);
        _maxAttempts = Math.Max(0, maxAttempts);
        _timer = new Timer(_ => Tick(), null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>The link's state (tests, logs).</summary>
    public G9ESyncLinkState LinkState
    {
        get
        {
            lock (_lock) return _linkState;
        }
    }

    /// <summary>A call or stream starts waiting for its answer or next chunk (a wait already running keeps its start).</summary>
    public void LinkWait()
    {
        lock (_lock)
        {
            _waitSince ??= Stopwatch.GetTimestamp();
            EnsureTimerLocked();
        }
    }

    /// <summary>Data arrived (an answer, a chunk that is not a heartbeat): the wait ends and the link is ok.</summary>
    public void LinkData()
    {
        G9DtSyncProgress? sample = null;
        lock (_lock)
        {
            _waitSince = null;
            if (_linkState != G9ESyncLinkState.Ok) sample = SetLinkLocked(G9ESyncLinkState.Ok, G9ESyncLinkReason.None, 0, null);
        }

        Emit(sample);
    }

    /// <summary>The wait ended without data (a failure, a stream's end, a connect): the state stays as it is.</summary>
    public void LinkIdle()
    {
        lock (_lock) _waitSince = null;
    }

    /// <summary>A transient failure was caught; the next attempt starts after <paramref name="delay" />.</summary>
    public void LinkRetrying(G9ESyncLinkReason reason, int attempt, TimeSpan delay)
    {
        G9DtSyncProgress? sample;
        lock (_lock)
        {
            _waitSince = null;
            var at = Stopwatch.GetTimestamp() + (long)(Math.Max(0, delay.TotalSeconds) * Stopwatch.Frequency);
            sample = SetLinkLocked(G9ESyncLinkState.Retrying, reason, attempt, at);
            EnsureTimerLocked();
        }

        Emit(sample);
    }

    /// <summary>The backoff is over and the next attempt runs: still retrying until its first data.</summary>
    public void LinkAttempt()
    {
        G9DtSyncProgress? sample;
        lock (_lock)
        {
            if (_linkState != G9ESyncLinkState.Retrying || _retryAt is null) return;
            _retryAt = null;
            _retrySeconds = -1;
            sample = SampleLocked(force: true);
        }

        Emit(sample);
    }

    /// <summary>The connection dropped between calls and the engine reconnects (attempt 0); nothing while already retrying.</summary>
    public void LinkReconnecting()
    {
        G9DtSyncProgress? sample = null;
        lock (_lock)
        {
            if (_linkState != G9ESyncLinkState.Retrying) sample = SetLinkLocked(G9ESyncLinkState.Retrying, G9ESyncLinkReason.ConnectionLost, 0, null);
        }

        Emit(sample);
    }

    private G9DtSyncProgress? SetLinkLocked(G9ESyncLinkState state, G9ESyncLinkReason reason, int attempt, long? retryAt)
    {
        if (_terminal || _disposed) return null;
        var changed = state != _linkState || attempt != _linkAttempt || reason != _linkReason;
        if (state != _linkState) _linkSince = Stopwatch.GetTimestamp();
        _linkState = state;
        _linkReason = reason;
        _linkAttempt = attempt;
        _retryAt = retryAt;
        _retrySeconds = retryAt is { } at ? RetrySeconds(at) : -1;
        return changed || retryAt is not null ? SampleLocked(force: true) : null;
    }

    private static long RetrySeconds(long at) =>
        (long)Math.Ceiling(Math.Max(0, at - Stopwatch.GetTimestamp()) / (double)Stopwatch.Frequency);

    private void EnsureTimerLocked()
    {
        if (_timerRunning || _terminal || _disposed) return;
        _timerRunning = true;
        _timer.Change(200, 200);
    }

    private void Tick()
    {
        G9DtSyncProgress? sample = null;
        lock (_lock)
        {
            if (_terminal || _disposed) return;
            var now = Stopwatch.GetTimestamp();
            if (_linkState == G9ESyncLinkState.Ok && _waitSince is { } since && now - since >= (long)(_slowAfter.TotalSeconds * Stopwatch.Frequency))
            {
                sample = SetLinkLocked(G9ESyncLinkState.Slow, G9ESyncLinkReason.NoAnswer, 0, null);
            }
            else if (_retryAt is { } at && RetrySeconds(at) is var seconds && seconds != _retrySeconds)
            {
                _retrySeconds = seconds;
                sample = SampleLocked(force: true);
            }
        }

        Emit(sample);
        Creep();
    }

    public double Overall
    {
        get
        {
            lock (_lock) return _overall;
        }
    }

    /// <summary>Measured milliseconds per phase (post steps keyed <c>PostStep:name</c>).</summary>
    public IReadOnlyDictionary<string, double> Durations
    {
        get
        {
            lock (_lock) return new Dictionary<string, double>(_durations, StringComparer.Ordinal);
        }
    }

    /// <summary>Appends a phase to the plan with its expected duration.</summary>
    public void Plan(G9ESyncPhase phase, double expectedMs, string? name = null)
    {
        lock (_lock)
        {
            if (!_terminal) _plan.Add(new PlanEntry(phase, name, Math.Max(0, expectedMs)));
        }
    }

    /// <summary>Updates the expected duration of a planned phase that has not started yet.</summary>
    public void Expect(G9ESyncPhase phase, double expectedMs, string? name = null)
    {
        lock (_lock)
        {
            var entry = _plan.Find(e => e.Phase == phase && string.Equals(e.Name, name, StringComparison.Ordinal));
            if (entry is not null) entry.ExpectedMs = Math.Max(0, expectedMs);
        }
    }

    public void Enter(G9ESyncPhase phase, long rowsTotal = 0, long bytesTotal = 0, string? name = null)
    {
        G9DtSyncProgress? sample;
        lock (_lock)
        {
            if (_terminal || _disposed) return;
            CloseLocked();

            var index = _plan.FindIndex(e => e.Phase == phase && string.Equals(e.Name, name, StringComparison.Ordinal));
            var expected = 500d;
            if (index >= 0)
            {
                expected = _plan[index].ExpectedMs;
                _plan.RemoveRange(0, index + 1);
            }

            expected = Math.Max(1, expected);
            var remaining = _plan.Sum(e => e.ExpectedMs);
            _base = _overall;
            _span = (1 - _base) * expected / (expected + remaining);
            _phase = phase;
            _postStep = name;
            _rowsDone = 0;
            _rowsTotal = Math.Max(0, rowsTotal);
            _bytesDone = 0;
            _bytesTotal = Math.Max(0, bytesTotal);
            _fraction = 0;
            _realSignal = false;
            _reconcileStep = G9EReconcileStep.None;
            _applyStep = G9EApplyStep.Rows;
            _phaseRowsTotal = _rowsTotal;
            _phaseExpectedMs = expected;
            _phaseClock.Restart();
            EnsureTimerLocked();
            sample = SampleLocked(force: true);
        }

        Emit(sample);
    }

    /// <summary>Reports absolute counts for the current phase.</summary>
    public void Report(long rowsDone, long bytesDone = -1, string? table = null, string? subscriptionKey = null)
    {
        G9DtSyncProgress? sample;
        lock (_lock)
        {
            if (_terminal || _disposed) return;
            var stepEnded = _applyStep != G9EApplyStep.Rows;
            if (stepEnded)
            {
                _applyStep = G9EApplyStep.Rows;
                _rowsTotal = _phaseRowsTotal;
            }

            _rowsDone = Math.Max(0, rowsDone);
            if (bytesDone >= 0) _bytesDone = bytesDone;
            if (table is not null) _table = table;
            if (subscriptionKey is not null) _subscription = subscriptionKey;
            var fraction = _rowsTotal > 0 ? (double)_rowsDone / _rowsTotal
                : _bytesTotal > 0 ? (double)_bytesDone / _bytesTotal
                : _fraction;
            if (_phase == G9ESyncPhase.Applying) fraction *= 1 - _applyTail;
            _realSignal = _rowsTotal > 0 || _bytesTotal > 0;
            AdvanceLocked(fraction);
            sample = SampleLocked(force: stepEnded);
        }

        Emit(sample);
    }

    /// <summary>
    ///     The phase's row total as it is known now (1.9.0): a plan's counts are estimates, and as each part ends what it carried takes its
    ///     place. Said with the next report. The bar keeps the place it reached.
    /// </summary>
    public void SetRowsTotal(long rowsTotal)
    {
        lock (_lock)
        {
            if (_terminal || _disposed) return;
            _rowsTotal = Math.Max(0, rowsTotal);
            _phaseRowsTotal = _rowsTotal;
        }
    }

    /// <summary>The phase's rows are all here: its last sample says as many of as many.</summary>
    public void FinishRows(long rows, long bytesDone)
    {
        G9DtSyncProgress? sample;
        lock (_lock)
        {
            if (_terminal || _disposed) return;
            _rowsTotal = _phaseRowsTotal = _rowsDone = Math.Max(0, rows);
            _bytesDone = bytesDone;
            _realSignal = true;
            AdvanceLocked(1);
            sample = SampleLocked(force: true);
        }

        Emit(sample);
    }

    /// <summary>
    ///     Keeps <paramref name="share" /> (0..0.5) of the Applying span for moving out after the rows: a run that handed a reconciliation
    ///     over sweeps after its last slice, and without the reserve the bar sat at 99 % through it (1.5.26). Call before entering Applying.
    /// </summary>
    public void ReserveApplyTail(double share)
    {
        lock (_lock) _applyTail = Math.Clamp(share, 0, 0.5);
    }

    /// <summary>Reports a step of the apply with its own counts (MovingOut: rows moved out of rows to move out); the bar fills the rest of the span.</summary>
    public void ReportApplyStep(G9EApplyStep step, long done, long total, string? table)
    {
        G9DtSyncProgress? sample;
        lock (_lock)
        {
            if (_terminal || _disposed || _phase != G9ESyncPhase.Applying) return;
            var changed = step != _applyStep;
            if (changed) _stepBase = _fraction;
            _applyStep = step;
            _rowsDone = Math.Max(0, done);
            _rowsTotal = Math.Max(0, total);
            if (table is not null) _table = table;
            _realSignal = true;
            AdvanceLocked(_stepBase + (1 - _stepBase) * (total > 0 ? Math.Min(1, (double)done / total) : 1));
            sample = SampleLocked(force: changed);
        }

        Emit(sample);
    }

    /// <summary>
    ///     Reports a reconciliation's step (ADR-0083): real counts for the app to show, and the 0..1 fraction of the phase they amount to.
    /// </summary>
    public void ReportReconcile(G9EReconcileStep step, long rowsDone, long rowsTotal, double fraction, string? table, string? subscriptionKey)
    {
        G9DtSyncProgress? sample;
        lock (_lock)
        {
            if (_terminal || _disposed || _phase != G9ESyncPhase.Reconciling) return;
            var changed = step != _reconcileStep;
            _reconcileStep = step;
            _rowsDone = Math.Max(0, rowsDone);
            _rowsTotal = Math.Max(0, rowsTotal);
            _table = table;
            if (subscriptionKey is not null) _subscription = subscriptionKey;
            _realSignal = true;
            AdvanceLocked(fraction);
            sample = SampleLocked(force: changed);
        }

        Emit(sample);
    }

    /// <summary>Reports a 0..1 fraction of the current phase (post steps).</summary>
    public void ReportFraction(double fraction)
    {
        G9DtSyncProgress? sample;
        lock (_lock)
        {
            if (_terminal || _disposed) return;
            _realSignal = true;
            AdvanceLocked(fraction);
            sample = SampleLocked(force: false);
        }

        Emit(sample);
    }

    public void SetCancelPending()
    {
        G9DtSyncProgress? sample;
        lock (_lock)
        {
            if (_terminal || _disposed) return;
            _cancelPending = true;
            sample = SampleLocked(force: true);
        }

        Emit(sample);
    }

    public void Complete(G9ESyncPhase terminal)
    {
        G9DtSyncProgress? sample;
        lock (_lock)
        {
            if (_terminal || _disposed) return;
            CloseLocked();
            _terminal = true;
            _timerRunning = false;
            _timer.Change(Timeout.Infinite, Timeout.Infinite);
            if (terminal == G9ESyncPhase.Completed)
            {
                _overall = 1;
                _fraction = 1;
            }

            _phase = terminal;
            sample = SampleLocked(force: true);
        }

        Emit(sample);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
        }

        _timer.Dispose();
    }

    private void Creep()
    {
        G9DtSyncProgress? sample;
        lock (_lock)
        {
            if (_terminal || _disposed || _realSignal || _phase == G9ESyncPhase.Queued) return;
            var elapsed = _phaseClock.Elapsed.TotalMilliseconds;
            AdvanceLocked(0.9 * (1 - Math.Exp(-elapsed / Math.Max(100, _phaseExpectedMs))));
            sample = SampleLocked(force: false);
        }

        Emit(sample);
    }

    private void AdvanceLocked(double fraction)
    {
        fraction = Math.Clamp(fraction, 0, 0.995);
        if (fraction > _fraction) _fraction = fraction;
        var overall = Math.Min(0.999, _base + (_span * _fraction));
        if (overall > _overall) _overall = overall;
    }

    private void CloseLocked()
    {
        if (_phase is G9ESyncPhase.Queued or G9ESyncPhase.Completed or G9ESyncPhase.Canceled or G9ESyncPhase.Failed) return;
        var key = _phase == G9ESyncPhase.PostStep ? "PostStep:" + _postStep : _phase.ToString();
        _durations[key] = _durations.GetValueOrDefault(key) + _phaseClock.Elapsed.TotalMilliseconds;
        _overall = Math.Max(_overall, Math.Min(0.999, _base + _span));
    }

    private G9DtSyncProgress? SampleLocked(bool force)
    {
        var now = Stopwatch.GetTimestamp();
        if (!force && now - _lastPublish < _minIntervalTicks) return null;
        _lastPublish = now;

        var phaseSeconds = Math.Max(0.001, _phaseClock.Elapsed.TotalSeconds);
        var rowsPerSecond = _rowsDone / phaseSeconds;
        TimeSpan? eta = null;
        if (_terminal)
        {
            eta = TimeSpan.Zero;
        }
        else if (_overall > 0.02)
        {
            eta = TimeSpan.FromMilliseconds(_runClock.Elapsed.TotalMilliseconds * (1 - _overall) / _overall);
        }

        return new G9DtSyncProgress(_runId, _phase, _overall, _fraction, _rowsDone, _rowsTotal, _bytesDone, _bytesTotal, _subscription, _table,
            rowsPerSecond, eta, SafeQueued(), _postStep, _cancelPending)
        {
            ReconcileStep = _phase == G9ESyncPhase.Reconciling ? _reconcileStep : G9EReconcileStep.None,
            ApplyStep = _phase == G9ESyncPhase.Applying ? _applyStep : G9EApplyStep.Rows,
            Link = new G9DtSyncLink(_linkState, _linkReason, _linkAttempt, _maxAttempts,
                _retryAt is { } at ? TimeSpan.FromSeconds(Math.Max(0, at - now) / (double)Stopwatch.Frequency) : null,
                TimeSpan.FromSeconds((now - _linkSince) / (double)Stopwatch.Frequency)),
            Sequence = ++_sequence
        };
    }

    private int SafeQueued()
    {
        try
        {
            return _queuedBehind();
        }
        catch (InvalidOperationException)
        {
            return 0;
        }
    }

    /// <summary>
    ///     Samples are taken under the state lock but published outside it, so the creep timer and the run thread can race.
    ///     Publishing is serialised and a sample older than the last published one (lower overall, or an earlier phase) is
    ///     dropped, so consumers always see a monotonic stream.
    /// </summary>
    private void Emit(G9DtSyncProgress? sample)
    {
        if (sample is null) return;
        lock (_publishLock)
        {
            if (_lastPublished is { } last && (sample.Overall < last.Overall || sample.Phase < last.Phase || sample.Sequence < last.Sequence)) return;
            _lastPublished = sample;
            try
            {
                _publish(sample);
            }
            catch (Exception)
            {
                // A progress consumer must never break the sync.
            }
        }
    }

    private sealed class PlanEntry(G9ESyncPhase phase, string? name, double expectedMs)
    {
        public G9ESyncPhase Phase { get; } = phase;
        public string? Name { get; } = name;
        public double ExpectedMs { get; set; } = expectedMs;
    }
}
