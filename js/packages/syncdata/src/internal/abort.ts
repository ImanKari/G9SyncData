// Cancellation (the CancellationToken twin) over AbortSignal. Lynx has AbortController on globalThis; a runtime without
// one gets a minimal stand-in with the same surface, so the library never depends on it existing.

type Listener = () => void;

interface MinimalSignal {
  readonly aborted: boolean;
  readonly reason: unknown;
  addEventListener(type: 'abort', listener: Listener, options?: { once?: boolean }): void;
  removeEventListener(type: 'abort', listener: Listener): void;
}

class FallbackSignal implements MinimalSignal {
  aborted = false;
  reason: unknown = undefined;
  onabort: ((this: unknown) => void) | null = null;
  private readonly _listeners: Listener[] = [];

  addEventListener(_type: 'abort', listener: Listener): void {
    this._listeners.push(listener);
  }

  removeEventListener(_type: 'abort', listener: Listener): void {
    const index = this._listeners.indexOf(listener);
    if (index >= 0) this._listeners.splice(index, 1);
  }

  /** @internal */
  fire(reason: unknown): void {
    if (this.aborted) return;
    this.aborted = true;
    this.reason = reason;
    const listeners = this._listeners.splice(0, this._listeners.length);
    for (const listener of listeners) {
      try {
        listener();
      } catch {
        // a listener must not stop the others
      }
    }
    if (this.onabort) {
      try {
        this.onabort.call(this);
      } catch {
        // ignore
      }
    }
  }
}

/** An AbortController (native when the runtime has one). */
export interface G9AbortController {
  readonly signal: AbortSignal;
  abort(reason?: unknown): void;
}

export function createAbortController(): G9AbortController {
  const Native = (globalThis as { AbortController?: new () => G9AbortController }).AbortController;
  if (typeof Native === 'function') return new Native();
  const signal = new FallbackSignal();
  return {
    signal: signal as unknown as AbortSignal,
    abort: (reason?: unknown) => signal.fire(reason === undefined ? cancellationError() : reason),
  };
}

/** Calls `callback` once when `signal` aborts (at once when it already has); returns the unsubscribe function. */
export function onAbort(signal: AbortSignal | null | undefined, callback: Listener): () => void {
  if (!signal) return noop;
  if (signal.aborted) {
    callback();
    return noop;
  }
  let done = false;
  const listener = (): void => {
    if (done) return;
    done = true;
    callback();
  };
  (signal as unknown as MinimalSignal).addEventListener('abort', listener);
  return () => {
    done = true;
    (signal as unknown as MinimalSignal).removeEventListener('abort', listener);
  };
}

function noop(): void {
  // nothing to undo
}

/** A controller that aborts when any of `signals` does (`CancellationTokenSource.CreateLinkedTokenSource`). */
export function linkSignals(...signals: (AbortSignal | null | undefined)[]): G9AbortController & { dispose(): void } {
  const controller = createAbortController();
  const unsubscribes: (() => void)[] = [];
  for (const signal of signals) {
    unsubscribes.push(onAbort(signal, () => controller.abort(signal ? signal.reason : undefined)));
  }
  return {
    signal: controller.signal,
    abort: (reason?: unknown) => controller.abort(reason),
    dispose: () => {
      for (const unsubscribe of unsubscribes) unsubscribe();
    },
  };
}

/** The error a cancelled operation rejects with (name `AbortError`, like DOM's). */
export function cancellationError(message = 'The operation was canceled.'): Error {
  const error = new Error(message);
  error.name = 'AbortError';
  return error;
}

export function throwIfAborted(signal: AbortSignal | null | undefined): void {
  if (signal && signal.aborted) throw cancellationError();
}

/** `Task.Delay(ms, token)`. */
export function delay(ms: number, signal?: AbortSignal | null): Promise<void> {
  return new Promise<void>((resolve, reject) => {
    if (signal && signal.aborted) {
      reject(cancellationError());
      return;
    }
    let unsubscribe: () => void = noop;
    const timer = setTimeout(() => {
      unsubscribe();
      resolve();
    }, Math.max(0, ms));
    unsubscribe = onAbort(signal, () => {
      clearTimeout(timer);
      reject(cancellationError());
    });
  });
}

/**
 * Calls `expired` after `ms` of time the process was AWAKE; returns the function that stops it. A phone that sleeps fires a timer late:
 * each step counts at most twice its own length, so an hour asleep costs a second, not the limit. 0 or less = never.
 */
export function awakeTimeout(ms: number, expired: () => void): () => void {
  if (!(ms > 0)) return noop;
  const step = Math.max(1, Math.min(1000, ms / 4));
  let left = ms;
  let timer: ReturnType<typeof setTimeout>;
  const next = (): void => {
    const wait = Math.min(step, left);
    const from = Date.now();
    timer = setTimeout(() => {
      left -= Math.min(Math.max(Date.now() - from, wait), 2 * step);
      if (left <= 0) expired();
      else next();
    }, wait);
  };
  next();
  return () => clearTimeout(timer);
}

/** Lets the event loop run (Lynx: keeps the background thread responsive during long applies). */
export function yieldToEventLoop(): Promise<void> {
  return new Promise<void>((resolve) => setTimeout(resolve, 0));
}

/**
 * A long loop over a table's rows gives the event loop a turn every {@link HASH_SLICE_MS}: hashing a large farm's every
 * row in one go (377,674 trees and their pots, placements, grafts on the reference app's largest farm) held the Lynx JS thread ~19 s —
 * no tap, no orb, the sync sheet opened that late (a field report from the reference app). The row work is unchanged; only its slicing is new.
 */
export const HASH_SLICE_MS = 8;

/** Returns a function that, every 256 calls, yields to the event loop when the current slice has run past its budget. */
export function createSlicer(budgetMs = HASH_SLICE_MS, now: () => number = Date.now): () => Promise<void> | null {
  let count = 0;
  let started = now();
  return () => {
    if ((++count & 255) !== 0 || now() - started < budgetMs) return null;
    return yieldToEventLoop().then(() => {
      started = now();
    });
  };
}
