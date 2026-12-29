// Twin of G9SyncData.Client/G9CSyncEngine.cs, .Execution.cs and .Reconcile.cs: one engine per local database, with a
// prioritised run queue (status queries never wait for a running sync) and background runs that yield to user runs.
import { DownloadTotal } from './downloadTotal.js';
import { FileMessageSize, FileSegmentParts } from './fileMessages.js';
import { G9SyncDigest } from '../abstractions/digest.js';
import { G9EMoveOutPolicy, G9ESyncDirection } from '../abstractions/enums.js';
import { G9SyncErrorCodes, G9SyncException, isSyncException } from '../abstractions/errors.js';
import { guidToN, newGuid } from '../abstractions/guid.js';
import { G9SyncParameters, compareOrdinal } from '../abstractions/parameters.js';
import type { G9Long } from '../abstractions/long.js';
import { createSlicer, delay, linkSignals, onAbort } from '../internal/abort.js';
import { sha256, toHex } from '../internal/sha256.js';
import { APPLY_COST, DOWNLOAD_COST, RECONCILE_COST_SAMPLE_ROWS, STAT_RECONCILE_FETCH_PER_K_ROW, decideHandOver, expectedMs, sampleCost } from './phaseCost.js';
import { utf8Encode } from '../internal/utf8.js';
import {
  G9EPullPartKind,
  G9ESubscriptionAction,
  type G9DtChangesAvailable,
  type G9DtHelloRequest,
  type G9DtHelloResult,
  type G9DtNegotiatedTable,
  type G9DtPullPlan,
  type G9DtPushRequest,
  type G9DtPushResult,
  type G9DtReconcileRequest,
  type G9DtReconcileSummary,
  type G9DtRowRejection,
  type G9DtSubscriptionDefinition,
  type G9DtTableBuckets,
  type G9DtSubscriptionState,
  type G9DtSyncChunk,
  syncErrorToException,
} from '../protocol/dtos.js';
import { openRowBatch } from '../protocol/rowBatch/reader.js';
import type { G9SyncClientModel } from './model.js';
import { G9EReconcileStep, G9ESyncPhase, G9SyncProgressTracker, phaseName, type G9SyncLinkReason } from './progress.js';
import {
  G9ESyncOutcome,
  G9ESyncPriority,
  G9SyncRun,
  canCoalesce,
  describeModelProblem,
  isTransientError,
  makeRunResult,
  normalizeError,
  outcomeName,
  priorityName,
  requestSignature,
  resolveEngineOptions,
  resolveRequest,
  type G9ResolvedEngineOptions,
  type G9ResolvedSyncRequest,
  type G9RowsAppliedEvent,
  type G9SubscriptionOptions,
  type G9SyncEngineOptions,
  type G9SyncHealth,
  type G9SyncLogLevel,
  type G9SyncModelProblem,
  type G9SyncRequest,
  type G9SyncRunResult,
} from './runs.js';
import {
  G9ApplyReport,
  G9ESubscriptionState,
  toSubscriptionRef,
  type G9ApplySlice,
  type G9ChangeFeedEntry,
  type G9ChangeFeedKeyFilter,
  validateChangeFeedKeyFilter,
  type G9LocalCommand,
  type G9LocalCommandWriter,
  type G9ELocalCommandState,
  type G9LocalRowEntry,
  type G9PendingSummary,
  type G9PushBatch,
  type G9ReconcileReason,
  type G9ReconcileRecord,
  type G9WaitingRow,
  type G9QuarantinedRow,
  type G9RetainedRow,
  type G9SyncClientStore,
  type G9SyncRejection,
  type G9SyncRunReport,
  type G9SyncSubscriptionRecord,
} from './storeTypes.js';
import type { G9SyncTransport } from './transport.js';

const STAT_CONNECTING = 'Connecting';
const STAT_PLANNING = 'Planning';
const STAT_PUSH_PER_K_ROW = 'PushPerKRow';
const STAT_RECONCILE_PER_SUBSCRIPTION = 'ReconcilePerSubscription';

interface QueuedRun {
  run: G9SyncRun;
  priority: number;
  order: number;
}

/** Memberships and move-outs one reconciliation group carries (1.5.28): a transaction per group, not a fetch. */
const RECONCILE_MARK_ROWS = 200_000;

/** The fetch by key (ADR-0102): keys per request, and the rows or bytes after which what arrived is committed (at the page that reaches it). */
const WAITING_KEYS_PER_REQUEST = 2_000;
const WAITING_COMMIT_ROWS = 1_000;
const WAITING_COMMIT_BYTES = 1024 * 1024;
/** Waiting rows of subscriptions the run did not select: enough for rows a person gave up (ADR-0090), never a farm's refetch. */
const WAITING_ROWS_OF_NO_SELECTION = 500;

/**
 * The client sync engine (`G9CSyncEngine`): one per local database. Owns a prioritised run queue, so status queries
 * never wait for a running sync and background runs yield to user runs.
 */
export class G9SyncEngine {
  readonly model: G9SyncClientModel;
  private readonly _store: G9SyncClientStore;
  private readonly _transport: G9SyncTransport;
  private readonly _options: G9ResolvedEngineOptions;
  private readonly _lifetime = linkSignals();
  private readonly _queue: QueuedRun[] = [];
  private readonly _pokedTables: { [lower: string]: string } = {};
  private readonly _rowsAppliedListeners: ((event: G9RowsAppliedEvent) => void)[] = [];
  private readonly _runCompletedListeners: ((result: G9SyncRunResult) => void)[] = [];
  private readonly _unsubscribePokes: () => void;

  private _initialized = false;
  private _initializing: Promise<void> | null = null;
  private _clientId = '';
  private _order = 0;
  private _current: G9SyncRun | null = null;
  private _suppressions = 0;
  private _autoTimer: ReturnType<typeof setInterval> | null = null;
  private _pokeTimer: ReturnType<typeof setTimeout> | null = null;
  private _wake: (() => void) | null = null;
  private _worker: Promise<void> | null = null;
  private _disposed = false;
  /** The model problems last logged, so the warning is said once per distinct set (ADR-0061). */
  private _reportedModelProblems: string | null = null;
  /**
   * What Hello does not send again (1.5.21, TR-0069; twin of .NET `G9CSyncEngine.HelloCache`): the last negotiated tables and definitions,
   * with the server's ids for them. In memory only: the first Hello of a process gets them in full.
   */
  /** The server epoch the device last saw (undefined: not read from the store yet). */
  private _knownEpoch: string | null | undefined = undefined;
  /** What the snapshot-file messages of this link should be (ADR-0111). */
  private _fileMessages: FileMessageSize | null = null;
  private _keptFileMessageBytes = 0;
  /** Parts of a segment whose stream broke, for the next stream of the same staged pull - in this run or the next one. */
  private _fileParts: { runId: string; parts: FileSegmentParts } | null = null;
  /** The running run's tracker: calls, streams and retries report the link to it (1.5.27). */
  private _link: G9SyncProgressTracker | null = null;
  /** The running run has been connected: a later reconnect means the connection dropped between calls. */
  private _connectedThisRun = false;
  private _lastAnswer: {
    tablesHash: string | null;
    tables: G9DtHelloResult['tables'];
    unknownTables: string[];
    definitionsHash: string | null;
    definitions: G9DtHelloResult['definitions'];
  } | null = null;
  /** The model as Hello sends it, built once: the transport recognises an unchanged model by this very array. */
  private _wireTables: G9DtHelloRequest['tables'] | null = null;

  private _facts: NegotiatedFacts | null = null;

  constructor(store: G9SyncClientStore, transport: G9SyncTransport, model: G9SyncClientModel, options?: G9SyncEngineOptions) {
    if (!store) throw new TypeError('A store is required.');
    if (!transport) throw new TypeError('A transport is required.');
    if (!model) throw new TypeError('A model is required.');
    this._store = store;
    this._transport = transport;
    this.model = model;
    this._options = resolveEngineOptions(options);
    // A store given no logger of its own logs through the engine's (its 201xx events were silent in an app that set only this one).
    if (this._options.logger) this._store.useEngineLogger?.(this._options.logger);
    this._unsubscribePokes = transport.onChangesAvailable((changes) => this._onChangesAvailable(changes));
  }

  get clientId(): string {
    if (!this._initialized) throw new Error('Call initialize first.');
    return this._clientId;
  }

  get isRunning(): boolean {
    return this._current !== null;
  }

  get queuedRuns(): number {
    return this._queue.length;
  }

  get isBackgroundSuppressed(): boolean {
    return this._suppressions > 0;
  }

  /** Raised after rows were written locally (download, reconciliation or canonical push results). Returns the unsubscribe function. */
  onRowsApplied(listener: (event: G9RowsAppliedEvent) => void): () => void {
    this._rowsAppliedListeners.push(listener);
    return () => remove(this._rowsAppliedListeners, listener);
  }

  onRunCompleted(listener: (result: G9SyncRunResult) => void): () => void {
    this._runCompletedListeners.push(listener);
    return () => remove(this._runCompletedListeners, listener);
  }

  /** Provisions local tables and capture, and starts the run worker. Idempotent. */
  initialize(signal?: AbortSignal): Promise<void> {
    if (this._initialized) return Promise.resolve();
    if (!this._initializing) {
      this._initializing = (async () => {
        try {
          await this._store.initialize(this.model, signal);
          this._clientId = await this._store.getClientId(signal);
          this._initialized = true;
          this._worker = this._workerLoop();
        } finally {
          if (!this._initialized) this._initializing = null;
        }
      })();
    }
    return this._initializing;
  }

  // ================================================================ subscriptions

  /** Adds (or returns) a subscription. Its rows arrive on the next run that includes it. */
  async subscribe(name: string, parameters?: G9SyncParameters | null, options?: G9SubscriptionOptions | null, signal?: AbortSignal): Promise<G9SyncSubscriptionRecord> {
    if (typeof name !== 'string' || name.trim() === '') throw new TypeError('A subscription name is required.');
    await this.initialize(signal);
    const state = await this._store.getServerState(signal);
    const definition = state.definitions.find((d) => d.name === name) ?? null;
    const ephemeral = options?.ephemeral ?? definition?.ephemeral ?? false;
    const ttlMs = options?.ttlMs ?? (definition && definition.ephemeral && definition.ttlSeconds > 0 ? definition.ttlSeconds * 1000 : null);
    const record = await this._store.ensureSubscription(name, parameters ?? new G9SyncParameters(), ephemeral, ttlMs, options?.adoptExistingRows ?? false, signal);
    await this._store.updateSubscription(record.key, { accessed: true }, signal);
    return record;
  }

  /** Removes a subscription; rows no other subscription holds follow the server's move-out policy. */
  async unsubscribe(name: string, parameters?: G9SyncParameters | null, signal?: AbortSignal): Promise<void> {
    await this.initialize(signal);
    const state = await this._store.getServerState(signal);
    const policy = state.definitions.find((d) => d.name === name)?.moveOutPolicy ?? G9EMoveOutPolicy.Delete;
    await this._store.removeSubscription(G9SyncParameters.buildSubscriptionKey(name, parameters ?? null), policy, signal);
  }

  async getSubscriptions(signal?: AbortSignal): Promise<G9SyncSubscriptionRecord[]> {
    await this.initialize(signal);
    return this._store.getSubscriptions(signal);
  }

  // ================================================================ runs

  /** Queues a run. Identical plain requests already waiting are coalesced into one run. */
  run(request?: G9SyncRequest | null): G9SyncRun {
    if (!this._initialized) throw new Error('Call initialize first.');
    const resolved = resolveRequest(request);
    if (canCoalesce(resolved)) {
      const signature = requestSignature(resolved);
      for (const queued of this._queue) {
        const r = queued.run;
        if (!r.isStarted && canCoalesce(r.request) && r.request.priority === resolved.priority && requestSignature(r.request) === signature) return r;
      }
    }
    const run = new G9SyncRun(resolved);
    this._queue.push({ run, priority: resolved.priority, order: this._order++ });
    const current = this._current;
    let preempted: G9SyncRun | null = null;
    if (current !== null && current.request.priority === G9ESyncPriority.Background && resolved.priority > G9ESyncPriority.Background) {
      // preempt() sets `preempted`; a push batch in flight defers the cancel until its answer is applied (ADR-0097).
      preempted = current;
    }
    this._signal();
    if (preempted) {
      preempted.preempt();
      this._log('information', 20001, `Background run ${preempted.runId} pre-empted by run ${run.runId}`);
    }
    return run;
  }

  /** Queues a run and awaits its result. */
  sync(request?: G9SyncRequest | null): Promise<G9SyncRunResult> {
    return this.run(request).completion;
  }

  /**
   * Queues a run that pulls these subscriptions (keys or names) and then compares exactly them with the server (1.6.0, ADR-0102): what a
   * host does with `dueReconciles` when nobody waits. Background by default, so a person's run pre-empts it; the repaired groups stay.
   */
  reconcileSubscriptions(subscriptions: readonly string[], request?: Pick<G9SyncRequest, 'priority' | 'progress' | 'signal'> | null): G9SyncRun {
    return this.run({ priority: G9ESyncPriority.Background, ...(request ?? {}), push: false, subscriptions, reconcileSubscriptions: subscriptions });
  }

  /** While the returned scope is alive, background runs are skipped. Call the returned function to end it. */
  suppressBackground(): () => void {
    this._suppressions++;
    let done = false;
    return () => {
      if (done) return;
      done = true;
      this._suppressions--;
    };
  }

  /** Queues a background push+pull of every non-heavy subscription on a fixed interval. */
  startAutomaticSync(intervalMs: number): void {
    if (!(intervalMs > 0)) throw new RangeError('The interval must be positive.');
    this.stopAutomaticSync();
    this._autoTimer = setInterval(() => this._tryQueueBackground(null), intervalMs);
  }

  stopAutomaticSync(): void {
    if (this._autoTimer !== null) {
      clearInterval(this._autoTimer);
      this._autoTimer = null;
    }
  }

  // ================================================================ queries

  /**
   * Records a command (ADR-0025): the server executes the handler registered for `name` on the next push, once, in
   * device order. `applyLocally` writes its local effects immediately, in the same transaction.
   */
  async executeCommand(
    name: string,
    payloadJson: string,
    applyLocally?: ((writer: G9LocalCommandWriter, signal?: AbortSignal) => Promise<void>) | null,
    version = 1,
    signal?: AbortSignal,
  ): Promise<G9LocalCommand> {
    if (typeof name !== 'string' || name.trim() === '') throw new TypeError('A command name is required.');
    if (typeof payloadJson !== 'string') throw new TypeError('The payload JSON is required.');
    await this.initialize(signal);
    return this._store.enqueueCommand({ name, version, payload: payloadJson }, applyLocally ?? null, signal);
  }

  /** Frees space taken by an UPLOAD-ONLY table: removes uploaded rows without uploading a delete. */
  async forgetUploadedRows(localTable: string, keys?: readonly string[] | null, signal?: AbortSignal): Promise<number> {
    await this.initialize(signal);
    return this._store.forgetUploadedRows(localTable, keys ?? null, signal);
  }

  async getCommands(state?: G9ELocalCommandState | null, limit = 200, signal?: AbortSignal): Promise<G9LocalCommand[]> {
    await this.initialize(signal);
    return this._store.getCommands(state ?? null, limit, signal);
  }

  async getPendingSummary(signal?: AbortSignal): Promise<G9PendingSummary> {
    await this.initialize(signal);
    return this._store.getPendingSummary(signal);
  }

  async getRejections(signal?: AbortSignal): Promise<G9SyncRejection[]> {
    await this.initialize(signal);
    return this._store.getRejections(signal);
  }

  async getQuarantined(signal?: AbortSignal): Promise<G9QuarantinedRow[]> {
    await this.initialize(signal);
    return this._store.getQuarantined(signal);
  }

  async restoreQuarantined(localTable: string, key: string, signal?: AbortSignal): Promise<number> {
    await this.initialize(signal);
    return this._store.restoreQuarantined(localTable, key, signal);
  }

  /** Throws away every staged pull, so the next run plans afresh. Returns whether there was one. */
  async discardStagedPull(signal?: AbortSignal): Promise<boolean> {
    await this.initialize(signal);
    return (await this._store.discardAllStagedPulls(signal)) > 0;
  }

  async discardQuarantined(localTable?: string | null, key?: string | null, signal?: AbortSignal): Promise<number> {
    await this.initialize(signal);
    return this._store.discardQuarantined(localTable ?? null, key ?? null, signal);
  }

  async getRetained(signal?: AbortSignal): Promise<G9RetainedRow[]> {
    await this.initialize(signal);
    return this._store.getRetained(signal);
  }

  async retryRejected(localTable?: string | null, key?: string | null, signal?: AbortSignal): Promise<number> {
    await this.initialize(signal);
    return this._store.retryRejected(localTable ?? null, key ?? null, signal);
  }

  /**
   * Gives up the local change of rejected rows and takes the server's copy (LES-0070, .NET `RevertRejectedAsync`): a row the server
   * never had is removed locally; any other is fetched again BY KEY by the next run that pulls (1.5.32, ADR-0090) - any selection,
   * even none: `sync({ push: false, subscriptions: [] })` brings back just those rows, without reconciling their subscriptions. Only a
   * row held by nothing but an ephemeral subscription still marks its holders NeedsReconcile. Nothing is uploaded. Omitted arguments
   * widen the scope.
   */
  async revertRejected(localTable?: string | null, key?: string | null, signal?: AbortSignal): Promise<number> {
    await this.initialize(signal);
    return this._store.revertRejected(localTable ?? null, key ?? null, signal);
  }

  async readChangeFeed(localTable: string, afterSequence: number, limit = 1000, signal?: AbortSignal): Promise<G9ChangeFeedEntry[]> {
    await this.initialize(signal);
    return this._store.readChangeFeed(localTable, afterSequence, limit, signal);
  }

  /**
   * The change feed for one table narrowed to the keys `keyFilter` selects (plus every deletion), so a projection of one site does
   * not walk the entries of every other one (`ReadChangeFeedAsync(..., G9CChangeFeedKeyFilter, ...)`).
   */
  async readChangeFeedFiltered(localTable: string, afterSequence: number, limit: number, keyFilter: G9ChangeFeedKeyFilter, signal?: AbortSignal): Promise<G9ChangeFeedEntry[]> {
    validateChangeFeedKeyFilter(keyFilter);
    await this.initialize(signal);
    return this._store.readChangeFeedFiltered(localTable, afterSequence, limit, keyFilter, signal);
  }

  /** The highest sequence readChangeFeed can return today (a watermark above it belongs to a store that no longer exists). */
  async getChangeSequence(signal?: AbortSignal): Promise<number> {
    await this.initialize(signal);
    return this._store.getChangeSequence(signal);
  }

  /** The highest sequence ever purged from the change feed; 0 when nothing was (ADR-0059). */
  async getChangeFeedFloor(signal?: AbortSignal): Promise<number> {
    await this.initialize(signal);
    return this._store.getChangeFeedFloor(signal);
  }

  async adoptExistingRows(signal?: AbortSignal): Promise<number> {
    await this.initialize(signal);
    return this._store.adoptExistingRows(signal);
  }

  async markDirty(localTable: string, keys: readonly string[], signal?: AbortSignal): Promise<number> {
    await this.initialize(signal);
    return this._store.markDirty(localTable, keys, signal);
  }

  /**
   * `ResequencePendingAsync` (1.5.22, ADR-0080): puts these pending rows at the end of the upload queue in exactly this order - a
   * parent next to the row that puts it in scope - so one batch carries both. Returns how many moved (0 for a store without it).
   */
  async resequencePending(rows: readonly { localTable: string; key: string }[], signal?: AbortSignal): Promise<number> {
    await this.initialize(signal);
    return this._store.resequencePending ? this._store.resequencePending(rows, signal) : 0;
  }

  /**
   * `RefetchRowsAsync` (1.5.19): has the next sync fetch these rows again and overwrite their local values with the server's
   * (all of a table, or `keys`) - for a server whose READ of a column changed while the rows did not, e.g. a column it now
   * serves empty (a reconcile compares key + version, never values). Only clean rows a subscription holds; a row with a pending
   * change, a rejection or a delete is left alone. Nothing is uploaded. The rows wait in the database (offline in between or not): a run
   * that pulls a subscription holding them fetches them by key after its pull, in commits of about 1,000 rows, so an interrupted one goes
   * on where it stopped (1.6.0, ADR-0102); no subscription is compared for them. Returns the rows marked.
   */
  async refetchRows(localTable: string, keys: readonly string[] | null = null, signal?: AbortSignal): Promise<number> {
    if (!localTable || !localTable.trim()) throw new Error('localTable is required');
    await this.initialize(signal);
    return this._store.refetchRows(localTable, keys, signal);
  }

  /**
   * `ReleaseUnclaimedRowsAsync` (1.5.19): removes rows of one table (all, or `keys`) that no subscription holds and the server
   * never claimed (`server_ver = 0`: adopted from the device's own table, never confirmed since). Locally only: capture is off,
   * nothing is uploaded. A row with a pending (or refused) change stays unless `includePending` - then the revocation policy
   * decides (by default quarantined, the refusal with it). Raises RowsApplied (PostStep) when anything left.
   */
  async releaseUnclaimedRows(localTable: string, keys: readonly string[] | null = null, includePending = false, signal?: AbortSignal): Promise<G9ApplyReport> {
    if (!localTable || !localTable.trim()) throw new Error('localTable is required');
    await this.initialize(signal);
    const report = await this._store.releaseUnclaimedRows(localTable, keys, includePending, signal);
    if (report.revokedDeleted + report.revokedQuarantined + report.revokedRetained > 0) this._raiseRowsApplied(report, G9ESyncPhase.PostStep);
    return report;
  }

  async getHealth(signal?: AbortSignal): Promise<G9SyncHealth> {
    await this.initialize(signal);
    const state = await this._store.getServerState(signal);
    return {
      clientId: this._clientId,
      isConnected: this._transport.isConnected,
      isRunning: this.isRunning,
      queuedRuns: this.queuedRuns,
      serverEpoch: state.epoch,
      lastHelloUtcMs: state.lastHelloUtcMs,
      pending: await this._store.getPendingSummary(signal),
      subscriptions: await this._store.getSubscriptions(signal),
      recentRuns: await this._store.getRecentRunReports(10, signal),
    };
  }

  async dispose(): Promise<void> {
    if (this._disposed) return;
    this._disposed = true;
    this.stopAutomaticSync();
    this._unsubscribePokes();
    this._lifetime.abort();
    const abandoned = this._queue.splice(0, this._queue.length);
    for (const { run } of abandoned) {
      run.complete(makeRunResult({ runId: run.runId, outcome: G9ESyncOutcome.Canceled, error: new G9SyncException(G9SyncErrorCodes.Canceled, 'The sync engine was disposed.') }));
    }
    this._current?.cancel();
    this._signal();
    if (this._worker) {
      try {
        await this._worker;
      } catch {
        // shutting down
      }
    }
    if (this._pokeTimer !== null) {
      clearTimeout(this._pokeTimer);
      this._pokeTimer = null;
    }
  }

  // ================================================================ worker

  private _signal(): void {
    const wake = this._wake;
    this._wake = null;
    if (wake) wake();
  }

  private _dequeue(): G9SyncRun | null {
    if (this._queue.length === 0) return null;
    let best = 0;
    for (let i = 1; i < this._queue.length; i++) {
      const a = this._queue[i] as QueuedRun;
      const b = this._queue[best] as QueuedRun;
      if (a.priority > b.priority || (a.priority === b.priority && a.order < b.order)) best = i;
    }
    return (this._queue.splice(best, 1)[0] as QueuedRun).run;
  }

  private async _workerLoop(): Promise<void> {
    while (!this._lifetime.signal.aborted) {
      const run = this._dequeue();
      if (!run) {
        await new Promise<void>((resolve) => {
          this._wake = resolve;
        });
        continue;
      }
      run.isStarted = true;
      this._current = run;
      try {
        await this._executeRun(run);
      } catch (exception) {
        this._log('error', 20002, `Unexpected failure executing run ${run.runId}`, exception);
        run.complete(makeRunResult({ runId: run.runId, outcome: G9ESyncOutcome.Failed, error: normalizeError(exception) }));
      } finally {
        this._current = null;
      }
      // A pre-empted background run still owes its work: queue it again behind the run that pre-empted it. Not a comparison the host
      // asked for: the host decides when (ADR-0102), and its result says what is owed.
      if (run.preempted && run.request.reconcileSubscriptions.length === 0 && run.request.priority === G9ESyncPriority.Background) this._tryQueueBackground(run.request.subscriptions);
      // The run is reported; the next one waits for one short step at most (ADR-0104).
      await this._store.maintain?.(() => this._queue.length > 0 || this._lifetime.signal.aborted);
    }
  }

  private _tryQueueBackground(subscriptions: readonly string[] | null): void {
    if (!this._initialized || this.isBackgroundSuppressed || (this._options.hooks && !this._options.hooks.isNetworkAvailable) || this._lifetime.signal.aborted) {
      return;
    }
    this.run({ priority: G9ESyncPriority.Background, subscriptions });
  }

  private _onChangesAvailable(payload: G9DtChangesAvailable): void {
    if (!this._options.pullOnChangesAvailable || payload.tables.length === 0) return;
    for (const table of payload.tables) this._pokedTables[table.toLowerCase()] = table;
    if (this._pokeTimer === null) this._pokeTimer = setTimeout(() => this._flushPokes(), this._options.changesDebounceMs);
  }

  private _flushPokes(): void {
    const tables = Object.keys(this._pokedTables);
    for (const key of tables) delete this._pokedTables[key];
    this._pokeTimer = null;
    if (tables.length === 0 || !this._initialized) return;
    const signal = this._lifetime.signal;
    void (async () => {
      try {
        const state = await this._store.getServerState(signal);
        const names: { [name: string]: true } = {};
        let any = false;
        for (const d of state.definitions) {
          if (!d.heavy && d.tables.some((t) => tables.indexOf(t.toLowerCase()) >= 0)) {
            names[d.name] = true;
            any = true;
          }
        }
        if (!any) return;
        const keys = (await this._store.getSubscriptions(signal)).filter((s) => names[s.name] === true).map((s) => s.key);
        if (keys.length > 0) this._tryQueueBackground(keys);
      } catch (exception) {
        if (!signal.aborted) this._log('warning', 20003, 'Handling a server change notification failed', exception);
      }
    })();
  }

  private _raiseRowsApplied(report: G9ApplyReport, source: G9ESyncPhase, slice: G9ApplySlice | null = null): void {
    for (const listener of this._rowsAppliedListeners.slice()) {
      try {
        listener({ report, source, slice });
      } catch (exception) {
        this._log('warning', 20004, 'A RowsApplied handler threw', exception);
      }
    }
  }

  private _log(level: G9SyncLogLevel, eventId: number, message: string, error?: unknown): void {
    const logger = this._options.logger;
    if (!logger) return;
    try {
      logger.log(level, eventId, message, error);
    } catch {
      // A logger must never break the sync.
    }
  }

  // ================================================================ execution

  private async _executeRun(run: G9SyncRun): Promise<void> {
    const request = run.request;
    const startedUtcMs = Date.now();
    const changes = new G9ApplyReport();
    const problems: G9DtSubscriptionState[] = [];
    let modelProblems: G9SyncModelProblem[] = [];
    const synced: string[] = [];
    let pushed = 0;
    let accepted = 0;
    let rejected = 0;
    let conflicts = 0;
    let downloaded = 0;
    let downloadedBytes = 0;
    // Rows that came by key: downloaded too, but not what a pull's cost is learned from.
    const byKey = { rows: 0, bytes: 0 };
    let reconciled = 0;
    const reconciles: G9ReconcileRecord[] = [];
    const dueReconciles: string[] = [];
    let error: G9SyncException | null = null;
    let outcome: G9ESyncOutcome = G9ESyncOutcome.Succeeded;

    const tracker = new G9SyncProgressTracker(run.runId, (p) => run.publish(p), () => this.queuedRuns, this._options.progressMaxHz, {
      slowAfterMs: this._options.linkSlowAfterMs,
      maxAttempts: this._options.maxRetries,
    });
    this._link = tracker;
    this._connectedThisRun = false;
    try {
      if (request.priority === G9ESyncPriority.Background && this.isBackgroundSuppressed) {
        tracker.complete(G9ESyncPhase.Canceled);
        run.complete(makeRunResult({ runId: run.runId, outcome: G9ESyncOutcome.Canceled, error: new G9SyncException(G9SyncErrorCodes.Canceled, 'Background sync is suppressed.') }));
        return;
      }

      const linked = linkSignals(run.cancellation.signal, this._lifetime.signal);
      const ct = linked.signal;
      const cancelRegistration = onAbort(ct, () => tracker.setCancelPending());
      let hostScope: { dispose(): void | Promise<void> } | null = null;

      try {
        const history = await this._store.getPhaseStatistics(ct);
        const pending = request.push ? await this._store.getPendingSummary(ct) : null;
        this._planPhases(tracker, history, request, pending ? pending.totalRows : 0);
        if (this._options.hooks) hostScope = await this._options.hooks.beginRun(run, ct);

        // ---------------------------------------------------------------- 1. connect + hello
        tracker.enter(G9ESyncPhase.Connecting);
        // Where the Connecting phase goes (a field report, 2026-11-13: «Connecting takes long»): each step is timed and the
        // split logged once per run (event 20030) — the transport, the ephemeral sweep, reading the subscriptions, the
        // Hello round trip and the save of its answer are separate costs with separate cures.
        const connectT0 = Date.now();
        // The first connect has the retries of every later one (1.6.0, ADR-0105).
        await this._withRetry(null, ct);
        const connectT1 = Date.now();
        await this._store.collectExpiredEphemeral(Date.now(), ct);
        const connectT2 = Date.now();
        const subscriptions = await this._store.getSubscriptions(ct);
        const connectT3 = Date.now();
        let helloMidpointMs = Date.now();
        const known = this._lastAnswer;
        const wireTables = this._wireTables ?? (this._wireTables = this.model.tables.map((t) => t.toWire()));
        const hello = await this._withRetry(async (token) => {
          // The round trip of the attempt that answered: its midpoint is the local time of the server's clock reading (LES-0075).
          const sent = Date.now();
          const answer = await this._transport.hello(
            {
              clientId: this._clientId,
              appVersion: this._options.appVersion,
              protocolVersion: 1,
              tables: wireTables,
              subscriptions: subscriptions.map(toSubscriptionRef),
              knownTablesHash: known ? known.tablesHash : null,
              knownDefinitionsHash: known ? known.definitionsHash : null,
            },
            token,
          );
          helloMidpointMs = sent + (Date.now() - sent) / 2;
          return answer;
        }, ct);
        if (hello.error) throw syncErrorToException(hello.error);
        const unchanged = (hello.tablesUnchanged ? 'tables' : '') + (hello.definitionsUnchanged ? (hello.tablesUnchanged ? '+' : '') + 'definitions' : '');
        restoreUnchanged(hello, known);
        const connectT4 = Date.now();
        // The epoch the device last saw: a different one means its rows came from another database (1.5.26).
        if (this._knownEpoch === undefined) this._knownEpoch = (await this._store.getServerState(ct)).epoch;
        const epochChanged = this._knownEpoch !== null && this._knownEpoch.toLowerCase() !== String(hello.epoch).toLowerCase();
        await this._store.saveHello(hello, ct, helloMidpointMs);
        this._knownEpoch = String(hello.epoch);
        this._lastAnswer =
          hello.tablesHash || hello.definitionsHash
            ? {
                tablesHash: hello.tablesHash ?? null,
                tables: hello.tables,
                unknownTables: hello.unknownTables,
                definitionsHash: hello.definitionsHash ?? null,
                definitions: hello.definitions,
              }
            : null;
        const connectT5 = Date.now();
        this._log(
          'information',
          20030,
          `Connecting ${connectT5 - connectT0} ms: transport ${connectT1 - connectT0}, ephemeral sweep ${connectT2 - connectT1}, ` +
            `subscriptions ${connectT3 - connectT2} (${subscriptions.length}), hello ${connectT4 - connectT3} ` +
            `(${this.model.tables.length} tables; unchanged: ${unchanged || 'none'}), save ${connectT5 - connectT4}`,
        );
        if (hello.unknownTables.length > 0) {
          this._log('warning', 20016, 'The server does not know these client tables (they will not sync): ' + hello.unknownTables.join(', '));
        }

        // A column declared with the wrong type syncs in NEITHER direction (ADR-0061): say it on every run's result, and once
        // per distinct set in the log.
        modelProblems = [];
        for (const table of hello.tables) {
          for (const column of table.typeMismatchColumns) {
            modelProblems.push({ code: G9SyncErrorCodes.ModelTypeMismatch, table: table.name, column: column.name, clientType: column.clientType, serverType: column.serverType });
          }
        }
        if (modelProblems.length > 0) {
          const described = modelProblems.map(describeModelProblem).join('; ');
          if (this._reportedModelProblems !== described) {
            this._reportedModelProblems = described;
            this._log(
              'warning',
              20022,
              `The client model declares ${modelProblems.length} column(s) with a type the server does not have; they sync in NEITHER direction until the model is fixed: ${described}`,
            );
          }
          if (this._options.failOnTypeMismatch) {
            throw new G9SyncException(G9SyncErrorCodes.ModelTypeMismatch, 'The client model declares column types the server does not have; those columns would not sync: ' + described);
          }
        }

        const negotiated = hello.tables;
        const definitions: { [name: string]: G9DtSubscriptionDefinition } = {};
        for (const d of hello.definitions) definitions[d.name] = d;
        const states: { [key: string]: G9DtSubscriptionState } = {};
        for (const state of hello.subscriptions) states[state.key] = state;

        // ---------------------------------------------------------------- 2. push
        // A FAILED PUSH MUST NOT COST THE PULL: the failure is rethrown after the pull, never swallowed.
        let pushFailure: { error: unknown } | null = null;
        if (request.push && pending && (pending.totalRows > 0 || pending.pendingCommands > 0)) {
          tracker.enter(G9ESyncPhase.Pushing, pending.totalRows + pending.pendingCommands);
          try {
            await this._learnBases(negotiated, subscriptions, hello.maxFetchKeys ?? 0, ct);
            const totals = await this._pushAll(negotiated, subscriptions, hello.maxPushRows, hello.maxPushBytes, tracker, changes, ct);
            pushed = totals.pushed;
            accepted = totals.accepted;
            rejected = totals.rejected;
            conflicts = totals.conflicts;
          } catch (exception) {
            if (ct.aborted) throw exception;
            this._log('warning', 20019, `Run ${run.runId}: the push failed; continuing to the pull so the device keeps receiving, then reporting the failure`, exception);
            pushFailure = { error: exception };
          }
        }

        if (request.pull) {
          // ------------------------------------------------------------ 3. select subscriptions (+ dependencies)
          const selected = await this._selectSubscriptions(request, subscriptions, definitions, problems, ct);
          const usable: G9SyncSubscriptionRecord[] = [];
          for (const subscription of selected) {
            const state = states[subscription.key];
            if (
              state &&
              (state.action === G9ESubscriptionAction.Unknown || state.action === G9ESubscriptionAction.InvalidParameters || state.action === G9ESubscriptionAction.Forbidden)
            ) {
              problems.push(state);
              await this._store.updateSubscription(subscription.key, { state: G9ESubscriptionState.Failed, errorCode: actionCode(state.action) }, ct);
              // Forbidden: these rows are no longer this caller's to hold (ADR-0048).
              if (state.action === G9ESubscriptionAction.Forbidden) {
                const released = await this._store.releaseSubscriptionRows(subscription.key, ct);
                changes.merge(released);
                if (released.total > 0) {
                  this._log(
                    'warning',
                    20018,
                    `Subscription ${subscription.key} is forbidden; released its rows (${released.revokedDeleted} deleted, ${released.revokedQuarantined} quarantined, ${released.revokedRetained} retained)`,
                  );
                  this._raiseRowsApplied(released, G9ESyncPhase.Reconciling);
                }
              }
              continue;
            }
            usable.push(subscription);
          }

          // ------------------------------------------------------------ 4. reconcile what cannot wait for the pull
          const now = Date.now();
          // A subscription handed over to the snapshot is swept after the apply: the bar keeps a tail of the Applying span for it.
          let handedOver = false;
          const reconcile = async (work: { subscription: G9SyncSubscriptionRecord; reason: G9ReconcileReason }[], afterPull: boolean): Promise<void> => {
            let done = 0;
            for (const { subscription, reason } of work) {
              // One report across the attempts of a retried comparison.
              const report = new G9ApplyReport();
              try {
                // Real counts inside the step (ADR-0083): the bar moves by the subscription's share, the app shows the counts.
                const index = done;
                const atOnce = !afterPull && epochChanged && this._options.reconcileHandOverOnNewEpoch && states[subscription.key]?.action === G9ESubscriptionAction.ResyncRequired;
                // A lost connection is retried like a call (1.5.29, ADR-0087): the link says retrying, the backoff counts down, the
                // connection is opened again and the subscription reconciled again - its committed groups made their buckets equal, so
                // the next digest lists only what is left; the subscriptions done before it in this run are not repeated.
                // One report across the attempts: the groups an interrupted attempt committed are applied rows too.
                for (let failures = 0; ; failures++) {
                  try {
                    await this._ensureConnected(ct);
                    await this._reconcileSubscription(
                      subscription,
                      definitions[subscription.name] as G9DtSubscriptionDefinition,
                      negotiated,
                      hello.maxFetchKeys ?? 0,
                      (step, stepDone, stepTotal, table, fraction) => {
                        if (step === G9EReconcileStep.HandedOver) handedOver = true;
                        tracker.reportReconcile(step, stepDone, stepTotal, (index + fraction) / work.length, table, subscription.key);
                      },
                      ct,
                      atOnce,
                      report,
                      history,
                      reason,
                    );
                    break;
                  } catch (exception) {
                    if (!ct.aborted && isTransientError(exception) && failures < this._options.maxRetries) {
                      this._log('warning', 20013, `Transient reconcile failure, retry ${failures + 1}: ${messageOf(exception)}`);
                      await this._backoffWait(exception, failures, ct);
                      continue;
                    }
                    throw exception;
                  }
                }
                reconciles.push({ key: subscription.key, reason });
                remove(dueReconciles, subscription.key);
              } catch (exception) {
                if (isSyncException(exception) && !exception.retryable && exception.code !== G9SyncErrorCodes.Canceled) {
                  problems.push({ key: subscription.key, action: G9ESubscriptionAction.Reconcile, message: exception.message });
                  await this._store.updateSubscription(subscription.key, { state: G9ESubscriptionState.Failed, errorCode: exception.code }, ct);
                } else {
                  throw exception;
                }
              } finally {
                // Also when the run was cut: the groups it committed are on the device, and an open screen has to know (ADR-0102).
                changes.merge(report);
                reconciled += report.total;
                if (report.total > 0) this._raiseRowsApplied(report, G9ESyncPhase.Reconciling);
              }
              tracker.report(++done, -1, null, subscription.key);
            }
          };
          // A comparison only the clock asks for can wait (ADR-0102): it is left to the host, or done after the pull when the run names it.
          const requested = usable.filter((s) => isNamed(s, request.reconcileSubscriptions));
          const before: { subscription: G9SyncSubscriptionRecord; reason: G9ReconcileReason }[] = [];
          for (const subscription of usable) {
            const reason = reconcileReason(subscription, request, states, definitions, now, epochChanged);
            const named = requested.indexOf(subscription) >= 0;
            if (reason !== null && (reason !== 'interval' || !(named || this._options.deferDueReconciles))) before.push({ subscription, reason });
            else if (reason !== null || named) dueReconciles.push(subscription.key);
          }
          tracker.expect(G9ESyncPhase.Reconciling, before.length * historyOf(history, STAT_RECONCILE_PER_SUBSCRIPTION, 2500));
          if (before.length > 0) {
            tracker.enter(G9ESyncPhase.Reconciling, before.length);
            await reconcile(before, false);
          }

          // ------------------------------------------------------------ 5. plan (or resume a staged pull)
          /** One pull of the usable subscriptions; returns them with the cursors it started from, and whether it resumed an earlier plan. */
          const pullOnce = async (): Promise<{ pulled: G9SyncSubscriptionRecord[]; resumed: boolean }> => {
            tracker.enter(G9ESyncPhase.Planning);
            const failedKeys: { [key: string]: true } = {};
            for (const p of problems) failedKeys[p.key] = true;
            const current: { [key: string]: G9SyncSubscriptionRecord } = {};
            for (const s of await this._store.getSubscriptions(ct)) current[s.key] = s;
            const plannable = usable.filter((s) => !failedKeys[s.key] && current[s.key] !== undefined).map((s) => current[s.key] as G9SyncSubscriptionRecord);

            // A stage is kept PER GENERATION (ADR-0060); what makes one resumable is that the epoch, permissions, columns and
            // the cursors it was planned from are all still exactly what they were.
            const generation = this._stageGeneration(hello, plannable, states, negotiated);
            const pruned = await this._store.pruneStagedPulls(Date.now() - this._options.stagedPullMaxAgeMs, this._options.stagedPullsMaxBytes, generation, ct);
            if (pruned > 0) this._log('information', 20021, `Removed ${pruned} staged pull(s) past their age or the byte cap`);

            // Snapshot files are offered unless one already failed in this run (ADR-0072): a file is a faster way to the same rows,
            // never the only one, so a file the server cannot build or the device rejects costs one replan as rows - not the run.
            let allowFiles = this._options.acceptSnapshotFiles;
            // A pull token the server no longer accepts (its signing key changed under a restart or a deploy without
            // TokenSigningKey, or the token outlived TokenLifetime) costs ONE replan from the same cursors before it fails the run:
            // nothing of a staged pull is applied before its download completes, so only the download is lost (ADR-0099).
            let tokenReplanned = false;
            for (let attempt = 0; ; attempt++) {
              const problemsBefore = problems.length;
              const syncedBefore = synced.length;
              let runId: string | null = null;
              let resumed = false;
              try {
                const staged = await this._store.getStagedPullForGeneration(generation, ct);
                let plan: G9DtPullPlan;
                if (staged && staged.createdUtcMs > Date.now() - this._options.stagedPullMaxAgeMs) {
                  plan = staged.plan;
                  runId = staged.runId;
                  resumed = true;
                  this._log('information', 20012, `Resuming staged pull ${runId} (${plan.totalRows} rows planned)`);
                } else {
                  const backfills = await this._store.getPendingBackfills(ct, plannable.map((s) => s.key));
                  const files = allowFiles && this._store.describeSnapshotFiles ? this._store.describeSnapshotFiles(negotiated) : null;
                  plan = await this._withRetry(
                    (token) =>
                      this._transport.planPull(
                        {
                          clientId: this._clientId,
                          subscriptions: plannable.map(toSubscriptionRef),
                          tables: this._negotiatedFacts(negotiated).planTables,
                          backfills: backfills.slice(),
                          frameVersion: this._options.maxFrameVersion,
                          ...(files ? { snapshotFiles: files } : {}),
                        },
                        token,
                      ),
                    ct,
                  );
                  if (plan.error) throw syncErrorToException(plan.error);
                  runId = guidToN(newGuid());
                  const plannedFromCursors: { [key: string]: string | null } = {};
                  for (const s of plannable) plannedFromCursors[s.key] = s.cursor;
                  await this._store.beginStagedPull(
                    { runId, plan, createdUtcMs: Date.now(), backfills, generation, plannedFromCursors, stageSequence: 0 },
                    ct,
                  );
                }

                for (const skipped of plan.skipped) {
                  problems.push(skipped);
                  if (skipped.action === G9ESubscriptionAction.Reconcile || skipped.action === G9ESubscriptionAction.ResyncRequired) {
                    await this._store.updateSubscription(skipped.key, { state: G9ESubscriptionState.NeedsReconcile }, ct);
                  }
                }

                for (const c of plan.cursors) if (synced.indexOf(c.key) < 0) synced.push(c.key);
                const fileParts = plan.parts.filter((p) => p.kind === G9EPullPartKind.SnapshotFile);
                if (fileParts.length > 0) {
                  this._log('information', 20025, `The pull carries ${fileParts.length} snapshot file(s) for ${fileParts.reduce((sum, p) => sum + p.rows, 0)} row(s)`);
                }
                tracker.expect(G9ESyncPhase.Downloading, Math.max(200, expectedMs(DOWNLOAD_COST, history, plan.totalRows)));
                tracker.expect(G9ESyncPhase.Applying, Math.max(100, expectedMs(APPLY_COST, history, plan.totalRows)));

                // ------------------------------------------------------------ 6. download (resumable)
                tracker.enter(G9ESyncPhase.Downloading, plan.totalRows, plan.estimatedBytes);
                const totals = await this._download(runId, plan, tracker, ct);
                downloaded += totals.rows;
                downloadedBytes += totals.bytes;

                // ------------------------------------------------------------ 7. apply (atomic, or in committed slices)
                if (handedOver) tracker.reserveApplyTail(0.1);
                tracker.enter(G9ESyncPhase.Applying, totals.rows);
                const applied = await this._store.applyStagedPull(
                  runId,
                  (rows, step) => (step ? tracker.reportApplyStep(step.step, step.done, step.total, step.table) : tracker.report(rows)),
                  (slice) => {
                    if (slice.report.total > 0) this._raiseRowsApplied(slice.report, G9ESyncPhase.Applying, slice);
                  },
                  ct,
                );
                changes.merge(applied);
                return { pulled: plannable, resumed };
              } catch (exception) {
                if (
                  attempt === 0 &&
                  !ct.aborted &&
                  isSyncException(exception) &&
                  (exception.code === G9SyncErrorCodes.SnapshotFileUnavailable || exception.code === G9SyncErrorCodes.SnapshotFileCorrupt)
                ) {
                  this._log('warning', 20026, `A snapshot file failed (${exception.code}); the staged download was discarded and the pull is planned again as rows`, exception);
                  if (runId !== null) await this._store.discardStagedPull(runId);
                  problems.length = problemsBefore;
                  synced.length = syncedBefore;
                  allowFiles = false;
                  tracker.enter(G9ESyncPhase.Planning);
                  continue;
                }
                if (
                  !tokenReplanned &&
                  !ct.aborted &&
                  isSyncException(exception) &&
                  (exception.code === G9SyncErrorCodes.TokenInvalid || exception.code === G9SyncErrorCodes.TokenExpired)
                ) {
                  this._log('warning', 20037, `The server refused the pull token (${exception.code}); the staged download was discarded and the pull is planned again once`, exception);
                  if (runId !== null) await this._store.discardStagedPull(runId);
                  problems.length = problemsBefore;
                  synced.length = syncedBefore;
                  tokenReplanned = true;
                  tracker.enter(G9ESyncPhase.Planning);
                  continue;
                }
                throw exception;
              }
            }
          };
          /**
           * A resumed pull ends where ITS plan was made, up to `stagedPullMaxAgeMs` ago. "Succeeded" means up to date now, so the run pulls
           * once more from the cursors that plan brought (1.6.2, ADR-0109) - once, whatever that pull finds. Cut in between, the first one
           * stays. Returns the subscriptions as the first pull found them: one without a cursor then was downloaded whole.
           */
          const pull = async (): Promise<G9SyncSubscriptionRecord[]> => {
            const first = await pullOnce();
            if (first.resumed) {
              handedOver = false;
              this._log('information', 20039, 'The resumed pull is applied; pulling once more for what changed since it was planned');
              await pullOnce();
            }
            return first.pulled;
          };
          const pulled = await pull();

          // ------------------------------------------------------------ 7b. rows waiting for the server's copy, by key (ADR-0090, ADR-0102)
          const fetched = await this._fetchWaitingRows(negotiated, definitions, states, pulled, hello.maxFetchKeys ?? 0, this._otherWaitingRows(request), tracker, changes, byKey, ct);
          reconciled += fetched;

          // ------------------------------------------------------------ 7c. the comparisons this run was asked for (ADR-0102)
          // After the pull, so a digest finds only what a delta cannot say. A subscription without a cursor was just downloaded whole.
          const comparable: { subscription: G9SyncSubscriptionRecord; reason: G9ReconcileReason }[] = [];
          if (requested.length > 0) {
            const started: { [key: string]: G9SyncSubscriptionRecord } = {};
            for (const s of pulled) started[s.key] = s;
            // As the pull left them: the server reads the cursor of the request.
            for (const subscription of await this._store.getSubscriptions(ct)) {
              if (!requested.some((r) => r.key === subscription.key) || dueReconciles.indexOf(subscription.key) < 0 || synced.indexOf(subscription.key) < 0) continue;
              if ((started[subscription.key]?.cursor ?? null) === null) remove(dueReconciles, subscription.key);
              else comparable.push({ subscription, reason: 'requested' });
            }
          }
          if (comparable.length > 0) {
            tracker.enter(G9ESyncPhase.Reconciling, comparable.length);
            handedOver = false;
            await reconcile(comparable, true);
            // Judged a download after all: its cursor is gone and the marked rows wait for a snapshot, so it comes now.
            if (handedOver) await pull();
          }
        }

        // ---------------------------------------------------------------- 8. post steps
        for (const step of request.postSteps) {
          tracker.enter(G9ESyncPhase.PostStep, 0, 0, step.name);
          await step.action({ run, changes, progress: (fraction) => tracker.reportFraction(fraction) }, ct);
        }

        // Rows retained after revocation by a RetainWhile rule are re-checked once per run (ADR-0026).
        changes.revokedDeleted += await this._store.reevaluateRetained(ct);

        // The pull has been applied and its cursors committed; now the push failure decides the run's fate.
        if (pushFailure) throw pushFailure.error;

        outcome = rejected > 0 || problems.length > 0 ? G9ESyncOutcome.CompletedWithRejections : G9ESyncOutcome.Succeeded;
        tracker.complete(G9ESyncPhase.Completed);
      } catch (exception) {
        if (ct.aborted) {
          outcome = G9ESyncOutcome.Canceled;
          error = new G9SyncException(G9SyncErrorCodes.Canceled, run.preempted ? 'Pre-empted by a higher-priority sync.' : 'The sync was canceled.', { cause: exception });
          tracker.complete(G9ESyncPhase.Canceled);
        } else {
          error = normalizeError(exception);
          outcome = G9ESyncOutcome.Failed;
          tracker.complete(G9ESyncPhase.Failed);
          this._log('warning', 20011, `Run ${run.runId} failed with ${error.code}`, error);
        }
      } finally {
        cancelRegistration();
        linked.dispose();
        if (hostScope) {
          try {
            await hostScope.dispose();
          } catch (exception) {
            this._log('warning', 20004, 'A host scope handler threw', exception);
          }
        }
      }

      const durations = tracker.durations;
      const phaseMs: { [phase: string]: number } = {};
      for (const key of Object.keys(durations)) phaseMs[key] = Math.floor(durations[key] as number);
      const result = makeRunResult({
        runId: run.runId,
        outcome,
        error,
        pushed,
        accepted,
        rejected,
        conflicts,
        downloaded: downloaded + byKey.rows,
        applied: changes.total,
        durationMs: Date.now() - startedUtcMs,
        subscriptions: synced,
        problems,
        modelProblems,
        reconciles,
        dueReconciles,
        changes,
        phaseMs,
      });

      try {
        await this._persistRun(run, result, durations, startedUtcMs, downloadedBytes + byKey.bytes, downloaded, reconciled);
      } catch (exception) {
        this._log('warning', 20004, 'A run report handler threw', exception);
      }

      this._log(
        'information',
        20010,
        `Run ${run.runId} finished ${outcomeName(outcome)}: pushed ${pushed}, downloaded ${result.downloaded}, applied ${changes.total} in ${result.durationMs} ms`,
      );
      run.complete(result);
      for (const listener of this._runCompletedListeners.slice()) {
        try {
          listener(result);
        } catch (exception) {
          this._log('warning', 20004, 'A RunCompleted handler threw', exception);
        }
      }
    } finally {
      tracker.dispose();
      if (this._link === tracker) this._link = null;
    }
  }

  private _planPhases(tracker: G9SyncProgressTracker, history: { [key: string]: number }, request: G9ResolvedSyncRequest, pendingRows: number): void {
    const connecting = historyOf(history, STAT_CONNECTING, 800);
    const pushing = request.push && pendingRows > 0 ? Math.max(300, (pendingRows / 1000) * historyOf(history, STAT_PUSH_PER_K_ROW, 1200)) : 0;
    const planning = request.pull ? historyOf(history, STAT_PLANNING, 700) : 0;
    const downloading = request.pull ? 2000 : 0;
    const applying = request.pull ? 1500 : 0;
    tracker.plan(G9ESyncPhase.Connecting, connecting);
    if (pushing > 0) tracker.plan(G9ESyncPhase.Pushing, pushing);
    if (request.pull) {
      tracker.plan(G9ESyncPhase.Reconciling, 0);
      tracker.plan(G9ESyncPhase.Planning, planning);
      tracker.plan(G9ESyncPhase.Downloading, downloading);
      tracker.plan(G9ESyncPhase.Applying, applying);
      // The comparisons the run was asked for come after its pull (ADR-0102).
      const compare = request.reconcileSubscriptions.length;
      if (compare > 0) tracker.plan(G9ESyncPhase.Reconciling, compare * historyOf(history, STAT_RECONCILE_PER_SUBSCRIPTION, 2500));
    }
    const core = connecting + pushing + planning + downloading + applying;
    for (const step of request.postSteps) {
      const hint = step.weightHint;
      tracker.plan(G9ESyncPhase.PostStep, historyOf(history, 'PostStep:' + step.name, hint >= 0.9 ? core * 9 : (core * hint) / (1 - hint)), step.name);
    }
  }

  private async _selectSubscriptions(
    request: G9ResolvedSyncRequest,
    all: G9SyncSubscriptionRecord[],
    definitions: { [name: string]: G9DtSubscriptionDefinition },
    problems: G9DtSubscriptionState[],
    ct: AbortSignal,
  ): Promise<G9SyncSubscriptionRecord[]> {
    const byKey: { [key: string]: G9SyncSubscriptionRecord } = {};
    for (const s of all) byKey[s.key] = s;
    const wanted = request.subscriptions;
    const compare = request.reconcileSubscriptions;
    let roots = wanted === null ? all.slice() : all.filter((s) => wanted.indexOf(s.key) >= 0 || wanted.indexOf(s.name) >= 0);
    if (request.priority === G9ESyncPriority.Background && wanted === null) {
      roots = roots.filter((s) => isNamed(s, compare) || !(definitions[s.name] && (definitions[s.name] as G9DtSubscriptionDefinition).heavy));
    }
    const ordered: G9SyncSubscriptionRecord[] = [];
    const visiting: { [key: string]: true } = {};
    const done: { [key: string]: true } = {};

    const visit = async (record: G9SyncSubscriptionRecord): Promise<void> => {
      if (done[record.key] || visiting[record.key]) return;
      visiting[record.key] = true;
      const definition = definitions[record.name];
      if (definition) {
        for (const dependency of definition.dependsOn) {
          const parentDefinition = definitions[dependency.name];
          if (!parentDefinition) {
            if (dependency.required) {
              problems.push({ key: record.key, action: G9ESubscriptionAction.Unknown, message: `Required dependency '${dependency.name}' is not available.` });
            }
            continue;
          }
          let parent = byKey[dependency.name];
          if (!parent) {
            parent = await this._store.ensureSubscription(
              dependency.name,
              new G9SyncParameters(),
              parentDefinition.ephemeral,
              parentDefinition.ephemeral ? parentDefinition.ttlSeconds * 1000 : null,
              false,
              ct,
            );
            byKey[parent.key] = parent;
          }
          await visit(parent);
        }
      }
      done[record.key] = true;
      ordered.push(record);
    };

    // Creation order. Two subscriptions created in the same millisecond keep it through their slots (handed out lowest
    // free first), then the key, ordinal (JS `<` compares UTF-16 units, like StringComparer.Ordinal) — never the order
    // the store happened to list them in (by key: a random GUID decided which site's rows came first, LES-0052).
    const sorted = roots
      .map((r, i) => ({ r, i }))
      .sort((a, b) => a.r.createdUtcMs - b.r.createdUtcMs || a.r.slot - b.r.slot || (a.r.key < b.r.key ? -1 : a.r.key > b.r.key ? 1 : 0) || a.i - b.i);
    for (const { r } of sorted) await visit(r);
    return ordered;
  }

  /**
   * Pushes every pending row (the .NET twin, PushAllAsync). A push is ONE set-based transaction on the server whatever its size
   * (ADR-0017): its cost is per push, not per row. A row's scope can depend on a row that travels LATER (ADR-0080): refusals for
   * a scope or a missing parent, when another batch came after them, get ONE more push in this run - all of them in one batch.
   */
  private async _pushAll(
    negotiated: G9DtNegotiatedTable[],
    subscriptions: G9SyncSubscriptionRecord[],
    serverMaxRows: number,
    serverMaxBytes: number,
    tracker: G9SyncProgressTracker,
    changes: G9ApplyReport,
    ct: AbortSignal,
  ): Promise<{ pushed: number; accepted: number; rejected: number; conflicts: number }> {
    const deferred: { tableId: number; key: string }[] = [];
    const first = await this._pushRound(negotiated, subscriptions, serverMaxRows, serverMaxBytes, tracker, changes, deferred, 0, 0, ct);
    if (deferred.length === 0 || ct.aborted || !this._store.retryRejectedRows) return first;
    const rearmed = await this._store.retryRejectedRows(deferred, ct);
    if (rearmed === 0) return first;
    this._log('information', 20032, `${rearmed} row(s) refused for a scope or a missing parent that later rows of this run may provide are pushed once more`);
    // The re-armed rows need each other: one push when the server allows that many rows, or a batch boundary could part them again.
    const second = await this._pushRound(negotiated, subscriptions, serverMaxRows, serverMaxBytes, tracker, changes, null, first.pushed, rearmed, ct);
    return {
      pushed: first.pushed + second.pushed,
      accepted: first.accepted + second.accepted,
      rejected: first.rejected - rearmed + second.rejected,
      conflicts: first.conflicts + second.conflicts,
    };
  }

  private async _pushRound(
    negotiated: G9DtNegotiatedTable[],
    subscriptions: G9SyncSubscriptionRecord[],
    serverMaxRows: number,
    serverMaxBytes: number,
    tracker: G9SyncProgressTracker,
    changes: G9ApplyReport,
    deferred: { tableId: number; key: string }[] | null,
    pushedBefore: number,
    minBatchRows: number,
    ct: AbortSignal,
  ): Promise<{ pushed: number; accepted: number; rejected: number; conflicts: number }> {
    let pushed = 0;
    let accepted = 0;
    let rejected = 0;
    let conflicts = 0;
    // Refusals a later row may cure, and whether another batch came after one of them (ADR-0080).
    const waiting: { tableId: number; key: string }[] = [];
    let cureSeen = false;
    const references = subscriptions.map(toSubscriptionRef);
    // The server's limits win over the device's preference; bytes keep a margin for the header and compression variance.
    const wantedRows = Math.max(this._options.pushBatchRows, minBatchRows);
    const targetRows = Math.max(1, serverMaxRows > 0 ? Math.min(wantedRows, serverMaxRows) : wantedRows);
    let batchRows = targetRows;
    const batchBytes = serverMaxBytes > 0 ? Math.floor(serverMaxBytes * 0.9) : Number.MAX_SAFE_INTEGER;
    // A pre-emption waits from a batch's send to its applied answer (ADR-0097, twin of the .NET push loop); released before the next
    // batch is built, and when the loop ends.
    let releaseHold: () => void = () => undefined;
    try {
      for (;;) {
        releaseHold();
        releaseHold = () => undefined;
        const batch = await this._store.buildPushBatch(negotiated, batchRows, batchBytes, ct);
        if (!batch) break;
        rejected += batch.rejectedLocally;
        if (batch.rowCount === 0 && batch.commands.length === 0) break; // only rows that can never be uploaded were left

        const request: G9DtPushRequest = {
          clientId: this._clientId,
          batchId: batch.batchId,
          subscriptions: references,
          tables: batch.tables.slice(),
          commands: batch.commands.slice(),
          // Canonical rows come back in the columns the DEVICE holds (LES-0035).
          heldTables: negotiated
            .filter((t) => batch.commands.length > 0 || batch.tables.some((p) => p.tableId === t.tableId))
            .map((t) => ({ tableId: t.tableId, columns: t.columns.map((c) => c.name) })),
          frameVersion: this._options.maxFrameVersion,
        };
        releaseHold = this._current?.holdPreemption() ?? releaseHold;
        let result: G9DtPushResult;
        try {
          result = await this._withRetry((token) => this._transport.push(request, toChunks(batch), token), ct);
          if (result.error && result.error.code === G9SyncErrorCodes.RejectTooMany && result.rejections.length > 0) {
            // Rolled back for the rejection cap AND the refused rows named (ADR-0078, 1.5.22): park exactly those, send the rest at once.
            const parked = await this._store.applyPushResult(batch, result, ct);
            if (parked.rejected > 0) {
              rejected += parked.rejected;
              this._log(
                'warning',
                20031,
                `Push batch ${batch.batchId} of ${batch.rowCount} rows was rolled back for too many rejections; parked the ${parked.rejected} refused row(s) the server named and sending the rest again`,
              );
              if (deferred) {
                if (waiting.length > 0) cureSeen = true;
                for (const r of result.rejections) if (mayBeCuredByLaterRows(r)) waiting.push({ tableId: r.tableId, key: r.key });
              }
              continue;
            }
          }
          if (result.error) throw syncErrorToException(result.error);
        } catch (exception) {
          if (isSyncException(exception) && exception.code === G9SyncErrorCodes.RejectTooMany && batchRows > 1 && batch.rowCount > 1) {
            // The server rolled the WHOLE push back for too many rejections and (before 1.5.22) did not say which (ADR-0063): halve
            // and resend the smaller prefix under the same batch id. The SLOW path: every halving is a full push rolled back.
            batchRows = Math.max(1, Math.floor(Math.min(batchRows, batch.rowCount) / 2));
            this._log(
              'warning',
              20023,
              `Push batch ${batch.batchId} of ${batch.rowCount} rows was rolled back for too many rejections; sending it again as ${batchRows} rows so the valid rows get through`,
            );
            continue;
          }
          throw exception;
        }

        const report = await this._store.applyPushResult(batch, result, ct);
        changes.merge(report);
        if (report.upserts + report.deletes > 0) this._raiseRowsApplied(report, G9ESyncPhase.Pushing);
        pushed += batch.rowCount + batch.commands.length;
        // What the server TOOK (its acknowledgement), not "sent minus refused": a row refused on the device (too large) is in
        // `rejected` but was never sent (LES-0071).
        accepted += report.accepted + report.commandsCompleted;
        // A conflict the device lost is kept on it as a rejection (LES-0072): refused work the operator must decide on.
        rejected += result.rejections.length + report.conflictsKept;
        conflicts += result.conflicts.length;
        tracker.report(pushedBefore + pushed);
        this._log(
          'debug',
          20014,
          `Pushed batch ${batch.batchId}: ${batch.rowCount} rows, ${result.rejections.length} rejected, ${result.conflicts.length} conflicts, replayed ${result.alreadyApplied}`,
        );
        if (deferred) {
          // A batch after curable refusals may have carried what they lacked (ADR-0080).
          if (waiting.length > 0) cureSeen = true;
          for (const r of result.rejections) if (mayBeCuredByLaterRows(r)) waiting.push({ tableId: r.tableId, key: r.key });
        }

        if (report.accepted + report.rejected + report.conflicts + report.commandsCompleted === 0 && !result.alreadyApplied) {
          this._log('warning', 20015, `Push batch ${batch.batchId} changed no row state; stopping the push loop for this run`);
          break;
        }
        if (batch.rowCount < batchRows && batch.commands.length < batchRows && !batch.truncated && !result.alreadyApplied) break;
        // After a split: grow back towards the normal size.
        if (batchRows < targetRows) batchRows = Math.min(targetRows, batchRows * 2);
      }
    } finally {
      releaseHold();
    }
    if (deferred && cureSeen) {
      const seen = new Set<string>();
      for (const w of waiting) {
        const id = `${w.tableId}\u0001${w.key}`;
        if (seen.has(id)) continue;
        seen.add(id);
        deferred.push(w);
      }
    }
    return { pushed, accepted, rejected, conflicts };
  }

  /**
   * What every run derives from the negotiated tables: the plan request's table list and the tables' part of the stage generation
   * (ADR-0100). An "unchanged" Hello puts the SAME array back (`restoreUnchanged`) and nothing writes into it, so its identity says
   * whether they still hold; one array also lets the transport keep its encoded bytes.
   */
  private _negotiatedFacts(negotiated: readonly G9DtNegotiatedTable[]): NegotiatedFacts {
    let facts = this._facts;
    if (facts === null || facts.negotiated !== negotiated) {
      facts = {
        negotiated,
        planTables: negotiated.map((t) => ({ tableId: t.tableId, columns: t.columns.map((c) => c.name) })),
        generationText: generationTables(negotiated),
        generationHead: null,
        generation: '',
      };
      this._facts = facts;
    }
    return facts;
  }

  /** {@link stageGeneration}, hashed again only when the epoch, a subscription or the tables changed since the last run. */
  private _stageGeneration(
    hello: G9DtHelloResult,
    plannable: readonly G9SyncSubscriptionRecord[],
    states: { [key: string]: G9DtSubscriptionState },
    negotiated: readonly G9DtNegotiatedTable[],
  ): string {
    const facts = this._negotiatedFacts(negotiated);
    const head = generationHead(hello, plannable, states);
    if (facts.generationHead !== head) {
      facts.generation = toHex(sha256(utf8Encode(head + facts.generationText)));
      facts.generationHead = head;
    }
    return facts.generation;
  }

  private async _download(runId: string, plan: G9DtPullPlan, tracker: G9SyncProgressTracker, ct: AbortSignal): Promise<{ rows: number; bytes: number }> {
    // maxRetries counts failures in a row WITHOUT progress (the .NET twin, DownloadAsync): progress is the DURABLE resume point
    // moving, not a chunk arriving - segments after the last checkpoint are written again on resume. Parts of a segment that are held for
    // the next stream (ADR-0112) are progress too: that stream goes on behind them.
    let failures = 0;
    let lastFailedAt: { stagedRows: number; stagedBytes: number; heldBytes: number } | null = null;
    const sizes = this._options.adaptFileMessages && plan.parts.some((p) => p.kind === G9EPullPartKind.SnapshotFile) ? await this._fileMessageSize(ct) : null;
    if (this._fileParts === null || this._fileParts.runId !== runId) this._fileParts = { runId, parts: new FileSegmentParts() };
    const parts = this._fileParts.parts;
    // After a break every segment is durable at once: a link that breaks often must not cost what came since the last checkpoint.
    let broke = false;
    let carry = true;
    const expected = new DownloadTotal(plan.parts);
    for (;;) {
      const resume = await this._store.getResumePoint(runId, ct);
      let rows = resume.stagedRows;
      let bytes = resume.stagedBytes;
      if (resume.complete) {
        tracker.finishRows(rows, bytes);
        return { rows, bytes };
      }
      if (lastFailedAt !== null && (resume.stagedRows > lastFailedAt.stagedRows || resume.stagedBytes > lastFailedAt.stagedBytes || parts.bytes > lastFailedAt.heldBytes)) failures = 0;
      const from = resume.continuation ?? { partIndex: 0, afterKey: null, nextSequence: 0 };
      tracker.setRowsTotal(expected.at(from.partIndex, rows));
      tracker.report(rows, bytes);
      // The message that never came may be a file's first, right after the rows of a small part: what counts is that a file is still to come.
      const fileFrom = (part: number): boolean => plan.parts.some((p, i) => i >= part && p.kind === G9EPullPartKind.SnapshotFile);
      let fileToCome = fileFrom(from.partIndex);
      const held = sizes !== null && carry ? parts.held(segmentOf(from.afterKey)) : null;
      if (held === null) parts.clear();
      const heldBytes = parts.bytes;
      sizes?.begin();
      try {
        // Inside the try (the .NET twin, DownloadAsync): a reconnect that fails while the network is still down is one more
        // transient failure, not the end of the run.
        await this._ensureConnected(ct);
        const continuation = sizes !== null && (sizes.bytes > 0 || held !== null) ? { ...from, fileMessageBytes: sizes.bytes, ...(held === null ? {} : { fileHeld: held }) } : resume.continuation;
        let larger = false;
        let part = from.partIndex;
        let asked = Date.now();
        for await (const chunk of this._watch(this._transport.pull(plan.token, continuation, ct))) {
          if (chunk.continuation) fileToCome = fileFrom(chunk.continuation.partIndex);
          if (chunk.file && chunk.payload) sizes?.arrived(chunk.payload.length, Date.now() - asked);
          const inParts = (chunk.file?.parts ?? 0) > 1;
          const whole = parts.join(chunk);
          if (whole !== null) {
            if (whole.file && sizes !== null && (broke || sizes.bytes > 0)) whole.file = { ...whole.file, parts: Math.max(1, whole.file.parts ?? 0) };
            try {
              await this._store.stageChunk(runId, whole, ct);
            } catch (exception) {
              // Joined from two streams and not the segment: the second server compressed it differently. Asked for again as one.
              if (!parts.carried || !isSyncException(exception) || exception.code !== G9SyncErrorCodes.SnapshotFileCorrupt) throw exception;
              carry = false;
              throw new G9SyncException(G9SyncErrorCodes.NetworkFailure, 'A snapshot-file segment joined from two streams failed its check; it is asked for again.', { retryable: true, cause: exception });
            }
          }
          if (chunk.isFinal) {
            sizes?.finished();
            await this._keepFileMessageSize(sizes);
            this._fileParts = null;
            tracker.finishRows(rows, bytes);
            return { rows, bytes };
          }
          rows += chunk.rowCount;
          bytes += chunk.payload ? chunk.payload.length : 0;
          if (chunk.continuation) part = chunk.continuation.partIndex;
          tracker.setRowsTotal(expected.at(part, rows));
          tracker.report(rows, bytes, null, chunk.subscriptionKey ?? null);
          // The link carries more than was asked: the segment is on disk, so the rest of the file is asked for again in larger messages.
          const better = whole !== null && inParts && chunk.continuation?.afterKey ? (sizes?.better ?? null) : null;
          if (better !== null && sizes !== null) {
            this._log('information', 20040, `The link carries ${Math.round((sizes.rate ?? 0) / 1024)} KB/s: the rest of the snapshot file comes in ${better === 0 ? 'whole segments' : `messages of ${better} bytes`}`);
            sizes.grow(better);
            await this._keepFileMessageSize(sizes);
            larger = true;
            break;
          }
          asked = Date.now();
        }
        if (larger) continue;
        throw new G9SyncException(G9SyncErrorCodes.NetworkFailure, 'The pull stream ended before its final chunk.');
      } catch (exception) {
        if (
          isSyncException(exception) &&
          (exception.code === G9SyncErrorCodes.TokenExpired ||
            exception.code === G9SyncErrorCodes.TokenInvalid ||
            exception.code === G9SyncErrorCodes.ResyncEpoch ||
            exception.code === G9SyncErrorCodes.ResyncAuthChanged)
        ) {
          await this._store.discardStagedPull(runId);
          throw exception;
        }
        // Only a link that failed says something about the size: a server that is busy or failed itself does not.
        if (sizes !== null && fileToCome && !ct.aborted && isTransientError(exception)) broke = true;
        if (sizes !== null && broke && fileToCome && !ct.aborted && isSyncException(exception) && exception.code === G9SyncErrorCodes.NetworkFailure && carry) {
          const before = sizes.bytes;
          sizes.failed();
          await this._keepFileMessageSize(sizes);
          if (sizes.bytes !== before) this._log('information', 20041, `The link broke in a snapshot file: it is asked for in messages of ${sizes.bytes} bytes now`);
        }
        if (!ct.aborted && isTransientError(exception) && failures < this._options.maxRetries) {
          this._log('warning', 20013, `Transient pull failure, retry ${failures + 1}: ${messageOf(exception)}`);
          await this._backoffWait(exception, failures, ct);
          failures++;
          lastFailedAt = { stagedRows: resume.stagedRows, stagedBytes: resume.stagedBytes, heldBytes: heldBytes };
          continue;
        }
        throw exception;
      }
    }
  }

  /** The size of this link's messages; the first time with what an earlier life of the app learned (ADR-0112). */
  private async _fileMessageSize(ct: AbortSignal): Promise<FileMessageSize> {
    if (this._fileMessages === null) {
      this._fileMessages = new FileMessageSize();
      const kept = (await this._store.getFileMessageBytes?.(ct)) ?? null;
      this._fileMessages.restore(kept);
      this._keptFileMessageBytes = kept ?? 0;
    }
    return this._fileMessages;
  }

  /** Best effort: a size that could not be kept is learned again. */
  private async _keepFileMessageSize(sizes: FileMessageSize | null): Promise<void> {
    if (sizes === null || sizes.bytes === this._keptFileMessageBytes || !this._store.setFileMessageBytes) return;
    try {
      await this._store.setFileMessageBytes(sizes.bytes);
      this._keptFileMessageBytes = sizes.bytes;
    } catch (exception) {
      this._log('debug', 20042, `The size of the snapshot-file messages could not be kept: ${messageOf(exception)}`);
    }
  }

  /** `operation` null = only connect. */
  private async _withRetry<T>(operation: ((signal: AbortSignal) => Promise<T>) | null, ct: AbortSignal): Promise<T> {
    for (let attempt = 0; ; attempt++) {
      try {
        await this._ensureConnected(ct);
        if (operation === null) return undefined as T;
        const link = this._link;
        link?.linkWait();
        try {
          const answer = await operation(ct);
          link?.linkData();
          return answer;
        } catch (exception) {
          link?.linkIdle();
          throw exception;
        }
      } catch (exception) {
        if (!ct.aborted && isTransientError(exception) && attempt < this._options.maxRetries) {
          this._log('warning', 20013, `Transient call failure, retry ${attempt + 1}: ${messageOf(exception)}`);
          await this._backoffWait(exception, attempt, ct);
          continue;
        }
        throw exception;
      }
    }
  }

  private _backoff(attempt: number): number {
    return Math.min(30000, this._options.retryBaseDelayMs * Math.pow(2, attempt)) * (0.85 + Math.random() * 0.3);
  }

  /**
   * The backoff before retry `attempt + 1`: the link says retrying with the failure's reason and counts the wait down; when the
   * wait is over the attempt runs, still retrying until its first data (1.5.27).
   */
  private async _backoffWait(exception: unknown, attempt: number, ct: AbortSignal): Promise<void> {
    const wait = this._backoff(attempt);
    this._link?.linkRetrying(linkReasonOf(exception), attempt + 1, wait);
    await delay(wait, ct);
    this._link?.linkAttempt();
  }

  private async _ensureConnected(ct: AbortSignal): Promise<void> {
    if (this._transport.isConnected) {
      this._connectedThisRun = true;
      return;
    }
    const link = this._link;
    if (this._connectedThisRun) link?.linkReconnecting();
    // A connect is a wait (slow after linkSlowAfterMs), but not data: a retry stays retrying until its first answer.
    link?.linkWait();
    try {
      await this._transport.connect(ct);
    } finally {
      link?.linkIdle();
    }
    this._connectedThisRun = true;
  }

  /**
   * A server stream as the link sees it (1.5.27): waiting while the next chunk has not come, data on a chunk that is not a
   * heartbeat (sequence -1, no payload, ADR-0083).
   */
  private _watch(source: AsyncIterable<G9DtSyncChunk>): AsyncIterable<G9DtSyncChunk> {
    const link = this._link;
    if (link === null) return source;
    return {
      async *[Symbol.asyncIterator](): AsyncGenerator<G9DtSyncChunk> {
        const iterator = source[Symbol.asyncIterator]();
        let finished = false;
        try {
          for (;;) {
            link.linkWait();
            let next: IteratorResult<G9DtSyncChunk>;
            try {
              next = await iterator.next();
            } catch (exception) {
              finished = true;
              link.linkIdle();
              throw exception;
            }
            if (next.done) {
              finished = true;
              link.linkIdle();
              return;
            }
            const chunk = next.value;
            if (chunk.isFinal || chunk.payload || chunk.sequence !== -1) link.linkData();
            yield chunk;
          }
        } finally {
          if (!finished) {
            link.linkIdle();
            await iterator.return?.();
          }
        }
      },
    };
  }

  private async _persistRun(
    run: G9SyncRun,
    result: G9SyncRunResult,
    durations: { [key: string]: number },
    startedUtcMs: number,
    downloadedBytes: number,
    pulledRows: number,
    reconciledRows: number,
  ): Promise<void> {
    const diagnostics = result.changes.diagnostics;
    const phaseMs: { [phase: string]: number } = {};
    for (const key of Object.keys(durations)) phaseMs[key] = Math.floor(durations[key] as number);
    const report: G9SyncRunReport = {
      runId: run.runId,
      startedUtcMs,
      durationMs: result.durationMs,
      outcome: outcomeName(result.outcome),
      priority: priorityName(run.request.priority),
      errorCode: result.error ? result.error.code : null,
      errorMessage: result.error ? result.error.message : null,
      pushed: result.pushed,
      rejected: result.rejected,
      conflicts: result.conflicts,
      downloaded: result.downloaded,
      applied: result.applied,
      downloadedBytes,
      subscriptions: result.subscriptions.slice(),
      phaseMs,
      reconciles: result.reconciles.slice(),
      dueReconciles: result.dueReconciles.slice(),
      triggersSkipped: diagnostics.triggersSkipped,
      foreignTriggers: diagnostics.foreignTriggers.slice(),
      applyTransactions: diagnostics.transactions,
      indexesDeferred: diagnostics.deferredIndexCount,
      indexRebuildMs: diagnostics.indexRebuildMs,
      liveIndexReasons: { ...diagnostics.liveIndexReasons },
      unchangedRows: result.changes.unchangedRows,
    };
    await this._store.saveRunReport(report, this._options.keepRunReports);

    if (!result.isSuccess) return;
    const samples: { [key: string]: number } = {};
    const connecting = durations[phaseName(G9ESyncPhase.Connecting)];
    if (connecting !== undefined) samples[STAT_CONNECTING] = connecting;
    const planning = durations[phaseName(G9ESyncPhase.Planning)];
    if (planning !== undefined) samples[STAT_PLANNING] = planning;
    const pushingMs = durations[phaseName(G9ESyncPhase.Pushing)];
    if (result.pushed >= 100 && pushingMs !== undefined) samples[STAT_PUSH_PER_K_ROW] = pushingMs / (result.pushed / 1000);
    // A fixed part and a rate, learned apart (1.5.35, ADR-0093): they are what the repair-or-download rule weighs.
    if (pulledRows > 0) {
      const history = await this._store.getPhaseStatistics();
      const downloadingMs = durations[phaseName(G9ESyncPhase.Downloading)];
      if (downloadingMs !== undefined) sampleCost(DOWNLOAD_COST, samples, history, pulledRows, downloadingMs);
      const applyingMs = durations[phaseName(G9ESyncPhase.Applying)];
      if (applyingMs !== undefined) sampleCost(APPLY_COST, samples, history, pulledRows, applyingMs);
    }
    const reconcilingMs = durations[phaseName(G9ESyncPhase.Reconciling)];
    if (reconcilingMs !== undefined && reconciledRows >= 0 && run.request.pull) {
      samples[STAT_RECONCILE_PER_SUBSCRIPTION] = reconcilingMs / Math.max(1, result.subscriptions.length);
    }
    for (const step of run.request.postSteps) {
      const stepMs = durations['PostStep:' + step.name];
      if (stepMs !== undefined) samples['PostStep:' + step.name] = stepMs;
    }
    if (Object.keys(samples).length > 0) await this._store.recordPhaseStatistics(samples);
    if (result.applied > 0) await this._store.purgeDeletedFeed(this._options.keepDeletedFeedEntries);
  }

  // ================================================================ reconciliation (D-07)

  /**
   * The rows of one FetchRows answer, handed to `flush` as they come (ADR-0102): whenever `sink` holds its limit of rows or bytes, at
   * the page that reaches it. What is left stays in the sink. Returns the keys that came - only after a COMPLETE answer (its final
   * chunk), so a missing key really is gone. A cut answer throws, and what was flushed is committed.
   */
  private async _streamRows(
    subscription: G9SyncSubscriptionRecord,
    table: G9DtNegotiatedTable,
    keys: string[],
    sink: RowSink,
    flush: () => Promise<void>,
    received: (rows: number) => void,
    ct: AbortSignal,
  ): Promise<Set<string>> {
    const returned = new Set<string>();
    let complete = false;
    const request = {
      clientId: this._clientId,
      subscription: toSubscriptionRef(subscription),
      tableId: table.tableId,
      keys,
      columns: table.columns.map((c) => c.name),
      frameVersion: this._options.maxFrameVersion,
    };
    for await (const chunk of this._watch(this._transport.fetchRows(request, ct))) {
      if (chunk.isFinal) complete = true;
      // No payload: the final chunk, or a heartbeat while the server's query runs (ADR-0083).
      if (chunk.isFinal || !chunk.payload) continue;
      const reader = await openRowBatch(chunk.payload, { maxBodyBytes: this._options.maxDecodedFrameBytes });
      while (reader.nextSection()) {
        while (reader.readRow()) {
          returned.add(reader.key);
          sink.keys.push(reader.key);
        }
      }
      sink.frames.push(chunk.payload);
      sink.bytes += chunk.payload.length;
      received(returned.size);
      if (sink.keys.length >= sink.maxRows || sink.bytes >= sink.maxBytes) await flush();
    }
    if (!complete) throw new G9SyncException(G9SyncErrorCodes.NetworkFailure, 'The row stream ended before its final chunk.');
    return returned;
  }

  /**
   * Before the push: rows marked for the server's copy by a version before 1.6.0 and edited since have no version to be pushed against
   * (ADR-0107). The server is asked for it by key; the edit then goes up on the row as it is now, only in the columns the user changed.
   * What cannot be asked is pushed against the highest version the device has seen. Costs one read when there is none, which is always
   * but once.
   */
  private async _learnBases(negotiated: G9DtNegotiatedTable[], subscriptions: readonly G9SyncSubscriptionRecord[], serverMaxFetchKeys: number, ct: AbortSignal): Promise<void> {
    const store = this._store;
    if (!store.readBaselessRows || !store.learnBases) return;
    const rows = await store.readBaselessRows(ct);
    if (rows.length === 0) return;
    const groups = new Map<string, { subscription: string; table: string; keys: string[] }>();
    for (const row of rows) {
      const id = row.subscriptionKey + '\u0001' + row.table;
      const group = groups.get(id);
      if (group) group.keys.push(row.key);
      else groups.set(id, { subscription: row.subscriptionKey, table: row.table, keys: [row.key] });
    }
    const size = Math.max(1, Math.min(WAITING_KEYS_PER_REQUEST, serverMaxFetchKeys > 0 ? serverMaxFetchKeys : WAITING_KEYS_PER_REQUEST));
    let learned = 0;
    for (const group of groups.values()) {
      const subscription = subscriptions.find((s) => s.key === group.subscription);
      const table = negotiated.find((t) => t.name.toLowerCase() === group.table.toLowerCase());
      if (!subscription || !table || table.direction === G9ESyncDirection.UploadOnly) continue;
      for (let i = 0; i < group.keys.length; i += size) {
        const keys = group.keys.slice(i, i + size);
        try {
          const frames = await this._withRetry(async (token) => {
            const sink: RowSink = { frames: [], keys: [], bytes: 0, maxRows: Infinity, maxBytes: Infinity };
            await this._streamRows(subscription, table, keys, sink, async () => undefined, () => undefined, token);
            return sink.frames;
          }, ct);
          const versions: { key: string; version: string }[] = [];
          for (const frame of frames) {
            const reader = await openRowBatch(frame, { maxBodyBytes: this._options.maxDecodedFrameBytes });
            while (reader.nextSection()) while (reader.readRow()) versions.push({ key: reader.key, version: reader.versionLong.toString() });
          }
          await store.learnBases(table.name, versions, ct);
          learned += versions.length;
        } catch (exception) {
          if (ct.aborted || !isSyncException(exception) || exception.retryable) throw exception;
          this._log('warning', 20038, `The versions of ${keys.length} edited row(s) of ${table.name} could not be asked for (${exception.code}); they are pushed without: ${exception.message}`);
        }
      }
    }
    this._log('information', 20038, `Asked the server for the version of ${rows.length} edited row(s) an earlier version had marked for a refetch; ${learned} answered`);
  }

  /**
   * Rows waiting for the server's copy (`revertRejected`, `refetchRows`; ADR-0090, ADR-0102), fetched BY KEY after the pull, which may
   * have brought some of them. The queue is the database: a row leaves it with the commit that writes it, so a run that is cut goes on
   * where it stopped and repeats at most one commit. Each row goes through the first subscription holding it that this run pulled from a
   * cursor - one without a cursor was downloaded whole. Of rows only OTHER subscriptions hold it takes at most `others`
   * ({@link _otherWaitingRows}); a farm's refetch waits for that farm's own run. Returns the rows applied.
   */
  /**
   * How many waiting rows of subscriptions the run did NOT select it takes along (1.6.3, ADR-0110): none when a person waits for what they
   * selected. A run that selects nothing is how a host takes the server's copy of a row given up (ADR-0090): it always takes some.
   */
  private _otherWaitingRows(request: G9ResolvedSyncRequest): number {
    if (request.subscriptions !== null && request.subscriptions.length === 0) return Math.max(WAITING_ROWS_OF_NO_SELECTION, this._options.otherWaitingRows);
    return request.priority === G9ESyncPriority.UserInteractive ? 0 : this._options.otherWaitingRows;
  }

  private async _fetchWaitingRows(
    negotiated: G9DtNegotiatedTable[],
    definitions: { [name: string]: G9DtSubscriptionDefinition },
    states: { [key: string]: G9DtSubscriptionState },
    pulled: readonly G9SyncSubscriptionRecord[],
    serverMaxFetchKeys: number,
    others: number,
    tracker: G9SyncProgressTracker,
    changes: G9ApplyReport,
    received: { rows: number; bytes: number },
    ct: AbortSignal,
  ): Promise<number> {
    const store = this._store;
    if (!store.readWaitingGroups || !store.readWaitingRows) return 0;
    const groups = await store.readWaitingGroups(ct);
    if (groups.length === 0) return 0;

    const selected = new Set<string>();
    for (const s of pulled) if (s.cursor !== null) selected.add(s.key);
    const inRun = new Set<string>(pulled.map((s) => s.key));
    const eligible = new Map<string, G9SyncSubscriptionRecord>();
    for (const s of await store.getSubscriptions(ct)) {
      if (s.ephemeral || s.cursor === null || !definitions[s.name] || (inRun.has(s.key) && !selected.has(s.key))) continue;
      if (s.state === G9ESubscriptionState.NeedsReconcile || s.state === G9ESubscriptionState.Failed) continue;
      const state = states[s.key];
      if (!state || state.action === G9ESubscriptionAction.Unknown || state.action === G9ESubscriptionAction.InvalidParameters || state.action === G9ESubscriptionAction.Forbidden) continue;
      eligible.set(s.key, s);
    }
    // Holder -> its memberships. The run's own subscriptions first, in the run's order.
    const work = new Map<string, string[]>();
    for (const s of pulled) if (selected.has(s.key)) work.set(s.key, []);
    for (const group of groups) {
      const holder = group.holders.find((k) => selected.has(k) && eligible.has(k)) ?? group.holders.find((k) => eligible.has(k));
      if (holder === undefined) continue;
      const list = work.get(holder);
      if (list) list.push(group.id);
      else work.set(holder, [group.id]);
    }
    for (const [holder, list] of Array.from(work)) if (list.length === 0) work.delete(holder);
    if (work.size === 0) return 0;

    const started = Date.now();
    const perRequest = Math.max(1, Math.min(WAITING_KEYS_PER_REQUEST, this._options.fetchKeysPerRequest, serverMaxFetchKeys > 0 ? serverMaxFetchKeys : WAITING_KEYS_PER_REQUEST));
    let done = 0;
    let left = 0;
    let applied = 0;
    let entered = false;

    for (const [holder, memberships] of work) {
      const subscription = eligible.get(holder) as G9SyncSubscriptionRecord;
      const definition = definitions[subscription.name] as G9DtSubscriptionDefinition;
      const own = selected.has(holder);
      const waiting = new Map<string, string[]>();
      const fetchPage = async (tableName: string, page: string[]): Promise<void> => {
        const table = negotiated.find((t) => t.name.toLowerCase() === tableName.toLowerCase());
        if (!table || table.direction === G9ESyncDirection.UploadOnly || !definition.tables.some((t) => t.toLowerCase() === tableName.toLowerCase())) return;
        if (!entered) tracker.enter(G9ESyncPhase.Reconciling);
        entered = true;
        // The total is not known without counting the queue: the counts are real, the bar moves towards the end of its span.
        const say = (step: G9EReconcileStep, rows: number): void => tracker.reportReconcile(step, rows, 0, rows / (rows + 5000), table.name, holder);
        const sink: RowSink = { frames: [], keys: [], bytes: 0, maxRows: WAITING_COMMIT_ROWS, maxBytes: WAITING_COMMIT_BYTES };
        const pending = new Set<string>(page);
        const commit = async (moveOut: string[]): Promise<void> => {
          if (sink.frames.length === 0 && moveOut.length === 0) return;
          say(G9EReconcileStep.Applying, done);
          const report = await store.applyReconcile(holder, table, sink.frames, [], moveOut, definition.moveOutPolicy, ct);
          for (const key of sink.keys) if (pending.delete(key)) done++;
          received.rows += sink.keys.length;
          received.bytes += sink.bytes;
          sink.frames = [];
          sink.keys = [];
          sink.bytes = 0;
          applied += report.total;
          changes.merge(report);
          if (report.total > 0) this._raiseRowsApplied(report, G9ESyncPhase.Reconciling);
        };
        for (let failures = 0; pending.size > 0; ) {
          const before = pending.size;
          const asked = Array.from(pending);
          sink.frames = [];
          sink.keys = [];
          sink.bytes = 0;
          try {
            await this._ensureConnected(ct);
            say(G9EReconcileStep.Fetching, done);
            const returned = await this._streamRows(subscription, table, asked, sink, () => commit([]), (rows) => say(G9EReconcileStep.Fetching, done + Math.min(rows, pending.size)), ct);
            // A key the server did not return is no longer this subscription's: it leaves it (another holder may keep the row).
            const gone = asked.filter((k) => !returned.has(k));
            await commit(gone);
            left += gone.length;
            done += gone.length;
            return;
          } catch (exception) {
            // What was committed is progress: only failures in a row without any count (like a download's).
            if (pending.size < before) failures = 0;
            if (ct.aborted || !isTransientError(exception) || failures >= this._options.maxRetries) throw exception;
            this._log('warning', 20013, `Transient failure fetching rows by key, retry ${failures + 1}: ${messageOf(exception)}`);
            await this._backoffWait(exception, failures, ct);
            failures++;
          }
        }
      };
      try {
        for (const membership of memberships) {
          let after: G9WaitingRow | null = null;
          for (;;) {
            const limit = own ? perRequest : Math.min(perRequest, others);
            if (limit <= 0) break;
            const rows: G9WaitingRow[] = await store.readWaitingRows(membership, after, limit, ct);
            if (!own) others -= rows.length;
            for (const row of rows) {
              if (row.table === null) continue;
              let keys = waiting.get(row.table);
              if (!keys) waiting.set(row.table, (keys = []));
              keys.push(row.key);
              if (keys.length < perRequest) continue;
              waiting.delete(row.table);
              await fetchPage(row.table, keys);
            }
            if (rows.length < limit) break;
            after = rows[rows.length - 1] as G9WaitingRow;
          }
        }
        for (const [table, keys] of waiting) await fetchPage(table, keys);
      } catch (exception) {
        if (isSyncException(exception) && !exception.retryable && exception.code !== G9SyncErrorCodes.Canceled) {
          // The rows stay in the queue for the next run. Not a problem of the subscription: its pull is done.
          this._log('warning', 20035, `Fetching rows by key through ${holder} failed (${exception.code}); they are tried again by the next run: ${exception.message}`);
        } else {
          throw exception;
        }
      }
    }
    if (done > 0) {
      this._log(
        'information',
        20034,
        `Fetched ${done} waiting row(s) by key through ${work.size} subscription(s) in ${Date.now() - started} ms; ${left} no longer in the subscription they were fetched through`,
      );
    }
    // A by-key fetch is a repair's fetch + apply: it teaches the repair's cost too (1.5.35, ADR-0093; 22,835 rows in 31.5 s taught nothing).
    if (done >= RECONCILE_COST_SAMPLE_ROWS) await store.recordPhaseStatistics({ [STAT_RECONCILE_FETCH_PER_K_ROW]: (Date.now() - started) / (done / 1000) });
    return applied;
  }

  private async _reconcileSubscription(
    subscription: G9SyncSubscriptionRecord,
    definition: G9DtSubscriptionDefinition,
    negotiated: G9DtNegotiatedTable[],
    serverMaxFetchKeys: number,
    progress: ReconcileProgress | null,
    ct: AbortSignal,
    handOverAtOnce = false,
    /** Where the applied rows are counted: one report across the attempts of a retried reconciliation (1.5.29). */
    into: G9ApplyReport = new G9ApplyReport(),
    /** This device's learned phase costs (`g9_stats`): the repair-or-download decision (ADR-0091). */
    history: { [key: string]: number } = {},
    reason: G9ReconcileReason = 'forced',
  ): Promise<G9ApplyReport> {
    this._log(
      'information',
      20020,
      `Reconciling ${subscription.key}: ${reason}` + (subscription.lastReconcileUtcMs ? `, last compared ${new Date(subscription.lastReconcileUtcMs).toISOString()}` : ', never compared before'),
    );
    const tables: G9DtNegotiatedTable[] = [];
    for (const name of definition.tables) {
      const table = negotiated.find((t) => t.name.toLowerCase() === name.toLowerCase());
      // UploadOnly: the device's own rows, nothing on the server to compare them with.
      if (table && table.direction !== G9ESyncDirection.UploadOnly) tables.push(table);
    }

    // A store that can confirm a snapshot's rows lets the server hand a large difference over (ADR-0083); an ephemeral subscription
    // shares its membership bit, so it is always repaired key by key.
    const handOver = this._store.supportsSnapshotHandOver === true && typeof this._store.markForSnapshot === 'function' && !subscription.ephemeral;
    if (handOver && handOverAtOnce) {
      // Another database (the epoch changed) and the server asks for a resync: every version differs, so a digest would only say
      // "download". Hand over without one - the device's rows wait for the snapshot of this run to confirm them (1.5.26).
      progress?.(G9EReconcileStep.HandedOver, 0, 0, null, 1);
      const started = Date.now();
      const marked = await (this._store.markForSnapshot as NonNullable<typeof this._store.markForSnapshot>)(subscription.key, tables, ct);
      this._log(
        'information',
        20028,
        `The server's epoch changed: ${subscription.key} handed over to a snapshot pull without a digest; ${marked} held rows wait for the snapshot to confirm them (marked in ${Date.now() - started} ms)`,
      );
      await this._store.updateSubscription(subscription.key, { clearCursor: true, state: G9ESubscriptionState.Active, clearError: true, reconciled: true }, ct);
      return into;
    }
    const request: G9DtReconcileRequest = { clientId: this._clientId, subscription: toSubscriptionRef(subscription), tables: [], frameVersion: this._options.maxFrameVersion, handOver };
    // Where a reconciliation's time goes, logged with its result (event 20020; D0 of the 1.5.28 field report).
    const timing = { digestMs: 0, listingMs: 0, localMs: 0, localRows: 0, compareMs: 0, fetchMs: 0, applyMs: 0 };
    let mark = Date.now();
    const lap = (): number => {
      const now = Date.now();
      const ms = now - mark;
      mark = now;
      return ms;
    };
    for (let i = 0; i < tables.length; i++) {
      const table = tables[i] as G9DtNegotiatedTable;
      progress?.(G9EReconcileStep.Digesting, i, tables.length, table.name, (0.1 * i) / Math.max(1, tables.length));
      request.tables.push(await this._store.computeDigest(subscription.key, table, ct));
    }
    timing.digestMs = lap();

    const serverRows: { [tableId: number]: Map<string, { version: number; hash: G9Long }> } = {};
    let summary: G9DtReconcileSummary | null = null;
    let listed = 0;
    progress?.(G9EReconcileStep.Listing, 0, 0, null, 0.1);
    // A large farm's rows come back here by the hundred thousand: the loops below give the event loop a turn (TR-0124).
    const slice = createSlicer();
    for await (const chunk of this._watch(this._transport.reconcile(request, ct))) {
      if (chunk.isFinal) {
        summary = chunk.reconcileSummary ?? null;
        break;
      }
      // No payload: a heartbeat while the server's query runs (ADR-0083).
      if (!chunk.payload) continue;
      const reader = await openRowBatch(chunk.payload, { maxBodyBytes: this._options.maxDecodedFrameBytes });
      while (reader.nextSection()) {
        let rows = serverRows[reader.tableId];
        if (!rows) serverRows[reader.tableId] = rows = new Map();
        while (reader.readRow()) {
          rows.set(reader.key, { version: reader.version, hash: reader.rowHash });
          listed++;
          const pause = slice();
          if (pause) await pause;
        }
      }
      progress?.(G9EReconcileStep.Listing, listed, 0, null, 0.1);
    }
    if (!summary) throw new G9SyncException(G9SyncErrorCodes.NetworkFailure, 'The reconcile stream ended before its summary.');
    timing.listingMs = lap();

    const report = into;
    if (summary.handOver && handOver) {
      // The server judged it a download (ADR-0083): it listed nothing, so every member row of the subscription's tables waits for the
      // snapshot that follows in this run to confirm it, and what that snapshot does not deliver is moved out after it.
      let differing = 0;
      let rows = 0;
      for (const d of summary.differences) {
        differing += d.differing;
        rows += d.rows;
      }
      progress?.(G9EReconcileStep.HandedOver, differing, rows, null, 1);
      const marked = await (this._store.markForSnapshot as NonNullable<typeof this._store.markForSnapshot>)(subscription.key, tables, ct);
      this._log(
        'information',
        20027,
        `The server handed the reconciliation of ${subscription.key} over to a snapshot pull: ~${differing} of ${rows} rows differ; ${marked} held rows wait for the snapshot to confirm them`,
      );
      await this._store.updateSubscription(subscription.key, { clearCursor: true, state: G9ESubscriptionState.Active, clearError: true, reconciled: true }, ct);
      return report;
    }

    let handedToSnapshot = false;
    const fetchPerRequest = Math.max(1, Math.min(this._options.fetchKeysPerRequest, serverMaxFetchKeys > 0 ? serverMaxFetchKeys : 2000));
    const mismatches = summary.mismatched.filter((m) => tables.some((t) => t.tableId === m.tableId));

    // 1. Compare every table first (1.5.33, ADR-0091): whether to repair or to download is decided for the WHOLE subscription.
    const plans: TablePlan[] = [];
    for (const mismatch of mismatches) {
      const table = tables.find((t) => t.tableId === mismatch.tableId) as G9DtNegotiatedTable;
      const server = serverRows[table.tableId] ?? new Map<string, { version: number; hash: G9Long }>();
      const buckets = new Set<number>(mismatch.buckets);
      const serverKeys = new Set<string>();
      server.forEach((_value, key) => serverKeys.add(key));
      lap();
      const local = await this._store.readLocalEntries(subscription.key, table, buckets, serverKeys, ct);
      const localByKey = new Map<string, G9LocalRowEntry>();
      for (const entry of local) localByKey.set(entry.key, entry);
      const localMs = lap();
      timing.localMs += localMs;
      timing.localRows += local.length;

      // The work per BUCKET (ADR-0083): a group applies whole buckets, so a reconciliation interrupted after some groups finds those
      // buckets equal at its next digest and lists, compares and fetches only the rest.
      const work = new Map<number, BucketWork>();
      const at = (bucket: number): BucketWork => {
        let w = work.get(bucket);
        if (!w) work.set(bucket, (w = { fetch: [], adopt: [], moveOut: [] }));
        return w;
      };
      let fetchCount = 0;
      let adoptCount = 0;
      let moveOutCount = 0;
      for (const [key, { hash }] of server) {
        const pause = slice();
        if (pause) await pause;
        const entry = localByKey.get(key);
        if (!entry) {
          at(G9SyncDigest.getBucket(key)).fetch.push(key);
          fetchCount++;
        } else if (entry.dirty) {
          // A pending local change is never overwritten here; a row visible again still gets its membership back.
          if (entry.member) continue;
          at(entry.bucket).adopt.push(key);
          adoptCount++;
        } else if (!entry.hash.equals(hash)) {
          at(entry.bucket).fetch.push(key);
          fetchCount++;
        } else if (!entry.member) {
          at(entry.bucket).adopt.push(key);
          adoptCount++;
        }
      }
      for (const entry of local) {
        // Rows with pending changes are released too; the store's revocation policy decides (ADR-0026).
        if (!entry.member || !buckets.has(entry.bucket) || server.has(entry.key)) continue;
        at(entry.bucket).moveOut.push(entry.key);
        moveOutCount++;
      }
      const ordered = Array.from(work.keys()).sort((x, y) => x - y);
      const compareMs = lap();
      timing.compareMs += compareMs;
      plans.push({ mismatch, table, localByKey, localRows: local.length, work, ordered, fetchCount, adoptCount, moveOutCount, timing: { localMs, compareMs, fetchMs: 0, applyMs: 0 } });
    }

    // 2. A difference this large is a download, not a repair (ADR-0066, ADR-0091): the TOTAL to fetch across the subscription's tables,
    // against what this device measured - a repair's ms per row against a pull's (download + apply) for every row of the subscription.
    let totalFetch = 0;
    for (const plan of plans) totalFetch += plan.fetchCount;
    let subscriptionRows = 0;
    for (const digest of request.tables) for (const c of digest.counts) subscriptionRows += c;
    const decision = decideHandOver(this._options.reconcileSnapshotThreshold, totalFetch, subscriptionRows, history);
    if (decision.handOver && handOver) {
      // The whole subscription waits for the snapshot of this run (the server's hand-over path, ADR-0083).
      progress?.(G9EReconcileStep.HandedOver, totalFetch, subscriptionRows, null, 1);
      const marked = await (this._store.markForSnapshot as NonNullable<typeof this._store.markForSnapshot>)(subscription.key, tables, ct);
      this._log(
        'information',
        20036,
        `Reconciling ${subscription.key} would fetch ${totalFetch} of its ${subscriptionRows} rows: a repair predicted at ${Math.round(decision.repairMs)} ms against ` +
          `${Math.round(decision.downloadMs)} ms to download it; handed over to the snapshot pull of this run, ${marked} held rows wait for it to confirm them`,
      );
      await this._store.updateSubscription(subscription.key, { clearCursor: true, state: G9ESubscriptionState.Active, clearError: true, reconciled: true }, ct);
      return report;
    }

    const repairStarted = Date.now();
    let repairedRows = 0;
    for (let tableIndex = 0; tableIndex < plans.length; tableIndex++) {
      const plan = plans[tableIndex] as TablePlan;
      const { table, work, ordered, fetchCount, localByKey } = plan;
      const tableStart = 0.25 + (0.75 * tableIndex) / plans.length;
      const tableSpan = 0.75 / plans.length;
      const tableTiming = plan.timing;

      // A store that cannot be handed over (or an ephemeral subscription): memberships and move-outs here, the rows to a snapshot by
      // clearing the cursor (the pre-1.5.25 path).
      if (decision.handOver && fetchCount > 0) {
        const adopt: string[] = [];
        const moveOut: string[] = [];
        for (const bucket of ordered) {
          const w = work.get(bucket) as BucketWork;
          for (const k of w.adopt) adopt.push(k);
          for (const k of w.moveOut) moveOut.push(k);
        }
        report.merge(await this._store.applyReconcile(subscription.key, table, [], adopt, moveOut, definition.moveOutPolicy, ct));
        handedToSnapshot = true;
        this._log(
          'information',
          20024,
          `Reconciling ${subscription.key} / ${table.name} would fetch ${fetchCount} rows (threshold ${this._options.reconcileSnapshotThreshold}): released what left, and leaving the rows to a staged snapshot pull`,
        );
        continue;
      }

      // Fetched and applied in groups (ADR-0066) of whole buckets (ADR-0083). Memberships and move-outs fetch nothing and are set
      // statements: they ride with the fetched rows up to RECONCILE_MARK_ROWS, not groupRows (1.5.28, ADR-0086) - a reconciliation's keys
      // are spread over every page of the table and g9_rows, so each committed group rewrites most of the database, and 30,000 move-outs
      // in two groups spent 2.7 s committing on Node.
      const groupRows = Math.max(fetchPerRequest, this._options.reconcileApplyRows);
      const counts = { fetched: 0, applied: 0 };
      const fraction = (done: number): number => tableStart + tableSpan * (fetchCount === 0 ? 1 : Math.min(1, done / (2 * fetchCount)));
      progress?.(G9EReconcileStep.Fetching, 0, fetchCount, table.name, tableStart);
      let pending: BucketWork = { fetch: [], adopt: [], moveOut: [] };
      // Rows fetched and not yet applied. A group closes at a bucket boundary by the bytes a row of this table has cost so far; when
      // that guess is wrong (or one bucket alone is larger) the rows are committed inside the group at the limit (ADR-0102).
      const maxBytes = this._options.reconcileApplyBytes > 0 ? this._options.reconcileApplyBytes : Number.MAX_SAFE_INTEGER;
      const sink: RowSink = { frames: [], keys: [], bytes: 0, maxRows: Number.MAX_SAFE_INTEGER, maxBytes };
      let tableRows = 0;
      let tableBytes = 0;
      const applySink = async (adopt: string[], moveOut: string[], total: number): Promise<void> => {
        const started = Date.now();
        const from = counts.applied;
        // Rows applied inside the one transaction (1.5.33, ADR-0091): a large commit does not hold the bar still.
        const inGroup = (rows: number): void => {
          const done = from + Math.min(rows, total);
          progress?.(G9EReconcileStep.Applying, done, fetchCount, table.name, fraction(counts.fetched + done));
        };
        tableRows += sink.keys.length;
        tableBytes += sink.bytes;
        const frames = sink.frames;
        sink.frames = [];
        sink.keys = [];
        sink.bytes = 0;
        progress?.(G9EReconcileStep.Applying, from, fetchCount, table.name, fraction(counts.fetched + from));
        report.merge(await this._store.applyReconcile(subscription.key, table, frames, adopt, moveOut, definition.moveOutPolicy, ct, inGroup));
        counts.applied += total;
        tableTiming.applyMs += Date.now() - started;
      };
      const repair = async (group: BucketWork): Promise<void> => {
        const started = Date.now();
        const applyBefore = tableTiming.applyMs;
        const returned = new Set<string>();
        const appliedBefore = counts.applied;
        for (const keys of chunked(group.fetch, fetchPerRequest)) {
          const before = returned.size;
          const received = (rows: number): void => {
            const arrived = counts.fetched + before + rows;
            progress?.(G9EReconcileStep.Fetching, arrived, fetchCount, table.name, fraction(arrived + counts.applied));
          };
          for (const key of await this._streamRows(subscription, table, keys, sink, () => applySink([], [], sink.keys.length), received, ct)) returned.add(key);
        }
        // A key listed but not returned left the subscription between listing and fetch.
        const moveOut = group.fetch.filter((k) => !returned.has(k) && (localByKey.get(k)?.member ?? false));
        for (const key of group.moveOut) moveOut.push(key);
        counts.fetched += group.fetch.length;
        tableTiming.fetchMs += Date.now() - started - (tableTiming.applyMs - applyBefore);
        await applySink(group.adopt, moveOut, group.fetch.length - (counts.applied - appliedBefore));
        progress?.(G9EReconcileStep.Applying, counts.applied, fetchCount, table.name, fraction(counts.fetched + counts.applied));
      };
      for (const bucket of ordered) {
        const w = work.get(bucket) as BucketWork;
        for (const k of w.fetch) pending.fetch.push(k);
        for (const k of w.adopt) pending.adopt.push(k);
        for (const k of w.moveOut) pending.moveOut.push(k);
        const bytes = tableRows > 0 ? (pending.fetch.length * tableBytes) / tableRows : 0;
        if (pending.fetch.length < groupRows && bytes < maxBytes && pending.adopt.length + pending.moveOut.length < RECONCILE_MARK_ROWS) continue;
        await repair(pending);
        pending = { fetch: [], adopt: [], moveOut: [] };
      }
      if (pending.fetch.length + pending.adopt.length + pending.moveOut.length > 0) await repair(pending);
      repairedRows += fetchCount;
      this._log(
        'information',
        20020,
        `Reconciled ${subscription.key} / ${table.name}: ${plan.mismatch.buckets.length} buckets differed, fetched ${fetchCount}, adopted ${plan.adoptCount}, moved out ${plan.moveOutCount}; ` +
          `local read ${tableTiming.localMs} ms (${plan.localRows} rows), compare ${tableTiming.compareMs} ms, fetch ${tableTiming.fetchMs} ms, apply ${tableTiming.applyMs} ms`,
      );
      timing.fetchMs += tableTiming.fetchMs;
      timing.applyMs += tableTiming.applyMs;
      lap();
    }
    // What a repaired row costs on this device (ADR-0091): fetch + apply, learned like the other phases.
    if (repairedRows >= RECONCILE_COST_SAMPLE_ROWS) {
      await this._store.recordPhaseStatistics({ [STAT_RECONCILE_FETCH_PER_K_ROW]: (Date.now() - repairStarted) / (repairedRows / 1000) });
    }

    this._log(
      'information',
      20020,
      `Reconciled ${subscription.key} (${reason}) in steps: digest ${timing.digestMs} ms, listing ${timing.listingMs} ms (${listed} keys), local read ${timing.localMs} ms ` +
        `(${timing.localRows} rows), compare ${timing.compareMs} ms, fetch ${timing.fetchMs} ms, apply ${timing.applyMs} ms` +
        serverPart(summary, tables.length, timing.listingMs),
    );
    await this._store.updateSubscription(
      subscription.key,
      handedToSnapshot
        ? // No cursor: the plan step of this run sees an initial pull and stages a snapshot.
          { clearCursor: true, state: G9ESubscriptionState.Active, clearError: true, reconciled: true }
        : {
            cursor: summary.cursor,
            definitionHash: summary.definitionHash,
            authHash: summary.authHash,
            state: G9ESubscriptionState.Active,
            clearError: true,
            reconciled: true,
          },
      ct,
    );
    return report;
  }
}

// ---------------------------------------------------------------- helpers

/** A reconciliation's step report: the step, its counts (done / total, 0 = unknown), the table, and 0..1 of the subscription (ADR-0083). */
type ReconcileProgress = (step: G9EReconcileStep, done: number, total: number, table: string | null, fraction: number) => void;

/** One bucket's repair work (ADR-0083). */
/** One mismatched table of a reconciliation, compared and waiting for the repair-or-download decision (ADR-0091). */
interface TablePlan {
  mismatch: G9DtTableBuckets;
  table: G9DtNegotiatedTable;
  localByKey: Map<string, G9LocalRowEntry>;
  localRows: number;
  work: Map<number, BucketWork>;
  ordered: number[];
  fetchCount: number;
  adoptCount: number;
  moveOutCount: number;
  timing: { localMs: number; compareMs: number; fetchMs: number; applyMs: number };
}

/** Rows downloaded and not yet applied, with the limit at which they are (ADR-0102). */
interface RowSink {
  frames: Uint8Array[];
  keys: string[];
  bytes: number;
  maxRows: number;
  maxBytes: number;
}

interface BucketWork {
  fetch: string[];
  adopt: string[];
  moveOut: string[];
}

/** A refusal that a row pushed LATER may cure (ADR-0080; .NET MayBeCuredByLaterRows): outside every scope, or a missing parent. */
function mayBeCuredByLaterRows(rejection: G9DtRowRejection): boolean {
  return (
    rejection.code === G9SyncErrorCodes.RejectLeavesScope ||
    rejection.code === G9SyncErrorCodes.RejectOutsideScope ||
    rejection.sqlState === '23503'
  );
}

function remove<T>(list: T[], item: T): void {
  const index = list.indexOf(item);
  if (index >= 0) list.splice(index, 1);
}

function messageOf(error: unknown): string {
  return error instanceof Error ? error.message : String(error);
}

function historyOf(history: { [key: string]: number }, key: string, fallback: number): number {
  const value = history[key];
  return value !== undefined && value > 0 ? value : fallback;
}

/**
 * The server's part of a reconciliation's listing (1.5.31, ADR-0089): what it spent before its store started, on the digests and on the
 * listing, and the rest of the device's listing time - the network and the device. Nothing from a server older than 1.5.31.
 */
function serverPart(summary: G9DtReconcileSummary, tables: number, listingMs: number): string {
  const server = summary.startMs + summary.digestMs + summary.listingMs;
  if (server <= 0) return '';
  return (
    `; the server: start ${summary.startMs} ms, digests ${summary.digestMs} ms (${summary.cachedTables} of ${tables} tables from its digest cache), ` +
    `listing ${summary.listingMs} ms; network and waiting ${Math.max(0, listingMs - server)} ms`
  );
}

function isNamed(subscription: G9SyncSubscriptionRecord, names: readonly string[]): boolean {
  return names.indexOf(subscription.key) >= 0 || names.indexOf(subscription.name) >= 0;
}

/** Why a subscription must be compared before this run's pull, 'interval' when only the clock says so, or null (ADR-0102). */
function reconcileReason(
  subscription: G9SyncSubscriptionRecord,
  request: G9ResolvedSyncRequest,
  states: { [key: string]: G9DtSubscriptionState },
  definitions: { [name: string]: G9DtSubscriptionDefinition },
  nowMs: number,
  epochChanged: boolean,
): G9ReconcileReason | null {
  if (subscription.state === G9ESubscriptionState.NeedsReconcile) return 'needs-reconcile';
  const state = states[subscription.key];
  if (state && state.action === G9ESubscriptionAction.ResyncRequired) return epochChanged ? 'epoch' : 'resync';
  if (state && state.action === G9ESubscriptionAction.Reconcile) {
    // The server compares the authorisation too: it is named only when the definition is the same.
    return state.definitionHash && state.definitionHash === subscription.definitionHash ? 'auth' : 'definition';
  }
  if (subscription.cursor === null) return null;
  if (request.forceReconcile) return 'forced';
  const definition = definitions[subscription.name];
  return definition !== undefined &&
    definition.reconcileIntervalMinutes > 0 &&
    (subscription.lastReconcileUtcMs ?? subscription.lastSuccessUtcMs ?? subscription.createdUtcMs) < nowMs - definition.reconcileIntervalMinutes * 60000
    ? 'interval'
    : null;
}

/**
 * Everything a staged pull's rows depend on (ADR-0046): the server's epoch, the exact set of subscriptions with their
 * definition and authorisation hashes, and the negotiated columns. The cursor is deliberately NOT part of it (ADR-0060).
 */
export function stageGeneration(
  hello: G9DtHelloResult,
  plannable: readonly G9SyncSubscriptionRecord[],
  states: { [key: string]: G9DtSubscriptionState },
  negotiated: readonly G9DtNegotiatedTable[],
): string {
  return toHex(sha256(utf8Encode(generationHead(hello, plannable, states) + generationTables(negotiated))));
}

/** Derived from one negotiated-tables array and kept while the engine holds that array (ADR-0100). */
interface NegotiatedFacts {
  negotiated: readonly G9DtNegotiatedTable[];
  planTables: { tableId: number; columns: string[] }[];
  generationText: string;
  /** The head `generation` was hashed with; null before the first. */
  generationHead: string | null;
  generation: string;
}

function generationHead(hello: G9DtHelloResult, plannable: readonly G9SyncSubscriptionRecord[], states: { [key: string]: G9DtSubscriptionState }): string {
  let text = guidToN(hello.epoch) + '\n';
  for (const subscription of plannable.slice().sort((a, b) => compareOrdinal(a.key, b.key))) {
    const state = states[subscription.key];
    text += subscription.key + '\u001F' + ((state ? state.definitionHash : null) ?? subscription.definitionHash ?? '') + '\u001F' + ((state ? state.authHash : null) ?? subscription.authHash ?? '') + '\n';
  }
  return text + '\n';
}

function generationTables(negotiated: readonly G9DtNegotiatedTable[]): string {
  let text = '';
  const tables = negotiated.map((t, i) => ({ t, i })).sort((a, b) => a.t.tableId - b.t.tableId || a.i - b.i);
  for (const { t } of tables) text += String(t.tableId) + '\u001F' + t.columns.map((c) => c.name).join(',') + '\n';
  return text;
}

/** The segment a resume point starts at (`seg:<sha256>:<index>`); 0 at the start of a file. */
function segmentOf(afterKey: string | null | undefined): number {
  return afterKey && afterKey.indexOf('seg:') === 0 ? Number(afterKey.slice(afterKey.lastIndexOf(':') + 1)) : 0;
}

function actionCode(action: number): string {
  switch (action) {
    case G9ESubscriptionAction.Unknown:
      return G9SyncErrorCodes.UnknownSubscription;
    case G9ESubscriptionAction.Forbidden:
      return G9SyncErrorCodes.SubscriptionForbidden;
    default:
      return G9SyncErrorCodes.InvalidParameters;
  }
}

function chunked<T>(items: readonly T[], size: number): T[][] {
  const out: T[][] = [];
  for (let i = 0; i < items.length; i += size) out.push(items.slice(i, i + size));
  return out;
}

async function* toChunks(batch: G9PushBatch): AsyncGenerator<G9DtSyncChunk> {
  let sequence = 0;
  for (const frame of batch.frames) yield { sequence: sequence++, payload: frame, rowCount: 0, isFinal: false };
}

/**
 * Puts back what an "unchanged" Hello answer left out (1.5.21; twin of .NET `RestoreUnchanged`), so the rest of a run reads a complete
 * answer either way. An answer that says unchanged for something this client never held is a server fault.
 */
function restoreUnchanged(
  hello: G9DtHelloResult,
  known: { tables: G9DtHelloResult['tables']; unknownTables: string[]; definitions: G9DtHelloResult['definitions'] } | null,
): void {
  if (hello.tablesUnchanged) {
    if (!known) throw new G9SyncException(G9SyncErrorCodes.ProtocolMismatch, "The server answered 'tables unchanged' to a client that holds none.");
    hello.tables = known.tables;
    hello.unknownTables = known.unknownTables;
  }
  if (hello.definitionsUnchanged) {
    if (!known) throw new G9SyncException(G9SyncErrorCodes.ProtocolMismatch, "The server answered 'definitions unchanged' to a client that holds none.");
    hello.definitions = known.definitions;
  }
}

/** The link's reason for a transient failure (1.5.27): a time limit, a connection that broke, or anything else. */
function linkReasonOf(exception: unknown): G9SyncLinkReason {
  if (isSyncException(exception)) {
    if (exception.timedOut) return 'timeout';
    if (exception.code === G9SyncErrorCodes.NetworkFailure) return 'connection-lost';
  }
  return 'no-answer';
}
