/// <reference types="node" />
// ADR-0113 (1.9.0): persistent subscriptions beyond the 63 bits of `g9_rows.subs` keep their rows in `g9_members`. The danger is a row
// wrongly judged "held by nobody" and deleted, so the store is driven by random operations and compared with a simple model after each:
// which subscriptions hold which row, which rows are on the device with which value, what is pending, what went to quarantine.
//   G9SYNC_MEMBERS=20 = 20 times the operations; G9SYNC_MEMBERS_SEED=n = one other seed.
import { copyFileSync, existsSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { gunzipSync } from 'node:zlib';
import { afterAll, describe, expect, it } from 'vitest';
import { G9EMoveOutPolicy, G9ESyncColumnType as T } from '../src/abstractions/enums.js';
import { G9SyncErrorCodes } from '../src/abstractions/errors.js';
import { G9Long } from '../src/abstractions/long.js';
import { G9SyncParameters } from '../src/abstractions/parameters.js';
import { G9SyncClientModelBuilder } from '../src/client/model.js';
import type { G9PushBatch } from '../src/client/storeTypes.js';
import { nodeSqliteDriver } from '../src/node/index.js';
import { G9EPullPartKind, type G9DtNegotiatedTable, type G9DtPullPlan, type G9DtPushResult, type G9DtSyncChunk } from '../src/protocol/dtos.js';
import { G9ERowBatchOp } from '../src/protocol/rowBatch/format.js';
import { G9RowBatchWriter } from '../src/protocol/rowBatch/writer.js';
import { readHelloResult } from '../src/protocol/wire.js';
import type { G9SqliteDriver, G9SqlValue } from '../src/sqlite/driver.js';
import { G9SqliteSyncStore } from '../src/sqlite/store.js';

const TABLES = ['Tree', 'Note'] as const;
const model = new G9SyncClientModelBuilder()
  .table('farm.Tree', 'Tree', (t) => t.key('Id').column('Text', T.String))
  .table('farm.Note', 'Note', (t) => t.key('Id').column('Text', T.String))
  .build();
const hello = readHelloResult({
  epoch: '0f8fad5b-d9cb-469f-a165-70867728950e',
  tables: TABLES.map((n, i) => ({ tableId: i + 1, name: 'farm.' + n, keyColumn: 'Id', keyType: T.Guid, columns: [{ name: 'Text', type: T.String, nullable: true }] })),
  definitions: [{ name: 'farm', tables: ['farm.Tree', 'farm.Note'] }, { name: 'opened', tables: ['farm.Tree', 'farm.Note'], ephemeral: true, ttlSeconds: 1_000_000 }],
});
const negotiated = hello.tables as G9DtNegotiatedTable[];
const guid = (i: number): string => `00000000-0000-4000-8000-${i.toString(16).padStart(12, '0')}`;
const farm = (i: number) => new G9SyncParameters().setString('Farm', String(i));
const farmKey = (i: number): string => G9SyncParameters.buildSubscriptionKey('farm', farm(i));

const cleanups: (() => Promise<void>)[] = [];
afterAll(async () => {
  for (const c of cleanups.splice(0)) await c();
});

function randomOf(seed: number): () => number {
  let s = seed | 0;
  return () => {
    s = (s + 0x6d2b79f5) | 0;
    let t = Math.imul(s ^ (s >>> 15), 1 | s);
    t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t;
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  };
}

type Sent = [key: string, version: number, text: string];
function upserts(table: number, rows: readonly Sent[]): Uint8Array {
  const w = new G9RowBatchWriter();
  w.beginSection(G9ERowBatchOp.Upsert, table, T.Guid, [T.String]);
  for (const [key, version, text] of rows) {
    w.beginRow(key, version);
    w.writeString(text);
    w.endRow();
  }
  w.endSection();
  return w.toFrame();
}
function keysOnly(op: number, table: number, keys: readonly string[], version: number): Uint8Array {
  const w = new G9RowBatchWriter();
  w.beginSection(op, table, T.Guid, []);
  for (const k of keys) w.addKey(k, version);
  w.endSection();
  return w.toFrame();
}

/** A device whose driver can lose its power: at a chosen statement the database files are copied as they are, mid-transaction. */
async function device(options: { maskSlots?: number; setBasedApplyRows?: number; keepLostConflicts?: boolean } = {}, from?: string) {
  const dir = mkdtempSync(join(tmpdir(), 'g9sync-members-'));
  const base = nodeSqliteDriver();
  const path = join(dir, 'd.db');
  if (from) copyFileSync(from, path);
  const power = { left: -1, photo: null as string | null };
  let photos = 0;
  const driver: G9SqliteDriver = {
    ...base,
    run: async (session, statements, o) => {
      if (power.left >= 0 && power.left-- === 0) {
        power.photo = join(dir, `photo${++photos}.db`);
        for (const end of ['', '-wal']) if (existsSync(path + end)) copyFileSync(path + end, power.photo + end);
      }
      return base.run(session, statements, o);
    },
  };
  const open = async (databasePath: string, d: G9SqliteDriver) => {
    const store = new G9SqliteSyncStore({ driver: d, databasePath, ...options });
    await store.initialize(model);
    await store.saveHello(hello);
    return store;
  };
  const state = { store: await open(path, driver) };
  const session = await base.open({ path, create: true, pragmas: { busyTimeoutMs: 30000 } });
  const all = async (sql: string, params: G9SqlValue[] = []) => (await base.run(session, [{ sql, params }]))[0]!.rows;
  cleanups.push(async () => {
    await base.close(session);
    await state.store.dispose();
    rmSync(dir, { recursive: true, force: true, maxRetries: 5 });
  });
  return {
    state,
    all,
    power,
    path,
    restart: async () => {
      await state.store.dispose();
      state.store = await open(path, driver);
    },
    /** What a phone finds after the power came back at the photo. */
    revive: async <R>(use: (all: (sql: string) => Promise<readonly (readonly G9SqlValue[])[]>, store: G9SqliteSyncStore) => Promise<R>): Promise<R> => {
      const store = await open(power.photo as string, base);
      const s = await base.open({ path: power.photo as string, create: true });
      try {
        return await use(async (sql) => (await base.run(s, [{ sql, params: [] }]))[0]!.rows, store);
      } finally {
        await base.close(s);
        await store.dispose();
      }
    },
  };
}
type Device = Awaited<ReturnType<typeof device>>;

/** A pull as the engine stages and applies it; `from` null = a whole download, after which what was not delivered moves out if it was marked. */
let stage = 0;
async function pull(d: Device, sub: string, from: string | null, frames: { bytes: Uint8Array; rows: number; table: number }[]): Promise<void> {
  const store = d.state.store;
  const runId = 'r' + ++stage;
  const plan = {
    token: 't',
    parts: frames.map((f) => ({ subscriptionKey: sub, tableId: f.table, kind: from === null ? G9EPullPartKind.Snapshot : G9EPullPartKind.Delta, rows: f.rows, estimatedBytes: 0 })),
    cursors: [{ key: sub, cursor: 'c' + stage, definitionHash: 'd', authHash: 'a' }],
    skipped: [],
    totalRows: frames.reduce((n, f) => n + f.rows, 0),
    estimatedBytes: 0,
  } as unknown as G9DtPullPlan;
  const sequence = Number((await d.all('SELECT seq FROM g9_clock'))[0]![0]);
  await store.beginStagedPull({ runId, plan, createdUtcMs: Date.now(), backfills: [], generation: 'g', plannedFromCursors: { [sub]: from }, stageSequence: sequence });
  let n = 0;
  for (const f of frames) await store.stageChunk(runId, { sequence: n++, subscriptionKey: sub, rowCount: f.rows, continuation: null, payload: f.bytes, isFinal: false } as unknown as G9DtSyncChunk);
  await store.stageChunk(runId, { sequence: n, subscriptionKey: null, rowCount: 0, continuation: null, payload: null, isFinal: true } as unknown as G9DtSyncChunk);
  await store.applyStagedPull(runId, () => undefined, null);
}

/** One row as the device should see it. */
interface Row {
  table: number;
  key: string;
  text: string;
  /** Subscriptions holding it. An accepted local delete keeps them, as the metadata does. */
  holders: Set<string>;
  /** `gone` = not on the device and nothing of it pending. */
  state: 'clean' | 'edited' | 'deleted' | 'gone';
  /** The server has it. */
  known: boolean;
  waiting: boolean;
}

/** The model: plain sets, no bits, no lists. */
class Simple {
  readonly rows = new Map<string, Row>();
  readonly quarantine = new Set<string>();
  readonly subs = new Set<string>();
  static id = (table: number, key: string): string => table + ':' + key;

  row(table: number, key: string): Row {
    const id = Simple.id(table, key);
    let r = this.rows.get(id);
    if (!r) this.rows.set(id, (r = { table, key, text: '', holders: new Set(), state: 'gone', known: false, waiting: false }));
    return r;
  }

  deliver(sub: string, table: number, sent: readonly Sent[]): void {
    for (const [key, , text] of sent) {
      const r = this.row(table, key);
      r.holders.add(sub);
      if (r.state === 'edited' || r.state === 'deleted') continue;
      r.state = 'clean';
      r.text = text;
      r.known = true;
      r.waiting = false;
    }
  }

  leave(sub: string, table: number, key: string): void {
    const r = this.row(table, key);
    r.holders.delete(sub);
    this.release(r);
  }

  release(r: Row): void {
    if (r.holders.size > 0 || r.state === 'gone') return;
    if (r.state === 'edited') this.quarantine.add(Simple.id(r.table, r.key));
    r.state = 'gone';
    r.waiting = false;
  }
}

/** Everything the store says, against the model. `sample` subscriptions are also asked through the public API. */
async function same(all: (sql: string) => Promise<readonly (readonly G9SqlValue[])[]>, store: G9SqliteSyncStore, m: Simple, sample: readonly string[], context: string): Promise<void> {
  const slots = new Map<number, string>();
  for (const [key, slot, ephemeral] of await all('SELECT key, slot, ephemeral FROM g9_subscriptions')) if (!Number(ephemeral)) slots.set(Number(slot), String(key));
  expect(new Set((await all('SELECT key FROM g9_subscriptions')).map((r) => String(r[0]))), context).toEqual(m.subs);

  const held = new Map<string, Set<string>>();
  const add = (id: string, sub: string | undefined): void => {
    expect(sub, context + ': a membership of no subscription, ' + id).toBeDefined();
    let s = held.get(id);
    if (!s) held.set(id, (s = new Set()));
    s.add(sub as string);
  };
  for (const [tid, pk, slot] of await all('SELECT tid, pk, slot FROM g9_members')) add(tid + ':' + pk, slots.get(Number(slot)));
  for (const [tid, pk, key] of await all('SELECT tid, pk, sub_key FROM g9_ephemeral_rows')) add(tid + ':' + pk, String(key));
  const meta = new Map<string, readonly G9SqlValue[]>();
  for (const r of await all('SELECT tid, pk, CAST(subs AS TEXT), dirty, deleted, rejected, unconfirmed, server_ver FROM g9_rows')) {
    const id = r[0] + ':' + r[1];
    meta.set(id, r);
    const bits = G9Long.parse(String(r[2]));
    // Bit 63 says exactly "a list has it".
    expect(bits.isNegative(), `${context}: bit 63 of ${id}`).toBe(held.has(id));
    for (let b = 0; b < 63; b++) if (bits.testBit(b)) add(id, slots.get(b));
    expect(Number(r[6]), context + ': unconfirmed left behind').toBe(0);
  }
  for (const id of held.keys()) expect(meta.has(id), `${context}: a list holds ${id}, which has no metadata`).toBe(true);
  expect(Number((await all('SELECT count(*) FROM g9_members WHERE unconfirmed <> 0'))[0]![0]), context).toBe(0);

  const live = new Map<string, string>();
  for (let t = 0; t < TABLES.length; t++) for (const [id, text] of await all(`SELECT Id, Text FROM ${TABLES[t]}`)) live.set(t + 1 + ':' + id, String(text));
  const wanted = new Map<string, string>();
  for (const [id, r] of m.rows) {
    if (r.state === 'clean' || r.state === 'edited') wanted.set(id, r.text);
    const row = meta.get(id);
    if (r.holders.size > 0 || held.has(id)) expect([...(held.get(id) ?? [])].sort(), `${context}: holders of ${id}`).toEqual([...r.holders].sort());
    const dirty = row === undefined ? 0 : Number(row[3]);
    expect(dirty, `${context}: pending of ${id}`).toBe(r.state === 'edited' ? 1 : r.state === 'deleted' ? 2 : 0);
    if (row !== undefined && Number(row[4]) === 0) expect(Number(row[7]) === -1, `${context}: waiting of ${id}`).toBe(r.waiting);
  }
  expect(live, context + ': the rows on the device').toEqual(wanted);
  expect(new Set((await all('SELECT tid, pk FROM g9_quarantine')).map((r) => r[0] + ':' + r[1])), context + ': quarantine').toEqual(m.quarantine);

  for (const sub of sample) {
    const mine = [...m.rows.values()].filter((r) => r.holders.has(sub) && r.state !== 'gone');
    const pending = await store.getSubscriptionPending(sub);
    if (!m.subs.has(sub)) {
      expect(pending, context).toBeNull();
      continue;
    }
    expect(pending, `${context}: pending of ${sub}`).toEqual({ edited: mine.filter((r) => r.state === 'edited').length, deleted: mine.filter((r) => r.state === 'deleted').length, refused: 0 });
    for (let t = 0; t < TABLES.length; t++) {
      const asked = [...m.rows.values()].filter((r) => r.table === t + 1).map((r) => r.key);
      const keys = await store.getHeldKeys(sub, TABLES[t] as string, asked.map((k) => k.toUpperCase()));
      expect(keys.map((k) => k.toLowerCase()), `${context}: ${TABLES[t]} held by ${sub}`).toEqual(asked.filter((k) => mine.some((r) => r.table === t + 1 && r.key === k)));
      const digest = await store.computeDigest(sub, negotiated[t] as G9DtNegotiatedTable);
      expect(digest.counts.reduce((a, b) => a + b, 0), `${context}: digest of ${sub}`).toBe(mine.filter((r) => r.table === t + 1 && r.state !== 'deleted').length);
    }
  }

  // Every row that waits for the server's copy is found through a persistent subscription that really holds it.
  const found = new Set<string>();
  for (const group of await store.readWaitingGroups()) {
    for (const row of await store.readWaitingRows(group.id, null, 10_000)) {
      const id = row.tid + ':' + row.key;
      found.add(id);
      for (const holder of group.holders) expect(m.rows.get(id)?.holders.has(holder), `${context}: ${holder} does not hold ${id}`).toBe(true);
    }
  }
  const waits = [...m.rows.entries()].filter(([, r]) => r.waiting && r.state === 'clean' && [...r.holders].some((h) => h.startsWith('farm'))).map(([id]) => id);
  expect([...found].sort(), context + ': waiting rows').toEqual(waits.sort());
}

/** One random operation, on the store and on the model. */
async function step(d: Device, m: Simple, random: () => number, count: number, keys: number, version: number): Promise<string> {
  const { store } = d.state;
  const int = (n: number): number => Math.floor(random() * n);
  const pick = <V>(of: readonly V[]): V => of[int(of.length)] as V;
  const table = 1 + int(2);
  // Half the time one of the last subscriptions: those are the lists.
  const n = random() < 0.5 ? count - 1 - int(Math.min(count, 8)) : int(count);
  const sub = farmKey(n);
  const mine = [...m.rows.values()].filter((r) => r.table === table && r.holders.has(sub) && r.state !== 'gone');
  const some = (of: readonly Row[], most: number): Row[] => {
    const out = new Set<Row>();
    for (let i = int(most) + 1; i > 0 && of.length > 0; i--) out.add(pick(of));
    return [...out];
  };
  const sent = (most: number): Sent[] => {
    const out = new Map<string, Sent>();
    for (let i = int(most) + 1; i > 0; i--) {
      const key = guid(int(keys));
      out.set(key, [key, version, 'v' + version + '-' + int(3)]);
    }
    return [...out.values()].sort((a, b) => (a[0] < b[0] ? -1 : 1));
  };
  const local = async (sql: string, params: G9SqlValue[]): Promise<void> => {
    await d.all(sql, params);
  };
  const ensure = async (): Promise<void> => {
    if (m.subs.has(sub)) return;
    await store.ensureSubscription('farm', farm(n), false, null, false);
    m.subs.add(sub);
  };

  const what = random();
  if (what < 0.26) {
    await ensure();
    const rows = sent(random() < 0.3 ? 60 : 8); // 32 and more go set-based
    await store.applyReconcile(sub, negotiated[table - 1] as G9DtNegotiatedTable, [upserts(table, rows)], [], [], G9EMoveOutPolicy.Delete);
    m.deliver(sub, table, rows);
    return `deliver ${rows.length} to ${sub}`;
  }
  if (what < 0.36) {
    const rows = some(mine, 12);
    if (rows.length === 0) return 'nothing';
    await store.applyReconcile(sub, negotiated[table - 1] as G9DtNegotiatedTable, [], [], rows.map((r) => r.key), G9EMoveOutPolicy.Delete);
    for (const r of rows) m.leave(sub, table, r.key);
    return `move ${rows.length} out of ${sub}`;
  }
  if (what < 0.42) {
    // A comparison finds rows the device has already, held by others: only the membership is new.
    await ensure();
    const rows = some([...m.rows.values()].filter((r) => r.table === table && r.state !== 'gone' && r.holders.size > 0), 10);
    await store.applyReconcile(sub, negotiated[table - 1] as G9DtNegotiatedTable, [], rows.map((r) => r.key), [], G9EMoveOutPolicy.Delete);
    for (const r of rows) r.holders.add(sub);
    return `adopt ${rows.length} into ${sub}`;
  }
  if (what < 0.5) {
    // The server deleted rows, for whoever holds them.
    if (!m.subs.has(sub)) return 'nothing';
    const rows = some([...m.rows.values()].filter((r) => r.table === table && r.state !== 'gone' && r.holders.size > 0), 5);
    if (rows.length === 0) return 'nothing';
    await store.applyReconcile(sub, negotiated[table - 1] as G9DtNegotiatedTable, [keysOnly(G9ERowBatchOp.Tombstone, table, rows.map((r) => r.key), version)], [], [], G9EMoveOutPolicy.Delete);
    for (const r of rows) {
      if (r.state !== 'clean') continue;
      r.state = 'gone';
      r.waiting = false;
      r.holders.clear();
    }
    return `tombstones ${rows.length}`;
  }
  if (what < 0.6) {
    // Handed over to a snapshot: what it does not bring has left the scope.
    if (!m.subs.has(sub)) return 'nothing';
    await store.markForSnapshot(sub, negotiated);
    const frames: { bytes: Uint8Array; rows: number; table: number }[] = [];
    const brought = new Set<string>();
    for (const t of [1, 2]) {
      const rows = sent(40);
      frames.push({ bytes: upserts(t, rows), rows: rows.length, table: t });
      for (const r of rows) brought.add(Simple.id(t, r[0]));
      m.deliver(sub, t, rows);
    }
    await pull(d, sub, null, frames);
    for (const [id, r] of m.rows) if (r.holders.has(sub) && r.state !== 'gone' && !brought.has(id)) m.leave(sub, r.table, r.key);
    return `snapshot of ${sub}`;
  }
  if (what < 0.66) {
    if (!m.subs.has(sub)) return 'nothing';
    await store.removeSubscription(sub, G9EMoveOutPolicy.Delete);
    m.subs.delete(sub);
    for (const r of m.rows.values()) if (r.holders.delete(sub)) m.release(r);
    return `remove ${sub}`;
  }
  if (what < 0.7) {
    // An opened document: the ephemeral subscriptions share bit 63 with the lists.
    const p = new G9SyncParameters().setString('Doc', String(int(4)));
    const key = G9SyncParameters.buildSubscriptionKey('opened', p);
    if (m.subs.has(key) && random() < 0.5) {
      await store.removeSubscription(key, G9EMoveOutPolicy.Delete);
      m.subs.delete(key);
      for (const r of m.rows.values()) if (r.holders.delete(key)) m.release(r);
      return `close ${key}`;
    }
    await store.ensureSubscription('opened', p, true, 1e9, false);
    m.subs.add(key);
    const rows = sent(6);
    await store.applyReconcile(key, negotiated[table - 1] as G9DtNegotiatedTable, [upserts(table, rows)], [], [], G9EMoveOutPolicy.Delete);
    m.deliver(key, table, rows);
    return `open ${key}`;
  }
  if (what < 0.8) {
    const rows = some([...m.rows.values()].filter((r) => r.table === table && (r.state === 'clean' || r.state === 'edited')), 3);
    for (const r of rows) {
      r.text = 'mine' + version;
      r.state = 'edited';
      await local(`UPDATE ${TABLES[table - 1]} SET Text = ?1 WHERE Id = ?2`, [r.text, r.key]);
    }
    return `edit ${rows.length}`;
  }
  if (what < 0.84) {
    const r = m.row(table, guid(keys + int(keys)));
    if (r.state !== 'gone') return 'nothing';
    r.state = 'edited';
    r.text = 'new' + version;
    await local(`INSERT INTO ${TABLES[table - 1]} (Id, Text) VALUES (?1, ?2)`, [r.key, r.text]);
    return 'insert';
  }
  if (what < 0.89) {
    const r = some([...m.rows.values()].filter((x) => x.table === table && (x.state === 'clean' || x.state === 'edited')), 1)[0];
    if (!r) return 'nothing';
    // A row the server never saw and nobody holds is simply forgotten.
    const ver = Number((await d.all('SELECT server_ver FROM g9_rows WHERE tid = ?1 AND pk = ?2', [table, r.key]))[0]?.[0] ?? 0);
    r.state = ver === 0 && r.holders.size === 0 && r.state === 'edited' ? 'gone' : 'deleted';
    await local(`DELETE FROM ${TABLES[table - 1]} WHERE Id = ?1`, [r.key]);
    return 'delete ' + r.key;
  }
  if (what < 0.94) {
    // A push the server accepts whole.
    const batch = await store.buildPushBatch(negotiated, 5000, 1 << 24);
    if (batch === null) return 'nothing';
    const pending = [...m.rows.values()].filter((r) => r.state === 'edited' || r.state === 'deleted');
    const accepted = [1, 2].map((t) => {
      const of = pending.filter((r) => r.table === t);
      return { tableId: t, keys: of.map((r) => r.key), versions: of.map(() => version), deleted: of.map((r) => r.state === 'deleted') };
    });
    await store.applyPushResult(batch, { batchId: batch.batchId, alreadyApplied: false, accepted, rejections: [], conflicts: [], canonicalFrames: [], commandResults: [] } as unknown as G9DtPushResult);
    for (const r of pending) {
      if (r.state === 'deleted') r.waiting = false;
      r.state = r.state === 'deleted' ? 'gone' : 'clean';
      r.known = true;
    }
    return `push ${pending.length}`;
  }
  if (what < 0.97) {
    const rows = some([...m.rows.values()].filter((r) => r.table === table && r.state !== 'gone'), 20);
    await store.refetchRows(TABLES[table - 1] as string, rows.map((r) => r.key));
    for (const r of rows) if (r.state === 'clean' && r.holders.size > 0) r.waiting = true;
    return `refetch ${rows.length}`;
  }
  if (what < 0.985) {
    await store.purgeDeletedFeed(0);
    // The newest tombstone stays; the others' metadata is gone, and with it who held them.
    const left = new Set((await d.all('SELECT tid, pk FROM g9_rows')).map((r) => r[0] + ':' + r[1]));
    for (const [id, r] of m.rows) if (r.state === 'gone' && !left.has(id)) r.holders.clear();
    return 'purge';
  }
  await d.restart();
  return 'restart';
}

const TIMES = Math.max(1, Number(process.env.G9SYNC_MEMBERS ?? 1));
const SEED = Number(process.env.G9SYNC_MEMBERS_SEED ?? 20261230);

describe('any number of persistent subscriptions (ADR-0113)', () => {
  for (const count of [10, 63, 64, 220, 500]) {
    it(`random operations at ${count} subscriptions leave what a simple model says, also after the power went mid-way`, async () => {
      const random = randomOf(SEED + count);
      const d = await device();
      const m = new Simple();
      for (let i = 0; i < count; i++) {
        await d.state.store.ensureSubscription('farm', farm(i), false, null, false);
        m.subs.add(farmKey(i));
      }
      const slots = (await d.all('SELECT slot FROM g9_subscriptions ORDER BY slot')).map((r) => Number(r[0]));
      expect(slots).toEqual(Array.from({ length: count }, (_, i) => (i < 63 ? i : i + 1)));
      const log: string[] = [];
      const sample = (): string[] => [farmKey(Math.floor(random() * count)), farmKey(count - 1 - Math.floor(random() * Math.min(count, 8)))];
      let photos = 0;
      let listed = 0;
      for (let i = 1; i <= 140 * TIMES; i++) {
        // Every fourth operation the power goes at a random statement: the photo is the state before it, or the state after it.
        const before = i % 4 === 0 ? structuredCloneOf(m) : null;
        d.power.photo = null;
        if (before) d.power.left = Math.floor(random() * 25);
        log.push(await step(d, m, random, count, 90, i + 1));
        d.power.left = -1;
        listed = Math.max(listed, Number((await d.all('SELECT count(*) FROM g9_members'))[0]![0]));
        const context = `seed ${SEED} at ${count}, operation ${i} (${log.slice(-3).join('; ')})`;
        await same(d.all, d.state.store, m, sample(), context);
        if (before && d.power.photo !== null && !/^(restart|purge|open|edit|insert|delete|snapshot)/.test(log[log.length - 1] as string)) {
          photos++;
          await d.revive(async (all, store) => {
            try {
              await same(all, store, before, [], context + ', the photo');
            } catch (error) {
              // An operation is one transaction (a subscription added just before it is its own): before it, or - the photo after its commit - after it.
              const subs = new Set((await all('SELECT key FROM g9_subscriptions')).map((r) => String(r[0])));
              for (const s of m.subs) if (subs.has(s)) before.subs.add(s);
              try {
                await same(all, store, before, [], context + ', the photo');
              } catch {
                await same(all, store, m, [], context + ', the photo after: ' + String(error).slice(0, 300));
              }
            }
          });
        }
      }
      expect(photos).toBeGreaterThan(5);
      expect((await d.all('PRAGMA integrity_check'))[0]![0]).toBe('ok');
      if (count > 63) expect(listed).toBeGreaterThan(0);
      else expect(listed).toBe(0);
    }, 60_000 + 120_000 * TIMES);
  }

  for (const setBasedApplyRows of [32, 0]) {
    it(`the same operations with bits and with lists leave the same database (set-based from ${setBasedApplyRows})`, async () => {
      const devices = [await device({ setBasedApplyRows }), await device({ setBasedApplyRows, maskSlots: 0 }), await device({ setBasedApplyRows, maskSlots: 3 })];
      const dumps = [];
      for (const d of devices) {
        const random = randomOf(SEED);
        const m = new Simple();
        for (let i = 1; i <= 200 * TIMES; i++) await step(d, m, random, 12, 90, i + 1);
        await same(d.all, d.state.store, m, [], 'the end');
        dumps.push({
          rows: await d.all('SELECT tid, pk, server_ver, local_seq, dirty, dirty_mask, subs = 0, rejected, deleted, base_ver FROM g9_rows ORDER BY tid, pk'),
          trees: await d.all('SELECT Id, Text FROM Tree ORDER BY Id'),
          notes: await d.all('SELECT Id, Text FROM Note ORDER BY Id'),
          quarantine: await d.all('SELECT tid, pk, reason, row_json, had_pending, dirty_mask FROM g9_quarantine ORDER BY tid, pk'),
          clock: await d.all('SELECT seq FROM g9_clock'),
        });
      }
      expect(dumps[0]!.rows.length).toBeGreaterThan(50);
      expect(dumps[1]).toEqual(dumps[0]);
      expect(dumps[2]).toEqual(dumps[0]);
    }, 60_000 + 60_000 * TIMES);
  }

  it('a removed list slot is used again, and its old rows are nobody’s', async () => {
    const d = await device({ maskSlots: 1 });
    const { store } = d.state;
    for (let i = 0; i < 4; i++) await store.ensureSubscription('farm', farm(i), false, null, false);
    await store.applyReconcile(farmKey(2), negotiated[0]!, [upserts(1, [[guid(1), 1, 'a']])], [], [], G9EMoveOutPolicy.Delete);
    await store.removeSubscription(farmKey(2), G9EMoveOutPolicy.Keep);
    const again = await store.ensureSubscription('farm', farm(9), false, null, false);
    expect(again.slot).toBe(65);
    expect(await store.getHeldKeys(farmKey(9), 'Tree', [guid(1)])).toEqual([]);
    expect((await d.all('SELECT Text FROM Tree'))[0]![0]).toBe('a');
    expect(await d.all('SELECT subs FROM g9_rows')).toEqual([[0]]);
  });

  it('a conflict the device lost to a delete comes back held by the lists that held it', async () => {
    const d = await device({ maskSlots: 1, keepLostConflicts: true });
    const { store } = d.state;
    for (let i = 0; i < 3; i++) await store.ensureSubscription('farm', farm(i), false, null, false);
    for (const i of [1, 2]) await store.applyReconcile(farmKey(i), negotiated[0]!, [upserts(1, [[guid(1), 5, 'server']])], [], [], G9EMoveOutPolicy.Delete);
    await d.all("UPDATE Tree SET Text = 'mine'");
    const batch = (await store.buildPushBatch(negotiated, 100, 1 << 20)) as G9PushBatch;
    await store.applyPushResult(batch, {
      batchId: batch.batchId,
      alreadyApplied: false,
      accepted: [],
      rejections: [],
      conflicts: [{ tableId: 1, key: guid(1), code: G9SyncErrorCodes.ConflictDeleted, serverChangedMask: G9Long.MINUS_ONE, partiallyApplied: false }],
      canonicalFrames: [keysOnly(G9ERowBatchOp.Tombstone, 1, [guid(1)], 9)],
      commandResults: [],
    } as unknown as G9DtPushResult);
    expect(await d.all('SELECT Text FROM Tree')).toEqual([['mine']]);
    for (const i of [1, 2]) {
      expect(await store.getHeldKeys(farmKey(i), 'Tree', [guid(1)])).toEqual([guid(1)]);
      expect(await store.getSubscriptionPending(farmKey(i))).toEqual({ edited: 0, deleted: 0, refused: 1 });
    }
    expect(await store.getSubscriptionPending(farmKey(0))).toEqual({ edited: 0, deleted: 0, refused: 0 });
    expect(await store.getSubscriptionPending('nothing')).toBeNull();
  });

  it('a real 1.8.1 database with 63 subscriptions and unsent changes goes on in place, and takes the 64th', async () => {
    // Written by the published 1.8.1 packages: test/fixtures/make-1.8.1.mjs.
    const packed = readFileSync(new URL('./fixtures/store-1.8.1.db.gz', import.meta.url));
    const dir = mkdtempSync(join(tmpdir(), 'g9sync-181-'));
    cleanups.push(async () => rmSync(dir, { recursive: true, force: true }));
    const file = join(dir, 'old.db');
    writeFileSync(file, gunzipSync(packed));
    const reader = nodeSqliteDriver();
    const s = await reader.open({ path: file, create: true });
    const read = async (sql: string) => (await reader.run(s, [{ sql, params: [] }]))[0]!.rows;
    expect(await read("SELECT count(*) FROM sqlite_master WHERE name = 'g9_members'")).toEqual([[0]]);
    const ROWS = 'SELECT tid, pk, server_ver, local_seq, dirty, dirty_mask, CAST(subs AS TEXT), rejected, deleted, base_ver FROM g9_rows ORDER BY tid, pk';
    const before = [await read(ROWS), await read('SELECT * FROM Tree ORDER BY Id'), await read('SELECT * FROM Note ORDER BY Id'), await read('SELECT key, slot, cursor FROM g9_subscriptions ORDER BY key')];
    await reader.close(s);

    const d = await device({}, file);
    const { store } = d.state;
    expect([await d.all(ROWS), await d.all('SELECT * FROM Tree ORDER BY Id'), await d.all('SELECT * FROM Note ORDER BY Id'), await d.all('SELECT key, slot, cursor FROM g9_subscriptions ORDER BY key')]).toEqual(before);
    const pending = await store.getPendingSummary();
    expect(pending.totalRows).toBe(3);
    // Held by farm 62, and shared with the new one.
    const shared = (await d.all('SELECT pk FROM g9_rows WHERE tid = 1 AND dirty = 0 AND deleted = 0 AND (subs >> 62) & 1 = 1 ORDER BY pk LIMIT 1'))[0]![0] as string;
    const added = await store.ensureSubscription('farm', farm(63), false, null, false);
    expect(added.slot).toBe(64);
    await pull(d, added.key, null, [{ bytes: upserts(1, [[shared, 900, 'both'], [guid(5000), 900, 'only the new one']]), rows: 2, table: 1 }]);
    await store.removeSubscription(farmKey(62), G9EMoveOutPolicy.Delete);
    expect(await d.all(`SELECT Text FROM Tree WHERE Id = '${shared}'`)).toEqual([['both']]);
    await store.removeSubscription(added.key, G9EMoveOutPolicy.Delete);
    expect(await d.all(`SELECT Text FROM Tree WHERE Id IN ('${shared}', '${guid(5000)}')`)).toEqual([]);
    const batch = (await store.buildPushBatch(negotiated, 100, 1 << 20)) as G9PushBatch;
    expect(batch.rowCount).toBe(3);
  });
});

function structuredCloneOf(m: Simple): Simple {
  const out = new Simple();
  for (const [id, r] of m.rows) out.rows.set(id, { ...r, holders: new Set(r.holders) });
  for (const q of m.quarantine) out.quarantine.add(q);
  for (const s of m.subs) out.subs.add(s);
  return out;
}
