/// <reference types="node" />
import { mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { afterEach, describe, expect, it } from 'vitest';
import { G9SyncDigest } from '../src/abstractions/digest.js';
import { G9ESyncColumnType, G9ESyncDirection } from '../src/abstractions/enums.js';
import { G9SyncErrorCodes, G9SyncException } from '../src/abstractions/errors.js';
import { G9Long } from '../src/abstractions/long.js';
import { G9SyncParameters } from '../src/abstractions/parameters.js';
import { G9SyncEngine } from '../src/client/engine.js';
import { G9SyncClientModelBuilder } from '../src/client/model.js';
import { G9ESyncOutcome, G9ESyncPriority, type G9SyncEngineOptions } from '../src/client/runs.js';
import { G9ESubscriptionState } from '../src/client/storeTypes.js';
import type { G9SyncTransport } from '../src/client/transport.js';
import { nodeSqliteDriver } from '../src/node/index.js';
import {
  G9EPullPartKind,
  G9ESubscriptionAction,
  type G9DtFetchRowsRequest,
  type G9DtHelloRequest,
  type G9DtHelloResult,
  type G9DtPullPlan,
  type G9DtPullRequest,
  type G9DtPushResult,
  type G9DtReconcileRequest,
  type G9DtSyncChunk,
} from '../src/protocol/dtos.js';
import { G9ERowBatchOp } from '../src/protocol/rowBatch/format.js';
import { G9RowBatchWriter } from '../src/protocol/rowBatch/writer.js';
import type { G9SqlValue } from '../src/sqlite/driver.js';
import { G9SqliteSyncStore } from '../src/sqlite/store.js';

// ADR-0102 (1.6.0): new data comes before checking. A comparison only the clock asks for is left to the host and done after a pull;
// rows waiting for the server's copy are fetched by key after the pull, in commits a cut cannot undo; nothing is fetched twice.

const model = new G9SyncClientModelBuilder().table('farm.Note', 'Note', (t) => t.key('Id').column('Text', G9ESyncColumnType.String)).build();
const key = (i: number): string => `00000000-0000-4000-8000-${i.toString(16).padStart(12, '0')}`;
const S = G9ESyncColumnType.String;

interface Row {
  version: number;
  text: string;
  group: string;
}

/** A real enough server: rows by group, subscription `notes(Group)`; cursors are the change counter. */
class Server implements G9SyncTransport {
  isConnected = false;
  calls: string[] = [];
  rows = new Map<string, Row>();
  /** Rows a page of a fetch carries. */
  pageRows = 500;
  authHash = 'a1';
  intervalMinutes = 0;
  fetched: string[][] = [];
  /** Breaks each fetch stream after this many pages, as often as the list says. */
  breakFetchAfter: number[] = [];
  /** Breaks each pull stream after this many chunks (-1 = not), as often as the list says. */
  breakPullAfter: number[] = [];
  beforeFetchPage: ((page: number) => void | Promise<void>) | null = null;
  /** Pages the running fetch sent. */
  sent: string[] = [];

  onChangesAvailable(): () => void {
    return () => undefined;
  }
  async connect(): Promise<void> {
    this.isConnected = true;
  }
  async hello(request: G9DtHelloRequest): Promise<G9DtHelloResult> {
    this.calls.push('hello');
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
          columns: [{ name: 'Text', type: S, nullable: true }],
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
          parameters: [{ name: 'Group', type: S, required: true, isList: false }],
          dependsOn: [],
          tables: ['farm.Note'],
          ephemeral: false,
          ttlSeconds: 0,
          heavy: false,
          moveOutPolicy: 0,
          reconcileIntervalMinutes: this.intervalMinutes,
          definitionHash: 'd1',
        },
      ],
      subscriptions: request.subscriptions.map((s) => ({
        key: 'notes?Group=' + s.parameters['Group'],
        action: !s.cursor ? G9ESubscriptionAction.Initial : s.authHash !== this.authHash ? G9ESubscriptionAction.Reconcile : G9ESubscriptionAction.Ok,
        definitionHash: 'd1',
        authHash: this.authHash,
      })),
      maxPushRows: 0,
      maxPushBytes: 0,
      maxFetchKeys: 10000,
      error: null,
    } as unknown as G9DtHelloResult;
  }
  async push(): Promise<G9DtPushResult> {
    throw new Error('no push scripted');
  }

  private _planned: { group: string; from: number }[] = [];
  /** What a plan's token stands for: its rows as they were then. */
  private readonly _tokens = new Map<string, { group: string; rows: [string, Row][] }[]>();
  private _counter(): number {
    let max = 0;
    this.rows.forEach((r) => (max = Math.max(max, r.version)));
    return max;
  }
  async planPull(request: G9DtPullRequest): Promise<G9DtPullPlan> {
    this.calls.push('plan');
    this._planned = request.subscriptions.map((s) => ({ group: s.parameters['Group'] as string, from: s.cursor ? Number(s.cursor) : -1 }));
    const now = String(this._counter());
    const parts = this._planned.map((p) => ({
      subscriptionKey: 'notes?Group=' + p.group,
      tableId: 1,
      kind: p.from < 0 ? G9EPullPartKind.Snapshot : G9EPullPartKind.Delta,
      rows: this._of(p.group).filter(([, r]) => r.version > p.from).length,
      estimatedBytes: 0,
    }));
    const token = 't' + this._tokens.size;
    this._tokens.set(token, this._planned.map((p) => ({ group: p.group, rows: this._of(p.group).filter(([, r]) => r.version > p.from) })));
    return {
      token,
      parts,
      totalRows: parts.reduce((n, p) => n + p.rows, 0),
      estimatedBytes: 0,
      cursors: this._planned.map((p) => ({ key: 'notes?Group=' + p.group, cursor: now, definitionHash: 'd1', authHash: this.authHash })),
      skipped: [],
      error: null,
    };
  }
  private _of(group: string): [string, Row][] {
    return Array.from(this.rows).filter(([, r]) => r.group === group);
  }
  private _frame(rows: [string, Row][]): Uint8Array {
    const writer = new G9RowBatchWriter();
    writer.beginSection(G9ERowBatchOp.Upsert, 1, G9ESyncColumnType.Guid, [S]);
    for (const [k, r] of rows) {
      writer.beginRow(k, r.version);
      writer.writeString(r.text);
      writer.endRow();
    }
    writer.endSection();
    return writer.toFrame();
  }
  async *pull(token: string): AsyncGenerator<G9DtSyncChunk> {
    this.calls.push('pull');
    const breakAfter = this.breakPullAfter.shift() ?? -1;
    let sequence = 0;
    for (const p of this._tokens.get(token)!) {
      if (sequence === breakAfter) throw new G9SyncException(G9SyncErrorCodes.NetworkFailure, 'cut', { retryable: true });
      const { rows } = p;
      if (rows.length > 0) yield { sequence: sequence++, payload: this._frame(rows), rowCount: rows.length, isFinal: false, subscriptionKey: 'notes?Group=' + p.group };
    }
    if (sequence === breakAfter) throw new G9SyncException(G9SyncErrorCodes.NetworkFailure, 'cut', { retryable: true });
    yield { sequence, payload: null, rowCount: 0, isFinal: true };
  }
  async *reconcile(request: G9DtReconcileRequest): AsyncGenerator<G9DtSyncChunk> {
    this.calls.push('reconcile ' + request.subscription.parameters['Group']);
    const digests = Array.from({ length: 256 }, () => G9Long.ZERO);
    const counts = new Array<number>(256).fill(0);
    const rows = this._of(request.subscription.parameters['Group'] as string);
    for (const [k, r] of rows) {
      const b = G9SyncDigest.getBucket(k);
      digests[b] = digests[b]!.xor(G9SyncDigest.getRowHash(k, r.version));
      counts[b]!++;
    }
    const device = request.tables[0]!;
    const buckets: number[] = [];
    for (let b = 0; b < 256; b++) if (counts[b] !== device.counts[b] || !digests[b]!.equals(device.digests[b]!)) buckets.push(b);
    const listed = rows.filter(([k]) => buckets.includes(G9SyncDigest.getBucket(k)));
    if (listed.length > 0) {
      const writer = new G9RowBatchWriter();
      writer.beginSection(G9ERowBatchOp.KeyVersions, 1, G9ESyncColumnType.Guid, []);
      for (const [k, r] of listed) writer.addKeyVersion(k, r.version, G9SyncDigest.getRowHash(k, r.version));
      writer.endSection();
      yield { sequence: 0, payload: writer.toFrame(), rowCount: listed.length, isFinal: false };
    }
    yield {
      sequence: 1,
      payload: null,
      rowCount: 0,
      isFinal: true,
      reconcileSummary: {
        cursor: String(this._counter()),
        definitionHash: 'd1',
        authHash: this.authHash,
        mismatched: buckets.length > 0 ? [{ tableId: 1, buckets }] : [],
        handOver: false,
        differences: [],
        startMs: 0,
        digestMs: 0,
        listingMs: 0,
        cachedTables: 0,
      },
    };
  }
  async *fetchRows(request: G9DtFetchRowsRequest, signal?: AbortSignal): AsyncGenerator<G9DtSyncChunk> {
    this.calls.push('fetch ' + request.subscription.parameters['Group']);
    this.fetched.push(request.keys.slice());
    const breakAfter = this.breakFetchAfter.shift() ?? -1;
    const rows = request.keys.filter((k) => this.rows.get(k)?.group === request.subscription.parameters['Group']).map((k) => [k, this.rows.get(k)!] as [string, Row]);
    let page = 0;
    for (let i = 0; i < rows.length; i += this.pageRows) {
      if (page === breakAfter) throw new G9SyncException(G9SyncErrorCodes.NetworkFailure, 'cut', { retryable: true });
      await this.beforeFetchPage?.(page);
      if (signal?.aborted) throw new G9SyncException(G9SyncErrorCodes.Canceled, 'canceled');
      const slice = rows.slice(i, i + this.pageRows);
      for (const [k] of slice) this.sent.push(k);
      yield { sequence: page++, payload: this._frame(slice), rowCount: slice.length, isFinal: false };
    }
    if (page === breakAfter) throw new G9SyncException(G9SyncErrorCodes.NetworkFailure, 'cut', { retryable: true });
    yield { sequence: page, payload: null, rowCount: 0, isFinal: true };
  }
  async dispose(): Promise<void> {
    this.isConnected = false;
  }
}

const cleanups: (() => Promise<void>)[] = [];
afterEach(async () => {
  for (const cleanup of cleanups.splice(0)) await cleanup();
});

async function setup(options: G9SyncEngineOptions = {}) {
  const dir = mkdtempSync(join(tmpdir(), 'g9sync-pullfirst-'));
  const path = join(dir, 'device.db');
  const driver = nodeSqliteDriver();
  const server = new Server();
  const lines: string[] = [];
  const open = async () => {
    const store = new G9SqliteSyncStore({ driver, databasePath: path });
    const engine = new G9SyncEngine(store, server, model, {
      retryBaseDelayMs: 1,
      maxRetries: 0,
      logger: { log: (_l, id, m) => void lines.push(`${id} ${m}`) },
      ...options,
    });
    await engine.initialize();
    return { store, engine };
  };
  let device = await open();
  const session = await driver.open({ path, create: true });
  cleanups.push(async () => {
    await device.engine.dispose();
    await driver.close(session);
    await device.store.dispose();
    rmSync(dir, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  });
  const query = async (sql: string, params: G9SqlValue[] = []) => (await driver.run(session, [{ sql, params }]))[0]!.rows;
  const one = async (sql: string, params: G9SqlValue[] = []) => Number((await query(sql, params))[0]![0]);
  return {
    server,
    lines,
    query,
    one,
    get engine() {
      return device.engine;
    },
    get store() {
      return device.store;
    },
    /** The app is killed and started again. */
    restart: async () => {
      await device.engine.dispose();
      await device.store.dispose();
      device = await open();
    },
    waiting: () => one('SELECT count(*) FROM g9_rows WHERE server_ver = -1 AND subs <> 0'),
    subscribe: async (group: string) => (await device.engine.subscribe('notes', new G9SyncParameters().setString('Group', group))).key,
  };
}

const seed = (server: Server, group: string, from: number, count: number, version = 1, text = 'v1'): void => {
  for (let i = from; i < from + count; i++) server.rows.set(key(i), { version, text, group });
};
const ago = 'UPDATE g9_subscriptions SET last_reconcile_utc = 1000';

describe('a run that resumes an earlier pull (1.6.2, ADR-0109)', () => {
  /** A first download cut in the download or in the apply, then one more row and one changed row on the server. */
  async function cut(where: 'download' | 'apply') {
    const d = await setup();
    seed(d.server, 'a', 1, 40);
    const a = await d.subscribe('a');
    if (where === 'download') d.server.breakPullAfter = [1];
    else {
      const apply = d.store.applyStagedPull.bind(d.store);
      d.store.applyStagedPull = async () => {
        d.store.applyStagedPull = apply;
        throw new G9SyncException(G9SyncErrorCodes.NetworkFailure, 'killed', { retryable: true });
      };
    }
    expect((await d.engine.sync({ push: false })).outcome).toBe(G9ESyncOutcome.Failed);
    await d.restart();
    d.server.rows.set(key(1), { version: 2, text: 'changed since', group: 'a' });
    d.server.rows.set(key(500), { version: 2, text: 'new since', group: 'a' });
    d.server.calls.length = 0;
    return { d, a };
  }
  const since = "SELECT count(*) FROM Note WHERE Text LIKE '% since'";

  it.each(['download', 'apply'] as const)('cut in the %s, it also brings what changed since that plan, with one more pull', async (where) => {
    const { d, a } = await cut(where);
    const result = await d.engine.sync({ push: false });
    expect(result.outcome).toBe(G9ESyncOutcome.Succeeded);
    expect(await d.one(since)).toBe(2);
    expect(await d.one('SELECT count(*) FROM Note')).toBe(41);
    expect(d.server.calls.filter((c) => c === 'plan').length).toBe(1);
    expect(result.downloaded).toBe(42); // the 40 rows of the old plan and the 2 since
    expect(result.subscriptions).toEqual([a]);
    expect(d.lines.filter((l) => l.startsWith('20039')).length).toBe(1);
    // A plan made in this very run is not followed by another.
    d.server.calls.length = 0;
    await d.engine.sync({ push: false });
    expect(d.server.calls).toEqual(['hello', 'plan', 'pull']);
  });

  it('the second pull fails: the first one stays with its cursors, the run is a link failure, and the next run ends it', async () => {
    const { d } = await cut('download');
    d.server.breakPullAfter = [-1, 0];
    const result = await d.engine.sync({ push: false });
    expect([result.outcome, result.error?.code]).toEqual([G9ESyncOutcome.Failed, G9SyncErrorCodes.NetworkFailure]);
    expect(await d.one('SELECT count(*) FROM Note')).toBe(40);
    expect((await d.query('SELECT cursor FROM g9_subscriptions'))[0]).toEqual(['1']);
    expect(await d.one(since)).toBe(0);
    expect((await d.engine.sync({ push: false })).outcome).toBe(G9ESyncOutcome.Succeeded);
    expect(await d.one(since)).toBe(2);
  });

  it('is done once, also when the server changes again meanwhile', async () => {
    const { d } = await cut('download');
    const plan = d.server.planPull.bind(d.server);
    d.server.planPull = async (request) => {
      const planned = await plan(request);
      d.server.rows.set(key(2), { version: 9, text: 'even later', group: 'a' });
      return planned;
    };
    expect((await d.engine.sync({ push: false })).outcome).toBe(G9ESyncOutcome.Succeeded);
    expect(d.server.calls.filter((c) => c === 'plan').length).toBe(1);
    expect(await d.one(since)).toBe(2);
  });
});

describe('a comparison only the clock asks for (ADR-0102)', () => {
  it('without the option it stays in the run, before the pull, and the run says why', async () => {
    const d = await setup();
    d.server.intervalMinutes = 60;
    seed(d.server, 'a', 0, 50);
    const a = await d.subscribe('a');
    await d.engine.sync({ push: false });
    await d.query(ago);
    d.server.calls.length = 0;
    const result = await d.engine.sync({ push: false });
    expect(d.server.calls).toEqual(['hello', 'reconcile a', 'plan', 'pull']);
    expect(result.reconciles).toEqual([{ key: a, reason: 'interval' }]);
    expect(result.dueReconciles).toEqual([]);
    expect(d.lines.some((l) => l.startsWith(`20020 Reconciling ${a}: interval`))).toBe(true);
    expect((await d.store.getRecentRunReports(1))[0]!.reconciles).toEqual([{ key: a, reason: 'interval' }]);
  });

  it('with the option the run pulls, ends and names the keys; the host then compares exactly those, after a pull', async () => {
    const d = await setup({ deferDueReconciles: true });
    d.server.intervalMinutes = 60;
    seed(d.server, 'a', 0, 300);
    seed(d.server, 'b', 1000, 20);
    const a = await d.subscribe('a');
    const b = await d.subscribe('b');
    await d.engine.sync({ push: false });
    await d.query(ago);
    // Changed in the ordinary way, and a row that left without a trace a delta could show.
    d.server.rows.set(key(1), { version: 2, text: 'v2', group: 'a' });
    d.server.rows.delete(key(2));
    d.server.calls.length = 0;

    const run = await d.engine.sync({ push: false });
    expect(d.server.calls).toEqual(['hello', 'plan', 'pull']);
    expect(run.dueReconciles.slice().sort()).toEqual([a, b].sort());
    expect(run.reconciles).toEqual([]);
    expect(await d.query('SELECT Text FROM Note WHERE Id = ?1', [key(1)])).toEqual([['v2']]);
    await new Promise((r) => setTimeout(r, 30));
    expect(d.engine.isRunning || d.engine.queuedRuns > 0).toBe(false); // the engine queued nothing by itself

    d.server.calls.length = 0;
    const handle = d.engine.reconcileSubscriptions([a]);
    expect(handle.request.priority).toBe(G9ESyncPriority.Background);
    const compare = await handle.completion;
    expect(d.server.calls).toEqual(['hello', 'plan', 'pull', 'reconcile a']);
    expect(compare.reconciles).toEqual([{ key: a, reason: 'requested' }]);
    expect(compare.dueReconciles).toEqual([]);
    expect(await d.one('SELECT count(*) FROM Note WHERE Id = ?1', [key(2)])).toBe(0);
    // b is still owed, a is not.
    expect((await d.engine.sync({ push: false })).dueReconciles).toEqual([b]);
  });

  it('an access change, NeedsReconcile and force still compare in the run, before the pull', async () => {
    const d = await setup({ deferDueReconciles: true });
    d.server.intervalMinutes = 60;
    seed(d.server, 'a', 0, 20);
    const a = await d.subscribe('a');
    await d.engine.sync({ push: false });
    await d.query(ago);
    d.server.authHash = 'a2';
    d.server.rows.delete(key(3)); // no longer this user's
    d.server.calls.length = 0;
    const access = await d.engine.sync({ push: false });
    expect(d.server.calls).toEqual(['hello', 'reconcile a', 'plan', 'pull']);
    expect(access.reconciles).toEqual([{ key: a, reason: 'auth' }]);
    expect(await d.one('SELECT count(*) FROM Note WHERE Id = ?1', [key(3)])).toBe(0);

    await d.query('UPDATE g9_subscriptions SET state = 1');
    expect((await d.engine.sync({ push: false })).reconciles).toEqual([{ key: a, reason: 'needs-reconcile' }]);
    expect((await d.engine.sync({ push: false, forceReconcile: true })).reconciles).toEqual([{ key: a, reason: 'forced' }]);
  });

  it('a pre-empted comparison is not queued again, says it is owed, and cut again and again it still ends', async () => {
    const d = await setup({ deferDueReconciles: true, reconcileApplyRows: 100, fetchKeysPerRequest: 100 });
    seed(d.server, 'a', 0, 1700);
    const a = await d.subscribe('a');
    await d.engine.sync({ push: false });
    // 1,500 rows whose values the delta cannot show: the server's versions differ, its cursor does not.
    await d.query("UPDATE g9_rows SET server_ver = 0 WHERE pk < ?1", [key(1500)]);
    const wrong = () => d.one('SELECT count(*) FROM g9_rows WHERE server_ver = 0');
    let cuts = 0;
    let last = await wrong();
    for (let i = 0; i < 5; i++) {
      let pages = 0;
      let user: Promise<unknown> | null = null;
      d.server.beforeFetchPage = () => {
        if (++pages === 4) user = d.engine.sync({ push: false, priority: G9ESyncPriority.UserInteractive });
      };
      const result = await d.engine.reconcileSubscriptions([a]).completion;
      d.server.beforeFetchPage = null;
      expect(result.outcome).toBe(G9ESyncOutcome.Canceled);
      expect(result.dueReconciles).toEqual([a]);
      expect(result.changes.total).toBeGreaterThan(0); // what it repaired is reported
      await user;
      await new Promise((r) => setTimeout(r, 10));
      expect(d.engine.queuedRuns).toBe(0);
      const now = await wrong();
      expect(now).toBeLessThan(last); // its group stayed
      last = now;
      cuts++;
    }
    expect(cuts).toBe(5);
    expect((await d.engine.reconcileSubscriptions([a]).completion).dueReconciles).toEqual([]);
    expect(await wrong()).toBe(0);
  });

  it('repair commits by bytes: about the limit per commit, whole buckets when the size of a row is known', async () => {
    const d = await setup({ reconcileApplyBytes: 200_000 });
    d.server.pageRows = 10;
    seed(d.server, 'a', 0, 400);
    const a = await d.subscribe('a');
    await d.engine.sync({ push: false });
    let n = 0;
    d.server.rows.forEach((r) => (r.text = String(n++) + 'x'.repeat(5000)));
    await d.query('UPDATE g9_rows SET server_ver = 0');
    let commits = 0;
    const apply = d.store.applyReconcile.bind(d.store);
    d.store.applyReconcile = (async (...args: Parameters<typeof apply>) => {
      const bytes = args[2].reduce((sum, f) => sum + f.length, 0);
      if (bytes > 0) commits++;
      expect(bytes).toBeLessThanOrEqual(200_000 + 10 * 5100);
      return apply(...args);
    }) as typeof apply;
    const result = await d.engine.sync({ push: false, forceReconcile: true });
    expect(result.reconciles).toEqual([{ key: a, reason: 'forced' }]);
    expect(commits).toBeGreaterThanOrEqual(9); // 2 MB
    expect(await d.one("SELECT count(*) FROM Note WHERE length(Text) > 5000")).toBe(400);
  });
});

describe('rows waiting for the server’s copy (ADR-0102)', () => {
  it('a refetch marks no subscription, comes after the pull, and only rows left waiting are asked for', async () => {
    const d = await setup();
    seed(d.server, 'a', 0, 100);
    const a = await d.subscribe('a');
    await d.engine.sync({ push: false });
    d.server.rows.forEach((r) => (r.text = 'recomputed'));
    d.server.rows.set(key(5), { version: 9, text: 'changed too', group: 'a' });
    d.server.rows.delete(key(6));
    expect(await d.engine.refetchRows('Note')).toBe(100);
    expect((await d.engine.getSubscriptions())[0]!.state).toBe(G9ESubscriptionState.Active);
    d.server.calls.length = 0;
    const result = await d.engine.sync({ push: false });
    expect(d.server.calls).toEqual(['hello', 'plan', 'pull', 'fetch a']);
    expect(d.server.fetched[0]).toHaveLength(99); // the pull brought key 5
    expect(result.reconciles).toEqual([]);
    expect(await d.waiting()).toBe(0);
    expect(await d.one("SELECT count(*) FROM Note WHERE Text = 'recomputed'")).toBe(98);
    expect(await d.one('SELECT count(*) FROM Note WHERE Id = ?1', [key(6)])).toBe(0); // not returned: it left
    expect(a).toContain('notes');
  });

  it('killed after every commit it goes on where it stopped: at most one commit is repeated', async () => {
    const d = await setup();
    seed(d.server, 'a', 0, 5000);
    await d.subscribe('a');
    await d.engine.sync({ push: false });
    d.server.rows.forEach((r) => (r.text = 'v2'));
    await d.engine.refetchRows('Note');
    let runs = 0;
    while ((await d.waiting()) > 0) {
      expect(++runs).toBeLessThan(12);
      // Two pages make a commit (1,000 rows); the third is lost with the connection, then the app is killed.
      d.server.breakFetchAfter = [3];
      const before = await d.waiting();
      const result = await d.engine.sync({ push: false });
      if (before > 1500) expect(result.outcome).toBe(G9ESyncOutcome.Failed);
      const after = await d.waiting();
      expect(before - after).toBeGreaterThanOrEqual(Math.min(before, 1000));
      expect(await d.one("SELECT count(*) FROM Note WHERE Text = 'v2'")).toBe(5000 - after);
      await d.restart();
    }
    const times = new Map<string, number>();
    for (const k of d.server.sent) times.set(k, (times.get(k) ?? 0) + 1);
    expect(times.size).toBe(5000);
    expect(d.server.sent.length - 5000).toBeLessThanOrEqual(runs * 1000);
    expect(await d.one('SELECT count(*) FROM Note')).toBe(5000);
    for (const keys of d.server.fetched) expect(keys.length).toBeLessThanOrEqual(2000);
  });

  it('a dropped connection is retried for what is left, and nothing is moved out by a cut answer', async () => {
    const d = await setup({ maxRetries: 3 });
    seed(d.server, 'a', 0, 2000);
    await d.subscribe('a');
    await d.engine.sync({ push: false });
    await d.engine.refetchRows('Note');
    d.server.breakFetchAfter = [2, 1, 0];
    const result = await d.engine.sync({ push: false });
    expect(result.outcome).toBe(G9ESyncOutcome.Succeeded);
    expect(d.server.fetched.map((k) => k.length)).toEqual([2000, 1000, 1000, 1000]);
    expect(result.changes.moveOuts).toBe(0);
    expect(await d.one('SELECT count(*) FROM Note')).toBe(2000);
    expect(await d.waiting()).toBe(0);
  });

  it('a subscription without a cursor is never fetched by key, selected or not: its rows come with its download', async () => {
    const d = await setup();
    seed(d.server, 'a', 0, 200);
    seed(d.server, 'b', 1000, 10);
    const a = await d.subscribe('a');
    const b = await d.subscribe('b');
    await d.engine.sync({ push: false });
    await d.engine.refetchRows('Note');
    await d.query('UPDATE g9_subscriptions SET cursor = NULL WHERE key = ?1', [a]);
    d.server.calls.length = 0;
    await d.engine.sync({ push: false, subscriptions: [b] });
    expect(d.server.calls).toEqual(['hello', 'plan', 'pull', 'fetch b']);
    d.server.calls.length = 0;
    await d.engine.sync({ push: false, subscriptions: [a] });
    expect(d.server.calls).toEqual(['hello', 'plan', 'pull']);
    expect(await d.waiting()).toBe(0);
  });

  it('a run that selects nothing brings a given-up row back, and at most 500 rows of the subscriptions it did not select', async () => {
    const d = await setup();
    seed(d.server, 'a', 0, 1300);
    await d.subscribe('a');
    await d.engine.sync({ push: false });
    await d.engine.refetchRows('Note');
    await d.engine.sync({ push: false, subscriptions: [] });
    expect(await d.waiting()).toBe(800);
    await d.engine.refetchRows('Note', []);
    await d.query('UPDATE g9_rows SET server_ver = 1 WHERE pk <> ?1', [key(1299)]);
    await d.engine.sync({ push: false, subscriptions: [] });
    expect(await d.waiting()).toBe(0);
  });

  it('a run a person waits for takes no rows of what it did not select; other runs take the option’s number', async () => {
    for (const [otherWaitingRows, taken] of [[undefined, 500], [70, 70], [0, 0]] as const) {
      const d = await setup(otherWaitingRows === undefined ? {} : { otherWaitingRows });
      seed(d.server, 'a', 0, 1300);
      seed(d.server, 'b', 5000, 30);
      const a = await d.subscribe('a');
      const b = await d.subscribe('b');
      await d.engine.sync({ push: false });
      await d.engine.refetchRows('Note');
      const left = async (group: string) => d.one(`SELECT count(*) FROM g9_rows WHERE server_ver = -1 AND pk IN (SELECT Id FROM Note WHERE ${group === 'b' ? 'Id >= ?1' : 'Id < ?1'})`, [key(5000)]);

      // The person's run brings its own rows and nothing else, however many wait elsewhere.
      d.server.fetched.length = 0;
      await d.engine.sync({ push: false, subscriptions: [b], priority: G9ESyncPriority.UserInteractive });
      expect([await left('a'), await left('b'), d.server.fetched.length]).toEqual([1300, 0, 1]);
      for (const priority of [G9ESyncPriority.Foreground, G9ESyncPriority.Background]) {
        const before = await left('a');
        await d.engine.sync({ push: false, subscriptions: [b], priority });
        expect(before - (await left('a'))).toBe(taken);
      }
      // "Take the server's copy": nothing is selected, so the row is what the person waits for, whatever the option says.
      await d.engine.sync({ push: false, subscriptions: [a], priority: G9ESyncPriority.UserInteractive });
      expect(await left('a')).toBe(0);
      await d.query('UPDATE g9_rows SET server_ver = -1 WHERE pk = ?1', [key(7)]);
      await d.engine.sync({ push: false, subscriptions: [], priority: G9ESyncPriority.UserInteractive });
      expect(await left('a')).toBe(0);
    }
  });

  it('a user’s edit between two commits survives', async () => {
    const d = await setup();
    seed(d.server, 'a', 0, 3000);
    await d.subscribe('a');
    await d.engine.sync({ push: false });
    d.server.rows.forEach((r) => (r.text = 'v2'));
    await d.engine.refetchRows('Note');
    const last = key(2999);
    d.server.beforeFetchPage = async (page) => {
      if (page === 3) await d.query("UPDATE Note SET Text = 'mine' WHERE Id = ?1", [last]);
    };
    expect((await d.engine.sync({ push: false })).outcome).toBe(G9ESyncOutcome.Succeeded);
    expect(await d.query('SELECT Text FROM Note WHERE Id = ?1', [last])).toEqual([['mine']]);
    expect(await d.one('SELECT dirty FROM g9_rows WHERE pk = ?1', [last])).toBe(1);
    expect(await d.one("SELECT count(*) FROM Note WHERE Text = 'v2'")).toBe(2999);
  });

  it('100,000 waiting rows of a subscription the run did not select cost it less than 50 ms', async () => {
    const d = await setup();
    seed(d.server, 'b', 900_000, 5);
    await d.subscribe('a');
    const b = await d.subscribe('b');
    await d.engine.sync({ push: false });
    const slot = await d.one("SELECT slot FROM g9_subscriptions WHERE key LIKE '%=a'");
    const best = async () => {
      const ms: number[] = [];
      for (let i = 0; i < 9; i++) {
        const started = performance.now();
        await d.engine.sync({ push: false, subscriptions: [b] });
        ms.push(performance.now() - started);
      }
      return Math.min(...ms); // the cost itself: a busy machine only adds to it
    };
    await best();
    const without = await best();
    await d.query(
      "WITH RECURSIVE g(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM g WHERE i < 100000) INSERT INTO g9_rows (tid, pk, server_ver, subs) " +
        "SELECT 1, '00000000-0000-4000-8000-' || printf('%012x', i), -1, ?1 FROM g",
      [2 ** slot],
    );
    for (let i = 1; i <= 100_000; i++) d.server.rows.set(key(i), { version: 1, text: 'v', group: 'a' });
    const withRows = await best();
    // The fetch of the 500 is in it; the reads of the list alone:
    const started = performance.now();
    const groups = await d.store.readWaitingGroups();
    await d.store.readWaitingRows(groups[0]!.id, null, 500);
    const reads = performance.now() - started;
    console.log(`100,000 waiting: run ${without.toFixed(1)} -> ${withRows.toFixed(1)} ms, the list ${reads.toFixed(1)} ms`);
    expect(withRows - without).toBeLessThan(50);
  });
});
