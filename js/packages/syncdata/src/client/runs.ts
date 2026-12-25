// Twins of G9SyncData.Client/Runs/G9SyncRunTypes.cs and the option/health/error types of G9CSyncEngineOptions.cs.
import type { G9ESyncColumnType } from '../abstractions/enums.js';
import { G9SyncErrorCodes, G9SyncException, isSyncException } from '../abstractions/errors.js';
import { newGuid } from '../abstractions/guid.js';
import { G9SyncProtocol } from '../protocol/protocol.js';
import type { G9DtSubscriptionState } from '../protocol/dtos.js';
import { G9RowBatchFormatError } from '../protocol/rowBatch/format.js';
import { columnTypeName } from '../abstractions/enums.js';
import { createAbortController, type G9AbortController } from '../internal/abort.js';
import type { G9DtSyncProgress, G9ESyncPhase } from './progress.js';
import {
  G9ApplyReport,
  G9ELocalStoreFailure,
  isLocalStoreFailure,
  type G9ApplySlice,
  type G9PendingSummary,
  type G9ReconcileRecord,
  type G9SyncRunReport,
  type G9SyncSubscriptionRecord,
} from './storeTypes.js';

/** Scheduling priority (`G9ESyncPriority`). A higher priority pre-empts a running background run. */
export const G9ESyncPriority = {
  Background: 0,
  Foreground: 1,
  UserInteractive: 2,
} as const;
export type G9ESyncPriority = (typeof G9ESyncPriority)[keyof typeof G9ESyncPriority];

const PRIORITY_NAMES = ['Background', 'Foreground', 'UserInteractive'];
export function priorityName(priority: number): string {
  return PRIORITY_NAMES[priority] ?? String(priority);
}

/** `G9ESyncOutcome`. */
export const G9ESyncOutcome = {
  Succeeded: 0,
  /** Data moved, but some rows were rejected or some subscriptions reported problems. */
  CompletedWithRejections: 1,
  Failed: 2,
  Canceled: 3,
} as const;
export type G9ESyncOutcome = (typeof G9ESyncOutcome)[keyof typeof G9ESyncOutcome];

const OUTCOME_NAMES = ['Succeeded', 'CompletedWithRejections', 'Failed', 'Canceled'];
export function outcomeName(outcome: number): string {
  return OUTCOME_NAMES[outcome] ?? String(outcome);
}

/** Context handed to an app-owned post step (`G9CSyncPostStepContext`). */
export interface G9SyncPostStepContext {
  run: G9SyncRun;
  /** Everything this run changed so far. */
  changes: G9ApplyReport;
  /** Report 0..1 of the step; mapped into the step's slice of the bar. */
  progress: (fraction: number) => void;
}

/** An app-owned step that runs after the data applied and owns a slice of the progress bar (`G9CSyncPostStep`). */
export class G9SyncPostStep {
  readonly name: string;
  readonly weightHint: number;
  readonly action: (context: G9SyncPostStepContext, signal: AbortSignal) => Promise<void>;

  constructor(name: string, weightHint: number, action: (context: G9SyncPostStepContext, signal: AbortSignal) => Promise<void>) {
    if (typeof name !== 'string' || name.trim() === '') throw new TypeError('A post step needs a name.');
    if (typeof action !== 'function') throw new TypeError('A post step needs an action.');
    this.name = name;
    this.weightHint = Math.min(Math.max(weightHint, 0), 0.9);
    this.action = action;
  }
}

/** A sync request (`G9CSyncRequest`). */
export interface G9SyncRequest {
  /** Subscription keys or names to pull; omitted = every local subscription (background runs skip heavy ones). */
  subscriptions?: readonly string[] | null;
  push?: boolean;
  pull?: boolean;
  /** Reconcile the selected subscriptions even when nothing asks for it. */
  forceReconcile?: boolean;
  /**
   * Compare exactly these subscriptions (keys or names) with the server, AFTER the run's pull (1.6.0, ADR-0102) - the other half of
   * `deferDueReconciles`. They join `subscriptions`; their dependencies are pulled, not compared. A Background run with it that is
   * pre-empted is not queued again by the engine: its result lists what is still owed in `dueReconciles`.
   */
  reconcileSubscriptions?: readonly string[] | null;
  priority?: G9ESyncPriority;
  postSteps?: readonly G9SyncPostStep[];
  progress?: ((progress: G9DtSyncProgress) => void) | null;
  signal?: AbortSignal | null;
}

/** The request with its defaults filled in. */
export interface G9ResolvedSyncRequest {
  subscriptions: readonly string[] | null;
  push: boolean;
  pull: boolean;
  forceReconcile: boolean;
  reconcileSubscriptions: readonly string[];
  priority: G9ESyncPriority;
  postSteps: readonly G9SyncPostStep[];
  progress: ((progress: G9DtSyncProgress) => void) | null;
  signal: AbortSignal | null;
}

export function resolveRequest(request: G9SyncRequest | null | undefined): G9ResolvedSyncRequest {
  const compare = request?.reconcileSubscriptions ?? [];
  const selected = request?.subscriptions ?? null;
  return {
    subscriptions: selected === null || compare.length === 0 ? selected : selected.concat(compare.filter((s) => selected.indexOf(s) < 0)),
    push: request?.push ?? true,
    pull: request?.pull ?? true,
    forceReconcile: request?.forceReconcile ?? false,
    reconcileSubscriptions: compare.slice(),
    priority: request?.priority ?? 1,
    postSteps: request?.postSteps ?? [],
    progress: request?.progress ?? null,
    signal: request?.signal ?? null,
  };
}

/** `G9CSyncRequest.CanCoalesce`. */
export function canCoalesce(request: G9ResolvedSyncRequest): boolean {
  return request.postSteps.length === 0 && request.progress === null && request.signal === null;
}

/** `G9CSyncRequest.Signature`. */
export function requestSignature(request: G9ResolvedSyncRequest): string {
  const subscriptions = request.subscriptions === null ? '*' : request.subscriptions.slice().sort((a, b) => (a < b ? -1 : a > b ? 1 : 0)).join(',');
  const compare = request.reconcileSubscriptions.length === 0 ? '' : '|' + request.reconcileSubscriptions.slice().sort().join(',');
  return `${request.push ? 'True' : 'False'}|${request.pull ? 'True' : 'False'}|${request.forceReconcile ? 'True' : 'False'}|${subscriptions}${compare}`;
}

/** One defect of the client model, as the server sees it (`G9CSyncModelProblem`). */
export interface G9SyncModelProblem {
  code: string;
  table: string;
  column: string;
  clientType: G9ESyncColumnType;
  serverType: G9ESyncColumnType;
}

export function describeModelProblem(problem: G9SyncModelProblem): string {
  return `${problem.table}.${problem.column} is ${columnTypeName(problem.clientType)} on the client and ${columnTypeName(problem.serverType)} on the server`;
}

/** The result of a run (`G9CSyncRunResult`). */
export interface G9SyncRunResult {
  runId: string;
  outcome: G9ESyncOutcome;
  error: G9SyncException | null;
  /** Rows and commands SENT, refused ones included (a row refused on the device before sending is not). */
  pushed: number;
  /** Rows and commands the server TOOK - what an app may call "sent"; never `pushed - rejected` (LES-0071). */
  accepted: number;
  /** Rows refused by the server, or on the device before sending (too large). */
  rejected: number;
  conflicts: number;
  /** Rows the pull brought, and rows fetched by key (`refetchRows`, `revertRejected`). What a comparison repaired is in `changes`. */
  downloaded: number;
  applied: number;
  durationMs: number;
  /** Milliseconds spent in each phase of this run, keyed by phase name. */
  phaseMs: { [phase: string]: number };
  subscriptions: string[];
  /** Subscriptions that could not sync, with the server's reason. */
  problems: G9DtSubscriptionState[];
  /** Defects of the client model the server reported in this run's hello (ADR-0061). */
  modelProblems: G9SyncModelProblem[];
  /** The subscriptions this run compared with the server, and why (1.6.0, ADR-0102). */
  reconciles: G9ReconcileRecord[];
  /**
   * Keys of the subscriptions of this run whose comparison is still owed: due by the server's `ReconcileEvery` and left to the host by
   * `deferDueReconciles`, or named by `reconcileSubscriptions` and not reached. Pass them to `reconcileSubscriptions` when it suits.
   */
  dueReconciles: string[];
  changes: G9ApplyReport;
  isSuccess: boolean;
}

export function makeRunResult(fields: Partial<G9SyncRunResult> & { runId: string; outcome: G9ESyncOutcome }): G9SyncRunResult {
  return {
    error: null,
    pushed: 0,
    accepted: 0,
    rejected: 0,
    conflicts: 0,
    downloaded: 0,
    applied: 0,
    durationMs: 0,
    phaseMs: {},
    subscriptions: [],
    problems: [],
    modelProblems: [],
    reconciles: [],
    dueReconciles: [],
    changes: new G9ApplyReport(),
    ...fields,
    isSuccess: fields.outcome === G9ESyncOutcome.Succeeded || fields.outcome === G9ESyncOutcome.CompletedWithRejections,
  };
}

/** A queued or running sync (`G9CSyncRun`). Await {@link completion}; read progress with {@link onProgress} or {@link progress}. */
export class G9SyncRun {
  readonly runId: string = newGuid();
  readonly request: G9ResolvedSyncRequest;
  readonly completion: Promise<G9SyncRunResult>;
  latestProgress: G9DtSyncProgress | null = null;
  isStarted = false;

  /** @internal */
  readonly cancellation: G9AbortController;
  /** @internal */
  preempted = false;

  private _resolve!: (result: G9SyncRunResult) => void;
  private readonly _listeners: ((progress: G9DtSyncProgress) => void)[] = [];
  private readonly _buffer: G9DtSyncProgress[] = [];
  private readonly _waiters: ((value: IteratorResult<G9DtSyncProgress>) => void)[] = [];
  private _done = false;
  private _unlink: () => void = () => undefined;

  constructor(request: G9ResolvedSyncRequest) {
    this.request = request;
    this.completion = new Promise<G9SyncRunResult>((resolve) => {
      this._resolve = resolve;
    });
    this.cancellation = createAbortController();
    const external = request.signal;
    if (external) {
      if (external.aborted) this.cancellation.abort();
      else {
        const listener = (): void => this.cancellation.abort();
        external.addEventListener('abort', listener);
        this._unlink = () => external.removeEventListener('abort', listener);
      }
    }
  }

  /** Requests cancellation. Network phases stop at once; an apply in progress finishes atomically first. */
  cancel(): void {
    this.cancellation.abort();
  }

  private _holds = 0;
  private _preemptPending = false;

  /**
   * @internal Pre-empts the run for a higher-priority one (1.5.39, ADR-0097): at once, unless a push batch is in flight - then when
   * that batch's answer has been applied, or after {@link preemptionGraceMs}. Cancelled mid-push, the batch was committed by the server,
   * never applied here, and sent again whole by the next run only to be answered «already applied». Twin of .NET `G9CSyncRun.Preempt`.
   */
  preempt(): void {
    this.preempted = true;
    if (this._holds === 0) {
      this.cancel();
      return;
    }
    this._preemptPending = true;
    setTimeout(() => {
      if (!this._preemptPending) return;
      this._preemptPending = false;
      this.cancel();
    }, G9SyncRun.preemptionGraceMs);
  }

  /** @internal How long a pre-emption waits for a push batch in flight: a dead link must not hold a person's run for the push timeout. */
  static preemptionGraceMs = 120000;

  /** @internal Defers pre-emption (never an explicit {@link cancel}) until the returned function is called. */
  holdPreemption(): () => void {
    this._holds++;
    let released = false;
    return () => {
      if (released) return;
      released = true;
      this._holds--;
      if (this._holds === 0 && this._preemptPending) {
        this._preemptPending = false;
        this.cancel();
      }
    };
  }

  /** Subscribes to progress samples; returns the unsubscribe function. */
  onProgress(listener: (progress: G9DtSyncProgress) => void): () => void {
    this._listeners.push(listener);
    return () => {
      const index = this._listeners.indexOf(listener);
      if (index >= 0) this._listeners.splice(index, 1);
    };
  }

  /** The progress stream (bounded: the oldest samples are dropped when a reader falls 64 behind), ending with the run. */
  progress(): AsyncIterable<G9DtSyncProgress> {
    // eslint-disable-next-line @typescript-eslint/no-this-alias
    const run = this;
    return {
      [Symbol.asyncIterator](): AsyncIterator<G9DtSyncProgress> {
        return {
          next(): Promise<IteratorResult<G9DtSyncProgress>> {
            const value = run._buffer.shift();
            if (value) return Promise.resolve({ value, done: false });
            if (run._done) return Promise.resolve({ value: undefined as unknown as G9DtSyncProgress, done: true });
            return new Promise((resolve) => run._waiters.push(resolve));
          },
        };
      },
    };
  }

  /** @internal */
  publish(progress: G9DtSyncProgress): void {
    this.latestProgress = progress;
    const waiter = this._waiters.shift();
    if (waiter) waiter({ value: progress, done: false });
    else {
      this._buffer.push(progress);
      if (this._buffer.length > 64) this._buffer.shift();
    }
    for (const listener of this._listeners.slice()) {
      try {
        listener(progress);
      } catch {
        // A progress consumer must never break the sync.
      }
    }
    try {
      this.request.progress?.(progress);
    } catch {
      // A progress consumer must never break the sync.
    }
  }

  /** @internal */
  complete(result: G9SyncRunResult): void {
    if (this._done) return;
    this._done = true;
    for (const waiter of this._waiters.splice(0, this._waiters.length)) waiter({ value: undefined as unknown as G9DtSyncProgress, done: true });
    this._unlink();
    this._resolve(result);
  }
}

/** `G9CSubscriptionOptions`. */
export interface G9SubscriptionOptions {
  /** Overrides the server definition's ephemeral flag. */
  ephemeral?: boolean;
  ttlMs?: number;
  /** The rows already exist locally: reconcile instead of downloading a snapshot. Call adoptExistingRows first. */
  adoptExistingRows?: boolean;
}

/** Engine options (`G9CSyncEngineOptions`). Durations are milliseconds. */
export interface G9SyncEngineOptions {
  /** Sent at Hello; the server's connect gates may refuse old versions. */
  appVersion?: string | null;
  pushBatchRows?: number;
  /** Transient failures retried inside one run. */
  maxRetries?: number;
  retryBaseDelayMs?: number;
  /** Queue a background pull when the server pokes about changed tables. */
  pullOnChangesAvailable?: boolean;
  changesDebounceMs?: number;
  progressMaxHz?: number;
  /**
   * A call or a stream that has waited this long for its answer or its next chunk makes the progress's `link` say `slow`
   * (heartbeats are not data); the next data makes it `ok` again (1.5.27). Default 8,000.
   */
  linkSlowAfterMs?: number;
  /** Keys per FetchRows request of a reconciliation, within what the server announces at Hello (ADR-0083; an older server: 2,000). Default 10,000. */
  fetchKeysPerRequest?: number;
  /** Rows a reconciliation fetches before it applies them (ADR-0066). */
  reconcileApplyRows?: number;
  /** Downloaded bytes a reconciliation holds before it applies them (1.6.0, ADR-0102). Default 4 MiB; 0 = rows alone decide. */
  reconcileApplyBytes?: number;
  /**
   * A comparison due ONLY because the server's `ReconcileEvery` passed is not done by the run (1.6.0, ADR-0102): the run pulls, ends and
   * lists the keys in `dueReconciles`; the host compares them when it suits with `reconcileSubscriptions`. The engine never queues them
   * itself. A changed definition, permission or epoch, a subscription that needs it and `forceReconcile` stay in the run. Default false.
   */
  deferDueReconciles?: boolean;
  /**
   * Rows marked for the server's copy (`refetchRows`, `revertRejected`) of subscriptions a run did NOT select that it takes along, at most
   * (1.6.3, ADR-0110). Only in runs nobody waits for: a UserInteractive run that selects something takes none; one that selects nothing
   * (`subscriptions: []`, "take the server's copy") takes at least 500. 0 = they come with their own subscription's runs. Default 500.
   */
  otherWaitingRows?: number;
  /**
   * Repair or download (ADR-0066, ADR-0091): a reconciliation that would fetch at least this many rows - the subscription's TOTAL, every
   * table - hands the subscription to the snapshot pull of the run; from 2,000 rows it also does when the device's measured repair cost
   * (`ReconcileFetchPerKRow`) exceeds downloading every row of the subscription (a download's and an apply's measured fixed part plus
   * rows × their measured rates, ADR-0093). 0 = never (and no cost decision). Default 100,000.
   */
  reconcileSnapshotThreshold?: number;
  /**
   * When the server's epoch differs from the one the device last saw (its rows came from another database, or the database was
   * restored or copied), a subscription the server answers ResyncRequired is handed over to the run's snapshot pull AT ONCE: no
   * digest, no reconcile round trip (1.5.26). Its rows wait unconfirmed, the snapshot confirms what it delivers, the rest is moved
   * out. Default true; false = the server decides from the digests (ADR-0083), which repairs a restored copy of the same data
   * key by key instead of downloading it.
   */
  reconcileHandOverOnNewEpoch?: boolean;
  /** The largest decoded body accepted from one server frame (ADR-0051). */
  maxDecodedFrameBytes?: number;
  /** The newest G9RowBatch body layout to ask the server for (ADR-0040). */
  maxFrameVersion?: number;
  /** Fail a run when the server reports a client column whose type differs (ADR-0061). */
  failOnTypeMismatch?: boolean;
  /**
   * Offer the server to send large first downloads as SQLite snapshot files (ADR-0072), when the store can take them (a store
   * with a `snapshotFiles` sink). Default true. A file that fails is replaced by the same pull as rows, in the same run.
   */
  acceptSnapshotFiles?: boolean;
  /**
   * Ask the server for a snapshot file in messages that fit the link (1.7.0, ADR-0111): whole segments on a good one, smaller parts after a
   * stream broke, larger again when the link recovers. Default true; false = always whole segments. A server before 1.7.0 ignores it.
   */
  adaptFileMessages?: boolean;
  /** A staged pull older than this is discarded instead of resumed. */
  stagedPullMaxAgeMs?: number;
  /** Most payload bytes kept in stages other than the one a run resumes (ADR-0060). */
  stagedPullsMaxBytes?: number;
  keepDeletedFeedEntries?: number;
  keepRunReports?: number;
  /** Where the engine logs (the ILogger twin); silent when omitted. */
  logger?: G9SyncLogger | null;
  /** Platform integration (foreground service, keep-awake, connectivity). */
  hooks?: G9SyncHostHooks | null;
}

export type G9ResolvedEngineOptions = Required<Omit<G9SyncEngineOptions, 'appVersion' | 'logger' | 'hooks'>> & {
  appVersion: string | null;
  logger: G9SyncLogger | null;
  hooks: G9SyncHostHooks | null;
};

export function resolveEngineOptions(options: G9SyncEngineOptions | null | undefined): G9ResolvedEngineOptions {
  return {
    appVersion: options?.appVersion ?? null,
    pushBatchRows: options?.pushBatchRows ?? 2000,
    maxRetries: options?.maxRetries ?? 5,
    retryBaseDelayMs: options?.retryBaseDelayMs ?? 1000,
    pullOnChangesAvailable: options?.pullOnChangesAvailable ?? true,
    changesDebounceMs: options?.changesDebounceMs ?? 2000,
    progressMaxHz: options?.progressMaxHz ?? 10,
    linkSlowAfterMs: options?.linkSlowAfterMs ?? 8000,
    fetchKeysPerRequest: options?.fetchKeysPerRequest ?? 10000,
    reconcileApplyRows: options?.reconcileApplyRows ?? 20000,
    reconcileApplyBytes: options?.reconcileApplyBytes ?? 4 * 1024 * 1024,
    deferDueReconciles: options?.deferDueReconciles ?? false,
    otherWaitingRows: options?.otherWaitingRows ?? 500,
    reconcileSnapshotThreshold: options?.reconcileSnapshotThreshold ?? 100000,
    reconcileHandOverOnNewEpoch: options?.reconcileHandOverOnNewEpoch ?? true,
    maxDecodedFrameBytes: options?.maxDecodedFrameBytes ?? 64 * 1024 * 1024,
    maxFrameVersion: options?.maxFrameVersion ?? G9SyncProtocol.MaxFrameVersion,
    failOnTypeMismatch: options?.failOnTypeMismatch ?? false,
    acceptSnapshotFiles: options?.acceptSnapshotFiles ?? true,
    adaptFileMessages: options?.adaptFileMessages ?? true,
    stagedPullMaxAgeMs: options?.stagedPullMaxAgeMs ?? 90 * 60 * 1000,
    stagedPullsMaxBytes: options?.stagedPullsMaxBytes ?? 64 * 1024 * 1024,
    keepDeletedFeedEntries: options?.keepDeletedFeedEntries ?? 50000,
    keepRunReports: options?.keepRunReports ?? 50,
    logger: options?.logger ?? null,
    hooks: options?.hooks ?? null,
  };
}

/** Log levels of {@link G9SyncLogger} (Microsoft.Extensions.Logging's). */
export type G9SyncLogLevel = 'debug' | 'information' | 'warning' | 'error';

/** Where the library logs. `eventId` is the .NET LoggerMessage event id of the same message. */
export interface G9SyncLogger {
  log(level: G9SyncLogLevel, eventId: number, message: string, error?: unknown): void;
}

/** Platform integration points (`IG9SyncHostHooks`). */
export interface G9SyncHostHooks {
  /** Called when a run starts executing; the returned scope's `dispose` runs when it ends. */
  beginRun(run: G9SyncRun, signal: AbortSignal): Promise<{ dispose(): void | Promise<void> } | null>;
  /** False skips automatic background runs. */
  readonly isNetworkAvailable: boolean;
}

/** `G9CSyncHealth`. */
export interface G9SyncHealth {
  clientId: string;
  isConnected: boolean;
  isRunning: boolean;
  queuedRuns: number;
  serverEpoch: string | null;
  lastHelloUtcMs: number | null;
  pending: G9PendingSummary;
  subscriptions: G9SyncSubscriptionRecord[];
  recentRuns: G9SyncRunReport[];
}

/** `G9CRowsAppliedEventArgs`. */
export interface G9RowsAppliedEvent {
  report: G9ApplyReport;
  source: G9ESyncPhase;
  /** Set for a staged pull applied in slices (ADR-0053). */
  slice: G9ApplySlice | null;
}

/** `G9CSyncErrors.Normalize`: every failure becomes a G9SyncException with a stable code. */
export function normalizeError(error: unknown): G9SyncException {
  if (isSyncException(error)) return error as G9SyncException;
  const message = error instanceof Error ? error.message : String(error);
  if (error instanceof Error && error.name === 'AbortError') return new G9SyncException(G9SyncErrorCodes.Canceled, 'The sync was canceled.', { cause: error });
  if (isLocalStoreFailure(error)) {
    const code =
      error.localStoreFailure === G9ELocalStoreFailure.Corrupt
        ? G9SyncErrorCodes.LocalStoreCorrupt
        : error.localStoreFailure === G9ELocalStoreFailure.DiskFull
          ? G9SyncErrorCodes.LocalStoreDiskFull
          : error.localStoreFailure === G9ELocalStoreFailure.Busy
            ? G9SyncErrorCodes.LocalStoreBusy
            : G9SyncErrorCodes.LocalStoreError;
    return new G9SyncException(code, message, { cause: error });
  }
  if (error instanceof G9RowBatchFormatError) return new G9SyncException(G9SyncErrorCodes.Unknown, message, { cause: error });
  if (error instanceof Error && (error.name === 'TimeoutError' || /network|socket|websocket|connection/i.test(error.name))) {
    return new G9SyncException(G9SyncErrorCodes.NetworkFailure, message, { timedOut: error.name === 'TimeoutError', cause: error });
  }
  return new G9SyncException(G9SyncErrorCodes.Unknown, message, { cause: error });
}

/** `G9CSyncErrors.IsTransient`. */
export function isTransientError(error: unknown): boolean {
  const code = normalizeError(error).code;
  return code === G9SyncErrorCodes.NetworkFailure || code === G9SyncErrorCodes.ServerError || code === G9SyncErrorCodes.ServerBusy;
}
