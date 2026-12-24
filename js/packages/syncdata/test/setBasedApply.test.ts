/// <reference types="node" />
import { mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { afterAll, describe, expect, it } from 'vitest';
import { G9ESyncColumnType } from '../src/abstractions/enums.js';
import { G9Long } from '../src/abstractions/long.js';
import { G9SyncParameters } from '../src/abstractions/parameters.js';
import { G9SyncClientModelBuilder } from '../src/client/model.js';
import { nodeSqliteDriver } from '../src/node/index.js';
import { G9ERowBatchOp } from '../src/protocol/rowBatch/format.js';
import { G9RowBatchWriter } from '../src/protocol/rowBatch/writer.js';
import { readHelloResult } from '../src/protocol/wire.js';
import { applyFrame, beginApply, endApply } from '../src/sqlite/apply.js';
import type { G9SqliteDriver, G9SqlValue } from '../src/sqlite/driver.js';
import { G9SqliteSyncStore } from '../src/sqlite/store.js';
import { carried } from '../src/sqlite/upsertChunk.js';

// ADR-0108: a frame's rows as one text leave EXACTLY the database the row path leaves. The same random frames go into two stores, one of
// them row by row (setBasedApplyRows: 0), and everything is compared: values with their storage class, g9_rows with the local
// sequences, the clock, the report.

const T = G9ESyncColumnType;
const COLUMNS: [string, G9ESyncColumnType][] = [['Flag', T.Boolean], ['Small', T.Int32], ['Big', T.Int64], ['Real', T.Double], ['Price', T.Decimal], ['Text', T.String], ['Ref', T.Guid], ['At', T.DateTime], ['Span', T.TimeSpan]];
const model = new G9SyncClientModelBuilder()
  .table('farm.Row', 'Row', (t) => COLUMNS.reduce((x, [n, type]) => x.column(n, type), t.key('Id')))
  .table('farm.Num', 'Num', (t) => t.key('Id', T.Int64).column('Text', T.String).column('Real', T.Double))
  .table('farm.Raw', 'Raw', (t) => t.key('Id').column('Data', T.Bytes).column('Text', T.String))
  .build();
const hello = readHelloResult({
  epoch: '0f8fad5b-d9cb-469f-a165-70867728950e',
  tables: [
    { tableId: 1, name: 'farm.Row', keyColumn: 'Id', keyType: T.Guid, columns: COLUMNS.map(([name, type]) => ({ name, type, nullable: true })) },
    { tableId: 2, name: 'farm.Num', keyColumn: 'Id', keyType: T.Int64, columns: [{ name: 'Text', type: T.String, nullable: true }, { name: 'Real', type: T.Double, nullable: true }] },
    { tableId: 3, name: 'farm.Raw', keyColumn: 'Id', keyType: T.Guid, columns: [{ name: 'Data', type: T.Bytes, nullable: true }, { name: 'Text', type: T.String, nullable: true }] },
  ],
  definitions: [{ name: 'rows', tables: ['farm.Row', 'farm.Num', 'farm.Raw'] }],
});

let seed = 20261225;
const random = (): number => {
  seed = (Math.imul(seed ^ (seed >>> 15), 0x2c1b3c6d) + 0x9e3779b9) | 0;
  let t = seed;
  t = Math.imul(t ^ (t >>> 12), 0x297a2d39);
  return ((t ^ (t >>> 15)) >>> 0) / 4294967296;
};
const pick = <V>(...of: V[]): V => of[Math.floor(random() * of.length)] as V;
const guid = (i: number): string => `00000000-0000-4000-8000-${i.toString(16).padStart(12, '0')}`;
const VIEW = new DataView(new ArrayBuffer(8));
const anyDouble = (): number => {
  VIEW.setUint32(0, Math.floor(random() * 4294967296));
  VIEW.setUint32(4, Math.floor(random() * 4294967296));
  const v = VIEW.getFloat64(0);
  return Number.isFinite(v) ? v : 0.1;
};
const double = (): number =>
  pick(() => random() * 180, () => anyDouble(), () => Math.round(random() * 1000) / 10, () => pick(0, -0, 1e300, 5e-324, 2 ** 53, 2 ** 60 + 4096, 1 / 3, -1e-7 / 3, 123456789012345680000), () => random() * 1e-9)();
const text = (): string => pick('', 'a', "it's \"quoted\" \\ and /", 'سلام ۱۲۳', '😀 line\nbreak\ttab', '12', '1e5', '0012', 'null', '[1,2]', 'x'.repeat(300), 'nul \u0000 inside', '\u2028\u2029\u007f');
const long = (): G9Long => pick(G9Long.fromNumber(Math.floor(random() * 1000)), G9Long.parse('9223372036854775807'), G9Long.parse('-9223372036854775808'), G9Long.parse('9007199254740993'), G9Long.fromNumber(-5));

type Write = (w: G9RowBatchWriter) => void;
const orNull = (f: Write): Write => (random() < 0.15 ? (w) => w.writeNull() : f);
const VALUES: { [type: number]: () => Write } = {
  [T.Boolean]: () => { const v = random() < 0.5; return (w) => w.writeBoolean(v); },
  [T.Int32]: () => { const v = Math.floor((random() - 0.5) * 4294967295); return (w) => w.writeInt32(v); },
  [T.Int64]: () => { const v = long(); return (w) => w.writeInt64(v); },
  [T.Double]: () => { const v = double(); return (w) => w.writeDouble(v); },
  [T.Decimal]: () => { const v = pick('0', '1.10', '-12345.678901', '79228162514264337593543950335', '0.0000000000000000000000000001', '3.3333333333333333333'); return (w) => w.writeDecimal(v); },
  [T.String]: () => { const v = text(); return (w) => w.writeString(v); },
  [T.Guid]: () => { const v = guid(Math.floor(random() * 1e6)); return (w) => w.writeGuid(v); },
  [T.DateTime]: () => { const v = G9Long.parse('638000000000000000').add(G9Long.fromNumber(Math.floor(random() * 1e15))); return (w) => w.writeDateTime({ ticks: v, kind: 0 }); },
  [T.TimeSpan]: () => { const v = long(); return (w) => w.writeTimeSpan(v); },
  [T.Bytes]: () => { const v = new Uint8Array([1, 0, Math.floor(random() * 255)]); return (w) => w.writeBytes(v); },
};

interface Row { key: string; version: G9Long; cells: Write[] }
const KEYED: { [table: number]: { type: number; columns: number[]; key: (i: number) => string } } = {
  1: { type: T.Guid, columns: COLUMNS.map((c) => c[1]), key: guid },
  2: { type: T.Int64, columns: [T.String, T.Double], key: (i) => (i === 0 ? '9223372036854775807' : i === 1 ? '-7' : String(i)) },
  3: { type: T.Guid, columns: [T.Bytes, T.String], key: guid },
};
function frame(table: number, rows: Row[]): Uint8Array {
  const w = new G9RowBatchWriter();
  const shape = KEYED[table]!;
  w.beginSection(G9ERowBatchOp.Upsert, table, shape.type, shape.columns);
  for (const r of rows) {
    w.beginRow(r.key, r.version);
    for (const c of r.cells) c(w);
    w.endRow();
  }
  w.endSection();
  return w.toFrame();
}
const row = (table: number, i: number): Row => ({
  key: KEYED[table]!.key(i),
  version: pick(G9Long.fromNumber(Math.floor(random() * 50)), G9Long.parse('9007199254740999')),
  cells: KEYED[table]!.columns.map((type) => orNull(VALUES[type]!())),
});

const cleanups: (() => Promise<void>)[] = [];
afterAll(async () => {
  for (const c of cleanups.splice(0)) await c();
});

async function device(setBasedApplyRows: number, prepare: string[] = []) {
  const dir = mkdtempSync(join(tmpdir(), 'g9sync-set-'));
  const base = nodeSqliteDriver();
  let statements = 0;
  const driver: G9SqliteDriver = { ...base, run: (s, a, o) => ((statements += a.length), base.run(s, a, o)) };
  const databasePath = join(dir, 'd.db');
  const session = await base.open({ path: databasePath, create: true });
  const all = async (sql: string, params: G9SqlValue[] = []) => (await base.run(session, [{ sql, params }]))[0]!.rows;
  for (const sql of prepare) await all(sql);
  const store = new G9SqliteSyncStore({ driver, databasePath, setBasedApplyRows, maxChangedKeysPerTable: 150 });
  await store.initialize(model);
  await store.saveHello(hello);
  cleanups.push(async () => {
    await base.close(session);
    await store.dispose();
    rmSync(dir, { recursive: true, force: true });
  });
  const reports: unknown[] = [];
  return {
    store,
    all,
    reports,
    count: () => statements,
    apply: async (frames: { bytes: Uint8Array; sub: string | null }[], changedAfter: number | null = null) => {
      const connection = store.writer();
      await connection.transaction('immediate', async () => {
        const context = await beginApply(store, connection, changedAfter === null ? {} : { changedAfterSequence: changedAfter });
        for (const f of frames) await applyFrame(store, context, f.bytes, f.sub);
        await endApply(context);
        const r = context.report;
        reports.push([r.upserts, r.unchangedRows, r.skippedDirty, r.moveOuts, JSON.stringify(r.changedKeys), context.rows]);
      });
    },
    dump: async () => {
      const out: { [name: string]: unknown } = { reports };
      for (const [name, columns] of [['Row', ['Id', ...COLUMNS.map((c) => c[0])]], ['Num', ['Id', 'Text', 'Real']], ['Raw', ['Id', 'Data', 'Text']]] as [string, string[]][]) {
        // hex and printf('%!.20g') show what equality of JavaScript values could hide: storage class, bytes and the last bit of a real.
        out[name] = await all(`SELECT ${columns.map((c) => `typeof("${c}") || ':' || CASE typeof("${c}") WHEN 'real' THEN printf('%!.20g', "${c}") WHEN 'blob' THEN hex("${c}") ELSE coalesce(hex(CAST("${c}" AS TEXT)), '') END`).join(', ')} FROM ${name} ORDER BY Id`);
      }
      out['rows'] = await all('SELECT tid, pk, CAST(server_ver AS TEXT), typeof(server_ver), local_seq, dirty, dirty_mask, CAST(subs AS TEXT), rejected, deleted, unconfirmed, base_ver FROM g9_rows ORDER BY tid, pk');
      out['clock'] = await all('SELECT seq FROM g9_clock');
      out['ephemeral'] = await all('SELECT * FROM g9_ephemeral_rows ORDER BY 1, 2, 3');
      out['left'] = await all('SELECT count(*) FROM g9_ctx WHERE applying = 1');
      return out;
    },
  };
}

describe('set-based apply (ADR-0108)', () => {
  it('random frames leave the database, the clock and the report of the row path', async () => {
    const a = await device(0);
    const b = await device(1);
    const both = [a, b];
    const subs: string[] = [];
    for (let i = 0; i < 60; i++) {
      for (const d of both) subs[i] = (await d.store.ensureSubscription('rows', new G9SyncParameters().setInt32('N', i), i === 59, i === 59 ? 60000 : null, false)).key;
    }
    let last: Row[] = [];
    for (let round = 0; round < 24; round++) {
      // Slots past 53 are no plain number, the last subscription is ephemeral, null is a push's canonical answer.
      const sub = pick(subs[0]!, subs[1]!, subs[54]!, subs[57]!, subs[58]!, subs[59]!, null);
      const frames: { bytes: Uint8Array; sub: string | null }[] = [];
      for (const table of [1, 2, 3]) {
        const rows = Array.from({ length: pick(1, 3, 40, 260) }, () => row(table, Math.floor(random() * 300))); // some keys come twice
        frames.push({ bytes: frame(table, rows), sub });
        if (table === 1) {
          if (random() < 0.6 && last.length > 0) frames.push({ bytes: frame(1, last), sub: pick(sub, subs[1]!) }); // the same rows again: unchanged
          last = rows;
        }
      }
      // What the apply must leave alone or bring back: a user's edit, a delete, an unconfirmed or a rejected row.
      const some = guid(Math.floor(random() * 300));
      const other = guid(Math.floor(random() * 300));
      const kind = Math.floor(random() * 5);
      let after: number | null = null;
      for (const d of both) {
        if (kind === 0) await d.all("UPDATE Row SET Text = 'mine' WHERE Id IN (?1, ?2)", [some, other]);
        if (kind === 1) await d.all('DELETE FROM Row WHERE Id = ?1', [some]);
        if (kind === 2) await d.all('UPDATE g9_rows SET unconfirmed = subs WHERE tid = 1');
        if (kind === 3) await d.all('UPDATE g9_rows SET deleted = 1, server_ver = -1 WHERE pk = ?1', [other]);
        if (kind === 4) {
          after = Number((await d.all('SELECT seq FROM g9_clock'))[0]![0]);
          await d.all("UPDATE Row SET Small = 5 WHERE Id = ?1", [some]);
          await d.all('UPDATE g9_rows SET dirty = 0, dirty_mask = 0 WHERE pk = ?1', [some]); // changed after the stage, clean now
        }
        await d.apply(frames, after);
      }
      expect(await b.dump(), `round ${round}`).toEqual(await a.dump());
    }
    expect(b.count()).toBeLessThan(a.count() * 1.2); // most of these rows cannot travel as text: no worse than row by row
  }, 120_000);

  it('ordinary rows cost a handful of statements, new, changed and unchanged', async () => {
    const plain = (i: number, change: number): Row => ({
      key: guid(i),
      version: G9Long.fromNumber(1 + change),
      cells: [(w) => w.writeBoolean(i % 2 === 0), (w) => w.writeInt32(i), (w) => w.writeInt64(i), (w) => w.writeDouble(35 + i / 7), (w) => w.writeDecimal('12.50'), (w) => w.writeString('row ' + (i % 3 === 0 ? change : 0)), (w) => w.writeGuid(guid(i)), (w) => w.writeNull(), (w) => w.writeNull()],
    });
    const devices = [await device(0), await device(32)];
    const cost: number[] = [];
    for (const d of devices) {
      const sub = (await d.store.ensureSubscription('rows', new G9SyncParameters().setInt32('N', 1), false, null, false)).key;
      const from = d.count();
      for (const change of [0, 1, 1]) await d.apply([{ bytes: frame(1, Array.from({ length: 2500 }, (_, i) => plain(i, change))), sub }]);
      cost.push(d.count() - from);
    }
    expect(await devices[1]!.dump()).toEqual(await devices[0]!.dump());
    expect(cost[0]).toBeGreaterThan(22_000);
    expect(cost[1]).toBeLessThan(250);
  }, 60_000);

  it('a table of the app’s own whose columns store a number differently goes row by row', async () => {
    const own = ['CREATE TABLE Num (Id INTEGER PRIMARY KEY, Text TEXT, Real TEXT)', 'CREATE TABLE Row (Id TEXT PRIMARY KEY COLLATE NOCASE, Flag BOOLEAN, Small NUMERIC, Big BIGINT, Real DECIMAL(9,2), Price FLOAT, Text NVARCHAR(9), Ref UNIQUEIDENTIFIER, At DATETIME, Span INT)'];
    const a = await device(0, own);
    const b = await device(1, own);
    for (let round = 0; round < 6; round++) {
      const frames = [1, 2].map((table) => ({ bytes: frame(table, Array.from({ length: 120 }, () => row(table, Math.floor(random() * 200)))), sub: null }));
      for (const d of [a, b]) await d.apply(frames);
      expect(await b.dump()).toEqual(await a.dump());
    }
  }, 60_000);

  it('a unique index refuses the same rows, and a failed apply leaves nothing', async () => {
    const bad = [row(1, 1), row(1, 2)];
    for (const n of [0, 1]) {
      const d = await device(n);
      await d.all('CREATE UNIQUE INDEX one_text ON Row (Small)');
      const same = Array.from({ length: 40 }, (_, i) => ({ ...row(1, i), cells: row(1, i).cells.map((c, k) => (k === 1 ? (w: G9RowBatchWriter) => w.writeInt32(i === 39 ? 3 : i) : c)) }));
      await expect(d.apply([{ bytes: frame(1, same), sub: null }])).rejects.toThrow(/UNIQUE/i);
      expect(await d.all('SELECT (SELECT count(*) FROM Row), (SELECT count(*) FROM g9_rows), (SELECT seq FROM g9_clock)')).toEqual([[0, 0, 0]]);
      await d.apply([{ bytes: frame(1, bad), sub: null }]);
      expect(Number((await d.all('SELECT count(*) FROM Row'))[0]![0])).toBeGreaterThan(0);
    }
  });

  it('a real is carried as an exact quotient or not at all', () => {
    let quotients = 0;
    for (let i = 0; i < 200_000; i++) {
      const v = pick(double, anyDouble, () => random())();
      const c = carried(v);
      if (Array.isArray(c)) {
        const [m, p, q] = JSON.parse(JSON.stringify(c)) as [number, number, number];
        expect(Object.is(m / p / q, v) && Number.isSafeInteger(m)).toBe(true);
        quotients++;
      } else if (c === undefined) expect(Math.abs(v) >= 2 ** 53 || Math.abs(v) < 2 ** -70).toBe(true);
      else expect(String(v).length <= 15 || Number.isSafeInteger(v)).toBe(true);
    }
    expect(quotients).toBeGreaterThan(50_000);
  });
});
