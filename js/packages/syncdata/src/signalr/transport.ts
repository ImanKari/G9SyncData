// Twin of G9SyncData.Client.SignalR/G9CSignalRSyncTransport.cs: the sync transport over the G9SignalRSuperNetCore client
// (its jittered reconnect policy and connection states), every failure surfacing as a G9SyncException with the server's
// stable code. Lynx hosts build the client with the native WebSocket of @g9tm/signalr-supernetcore-lynx
// (`createLynxSyncTransport` in @g9tm/syncdata-lynx does).
import { G9Client, G9ReconnectPolicy, type G9ClientOptions, type G9ReconnectPolicyOptions } from '@g9tm/signalr-supernetcore-client';
import { HubConnectionState, Subject, type IHubProtocol, type IRetryPolicy, type IStreamResult, type ISubscription } from '@microsoft/signalr';
import { G9SyncErrorCodes, G9SyncException, isSyncException } from '../abstractions/errors.js';
import { awakeTimeout, createAbortController, onAbort } from '../internal/abort.js';
import type { G9SyncTransport } from '../client/transport.js';
import type {
  G9DtChangesAvailable,
  G9DtFetchRowsRequest,
  G9DtHelloRequest,
  G9DtHelloResult,
  G9DtPullContinuation,
  G9DtPullPlan,
  G9DtPullRequest,
  G9DtPushRequest,
  G9DtPushResult,
  G9DtReconcileRequest,
  G9DtSyncChunk,
} from '../protocol/dtos.js';
import { G9SyncHubErrors, G9SyncProtocol } from '../protocol/protocol.js';
import {
  fromMessagePackNames,
  G9WireEncoded,
  readChangesAvailable,
  readHelloResult,
  readPullPlan,
  readPushResult,
  readSyncChunk,
  toMessagePackNames,
  type G9WireFormat,
} from '../protocol/wire.js';
import { createSyncMessagePackProtocol, G9SyncJsonHubProtocol } from './protocols.js';

/** The SignalR hub protocol a client speaks (`G9ESyncHubProtocol`). The server accepts both. */
export const G9ESyncHubProtocol = {
  /** Text frames; payloads base64-encoded (+33%). Readable in traces. */
  Json: 0,
  /** Binary frames: payloads as raw bytes. The default. */
  MessagePack: 1,
} as const;
export type G9ESyncHubProtocol = (typeof G9ESyncHubProtocol)[keyof typeof G9ESyncHubProtocol];

/** Options of {@link G9SignalRSyncTransport} (`G9CSignalRSyncTransportOptions`). Durations are milliseconds. */
export interface G9SignalRSyncTransportOptions {
  /** Absolute hub URL, e.g. `https://sync.example.com/g9sync`. */
  url: string;
  /** Hub protocol; MessagePack by default. */
  protocol?: G9ESyncHubProtocol;
  /** Supplies the bearer token for every (re)connect. */
  accessTokenFactory?: () => string | Promise<string>;
  /**
   * Headers of the host's own, sent with every connect and reconnect (1.9.0); a server's connect gate reads them in
   * `G9CSyncCaller.Items`. They reach the server from Lynx on Android and iOS (the native WebSocket sends them with its upgrade request)
   * and from Node; a browser cannot put a header on a WebSocket: use {@link query} there. Not for the token (`accessTokenFactory`).
   */
  headers?: { [name: string]: string };
  /**
   * Query values of the host's own, on the hub's URL at every connect and reconnect (1.9.0); a gate reads them in the same `Items`, where
   * a header of the same name wins. URLs end up in access logs: nothing secret.
   */
  query?: { [name: string]: string };
  /** SignalR stateful reconnect (ADR-0069); off by default, the server must allow it too. */
  statefulReconnect?: boolean;
  /** How long a caller waits for the connection, token refresh to handshake, in awake time; then a retryable network failure. Default 20000; 0 = no limit. */
  connectTimeoutMs?: number;
  serverTimeoutMs?: number;
  keepAliveIntervalMs?: number;
  /**
   * How long a Hello waits for its answer before it is a retryable G9S-NET-FAILURE (ADR-0074). Default 60000; 0 = no limit.
   * A live connection does not guarantee an answer: pings keep it up while the call's message was lost on the way.
   */
  callTimeoutMs?: number;
  /**
   * How long a PlanPull waits for its plan. Default 300000 (5 minutes); 0 = no limit (ADR-0074, amended in 1.5.1): a site's first
   * plan builds key sets and plans a snapshot file - 16 s for a 450,000-row farm on a desktop, several times that on a busy server.
   */
  planTimeoutMs?: number;
  /** How long a push may take from its first chunk to its result; a safety net, not a pace. Default 600000; 0 = no limit. */
  pushTimeoutMs?: number;
  /**
   * How long a server stream (Pull, Reconcile, FetchRows) may go without a chunk before it is a retryable G9S-NET-FAILURE; the
   * engine resumes from its last continuation. Default 120000 (a snapshot file may still be building); 0 = no limit (ADR-0074).
   */
  streamIdleTimeoutMs?: number;
  /**
   * Everything else the G9 client takes (transport, headers, WebSocket constructor, skipNegotiation, reconnect policy, log
   * level…) — the twin of ConfigureHttpConnection/ConfigureBuilder. `url`, `protocol` and the timeouts above win.
   */
  client?: Partial<G9ClientOptions>;
  /** Builds the client (tests, hosts with their own wiring); `new G9Client(options)` by default. */
  createClient?: (options: G9ClientOptions) => G9Client;
}

/** The URL with the host's query values behind its own (no `URL` on Lynx). */
function withQuery(url: string, query: { [name: string]: string } | undefined): string {
  const pairs = Object.keys(query ?? {}).map((name) => encodeURIComponent(name) + '=' + encodeURIComponent(String((query as { [name: string]: string })[name])));
  return pairs.length === 0 ? url : url + (url.indexOf('?') < 0 ? '?' : '&') + pairs.join('&');
}

/** The SignalR implementation of {@link G9SyncTransport}. */
export class G9SignalRSyncTransport implements G9SyncTransport {
  readonly client: G9Client;
  readonly format: G9WireFormat;
  private readonly _options: G9SignalRSyncTransportOptions;
  private readonly _handlers: ((changes: G9DtChangesAvailable) => void)[] = [];
  /** The connect in progress, and how many callers' limits still run on it. */
  private _attempt: { clocks: number; done: Promise<void>; end: () => void } | null = null;
  private _lastHello: G9DtHelloRequest | null = null;
  /** The model this connection already sent in full, and the server's id for it (1.5.21, twin of .NET `_modelOnConnection`). */
  private _modelOnConnection: { connectionId: string | null; tables: G9DtHelloRequest['tables']; modelHash: string } | null = null;

  private readonly _encodedTables = new WeakMap<object, G9WireEncoded>();

  constructor(options: G9SignalRSyncTransportOptions) {
    if (!options || typeof options.url !== 'string' || options.url.trim() === '') throw new TypeError('A hub URL is required.');
    this._options = options;
    const json = options.protocol === G9ESyncHubProtocol.Json;
    this.format = json ? 'json' : 'messagepack';
    const protocol: IHubProtocol = json ? new G9SyncJsonHubProtocol() : createSyncMessagePackProtocol();
    const clientOptions: G9ClientOptions = {
      ...(options.client ?? {}),
      url: withQuery(options.url, options.query),
      protocol,
      statefulReconnect: options.statefulReconnect ?? false,
      serverTimeoutMs: options.serverTimeoutMs ?? 30000,
      keepAliveIntervalMs: options.keepAliveIntervalMs ?? 10000,
    };
    if (options.headers) clientOptions.headers = { ...options.headers, ...(options.client?.headers ?? {}) };
    clientOptions.reconnectPolicy = stopOnRefusal(options.client?.reconnectPolicy);
    if (options.accessTokenFactory) clientOptions.accessTokenFactory = options.accessTokenFactory;
    this.client = options.createClient ? options.createClient(clientOptions) : new G9Client(clientOptions);
    this.client.on(G9SyncProtocol.Listeners.OnChangesAvailable, (payload: unknown) => this._onChanges(payload));
    // Twin of .NET OnReconnectedAsync (S-2, LES-0087): a connection that reconnected by itself is a new connection id in no table group.
    const connection = this.client.connection as { onreconnected?: (callback: (connectionId?: string) => void) => void };
    if (typeof connection.onreconnected === 'function') connection.onreconnected(() => this._rejoin());
  }

  get isConnected(): boolean {
    return this.client.connection.state === HubConnectionState.Connected;
  }

  onChangesAvailable(handler: (changes: G9DtChangesAvailable) => void): () => void {
    this._handlers.push(handler);
    return () => {
      const index = this._handlers.indexOf(handler);
      if (index >= 0) this._handlers.splice(index, 1);
    };
  }

  /**
   * Connects, or joins the connect in progress. Every caller has its own limit of `connectTimeoutMs` of awake time (1.6.0, ADR-0105): a run
   * that joins an app's early connect does not inherit what is left of its clock, and a phone's sleep is not counted. A caller that is
   * cancelled leaves the attempt to the others and to the rest of its own limit; the attempt ends with the last limit.
   */
  connect(signal?: AbortSignal): Promise<void> {
    if (this.isConnected) return Promise.resolve();
    const attempt = this._attempt ?? (this._attempt = this._startAttempt());
    return new Promise<void>((resolve, reject) => {
      let unsubscribe: () => void = () => undefined;
      attempt.clocks++;
      const stopClock = awakeTimeout(this._options.connectTimeoutMs ?? 20000, () => {
        attempt.clocks--;
        unsubscribe();
        reject(new G9SyncException(G9SyncErrorCodes.NetworkFailure, `The sync connection to ${this._options.url} did not open in time.`, { retryable: true, timedOut: true }));
        if (attempt.clocks === 0) attempt.end();
      });
      unsubscribe = onAbort(signal, () => reject(new G9SyncException(G9SyncErrorCodes.Canceled, 'The connect was canceled.')));
      attempt.done.then(
        () => {
          stopClock();
          unsubscribe();
          resolve();
        },
        (error) => {
          stopClock();
          unsubscribe();
          reject(error);
        },
      );
    });
  }

  private _startAttempt(): { clocks: number; done: Promise<void>; end: () => void } {
    const controller = createAbortController();
    const clear = (): void => {
      if (this._attempt === attempt) this._attempt = null;
    };
    const attempt = {
      clocks: 0,
      done: this._connectCore(controller.signal).finally(clear),
      end: (): void => {
        clear(); // the next caller starts afresh
        controller.abort();
      },
    };
    return attempt;
  }

  private async _connectCore(signal: AbortSignal): Promise<void> {
    try {
      await this.client.start(signal);
    } catch (error) {
      throw mapError(error, false) ?? new G9SyncException(G9SyncErrorCodes.NetworkFailure, messageOf(error), { retryable: true, cause: error });
    }
    if (!this.isConnected) {
      throw new G9SyncException(G9SyncErrorCodes.NetworkFailure, `The sync connection is ${String(this.client.connection.state)}.`, { retryable: true });
    }
  }

  /**
   * The model once per connection (1.5.21, TR-0069; twin of .NET `HelloAsync`): the first Hello of a connection sends the whole model, a
   * later one on the same connection with the same tables (the engine keeps one array) only the server's id for it. A server that lost it
   * answers `modelRequired` and the full Hello goes at once. A new connection — a reconnect included — always starts with the full model.
   */
  async hello(request: G9DtHelloRequest, signal?: AbortSignal): Promise<G9DtHelloResult> {
    const known = this._modelOnConnection;
    const sent: G9DtHelloRequest =
      known && known.connectionId === this._connectionId() && known.tables === request.tables && request.tables.length > 0
        ? { ...request, tables: [], modelHash: known.modelHash }
        : request;
    let result = await this._invoke(G9SyncProtocol.Methods.Hello, [this._wireWithTables(sent)], readHelloResult, this._callTimeoutMs(), signal);
    if (result.modelRequired && sent !== request) {
      this._modelOnConnection = null;
      result = await this._invoke(G9SyncProtocol.Methods.Hello, [this._wireWithTables(request)], readHelloResult, this._callTimeoutMs(), signal);
    }
    if (!result.error) {
      this._lastHello = request;
      this._rememberModel(request, result);
    }
    return result;
  }

  private _rememberModel(full: G9DtHelloRequest, result: G9DtHelloResult): void {
    if (result.modelHash && full.tables.length > 0) this._modelOnConnection = { connectionId: this._connectionId(), tables: full.tables, modelHash: result.modelHash };
  }

  private _connectionId(): string | null {
    const id = (this.client.connection as { connectionId?: string | null }).connectionId;
    return typeof id === 'string' ? id : null;
  }

  /**
   * After an automatic reconnect the last accepted Hello is sent again, so the new connection joins the table groups pokes go to
   * (S-2, LES-0087). Fire and forget, bounded by the call timeout; the answer is not used and a failure only delays a hint.
   */
  private _rejoin(): void {
    const hello = this._lastHello;
    if (!hello) return;
    // The full Hello (a new connection never holds the model): its answer names the model for the next Hello on it.
    this._invoke(G9SyncProtocol.Methods.Hello, [this._wireWithTables(hello)], readHelloResult, this._callTimeoutMs())
      .then((result) => {
        if (!result.error) this._rememberModel(hello, result);
      })
      .catch(() => undefined);
  }

  push(request: G9DtPushRequest, chunks: AsyncIterable<G9DtSyncChunk>, signal?: AbortSignal): Promise<G9DtPushResult> {
    const subject = new Subject<unknown>();
    const result = this._invoke(G9SyncProtocol.Methods.Push, [this._wire(request), subject], readPushResult, this._options.pushTimeoutMs ?? 600000, signal);
    void (async () => {
      try {
        for await (const chunk of chunks) subject.next(this._wire(chunk));
        subject.complete();
      } catch (error) {
        subject.error(error);
      }
    })();
    return result;
  }

  planPull(request: G9DtPullRequest, signal?: AbortSignal): Promise<G9DtPullPlan> {
    return this._invoke(G9SyncProtocol.Methods.PlanPull, [this._wireWithTables(request)], readPullPlan, this._options.planTimeoutMs ?? 300000, signal);
  }

  pull(token: string, continuation: G9DtPullContinuation | null, signal?: AbortSignal): AsyncIterable<G9DtSyncChunk> {
    return this._stream(G9SyncProtocol.Methods.Pull, [token, continuation === null ? null : this._wire(continuation)], signal);
  }

  reconcile(request: G9DtReconcileRequest, signal?: AbortSignal): AsyncIterable<G9DtSyncChunk> {
    return this._stream(G9SyncProtocol.Methods.Reconcile, [this._wire(request)], signal);
  }

  fetchRows(request: G9DtFetchRowsRequest, signal?: AbortSignal): AsyncIterable<G9DtSyncChunk> {
    return this._stream(G9SyncProtocol.Methods.FetchRows, [this._wire(request)], signal);
  }

  async dispose(): Promise<void> {
    this._handlers.length = 0;
    await this.client.stop();
  }

  // ================================================================ plumbing

  private _wire(value: unknown): unknown {
    return this.format === 'messagepack' ? toMessagePackNames(value) : value;
  }

  /**
   * {@link _wire} for a request whose `tables` is one array on every run (the engine keeps it, as `hello` already relies on):
   * named and encoded once, then its bytes are reused (ADR-0100). Another array is another entry.
   */
  private _wireWithTables(request: { tables: readonly object[] }): unknown {
    if (this.format !== 'messagepack' || request.tables.length === 0) return this._wire(request);
    let tables = this._encodedTables.get(request.tables);
    if (!tables) {
      tables = new G9WireEncoded(toMessagePackNames(request.tables));
      this._encodedTables.set(request.tables, tables);
    }
    return toMessagePackNames({ ...request, tables });
  }

  private _read(value: unknown): unknown {
    return this.format === 'messagepack' ? fromMessagePackNames(value) : value;
  }

  private _callTimeoutMs(): number {
    return this._options.callTimeoutMs ?? 60000;
  }

  private async _invoke<T>(method: string, args: unknown[], read: (value: unknown) => T, timeoutMs: number, signal?: AbortSignal): Promise<T> {
    if (signal && signal.aborted) throw new G9SyncException(G9SyncErrorCodes.Canceled, 'The call was canceled.');
    let unsubscribe: () => void = () => undefined;
    let timer: ReturnType<typeof setTimeout> | null = null;
    let timedOut = false;
    try {
      const call = this.client.connection.invoke(method, ...args);
      const raw =
        signal || timeoutMs > 0
          ? await new Promise<unknown>((resolve, reject) => {
              if (signal) unsubscribe = onAbort(signal, () => reject(new G9SyncException(G9SyncErrorCodes.Canceled, 'The call was canceled.')));
              if (timeoutMs > 0) {
                timer = setTimeout(() => {
                  timedOut = true;
                  reject(
                    new G9SyncException(G9SyncErrorCodes.NetworkFailure, `The sync server did not answer ${method} within ${Math.round(timeoutMs / 1000)} s.`, {
                      retryable: true,
                      timedOut: true,
                    }),
                  );
                }, timeoutMs);
              }
              call.then(resolve, reject);
            })
          : await call;
      return read(this._read(raw));
    } catch (error) {
      // ADR-0074: the answer did not come in time. The connection is not trusted any more (the server runs one invocation per
      // connection at a time, and whatever lost this answer may lose the next): drop it, so the retry runs on a fresh one.
      if (timedOut) await this._dropConnection();
      throw mapError(error, signal ? signal.aborted : false) ?? error;
    } finally {
      if (timer !== null) clearTimeout(timer);
      unsubscribe();
    }
  }

  /** Ends the connection after a call or stream ran out of time (ADR-0074); the next call connects afresh. Never throws. */
  private async _dropConnection(): Promise<void> {
    try {
      await this.client.connection.stop();
    } catch {
      // Stopping a connection that is already gone may throw; the next call connects afresh either way.
    }
  }

  private _stream(method: string, args: unknown[], signal?: AbortSignal): AsyncIterable<G9DtSyncChunk> {
    // eslint-disable-next-line @typescript-eslint/no-this-alias
    const self = this;
    return {
      [Symbol.asyncIterator](): AsyncIterator<G9DtSyncChunk> {
        const queue: G9DtSyncChunk[] = [];
        let done = false;
        let failure: unknown = null;
        let wake: (() => void) | null = null;
        let subscription: ISubscription<unknown> | null = null;
        // The final chunk is here: the server is completing the stream. A cancel now helps nobody, and one that meets the completion makes
        // the server's SignalR close the whole connection (LES-0114), so from here the completion is left to arrive by itself.
        let ended = false;
        const notify = (): void => {
          const w = wake;
          wake = null;
          if (w) w();
        };
        let unsubscribeAbort: () => void = () => undefined;
        // ADR-0074: the idle limit runs only while the iterator waits for the next chunk, never while the caller processes one.
        const idleMs = self._options.streamIdleTimeoutMs ?? 120000;
        let idleTimer: ReturnType<typeof setTimeout> | null = null;
        let idleExpired = false;
        const stopIdle = (): void => {
          if (idleTimer !== null) clearTimeout(idleTimer);
          idleTimer = null;
        };
        const armIdle = (): void => {
          stopIdle();
          if (idleMs <= 0 || done) return;
          idleTimer = setTimeout(() => {
            idleTimer = null;
            if (done) return;
            idleExpired = true;
            failure = new G9SyncException(G9SyncErrorCodes.NetworkFailure, `The sync server sent nothing on ${method} for ${Math.round(idleMs / 1000)} s.`, {
              retryable: true,
              timedOut: true,
            });
            done = true;
            subscription?.dispose();
            notify();
          }, idleMs);
        };
        const start = (): void => {
          if (subscription || done) return;
          let stream: IStreamResult<unknown>;
          try {
            stream = self.client.connection.stream(method, ...args);
          } catch (error) {
            failure = error;
            done = true;
            return;
          }
          subscription = stream.subscribe({
            next: (item) => {
              const chunk = readSyncChunk(self._read(item));
              if (chunk.isFinal) ended = true;
              queue.push(chunk);
              notify();
            },
            error: (error) => {
              failure = error;
              done = true;
              notify();
            },
            complete: () => {
              done = true;
              notify();
            },
          });
          unsubscribeAbort = onAbort(signal, () => {
            failure = new G9SyncException(G9SyncErrorCodes.Canceled, 'The stream was canceled.');
            done = true;
            if (!ended) subscription?.dispose();
            notify();
          });
        };
        const finish = (): void => {
          stopIdle();
          unsubscribeAbort();
          if (subscription && !done && !ended) subscription.dispose();
          done = true;
        };
        return {
          async next(): Promise<IteratorResult<G9DtSyncChunk>> {
            start();
            for (;;) {
              const item = queue.shift();
              if (item) {
                stopIdle();
                return { value: item, done: false };
              }
              if (done) {
                stopIdle();
                unsubscribeAbort();
                if (idleExpired) await self._dropConnection();
                if (failure !== null) throw mapError(failure, signal ? signal.aborted : false) ?? failure;
                return { value: undefined as unknown as G9DtSyncChunk, done: true };
              }
              if (idleTimer === null) armIdle();
              await new Promise<void>((resolve) => {
                wake = resolve;
              });
            }
          },
          async return(): Promise<IteratorResult<G9DtSyncChunk>> {
            finish();
            return { value: undefined as unknown as G9DtSyncChunk, done: true };
          },
        };
      },
    };
  }

  private _onChanges(payload: unknown): void {
    const changes = readChangesAvailable(this._read(payload));
    for (const handler of this._handlers.slice()) {
      try {
        handler(changes);
      } catch {
        // A ChangesAvailable handler threw (logged by the .NET transport); it must not break the connection.
      }
    }
  }
}

function messageOf(error: unknown): string {
  return error instanceof Error ? error.message : String(error);
}

/**
 * Whether the server refused the credentials (401 or 403). SignalR puts the status of a refused negotiate only into the TEXT of a
 * `FailedToNegotiateWithServerError` (LES-0116).
 */
function isRefusal(error: unknown): boolean {
  const status = (error as { statusCode?: unknown } | null | undefined)?.statusCode;
  if (status === 401 || status === 403) return true;
  const message = messageOf(error);
  return message.indexOf('Failed to complete negotiation with the server') >= 0 && /status code\b[^']*'40[13]'/i.test(message);
}

/**
 * The client's own connect and reconnect loops give up on a refusal: the same token is refused again, and every caller waiting on the loop
 * would see a connection that "did not open in time" instead of the reason. The next connect asks the token factory afresh.
 */
function stopOnRefusal(policy: G9ClientOptions['reconnectPolicy']): IRetryPolicy {
  const inner: IRetryPolicy =
    policy && typeof (policy as IRetryPolicy).nextRetryDelayInMilliseconds === 'function' ? (policy as IRetryPolicy) : new G9ReconnectPolicy(policy as G9ReconnectPolicyOptions | undefined);
  return { nextRetryDelayInMilliseconds: (context) => (isRefusal(context.retryReason) ? null : inner.nextRetryDelayInMilliseconds(context)) };
}

/**
 * The sync exception for a transport failure (`Map`): the server's `[G9S|code|retryable]` marker wins; any other hub
 * error is a retryable server error; 401/403 is Unauthorized; the rest is a retryable network failure. Null leaves the
 * error as it is (an already mapped one).
 */
export function mapError(error: unknown, canceled: boolean): G9SyncException | null {
  if (isSyncException(error)) return null;
  if (canceled) return new G9SyncException(G9SyncErrorCodes.Canceled, 'The call was canceled.', { cause: error });
  const message = messageOf(error);
  const marked = G9SyncHubErrors.tryParse(message);
  if (marked) return marked;
  if (isRefusal(error)) return new G9SyncException(G9SyncErrorCodes.Unauthorized, 'The sync server refused the credentials.', { cause: error });
  if (error instanceof Error && error.name === 'AbortError') return new G9SyncException(G9SyncErrorCodes.Canceled, message, { cause: error });
  // A completion error from the hub: SignalR words it "An unexpected error occurred invoking '…' on the server."
  if (/on the server|HubException/i.test(message)) return new G9SyncException(G9SyncErrorCodes.ServerError, message, { retryable: true, cause: error });
  return new G9SyncException(G9SyncErrorCodes.NetworkFailure, message, { retryable: true, cause: error });
}
