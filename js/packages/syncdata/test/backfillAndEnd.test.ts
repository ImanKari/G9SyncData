/// <reference types="node" />
import { mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import type { G9Client } from '@g9tm/signalr-supernetcore-client';
import { HubConnectionState } from '@microsoft/signalr';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { G9ESyncColumnType } from '../src/abstractions/enums.js';
import { G9SyncErrorCodes, G9SyncException } from '../src/abstractions/errors.js';
import { G9SyncParameters } from '../src/abstractions/parameters.js';
import { G9SyncEngine } from '../src/client/engine.js';
import { G9SyncClientModelBuilder } from '../src/client/model.js';
import { G9ESyncOutcome } from '../src/client/runs.js';
import type { G9SyncClientStore } from '../src/client/storeTypes.js';
import type { G9SyncTransport } from '../src/client/transport.js';
import { awakeTimeout } from '../src/internal/abort.js';
import { nodeSqliteDriver } from '../src/node/index.js';
import { G9EPullPartKind, type G9DtPullPlan, type G9DtSyncChunk } from '../src/protocol/dtos.js';
import { G9ERowBatchOp } from '../src/protocol/rowBatch/format.js';
import { openRowBatch } from '../src/protocol/rowBatch/reader.js';
import { G9RowBatchWriter } from '../src/protocol/rowBatch/writer.js';
import { readHelloResult } from '../src/protocol/wire.js';
import { G9ESyncHubProtocol, G9SignalRSyncTransport } from '../src/signalr/transport.js';
import type { G9SqliteDriver, G9SqlValue } from '../src/sqlite/driver.js';
import { G9SqliteSyncStore } from '../src/sqlite/store.js';

// 1.6.0: a newly served column is filled for EVERY subscription that holds its rows (ADR-0103); housekeeping is not part of a run
// (ADR-0104); the first connect is a connect like any other, with a limit per caller that a sleeping phone does not use up (ADR-0105).

const S = G9ESyncColumnType.String;
const key = (i: number): string => `00000000-0000-4000-8000-${i.toString(16).padStart(12, '0')}`;
const build = (names: string[]) => new G9SyncClientModelBuilder().table('farm.Note', 'Note', (t) => names.reduce((x, n) => x.column(n, S), t.key('Id'))).build();
const hello = (names: string[]) =>
  readHelloResult({
    epoch: '0f8fad5b-d9cb-469f-a165-70867728950e',
    tables: [{ tableId: 1, name: 'farm.Note', keyColumn: 'Id', keyType: G9ESyncColumnType.Guid, columns: names.map((n) => ({ name: n, type: S, nullable: true })) }],
    definitions: [
      { name: 'notes', tables: ['farm.Note'] },
      { name: 'other', tables: ['farm.Else'] },
    ],
  });

const cleanups: (() => Promise<void> | void)[] = [];
afterEach(async () => {
  vi.useRealTimers();
  for (const c of cleanups.splice(0).reverse()) await c();
});

async function device(options: { maintenanceAfterRows?: number; driver?: G9SqliteDriver } = {}) {
  const dir = mkdtempSync(join(tmpdir(), 'g9sync-backfill-'));
  const driver = options.driver ?? nodeSqliteDriver();
  const databasePath = join(dir, 'device.db');
  const open = async (names: string[]): Promise<G9SqliteSyncStore> => {
    const store = new G9SqliteSyncStore({ driver, databasePath, ...(options.maintenanceAfterRows === undefined ? {} : { maintenanceAfterRows: options.maintenanceAfterRows }) });
    await store.initialize(build(names));
    await store.saveHello(hello(names));
    return store;
  };
  const state = { store: await open(['Text']) };
  const session = await driver.open({ path: databasePath, create: true });
  cleanups.push(async () => {
    await driver.close(session);
    await state.store.dispose();
    rmSync(dir, { recursive: true, force: true });
  });
  const run = async (sql: string, params: G9SqlValue[] = []) => (await driver.run(session, [{ sql, params }]))[0]!.rows;
  return {
    state,
    run,
    update: async (names: string[]): Promise<void> => {
      await state.store.dispose();
      state.store = await open(names);
    },
    subscribe: async (name: string, group: string): Promise<string> => (await state.store.ensureSubscription(name, new G9SyncParameters().setString('Group', group), false, null, false)).key,
  };
}

type Device = Awaited<ReturnType<typeof device>>;
let stage = 0;

/** One pull as the engine does it: `parts` = the frames per (subscription, kind). */
async function pull(d: Device, from: { [key: string]: string | null }, frames: { sub: string; op: number; names: string[]; rows: [string, number, ...(string | null)[]][] }[]) {
  const store = d.state.store;
  const backfills = await store.getPendingBackfills(undefined, Object.keys(from));
  const runId = 'r' + ++stage;
  const plan = {
    token: 't',
    parts: frames.map((f) => ({ subscriptionKey: f.sub, tableId: 1, kind: f.op === G9ERowBatchOp.Backfill ? G9EPullPartKind.Backfill : from[f.sub] === null ? G9EPullPartKind.Snapshot : G9EPullPartKind.Delta, rows: f.rows.length, estimatedBytes: 0 })),
    cursors: Object.keys(from).map((k) => ({ key: k, cursor: 'c' + stage, definitionHash: 'd', authHash: 'a' })),
    skipped: [],
    totalRows: frames.reduce((n, f) => n + f.rows.length, 0),
    estimatedBytes: 0,
  } as unknown as G9DtPullPlan;
  const sequence = Number((await d.run('SELECT seq FROM g9_clock'))[0]![0]);
  await store.beginStagedPull({ runId, plan, createdUtcMs: Date.now(), backfills, generation: 'g', plannedFromCursors: from, stageSequence: sequence });
  let n = 0;
  for (const f of frames) {
    const writer = new G9RowBatchWriter();
    writer.beginSection(f.op, 1, G9ESyncColumnType.Guid, f.names.map(() => S));
    for (const [k, version, ...values] of f.rows) {
      writer.beginRow(k, version);
      for (const v of values) writer.writeString(v);
      writer.endRow();
    }
    writer.endSection();
    await store.stageChunk(runId, { sequence: n++, subscriptionKey: f.sub, rowCount: f.rows.length, continuation: null, payload: writer.toFrame(), isFinal: false } as unknown as G9DtSyncChunk);
  }
  await store.stageChunk(runId, { sequence: n, subscriptionKey: null, rowCount: 0, continuation: null, payload: null, isFinal: true } as unknown as G9DtSyncChunk);
  return { backfills, report: await store.applyStagedPull(runId, () => undefined, null) };
}

const asked = [{ tableId: 1, columns: ['Extra'] }];

describe('a column the server newly serves (ADR-0103)', () => {
  /** Two groups of notes and a subscription without the table, all with cursors; then the app is updated with a new column. */
  async function updated(before?: (d: Device) => Promise<void>) {
    const d = await device();
    const a = await d.subscribe('notes', 'a');
    const b = await d.subscribe('notes', 'b');
    const other = await d.subscribe('other', 'x');
    await pull(d, { [a]: null, [b]: null, [other]: null }, [
      { sub: a, op: G9ERowBatchOp.Upsert, names: ['Text'], rows: [[key(1), 1, 'a1'], [key(2), 1, 'a2'], [key(3), 1, 'a3']] },
      { sub: b, op: G9ERowBatchOp.Upsert, names: ['Text'], rows: [[key(9), 1, 'b9']] },
    ]);
    await before?.(d);
    await d.update(['Text', 'Extra']);
    return { d, a, b, other };
  }
  const extra = async (d: Device) => (await d.run('SELECT Extra FROM Note ORDER BY Id')).map((r) => r[0]);

  it('is asked for until every subscription that holds its rows brought it, and only in runs that can', async () => {
    const { d, a, b, other } = await updated();
    // The run that lost it: one without the table.
    expect((await pull(d, { [other]: 'c' }, [])).backfills).toEqual([]);
    expect(await d.state.store.getPendingBackfills()).toEqual(asked);

    const first = await pull(d, { [a]: 'c' }, [{ sub: a, op: G9ERowBatchOp.Backfill, names: ['Extra'], rows: [[key(1), 1, 'x1'], [key(2), 1, null], [key(3), 1, 'x3']] }]);
    expect(first.backfills).toEqual(asked);
    // An open screen is told which rows changed, and only those.
    expect(first.report.changedKeys).toEqual({ Note: [key(1), key(3)] });
    expect(await extra(d)).toEqual(['x1', null, 'x3', null]);
    expect(await d.state.store.getPendingBackfills(undefined, [a])).toEqual([]); // not downloaded again by every run of a
    expect(await d.state.store.getPendingBackfills(undefined, [a, b])).toEqual(asked);

    // The progress survives a restart; b completes it.
    await d.update(['Text', 'Extra']);
    expect(await d.state.store.getPendingBackfills(undefined, [a])).toEqual([]);
    await pull(d, { [b]: 'c' }, [{ sub: b, op: G9ERowBatchOp.Backfill, names: ['Extra'], rows: [[key(9), 1, 'x9']] }]);
    expect(await extra(d)).toEqual(['x1', null, 'x3', 'x9']);
    expect(await d.state.store.getPendingBackfills()).toEqual([]);
    expect(await d.run("SELECT value FROM g9_meta WHERE key = 'backfill_covered'")).toEqual([[null]]);
  });

  it('a subscription downloaded whole covers itself; one that is gone is not waited for', async () => {
    const { d, a, b } = await updated();
    await d.run('UPDATE g9_subscriptions SET cursor = NULL WHERE key = ?1', [a]);
    expect(await d.state.store.getPendingBackfills(undefined, [a])).toEqual([]);
    await pull(d, { [a]: null }, [{ sub: a, op: G9ERowBatchOp.Upsert, names: ['Text', 'Extra'], rows: [[key(1), 1, 'a1', 'x1'], [key(2), 1, 'a2', 'x2'], [key(3), 1, 'a3', 'x3']] }]);
    expect(await extra(d)).toEqual(['x1', 'x2', 'x3', null]);
    expect(await d.state.store.getPendingBackfills()).toEqual(asked);
    await d.run('DELETE FROM g9_subscriptions WHERE key = ?1', [b]);
    await pull(d, { [a]: 'c' }, []);
    expect(await d.state.store.getPendingBackfills()).toEqual([]);
  });

  it('fills rows with unsent changes, but never a value the user gave that column', async () => {
    const { d, a } = await updated();
    await d.run("UPDATE Note SET Text = 'mine' WHERE Id = ?1", [key(1)]);
    await d.run("UPDATE Note SET Extra = 'typed' WHERE Id = ?1", [key(2)]);
    const { report } = await pull(d, { [a]: 'c' }, [{ sub: a, op: G9ERowBatchOp.Backfill, names: ['Extra'], rows: [[key(1), 1, 'x1'], [key(2), 1, 'x2'], [key(3), 1, 'x3']] }]);
    expect(await d.run('SELECT Text, Extra FROM Note WHERE Id < ?1 ORDER BY Id', [key(4)])).toEqual([['mine', 'x1'], ['a2', 'typed'], ['a3', 'x3']]);
    expect(report.changedKeys).toEqual({ Note: [key(1), key(3)] });
    expect(await d.run('SELECT dirty, dirty_mask FROM g9_rows WHERE pk < ?1 ORDER BY pk', [key(4)])).toEqual([[1, 1], [1, 2], [0, 0]]);
  });

  it('a change left unsent by the old app does not send the new column empty', async () => {
    const { d } = await updated(async (x) => {
      await x.run("UPDATE Note SET Text = 'offline' WHERE Id = ?1", [key(1)]);
      await x.run("INSERT INTO Note (Id, Text) VALUES (?1, 'new here')", [key(20)]);
    });
    // The downloaded row sends what the old app knew; the device's own row sends every column.
    expect(await d.run('SELECT pk, dirty_mask FROM g9_rows WHERE dirty = 1 ORDER BY pk')).toEqual([[key(1), 1], [key(20), 3]]);
  });
});

describe('a waiting row that was edited (ADR-0107)', () => {
  it('a database that is stuck now is opened, its push is built, and a row that cannot be written is refused alone', async () => {
    const d = await device();
    const a = await d.subscribe('notes', 'a');
    await pull(d, { [a]: null }, [{ sub: a, op: G9ERowBatchOp.Upsert, names: ['Text'], rows: [[key(1), 4, 'a1'], [key(2), 9, 'a2'], [key(3), 6, 'a3']] }]);
    // As 1.5.32-1.6.0-rc.3 left it: no base_ver column, a marked row edited, another marked row deleted.
    await d.run('ALTER TABLE g9_rows DROP COLUMN base_ver');
    await d.run('UPDATE g9_rows SET server_ver = -1 WHERE pk IN (?1, ?2)', [key(1), key(3)]);
    await d.run("UPDATE Note SET Text = 'mine' WHERE Id = ?1", [key(1)]);
    await d.run("INSERT INTO Note (Id, Text) VALUES ('no guid', 'x')");
    await d.run('DELETE FROM Note WHERE Id = ?1', [key(3)]);
    await d.update(['Text']);

    expect((await d.state.store.readBaselessRows()).map((r) => r.key)).toEqual([key(1), key(3)]);
    await d.state.store.learnBases('farm.Note', [{ key: key(1), version: '9007199254740993' }]);
    expect((await d.state.store.readBaselessRows()).map((r) => r.key)).toEqual([key(3)]);
    const batch = await d.state.store.buildPushBatch(hello(['Text']).tables, 100, 1_000_000);
    expect([batch?.rowCount, batch?.rejectedLocally]).toEqual([2, 1]);
    const reader = await openRowBatch(batch!.frames[0]!);
    const sent: [string, string][] = [];
    while (reader.nextSection()) while (reader.readRow()) sent.push([reader.key, reader.baseVersion.toString()]);
    expect(sent).toEqual([[key(1), '9007199254740992'], [key(3), '9']]); // learnt (as a number), and the highest version seen
    expect((await d.state.store.getRejections()).map((r) => r.key)).toEqual(['no guid']);
  });
});

describe('housekeeping after a run (ADR-0104)', () => {
  async function loaded() {
    const seen: string[] = [];
    const base = nodeSqliteDriver();
    const driver: G9SqliteDriver = {
      ...base,
      run: (session, statements, options) => {
        for (const s of statements) if (/ANALYZE|optimize|wal_checkpoint/i.test(s.sql)) seen.push(s.sql);
        return base.run(session, statements, options);
      },
    };
    const d = await device({ driver, maintenanceAfterRows: 100 });
    const a = await d.subscribe('notes', 'a');
    const rows = Array.from({ length: 2000 }, (_, i) => [key(i), 1, 'n' + (i % 5)] as [string, number, string]);
    const load = () => pull(d, { [a]: 'c' }, [{ sub: a, op: G9ERowBatchOp.Upsert, names: ['Text'], rows }]);
    return { d, seen, load };
  }

  it('the apply only leaves a mark, which a restart keeps; maintain does it once, statistics at most daily', async () => {
    const { d, seen, load } = await loaded();
    await load();
    expect(seen).toEqual([]);
    await d.update(['Text']);
    expect(await d.state.store.maintain()).toBe(true);
    expect(seen.filter((s) => /optimize\(3\)/.test(s)).length).toBe(1);
    expect(seen.filter((s) => /checkpoint/.test(s)).length).toBe(1);
    seen.length = 0;
    await d.state.store.maintain();
    expect(seen).toEqual([]); // nothing due
    await load();
    await d.state.store.maintain();
    expect(seen.map((s) => /checkpoint/.test(s))).toEqual([true]); // due, but the statistics are of today
  });

  it('stops before its next step when a run waits, holding no lock, and goes on after it', async () => {
    const { d, seen, load } = await loaded();
    await load();
    expect(await d.state.store.maintain(() => true)).toBe(false);
    expect(seen).toEqual([]);
    let asks = 0;
    expect(await d.state.store.maintain(() => ++asks > 1)).toBe(false);
    expect(seen.some((s) => /checkpoint/.test(s))).toBe(false);
    expect(await d.state.store.maintain()).toBe(true);
    expect(seen.some((s) => /checkpoint/.test(s))).toBe(true);
  });

  it('the engine reports the run first', async () => {
    const { d } = await loaded();
    const order: string[] = [];
    let release: () => void = () => undefined;
    (d.state.store as unknown as G9SyncClientStore).maintain = async () => {
      order.push('maintain');
      await new Promise<void>((r) => (release = r));
      return true;
    };
    const failing = { isConnected: false, onChangesAvailable: () => () => undefined, connect: async () => { throw new G9SyncException(G9SyncErrorCodes.Unauthorized, 'no'); } } as unknown as G9SyncTransport;
    const engine = new G9SyncEngine(d.state.store, failing, build(['Text']), { pullOnChangesAvailable: false });
    await engine.initialize();
    engine.onRunCompleted(() => order.push('completed'));
    expect((await engine.sync()).outcome).toBe(G9ESyncOutcome.Failed);
    await vi.waitFor(() => expect(order).toEqual(['completed', 'maintain']));
    expect(engine.isRunning).toBe(false);
    release();
    await engine.dispose();
  });
});

describe('connecting (ADR-0105)', () => {
  it('a first connect that fails is retried like a later one', async () => {
    const d = await device();
    let connects = 0;
    const transport = {
      isConnected: false,
      onChangesAvailable: () => () => undefined,
      connect: async () => {
        if (++connects < 3) throw new G9SyncException(G9SyncErrorCodes.NetworkFailure, 'no route', { retryable: true });
        throw new G9SyncException(G9SyncErrorCodes.Unauthorized, 'reached');
      },
    } as unknown as G9SyncTransport;
    const engine = new G9SyncEngine(d.state.store, transport, build(['Text']), { pullOnChangesAvailable: false, retryBaseDelayMs: 1 });
    await engine.initialize();
    const result = await engine.sync();
    expect(connects).toBe(3);
    expect(result.error?.code).toBe(G9SyncErrorCodes.Unauthorized);
    await engine.dispose();
  });

  function connecting(connectTimeoutMs: number) {
    const fake = { state: HubConnectionState.Disconnected as HubConnectionState, starts: 0, aborted: 0, open: (): void => undefined };
    const client = {
      connection: fake,
      on: () => undefined,
      start: (signal: AbortSignal) =>
        new Promise<void>((resolve, reject) => {
          fake.starts++;
          signal.addEventListener('abort', () => (fake.aborted++, reject(new Error('aborted'))));
          fake.open = () => ((fake.state = HubConnectionState.Connected), resolve());
        }),
    } as unknown as G9Client;
    return { fake, transport: new G9SignalRSyncTransport({ url: 'https://sync.example/g9sync', protocol: G9ESyncHubProtocol.Json, connectTimeoutMs, createClient: () => client }) };
  }
  const outcome = (p: Promise<void>) => p.then(() => 'open', (e: G9SyncException) => (e.timedOut ? 'timed out' : e.code));

  it('every caller has its own clock on one attempt, which ends with the last of them', async () => {
    vi.useFakeTimers();
    const { fake, transport } = connecting(1000);
    const early = outcome(transport.connect());
    await vi.advanceTimersByTimeAsync(900);
    const abort = new AbortController();
    const run = outcome(transport.connect());
    const cancelled = outcome(transport.connect(abort.signal));
    abort.abort();
    expect(await cancelled).toBe(G9SyncErrorCodes.Canceled);
    await vi.advanceTimersByTimeAsync(300);
    expect(await early).toBe('timed out');
    expect([fake.starts, fake.aborted]).toEqual([1, 0]);
    fake.open();
    expect(await run).toBe('open');

    const lonely = connecting(1000);
    const only = outcome(lonely.transport.connect());
    await vi.advanceTimersByTimeAsync(1100);
    expect(await only).toBe('timed out');
    expect(lonely.fake.aborted).toBe(1);
    void lonely.transport.connect().catch(() => undefined);
    expect(lonely.fake.starts).toBe(2);
  });

  it('time asleep does not count', async () => {
    vi.useFakeTimers();
    let expired = false;
    awakeTimeout(20000, () => (expired = true));
    await vi.advanceTimersByTimeAsync(5000);
    vi.setSystemTime(Date.now() + 3600_000); // an hour asleep: the timer in flight fires late
    await vi.advanceTimersByTimeAsync(12000);
    expect(expired).toBe(false);
    await vi.advanceTimersByTimeAsync(4000);
    expect(expired).toBe(true);
  });
});
