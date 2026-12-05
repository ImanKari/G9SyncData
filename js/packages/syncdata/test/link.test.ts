/// <reference types="node" />
import { mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { afterEach, describe, expect, it } from 'vitest';
import { G9ESyncColumnType, G9ESyncDirection } from '../src/abstractions/enums.js';
import { G9SyncErrorCodes } from '../src/abstractions/errors.js';
import { G9SyncParameters } from '../src/abstractions/parameters.js';
import { G9SyncEngine } from '../src/client/engine.js';
import { G9SyncClientModelBuilder } from '../src/client/model.js';
import { G9ESyncPhase, G9SyncProgressTracker, type G9DtSyncLink, type G9DtSyncProgress } from '../src/client/progress.js';
import { G9ESyncOutcome, type G9SyncEngineOptions } from '../src/client/runs.js';
import type { G9SyncTransport } from '../src/client/transport.js';
import { nodeSqliteDriver } from '../src/node/index.js';
import { G9ESubscriptionAction, type G9DtHelloResult, type G9DtPullPlan, type G9DtPushResult, type G9DtSyncChunk } from '../src/protocol/dtos.js';
import { G9SqliteSyncStore } from '../src/sqlite/store.js';
import { G9ETransportOperation, G9FaultInjectingTransport } from '../src/testing/index.js';

// 1.5.27: the progress says how the link to the server is doing - slow, retrying (with the reason, the attempt and the backoff
// counting down), ok again - and a run that failed on a time limit says so in `timedOut`. The .NET twin: LinkStateTests.

const model = new G9SyncClientModelBuilder().table('farm.Note', 'Note', (t) => t.key('Id').column('Text', G9ESyncColumnType.String)).build();

/** One table, one definition; a pull is `heartbeats` heartbeats (100 ms apart) and the final chunk. */
class ScriptedServer implements G9SyncTransport {
  isConnected = false;
  heartbeats = 0;
  /** A subscription the server asks to reconcile at Hello; its reconcile finds nothing different (1.5.29). */
  reconcileKey: string | null = null;

  onChangesAvailable(): () => void {
    return () => undefined;
  }

  async connect(): Promise<void> {
    this.isConnected = true;
  }

  async hello(): Promise<G9DtHelloResult> {
    return {
      epoch: '0f8fad5b-d9cb-469f-a165-70867728950e',
      serverTimeUtcMs: Date.now(),
      protocolVersion: 1,
      tables: [
        {
          tableId: 1,
          name: 'farm.Note',
          keyColumn: 'Id',
          keyType: G9ESyncColumnType.Guid,
          columns: [{ name: 'Text', type: G9ESyncColumnType.String, nullable: true }],
          computedColumns: [],
          readOnlyColumns: [],
          missingColumns: [],
          typeMismatchColumns: [],
          direction: G9ESyncDirection.Bidirectional,
          conflictPolicy: 0,
        },
      ],
      unknownTables: [],
      definitions: [
        {
          name: 'notes',
          parameters: [{ name: 'Group', type: G9ESyncColumnType.String, required: true, isList: false }],
          dependsOn: [],
          tables: ['farm.Note'],
          ephemeral: false,
          ttlSeconds: 0,
          heavy: false,
          moveOutPolicy: 0,
          reconcileIntervalMinutes: 0,
          definitionHash: 'd1',
        },
      ],
      subscriptions: this.reconcileKey ? [{ key: this.reconcileKey, action: G9ESubscriptionAction.Reconcile }] : [],
      maxPushRows: 0,
      maxPushBytes: 0,
      error: null,
    };
  }

  async push(): Promise<G9DtPushResult> {
    throw new Error('not scripted');
  }

  async planPull(): Promise<G9DtPullPlan> {
    return { token: 't', parts: [], totalRows: 0, estimatedBytes: 0, cursors: [], skipped: [], error: null };
  }

  pull(): AsyncIterable<G9DtSyncChunk> {
    const heartbeats = this.heartbeats;
    return (async function* () {
      for (let i = 0; i < heartbeats; i++) {
        await new Promise((r) => setTimeout(r, 100));
        yield { sequence: -1, payload: null, rowCount: 0, isFinal: false };
      }
      yield { sequence: 0, payload: null, rowCount: 0, isFinal: true };
    })();
  }

  reconcile(): AsyncIterable<G9DtSyncChunk> {
    return (async function* () {
      yield {
        sequence: 0,
        payload: null,
        rowCount: 0,
        isFinal: true,
        reconcileSummary: { cursor: 'c1', definitionHash: 'd1', authHash: 'a1', mismatched: [], handOver: false, differences: [], startMs: 0, digestMs: 0, listingMs: 0, cachedTables: 0 },
      };
    })();
  }

  fetchRows(): AsyncIterable<G9DtSyncChunk> {
    throw new Error('not scripted');
  }

  async dispose(): Promise<void> {
    this.isConnected = false;
  }
}

const cleanups: (() => Promise<void>)[] = [];
afterEach(async () => {
  for (const cleanup of cleanups.splice(0)) await cleanup();
});

async function setup(options: G9SyncEngineOptions) {
  const dir = mkdtempSync(join(tmpdir(), 'g9sync-link-'));
  const store = new G9SqliteSyncStore({ driver: nodeSqliteDriver(), databasePath: join(dir, 'device.db') });
  const server = new ScriptedServer();
  const transport = new G9FaultInjectingTransport(server);
  const engine = new G9SyncEngine(store, transport, model, options);
  await engine.initialize();
  cleanups.push(async () => {
    await engine.dispose();
    await store.dispose();
    rmSync(dir, { recursive: true, force: true });
  });
  const subscription = await engine.subscribe('notes', new G9SyncParameters().setString('Group', 'a'));
  return { engine, server, transport, subscription };
}

async function sync(engine: G9SyncEngine) {
  const samples: G9DtSyncProgress[] = [];
  const run = engine.run({ push: false });
  run.onProgress((p) => samples.push(p));
  const result = await run.completion;
  const links = samples.map((s) => s.link as G9DtSyncLink);
  return { result, samples, links };
}

/** The states in order, repeats collapsed. */
const states = (links: G9DtSyncLink[]): string[] =>
  links.map((l) => (l.state === 'retrying' ? `retrying ${l.reason} ${l.attempt}` : l.state)).filter((s, i, all) => i === 0 || s !== all[i - 1]);

describe('the link in the progress (1.5.27)', () => {
  it('a run without faults publishes the link in every sample, always ok', async () => {
    const { engine } = await setup({ maxRetries: 5 });
    const { result, links } = await sync(engine);
    expect(result.outcome).toBe(G9ESyncOutcome.Succeeded);
    expect(links.length).toBeGreaterThan(2);
    for (const link of links) expect(link).toMatchObject({ state: 'ok', reason: null, attempt: 0, maxAttempts: 5, retryInMs: null });
  });

  it('a stream that stalls past the threshold is slow, then ok on its next chunk', async () => {
    const { engine, transport } = await setup({ linkSlowAfterMs: 300 });
    transport.faults.stallStreamAfter(G9ETransportOperation.Pull, 0, 900);
    const { result, links } = await sync(engine);
    expect(result.outcome).toBe(G9ESyncOutcome.Succeeded);
    expect(states(links)).toEqual(['ok', 'slow', 'ok']);
    const slow = links.find((l) => l.state === 'slow')!;
    expect(slow.reason).toBe('no-answer');
  });

  it('heartbeats are not data: a stream sending only heartbeats past the threshold is slow', async () => {
    const { engine, server } = await setup({ linkSlowAfterMs: 300 });
    server.heartbeats = 8;
    const { links } = await sync(engine);
    expect(states(links)).toEqual(['ok', 'slow', 'ok']);
  });

  it('a stream broken twice: retrying 1 then 2 (connection lost) with the backoff counting down, then ok, and the run completes', async () => {
    const { engine, transport } = await setup({ maxRetries: 5, retryBaseDelayMs: 2000 }); // ±15 % jitter: never under the 1 s countdown tick
    transport.faults.breakStreamAfter(G9ETransportOperation.Pull, 0, 2);
    const { result, links } = await sync(engine);
    expect(result.outcome).toBe(G9ESyncOutcome.Succeeded);
    expect(states(links)).toEqual(['ok', 'retrying connection-lost 1', 'retrying connection-lost 2', 'ok']);
    const first = links.filter((l) => l.state === 'retrying' && l.attempt === 1);
    const counting = first.map((l) => l.retryInMs).filter((ms): ms is number => ms !== null);
    expect(counting.length).toBeGreaterThanOrEqual(2); // published at the failure and at least once a second while it waits
    for (let i = 1; i < counting.length; i++) expect(counting[i]!).toBeLessThan(counting[i - 1]!);
    expect(first.some((l) => l.retryInMs === null)).toBe(true); // the attempt runs: no countdown, still retrying
    expect(first.every((l) => l.maxAttempts === 5)).toBe(true);
    expect(transport.callCount(G9ETransportOperation.Pull)).toBe(3);
  }, 20_000);

  it('retries run out on a time limit: the run fails with timedOut, the link said timeout', async () => {
    const { engine, transport } = await setup({ maxRetries: 2, retryBaseDelayMs: 1 });
    transport.faults.timeOut(G9ETransportOperation.Hello, 3);
    const { result, links } = await sync(engine);
    expect(result.outcome).toBe(G9ESyncOutcome.Failed);
    expect(result.error?.code).toBe(G9SyncErrorCodes.NetworkFailure);
    expect(result.error?.timedOut).toBe(true);
    expect(states(links)).toEqual(['ok', 'retrying timeout 1', 'retrying timeout 2']);
  });

  it('retries run out on a broken connection: the run fails, not timedOut', async () => {
    const { engine, transport } = await setup({ maxRetries: 2, retryBaseDelayMs: 1 });
    transport.faults.failBefore(G9ETransportOperation.Hello, 3);
    const { result, links } = await sync(engine);
    expect(result.outcome).toBe(G9ESyncOutcome.Failed);
    expect(result.error?.timedOut).toBe(false);
    expect(states(links)).toEqual(['ok', 'retrying connection-lost 1', 'retrying connection-lost 2']);
  });

  it('a connection dropped between calls is a reconnect: retrying, attempt 0, until the next answer', async () => {
    const { engine, transport } = await setup({ maxRetries: 5 });
    const samples: G9DtSyncProgress[] = [];
    const run = engine.run({ push: false });
    let dropped = false;
    run.onProgress((p) => {
      samples.push(p);
      // Hello answered; the connection drops as the plan starts.
      if (p.phase === G9ESyncPhase.Planning && !dropped) {
        dropped = true;
        transport.disconnect();
      }
    });
    const result = await run.completion;
    expect(result.outcome).toBe(G9ESyncOutcome.Succeeded);
    expect(states(samples.map((s) => s.link!))).toEqual(['ok', 'retrying connection-lost 0', 'ok']);
  });

  it('a connection lost mid-reconcile is retried like a call: retrying 1 then 2, a reconnect, and the run completes (1.5.29)', async () => {
    const { engine, server, transport, subscription } = await setup({ maxRetries: 5, retryBaseDelayMs: 1 });
    server.reconcileKey = subscription.key;
    transport.faults.breakStreamAfter(G9ETransportOperation.Reconcile, 0, 2);
    const { result, samples, links } = await sync(engine);
    expect(result.error?.message ?? null).toBeNull();
    expect(result.outcome).toBe(G9ESyncOutcome.Succeeded);
    expect(states(links)).toEqual(['ok', 'retrying connection-lost 1', 'retrying connection-lost 2', 'ok']);
    // The retries happen inside the Reconciling phase, not after the run gave up.
    expect(samples.some((s) => s.phase === G9ESyncPhase.Reconciling && s.link?.state === 'retrying')).toBe(true);
    expect(transport.callCount(G9ETransportOperation.Reconcile)).toBe(3);
  });

  it('a connection lost mid-reconcile past the retries fails the run with the same error as before', async () => {
    const { engine, server, transport, subscription } = await setup({ maxRetries: 2, retryBaseDelayMs: 1 });
    server.reconcileKey = subscription.key;
    transport.faults.breakStreamAfter(G9ETransportOperation.Reconcile, 0, 3);
    const { result, links } = await sync(engine);
    expect(result.outcome).toBe(G9ESyncOutcome.Failed);
    expect(result.error?.code).toBe(G9SyncErrorCodes.NetworkFailure);
    expect(states(links)).toEqual(['ok', 'retrying connection-lost 1', 'retrying connection-lost 2']);
    expect(transport.callCount(G9ETransportOperation.Reconcile)).toBe(3);
  });

  it('a plan call whose connection is lost is retried: retrying, then ok (1.5.29 check of the other phases)', async () => {
    const { engine, transport } = await setup({ maxRetries: 5, retryBaseDelayMs: 1 });
    transport.faults.failBefore(G9ETransportOperation.PlanPull, 2);
    const { result, links } = await sync(engine);
    expect(result.outcome).toBe(G9ESyncOutcome.Succeeded);
    expect(states(links)).toEqual(['ok', 'retrying connection-lost 1', 'retrying connection-lost 2', 'ok']);
  });

  it('the tracker publishes a link change through the throttle: slow after the threshold, the retry countdown, ok on data', async () => {
    const samples: G9DtSyncProgress[] = [];
    const tracker = new G9SyncProgressTracker('run', (p) => samples.push(p), () => 0, 0.01, { slowAfterMs: 150, maxAttempts: 4 });
    tracker.enter(G9ESyncPhase.Downloading, 100);
    tracker.report(50);
    tracker.linkWait();
    await new Promise((r) => setTimeout(r, 700));
    expect(samples.some((s) => s.link?.state === 'slow' && s.link.reason === 'no-answer' && s.link.maxAttempts === 4)).toBe(true);
    tracker.linkRetrying('timeout', 1, 3000);
    const waiting = samples[samples.length - 1]!.link!;
    expect([waiting.state, waiting.reason, waiting.attempt]).toEqual(['retrying', 'timeout', 1]);
    expect(waiting.retryInMs!).toBeGreaterThan(2500);
    tracker.linkAttempt();
    expect(samples[samples.length - 1]!.link!).toMatchObject({ state: 'retrying', retryInMs: null });
    tracker.linkData();
    expect(samples[samples.length - 1]!.link!.state).toBe('ok');
    tracker.dispose();
  });
});
