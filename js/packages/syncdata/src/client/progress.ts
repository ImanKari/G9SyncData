// Twins of G9SyncData.Client/Progress/G9DtSyncProgress.cs and G9CSyncProgressTracker.cs
// (.agents/skills/g9-syncdata/references/progress.md): monotonic progress from phase transitions and row/byte counts.

/** Phases of a sync run, in execution order (`G9ESyncPhase`). */
export const G9ESyncPhase = {
  Queued: 0,
  Connecting: 1,
  Pushing: 2,
  Reconciling: 3,
  Planning: 4,
  Downloading: 5,
  Applying: 6,
  PostStep: 7,
  Completed: 8,
  Canceled: 9,
  Failed: 10,
} as const;
export type G9ESyncPhase = (typeof G9ESyncPhase)[keyof typeof G9ESyncPhase];

const PHASE_NAMES = ['Queued', 'Connecting', 'Pushing', 'Reconciling', 'Planning', 'Downloading', 'Applying', 'PostStep', 'Completed', 'Canceled', 'Failed'];

/** The .NET enum member name of a phase (the statistics and PhaseMs keys), e.g. `Downloading`. */
export function phaseName(phase: number): string {
  return PHASE_NAMES[phase] ?? String(phase);
}

/**
 * One progress sample. `overall` is monotonic within a run and reaches 1 only when the run completed. The library emits
 * numbers and phases; localising them is the app's job.
 */
/** What a reconciliation is doing, inside `Reconciling` (ADR-0083; .NET `G9EReconcileStep`). */
export enum G9EReconcileStep {
  /** Not reconciling. */
  None = 0,
  /** Hashing the device's rows: rowsDone / rowsTotal = tables digested / tables. */
  Digesting = 1,
  /** Receiving the server's keys of the buckets that differ: rowsDone = keys listed (rowsTotal 0). */
  Listing = 2,
  /** Fetching the rows that differ: rowsDone / rowsTotal = rows fetched / rows to fetch of `table`. */
  Fetching = 3,
  /** Applying fetched rows: rowsDone / rowsTotal = rows applied / rows to fetch of `table`. */
  Applying = 4,
  /** The server judged the difference a download: rowsDone / rowsTotal = rows estimated to differ / rows; the pull follows. */
  HandedOver = 5,
}

/** What the Applying phase is doing (1.5.26; .NET `G9EApplyStep`). */
export enum G9EApplyStep {
  /** Writing rows: rowsDone / rowsTotal = rows applied / rows downloaded. Also the value outside Applying. */
  Rows = 0,
  /**
   * Moving out rows the server no longer sends: the sweep after a reconciliation handed over (ADR-0083), or a large MoveOut
   * section. rowsDone / rowsTotal = rows moved out / rows to move out; table = the table being moved out.
   */
  MovingOut = 1,
}

/** How the connection to the server is doing (1.5.27; .NET `G9ESyncLinkState`). */
export type G9SyncLinkState = 'ok' | 'slow' | 'retrying';

/**
 * Why the link is not ok (.NET `G9ESyncLinkReason`): `timeout` - a call, a stream or a connect ran out of time; `connection-lost` -
 * the connection closed or broke; `no-answer` - waiting for an answer that has not come yet (slow), or any other transient failure.
 */
export type G9SyncLinkReason = 'no-answer' | 'connection-lost' | 'timeout';

/**
 * The link to the server, in every sample of a run (1.5.27; .NET `G9DtSyncLink`). Absent from a sample of an older engine: read
 * it as ok. A sample is published at every change of `state` or `attempt`, and every whole second of `retryInMs`.
 */
export interface G9DtSyncLink {
  /**
   * `ok`; `slow` - a call or stream has waited longer than `linkSlowAfterMs` for its answer or next chunk (heartbeats are not
   * data); `retrying` - a transient failure was caught, from then through the backoff and the reconnect until the first data of
   * the next attempt. Data makes it `ok`.
   */
  state: G9SyncLinkState;
  /** Why it is not ok; null while ok. */
  reason: G9SyncLinkReason | null;
  /** 1-based retry number while retrying (0: a reconnect after the connection dropped between calls); 0 otherwise. */
  attempt: number;
  /** The engine's `maxRetries`. */
  maxAttempts: number;
  /** Milliseconds until the next attempt while waiting in backoff; null while an attempt runs (or not retrying). */
  retryInMs: number | null;
  /** How long the current state has lasted. */
  sinceMs: number;
}

export interface G9DtSyncProgress {
  runId: string;
  phase: G9ESyncPhase;
  /** 0..1, monotonic. */
  overall: number;
  /** 0..1 inside the phase. */
  phaseFraction: number;
  rowsDone: number;
  rowsTotal: number;
  bytesDone: number;
  bytesTotal: number;
  subscriptionKey: string | null;
  table: string | null;
  rowsPerSecond: number;
  /** Estimated milliseconds to completion of the run, or null while unknown. */
  etaMs: number | null;
  queuedBehind: number;
  postStepName: string | null;
  cancelPending: boolean;
  /** The reconciliation's step while `phase` is Reconciling; otherwise None (ADR-0083). */
  reconcileStep: G9EReconcileStep;
  /** The apply's step while `phase` is Applying (MovingOut: "removing rows the server no longer sends"); otherwise Rows (1.5.26). */
  applyStep: G9EApplyStep;
  /** The link to the server (1.5.27). Undefined from an older engine: read as ok. */
  link?: G9DtSyncLink;
}

/** The link settings of a tracker (the engine's `linkSlowAfterMs` and `maxRetries`). */
export interface G9SyncLinkOptions {
  slowAfterMs: number;
  maxAttempts: number;
}

interface PlanEntry {
  phase: G9ESyncPhase;
  name: string | null;
  expectedMs: number;
}

/**
 * Turns phase transitions and counts into monotonic progress. Each phase entered gets a span of the REMAINING bar in
 * proportion to its expected share of the remaining work, so monotonicity holds by construction; a phase without a
 * real signal creeps toward 90% of its span along an exponential curve scaled by its expected duration.
 */
export class G9SyncProgressTracker {
  private readonly _runId: string;
  private readonly _publish: (progress: G9DtSyncProgress) => void;
  private readonly _queuedBehind: () => number;
  private readonly _minIntervalMs: number;
  private readonly _plan: PlanEntry[] = [];
  private readonly _durations: { [key: string]: number } = {};
  private readonly _runStart = Date.now();
  private _phaseStart = Date.now();
  private _timer: ReturnType<typeof setInterval> | null = null;

  private _phase: G9ESyncPhase = G9ESyncPhase.Queued;
  private _postStep: string | null = null;
  private _table: string | null = null;
  private _subscription: string | null = null;
  private _base = 0;
  private _span = 0;
  private _overall = 0;
  private _fraction = 0;
  private _phaseExpectedMs = 0;
  private _rowsDone = 0;
  private _rowsTotal = 0;
  private _bytesDone = 0;
  private _bytesTotal = 0;
  private _lastPublish = 0;
  private _realSignal = false;
  private _reconcileStep: G9EReconcileStep = G9EReconcileStep.None;
  private _applyStep: G9EApplyStep = G9EApplyStep.Rows;
  /** The phase's own row total (Applying: rows downloaded), restored after a step reported its own counts. */
  private _phaseRowsTotal = 0;
  /** The share of the Applying span kept for moving out after the rows (a run that handed a reconciliation over). */
  private _applyTail = 0;
  /** The phase fraction when the current MovingOut step began: the step fills the span from there. */
  private _stepBase = 0;
  private _terminal = false;
  private _cancelPending = false;
  private _disposed = false;
  private _lastPublished: G9DtSyncProgress | null = null;
  private readonly _slowAfterMs: number;
  private readonly _maxAttempts: number;
  private _linkState: G9SyncLinkState = 'ok';
  private _linkReason: G9SyncLinkReason | null = null;
  private _linkAttempt = 0;
  private _linkSince = Date.now();
  /** When the next attempt starts (backoff), or null. */
  private _retryAt: number | null = null;
  /** The whole seconds of retryInMs last published. */
  private _retrySeconds = -1;
  /** Since when a call or stream has waited for data, or null. */
  private _waitSince: number | null = null;

  constructor(
    runId: string,
    publish: (progress: G9DtSyncProgress) => void,
    queuedBehind: () => number,
    maxHz: number,
    link: G9SyncLinkOptions = { slowAfterMs: 8000, maxAttempts: 5 },
  ) {
    this._runId = runId;
    this._publish = publish;
    this._queuedBehind = queuedBehind;
    this._minIntervalMs = maxHz <= 0 ? 0 : 1000 / maxHz;
    this._slowAfterMs = Math.max(0, link.slowAfterMs);
    this._maxAttempts = Math.max(0, link.maxAttempts);
  }

  /** The link's state (tests, logs). */
  get linkState(): G9SyncLinkState {
    return this._linkState;
  }

  /** A call or stream starts waiting for its answer or next chunk (a wait already running keeps its start). */
  linkWait(): void {
    if (this._waitSince === null) this._waitSince = Date.now();
    this._ensureTimer();
  }

  /** Data arrived (an answer, a chunk that is not a heartbeat): the wait ends and the link is ok. */
  linkData(): void {
    this._waitSince = null;
    if (this._linkState !== 'ok') this._setLink('ok', null, 0, null);
  }

  /** The wait ended without data (a failure, a stream's end, a connect): the state stays as it is. */
  linkIdle(): void {
    this._waitSince = null;
  }

  /** A transient failure was caught; the next attempt starts after `delayMs`. */
  linkRetrying(reason: G9SyncLinkReason, attempt: number, delayMs: number): void {
    this._waitSince = null;
    this._setLink('retrying', reason, attempt, Date.now() + Math.max(0, delayMs));
    this._ensureTimer();
  }

  /** The backoff is over and the next attempt runs: still retrying until its first data. */
  linkAttempt(): void {
    if (this._linkState !== 'retrying' || this._retryAt === null) return;
    this._retryAt = null;
    this._retrySeconds = -1;
    this._emit(this._sample(true));
  }

  /** The connection dropped between calls and the engine reconnects (attempt 0); nothing while already retrying. */
  linkReconnecting(): void {
    if (this._linkState !== 'retrying') this._setLink('retrying', 'connection-lost', 0, null);
  }

  private _setLink(state: G9SyncLinkState, reason: G9SyncLinkReason | null, attempt: number, retryAt: number | null): void {
    const changed = state !== this._linkState || attempt !== this._linkAttempt || reason !== this._linkReason;
    if (state !== this._linkState) this._linkSince = Date.now();
    this._linkState = state;
    this._linkReason = reason;
    this._linkAttempt = attempt;
    this._retryAt = retryAt;
    this._retrySeconds = retryAt === null ? -1 : Math.ceil(Math.max(0, retryAt - Date.now()) / 1000);
    if (changed || retryAt !== null) this._emit(this._sample(true));
  }

  private _tickLink(): void {
    const now = Date.now();
    if (this._linkState === 'ok' && this._waitSince !== null && now - this._waitSince >= this._slowAfterMs) {
      this._setLink('slow', 'no-answer', 0, null);
      return;
    }
    if (this._retryAt !== null) {
      const seconds = Math.ceil(Math.max(0, this._retryAt - now) / 1000);
      if (seconds !== this._retrySeconds) {
        this._retrySeconds = seconds;
        this._emit(this._sample(true));
      }
    }
  }

  private _ensureTimer(): void {
    if (this._timer === null && !this._terminal && !this._disposed) this._timer = setInterval(() => this._tick(), 200);
  }

  private _tick(): void {
    if (this._terminal || this._disposed) return;
    this._tickLink();
    this._creep();
  }

  get overall(): number {
    return this._overall;
  }

  /** Measured milliseconds per phase (post steps keyed `PostStep:name`). */
  get durations(): { [key: string]: number } {
    const out: { [key: string]: number } = {};
    for (const key of Object.keys(this._durations)) out[key] = this._durations[key] as number;
    return out;
  }

  /** Appends a phase to the plan with its expected duration. */
  plan(phase: G9ESyncPhase, expectedMs: number, name: string | null = null): void {
    if (!this._terminal) this._plan.push({ phase, name, expectedMs: Math.max(0, expectedMs) });
  }

  /** Updates the expected duration of a planned phase that has not started yet. */
  expect(phase: G9ESyncPhase, expectedMs: number, name: string | null = null): void {
    for (const entry of this._plan) {
      if (entry.phase === phase && entry.name === name) {
        entry.expectedMs = Math.max(0, expectedMs);
        return;
      }
    }
  }

  enter(phase: G9ESyncPhase, rowsTotal = 0, bytesTotal = 0, name: string | null = null): void {
    if (this._terminal || this._disposed) return;
    this._close();
    let index = -1;
    for (let i = 0; i < this._plan.length; i++) {
      const entry = this._plan[i] as PlanEntry;
      if (entry.phase === phase && entry.name === name) {
        index = i;
        break;
      }
    }
    let expected = 500;
    if (index >= 0) {
      expected = (this._plan[index] as PlanEntry).expectedMs;
      this._plan.splice(0, index + 1);
    }
    expected = Math.max(1, expected);
    let remaining = 0;
    for (const entry of this._plan) remaining += entry.expectedMs;
    this._base = this._overall;
    this._span = ((1 - this._base) * expected) / (expected + remaining);
    this._phase = phase;
    this._postStep = name;
    this._rowsDone = 0;
    this._rowsTotal = Math.max(0, rowsTotal);
    this._bytesDone = 0;
    this._bytesTotal = Math.max(0, bytesTotal);
    this._fraction = 0;
    this._realSignal = false;
    this._reconcileStep = G9EReconcileStep.None;
    this._applyStep = G9EApplyStep.Rows;
    this._phaseRowsTotal = this._rowsTotal;
    this._phaseExpectedMs = expected;
    this._phaseStart = Date.now();
    this._ensureTimer();
    this._emit(this._sample(true));
  }

  /** Reports absolute counts for the current phase. */
  report(rowsDone: number, bytesDone = -1, table: string | null = null, subscriptionKey: string | null = null): void {
    if (this._terminal || this._disposed) return;
    const stepEnded = this._applyStep !== G9EApplyStep.Rows;
    if (stepEnded) {
      this._applyStep = G9EApplyStep.Rows;
      this._rowsTotal = this._phaseRowsTotal;
    }
    this._rowsDone = Math.max(0, rowsDone);
    if (bytesDone >= 0) this._bytesDone = bytesDone;
    if (table !== null) this._table = table;
    if (subscriptionKey !== null) this._subscription = subscriptionKey;
    let fraction = this._rowsTotal > 0 ? this._rowsDone / this._rowsTotal : this._bytesTotal > 0 ? this._bytesDone / this._bytesTotal : this._fraction;
    if (this._phase === G9ESyncPhase.Applying) fraction *= 1 - this._applyTail;
    this._realSignal = this._rowsTotal > 0 || this._bytesTotal > 0;
    this._advance(fraction);
    this._emit(this._sample(stepEnded));
  }

  /**
   * The phase's row total as it is known now (1.9.0): a plan's counts are estimates, and as each part ends what it carried takes its
   * place. Said with the next report. The bar keeps the place it reached.
   */
  setRowsTotal(rowsTotal: number): void {
    if (this._terminal || this._disposed) return;
    this._rowsTotal = Math.max(0, rowsTotal);
    this._phaseRowsTotal = this._rowsTotal;
  }

  /** The phase's rows are all here: its last sample says as many of as many. */
  finishRows(rows: number, bytesDone: number): void {
    if (this._terminal || this._disposed) return;
    this.setRowsTotal(rows);
    this._rowsDone = this._rowsTotal;
    this._bytesDone = bytesDone;
    this._realSignal = true;
    this._advance(1);
    this._emit(this._sample(true));
  }

  /**
   * Keeps `share` (0..0.5) of the Applying span for moving out after the rows: a run that handed a reconciliation over sweeps
   * after its last slice, and without the reserve the bar sat at 99 % through it (1.5.26). Call before entering Applying.
   */
  reserveApplyTail(share: number): void {
    this._applyTail = Math.min(0.5, Math.max(0, share));
  }

  /** Reports a step of the apply with its own counts (MovingOut: rows moved out of rows to move out); the bar fills the rest of the span. */
  reportApplyStep(step: G9EApplyStep, done: number, total: number, table: string | null): void {
    if (this._terminal || this._disposed || this._phase !== G9ESyncPhase.Applying) return;
    const changed = step !== this._applyStep;
    if (changed) this._stepBase = this._fraction;
    this._applyStep = step;
    this._rowsDone = Math.max(0, done);
    this._rowsTotal = Math.max(0, total);
    if (table !== null) this._table = table;
    this._realSignal = true;
    this._advance(this._stepBase + (1 - this._stepBase) * (total > 0 ? Math.min(1, done / total) : 1));
    this._emit(this._sample(changed));
  }

  /** Reports a reconciliation's step (ADR-0083): real counts for the app, and the 0..1 fraction of the phase they amount to. */
  reportReconcile(step: G9EReconcileStep, rowsDone: number, rowsTotal: number, fraction: number, table: string | null, subscriptionKey: string | null): void {
    if (this._terminal || this._disposed || this._phase !== G9ESyncPhase.Reconciling) return;
    const changed = step !== this._reconcileStep;
    this._reconcileStep = step;
    this._rowsDone = Math.max(0, rowsDone);
    this._rowsTotal = Math.max(0, rowsTotal);
    this._table = table;
    if (subscriptionKey !== null) this._subscription = subscriptionKey;
    this._realSignal = true;
    this._advance(fraction);
    this._emit(this._sample(changed));
  }

  /** Reports a 0..1 fraction of the current phase (post steps). */
  reportFraction(fraction: number): void {
    if (this._terminal || this._disposed) return;
    this._realSignal = true;
    this._advance(fraction);
    this._emit(this._sample(false));
  }

  setCancelPending(): void {
    if (this._terminal || this._disposed) return;
    this._cancelPending = true;
    this._emit(this._sample(true));
  }

  complete(terminal: G9ESyncPhase): void {
    if (this._terminal || this._disposed) return;
    this._close();
    this._terminal = true;
    this._stopTimer();
    if (terminal === G9ESyncPhase.Completed) {
      this._overall = 1;
      this._fraction = 1;
    }
    this._phase = terminal;
    this._emit(this._sample(true));
  }

  dispose(): void {
    if (this._disposed) return;
    this._disposed = true;
    this._stopTimer();
  }

  private _stopTimer(): void {
    if (this._timer !== null) {
      clearInterval(this._timer);
      this._timer = null;
    }
  }

  private _creep(): void {
    if (this._terminal || this._disposed || this._realSignal || this._phase === G9ESyncPhase.Queued) return;
    const elapsed = Date.now() - this._phaseStart;
    this._advance(0.9 * (1 - Math.exp(-elapsed / Math.max(100, this._phaseExpectedMs))));
    this._emit(this._sample(false));
  }

  private _advance(fraction: number): void {
    const clamped = Math.min(Math.max(fraction, 0), 0.995);
    if (clamped > this._fraction) this._fraction = clamped;
    const overall = Math.min(0.999, this._base + this._span * this._fraction);
    if (overall > this._overall) this._overall = overall;
  }

  private _close(): void {
    const phase = this._phase;
    if (phase === G9ESyncPhase.Queued || phase === G9ESyncPhase.Completed || phase === G9ESyncPhase.Canceled || phase === G9ESyncPhase.Failed) return;
    const key = phase === G9ESyncPhase.PostStep ? 'PostStep:' + (this._postStep ?? '') : phaseName(phase);
    this._durations[key] = (this._durations[key] ?? 0) + (Date.now() - this._phaseStart);
    this._overall = Math.max(this._overall, Math.min(0.999, this._base + this._span));
  }

  private _sample(force: boolean): G9DtSyncProgress | null {
    const now = Date.now();
    if (!force && now - this._lastPublish < this._minIntervalMs) return null;
    this._lastPublish = now;
    const phaseSeconds = Math.max(0.001, (now - this._phaseStart) / 1000);
    let eta: number | null = null;
    if (this._terminal) eta = 0;
    else if (this._overall > 0.02) eta = ((now - this._runStart) * (1 - this._overall)) / this._overall;
    let queued = 0;
    try {
      queued = this._queuedBehind();
    } catch {
      queued = 0;
    }
    return {
      runId: this._runId,
      phase: this._phase,
      overall: this._overall,
      phaseFraction: this._fraction,
      rowsDone: this._rowsDone,
      rowsTotal: this._rowsTotal,
      bytesDone: this._bytesDone,
      bytesTotal: this._bytesTotal,
      subscriptionKey: this._subscription,
      table: this._table,
      rowsPerSecond: this._rowsDone / phaseSeconds,
      etaMs: eta,
      queuedBehind: queued,
      postStepName: this._postStep,
      cancelPending: this._cancelPending,
      reconcileStep: this._phase === G9ESyncPhase.Reconciling ? this._reconcileStep : G9EReconcileStep.None,
      applyStep: this._phase === G9ESyncPhase.Applying ? this._applyStep : G9EApplyStep.Rows,
      link: {
        state: this._linkState,
        reason: this._linkReason,
        attempt: this._linkAttempt,
        maxAttempts: this._maxAttempts,
        retryInMs: this._retryAt === null ? null : Math.max(0, this._retryAt - now),
        sinceMs: now - this._linkSince,
      },
    };
  }

  /** Publishes a sample unless it would go backwards (lower overall or an earlier phase). */
  private _emit(sample: G9DtSyncProgress | null): void {
    if (sample === null) return;
    const last = this._lastPublished;
    // Reconciling may follow the pull (ADR-0102): the one phase that comes after a later one.
    if (last !== null && (sample.overall < last.overall || (sample.phase < last.phase && sample.phase !== G9ESyncPhase.Reconciling))) return;
    this._lastPublished = sample;
    try {
      this._publish(sample);
    } catch {
      // A progress consumer must never break the sync.
    }
  }
}
