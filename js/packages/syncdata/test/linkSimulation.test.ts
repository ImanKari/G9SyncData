/// <reference types="node" />
// ADR-0111, ADR-0112: a snapshot file over links of every kind, in VIRTUAL time. The engine's own download loop, a real SQLite store and a
// server that cuts and resumes like the real one; the link decides when a message arrives, and a connection that receives nothing complete
// for 30 s is lost, as on a phone. Whatever happens, the file on the device is the server's, bit for bit, and the download ends.
// G9SYNC_SIM=5000 runs that many random links instead of the default; G9SYNC_SIM_SEED replays from a seed.
import { createHash, randomBytes } from 'node:crypto';
import { mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { brotliCompressSync, brotliDecompressSync, constants } from 'node:zlib';
import { afterAll, afterEach, describe, expect, it, vi } from 'vitest';
import { G9ESyncColumnType } from '../src/abstractions/enums.js';
import { G9SyncErrorCodes, G9SyncException } from '../src/abstractions/errors.js';
import { G9SyncEngine } from '../src/client/engine.js';
import { G9SyncClientModelBuilder } from '../src/client/model.js';
import type { G9SyncTransport } from '../src/client/transport.js';
import { nodeSqliteDriver } from '../src/node/index.js';
import { G9EPullPartKind, type G9DtPullContinuation, type G9DtPullPlan, type G9DtSnapshotFileManifest, type G9DtSyncChunk } from '../src/protocol/dtos.js';
import type { G9SnapshotFileSink } from '../src/sqlite/options.js';
import { G9SqliteSyncStore } from '../src/sqlite/store.js';

const KB = 1024;
const model = new G9SyncClientModelBuilder().table('farm.Pot', 'Pot', (t) => t.key('Id').column('Code', G9ESyncColumnType.String)).build();

interface Built {
  raw: Buffer;
  manifest: G9DtSnapshotFileManifest;
  segments: { compressed: Uint8Array; length: number; sha256: string }[];
}

const sha = (b: Uint8Array): string => createHash('sha256').update(b).digest('hex');
/** `count` segments of `segmentKb`; random bytes hardly compress, so a segment is about its raw size on the wire. */
function build(count: number, segmentKb: number): Built {
  const raw = randomBytes(count * segmentKb * KB - 777);
  const segments: Built['segments'] = [];
  for (let at = 0; at < raw.length; at += segmentKb * KB) {
    const piece = raw.subarray(at, at + segmentKb * KB);
    segments.push({ compressed: new Uint8Array(brotliCompressSync(piece, { params: { [constants.BROTLI_PARAM_QUALITY]: 0 } })), length: piece.length, sha256: sha(piece) });
  }
  return { raw, segments, manifest: { fileId: 'f', formatVersion: 1, bytes: raw.length, segmentBytes: segmentKb * KB, segments: count, sha256: sha(raw), compression: 'br', builtUtcMs: 0, tables: [] } };
}

interface Link {
  /** Bytes a second from each moment on (ms); the last one lasts. 0 = nothing passes. */
  rates: [number, number][];
  /** Moments at which the connection drops whatever the rate. */
  cuts: number[];
}

/** The virtual world: a clock, a link, a server with one file (or, after `rebuildAt`, another build of it). */
class World {
  clock = 1_000_000;
  isConnected = false;
  pulls: number[] = [];
  messages = 0;
  sent = 0;
  sizes = new Set<number>();
  /** Behaves like a server before 1.7.0. */
  old = false;
  /** Like 1.7.0: it knows sizes, not what a client holds. */
  noHeld = false;
  busy = 0;
  rebuildAt = Infinity;
  killAt = Infinity;
  firstMs = 200;
  readonly start = this.clock;
  constructor(readonly link: Link, readonly builds: Built[], readonly leadingRows = false) {}

  get now(): number {
    return this.clock - this.start;
  }
  get current(): Built {
    return this.now >= this.rebuildAt ? this.builds[1]! : this.builds[0]!;
  }
  private rate(): number {
    let rate = 0;
    for (const [from, bytes] of this.link.rates) if (this.now >= from) rate = bytes;
    return rate;
  }
  /** Lets `bytes` through; false = the connection was lost on the way (30 s without a complete message, or a cut). */
  private pass(bytes: number): boolean {
    const deadline = this.now + 30_000;
    let left = bytes + 200;
    while (left > 0) {
      const next = Math.min(deadline, ...this.link.rates.map(([t]) => t).filter((t) => t > this.now), ...this.link.cuts.filter((t) => t > this.now));
      const rate = this.rate();
      const need = rate === 0 ? Infinity : (left / rate) * 1000;
      if (this.now + need <= next) {
        this.clock += need;
        return true;
      }
      left -= (rate * (next - this.now)) / 1000;
      this.clock = this.start + next;
      if (next === deadline || this.link.cuts.includes(next)) return false;
    }
    return true;
  }
  private lost(what: string): G9SyncException {
    this.isConnected = false;
    return new G9SyncException(G9SyncErrorCodes.NetworkFailure, what, { retryable: true });
  }

  onChangesAvailable(): () => void {
    return () => undefined;
  }
  async connect(): Promise<void> {
    this.clock += 1500; // the backoff before it, and the handshake
    if (this.rate() < 300) {
      this.clock += 20_000;
      throw this.lost('no connection');
    }
    this.isConnected = true;
  }
  async *pull(_token: string, continuation: G9DtPullContinuation | null): AsyncGenerator<G9DtSyncChunk> {
    const asked = this.old ? 0 : (continuation?.fileMessageBytes ?? 0);
    this.pulls.push(continuation?.fileMessageBytes ?? 0);
    this.sizes.add(continuation?.fileMessageBytes ?? 0);
    if (this.pulls.length > 4000) throw new Error('endless');
    if (this.busy > 0) {
      this.busy--;
      this.clock += 5000;
      throw new G9SyncException(G9SyncErrorCodes.ServerBusy, 'busy', { retryable: true });
    }
    const file = this.current;
    let sequence = continuation?.nextSequence ?? 0;
    const filePart = this.leadingRows ? 1 : 0;
    let from = 0;
    const partIndex = continuation?.partIndex ?? 0;
    const send = async (chunk: G9DtSyncChunk): Promise<G9DtSyncChunk> => {
      if (!this.isConnected) throw this.lost('not connected');
      if (this.now >= this.killAt) {
        this.killAt = Infinity;
        this.isConnected = false;
        throw new Error('KILLED');
      }
      const size = chunk.payload?.length ?? 0;
      if (!this.pass(size)) throw this.lost('the connection was lost');
      this.messages++;
      this.sent += size;
      return chunk;
    };
    this.clock += this.firstMs; // the server's own part before the first message
    if (this.leadingRows && partIndex === 0) {
      yield await send({ sequence: sequence++, payload: new Uint8Array(2000), rowCount: 5, subscriptionKey: 's', isFinal: false, continuation: { partIndex: 1, afterKey: null, nextSequence: sequence }, file: null });
    }
    if (partIndex <= filePart) {
      const seg = /^seg:([0-9a-f]+):(\d+)$/.exec(continuation?.afterKey ?? '');
      if (seg && seg[1] === file.manifest.sha256) from = Number(seg[2]);
      for (let i = from; i < file.segments.length; i++) {
        const s = file.segments[i]!;
        const [heldSha, heldIndex, heldBytes] = i === from && !this.old && !this.noHeld ? (continuation?.fileHeld ?? '').split(':') : [];
        const skip = heldSha === file.manifest.sha256 && Number(heldIndex) === i && Number(heldBytes) < s.compressed.length ? Number(heldBytes) : 0;
        const body = s.compressed.subarray(skip);
        const size = asked > 0 ? Math.max(4096, asked) : body.length;
        const parts = Math.max(1, Math.ceil(body.length / size));
        for (let p = 0; p < parts; p++) {
          const lastPart = p === parts - 1;
          const lastSegment = i === file.segments.length - 1;
          yield await send({
            sequence: sequence++,
            payload: body.subarray(p * size, (p + 1) * size),
            rowCount: lastPart ? 10 : 0,
            subscriptionKey: 's',
            isFinal: false,
            continuation: lastPart ? { partIndex: lastSegment ? filePart + 1 : filePart, afterKey: lastSegment ? null : `seg:${file.manifest.sha256}:${i + 1}`, nextSequence: sequence } : null,
            file: { fileId: 'f', index: i, offset: i * file.manifest.segmentBytes, length: s.length, sha256: s.sha256, manifest: i === from && p === 0 ? file.manifest : null, part: parts > 1 ? p : 0, parts: parts > 1 ? parts : 0, at: skip },
          });
        }
      }
    }
    yield await send({ sequence, payload: null, rowCount: 0, isFinal: true });
  }
  async dispose(): Promise<void> {
    this.isConnected = false;
  }
}

let world: World | null = null;
vi.spyOn(Date, 'now').mockImplementation(() => Math.floor(world?.clock ?? 1_000_000));
const cleanups: (() => Promise<void>)[] = [];
afterEach(async () => {
  for (const c of cleanups.splice(0)) await c();
  world = null;
});
afterAll(() => vi.restoreAllMocks());

/** One device; its files live in memory, checked exactly as the Node sink checks them. */
async function device() {
  const dir = mkdtempSync(join(tmpdir(), 'g9sync-link-'));
  const files = new Map<string, Buffer>();
  let writeMs = 15;
  const sink: G9SnapshotFileSink = {
    directory: dir,
    create: async (path, size) => void files.set(path, Buffer.alloc(size)),
    writeSegment: async (path, offset, compressed, length, sha256) => {
      const raw = brotliDecompressSync(compressed);
      if (raw.length !== length || sha(raw) !== sha256) throw new Error('a wrong segment');
      raw.copy(files.get(path)!, offset);
      if (world) world.clock += writeMs;
    },
    size: async (path) => files.get(path)?.length ?? null,
    head: async (path, length) => new Uint8Array(files.get(path)!.subarray(0, length)),
    remove: async (path) => void files.delete(path),
    list: async () => Array.from(files.keys()),
  };
  const open = async () => {
    const store = new G9SqliteSyncStore({ driver: nodeSqliteDriver(), databasePath: join(dir, 'd.db'), snapshotFiles: sink });
    await store.initialize(model);
    return store;
  };
  let store = await open();
  cleanups.push(async () => {
    await store.dispose();
    rmSync(dir, { recursive: true, force: true });
  });
  let run = 0;
  /** Runs until the file is there; returns what it took. `adapt` false = whole segments, as before 1.7.0. */
  const download = async (w: World, options: { adapt?: boolean; maxRuns?: number; keepEngine?: boolean; phoneMs?: number } = {}) => {
    world = w;
    writeMs = options.phoneMs ?? 15;
    const id = String(++run).padStart(32, '0');
    const plan = {
      token: 't',
      parts: [...(w.leadingRows ? [{ subscriptionKey: 's', tableId: 1, kind: G9EPullPartKind.Snapshot, rows: 5, estimatedBytes: 0 }] : []), { subscriptionKey: 's', tableId: 1, kind: G9EPullPartKind.SnapshotFile, rows: 1, estimatedBytes: 0 }],
      cursors: [],
      skipped: [],
      totalRows: 1,
      estimatedBytes: 0,
    } as unknown as G9DtPullPlan;
    await store.beginStagedPull({ runId: id, plan, createdUtcMs: Date.now(), backfills: [], generation: 'g' + id, plannedFromCursors: {}, stageSequence: 0 });
    const lines: string[] = [];
    const engine = () => new G9SyncEngine(store, w as unknown as G9SyncTransport, model, { retryBaseDelayMs: 0, adaptFileMessages: options.adapt ?? true, pullOnChangesAvailable: false, logger: { log: (_l, i, m) => void lines.push(`${i} ${m}`) } });
    let current = engine();
    let runs = 0;
    let done = false;
    while (!done && runs < (options.maxRuns ?? 60)) {
      runs++;
      try {
        await (current as unknown as { _download: (...a: unknown[]) => Promise<unknown> })._download(id, plan, { report: () => undefined, setRowsTotal: () => undefined, finishRows: () => undefined }, new AbortController().signal);
        done = true;
      } catch (error) {
        if (error instanceof Error && error.message === 'KILLED') {
          // The app is gone: what was not durable is lost with it.
          await store.dispose();
          store = await open();
          current = engine();
        } else if (!(error instanceof G9SyncException) || !error.retryable) throw error;
        w.clock += 3000;
      }
    }
    const path = Array.from(files.keys()).find((p) => p.includes(id));
    // One build or the other, never a mixture.
    const equal = done && path !== undefined && w.builds.some((b) => sha(files.get(path)!) === b.manifest.sha256);
    if (path) files.delete(path);
    await store.discardStagedPull(id);
    return { done, equal, runs, seconds: Math.round(w.now / 100) / 10, pulls: w.pulls, messages: w.messages, sent: w.sent, sizes: Array.from(w.sizes), grown: lines.filter((l) => l.startsWith('20040')).length, lines };
  };
  return { download };
}

const steady = (rate: number): Link => ({ rates: [[0, rate]], cuts: [] });
/** 14 segments of about 300 KB on the wire: a farm of about 40 MB as SQLite. */
const farm = [build(14, 300), build(14, 300)];

describe('a snapshot file over a simulated link', () => {
  it('a steady link of any speed: it arrives, and a good one pays nothing', async () => {
    const table: string[] = [];
    for (const kbs of [0.7, 1, 2, 5, 8, 12, 20, 40, 100, 500, 5000]) {
      const d = await device(); // a new app: nothing learned yet
      const fixed = await d.download(new World(steady(kbs * KB), farm), { adapt: false, maxRuns: 6 });
      const r = await d.download(new World(steady(kbs * KB), farm), { maxRuns: 60 });
      table.push(`${kbs} KB/s: whole ${fixed.done ? fixed.seconds + ' s' : 'NEVER'} | adapted ${r.done ? r.seconds + ' s' : 'NEVER'}, ${r.runs} run(s), ${r.pulls.length} pull(s), ideal ${Math.round((14 * 300) / kbs)} s`);
      expect([kbs, r.done, r.equal]).toEqual([kbs, true, true]);
      expect(r.seconds).toBeLessThan(((14 * 300) / kbs) * 1.6 + 200);
      if (kbs >= 12) expect([r.pulls, r.messages]).toEqual([[0], 15]); // exactly as without it
    }
    console.log(table.join('\n'));
  }, 120_000);

  it('what one farm’s download learned is where the next one starts, and a better link is noticed there too', async () => {
    const d = await device();
    await d.download(new World(steady(3 * KB), farm));
    const next = await d.download(new World(steady(3 * KB), farm));
    expect([next.done, next.equal, next.pulls]).toEqual([true, true, [16 * KB]]); // no break to learn from
    const home = await d.download(new World(steady(3000 * KB), farm));
    expect([home.done, home.equal, home.pulls]).toEqual([true, true, [16 * KB, 0]]);
    const after = await d.download(new World(steady(3000 * KB), farm));
    expect(after.pulls).toEqual([0]);
  }, 60_000);

  it('a fast link that is cut again and again still moves on', async () => {
    const d = await device();
    const big = [build(20, 1024), build(20, 1024)];
    for (const everyMs of [2500, 4000, 7000, 15_000]) {
      const link: Link = { rates: [[0, 1500 * KB]], cuts: Array.from({ length: 2000 }, (_, i) => (i + 1) * everyMs) };
      const r = await d.download(new World(link, big));
      expect([everyMs, r.done, r.equal]).toEqual([everyMs, true, true]);
      expect(r.runs).toBeLessThan(8);
    }
  }, 120_000);

  it('a link that swings does not swing the size with it for ever', async () => {
    const d = await device();
    const rates: [number, number][] = [];
    // 45 s of 3 KB/s, in which a large message dies, then 5 s of 400 KB/s, which invites one.
    for (let i = 0; i < 400; i++) rates.push([i * 50_000, 3 * KB], [i * 50_000 + 45_000, 400 * KB]);
    const r = await d.download(new World({ rates, cuts: [] }, [build(60, 300), build(1, 300)]));
    expect([r.done, r.equal]).toEqual([true, true]);
    expect(r.grown).toBeLessThan(6);
    console.log(`swinging link: ${r.seconds} s, ${r.pulls.length} pulls, grown ${r.grown} time(s)`);
  }, 60_000);

  it('a link that never lives as long as a segment takes still brings the file, part by part', async () => {
    const d = await device();
    // 5 KB/s for 20 s at a time: 100 KB a connection, a segment is 300 KB.
    const cuts = Array.from({ length: 3000 }, (_, i) => (i + 1) * 20_000);
    const r = await d.download(new World({ rates: [[0, 5 * KB]], cuts }, farm));
    expect([r.done, r.equal]).toEqual([true, true]);
    expect(r.seconds).toBeLessThan(((14 * 300) / 5) * 2);
    // A server that cannot go on in the middle of a segment (1.7.0) gives what it can: the link has to live for a segment.
    const w = new World({ rates: [[0, 5 * KB]], cuts: [40_000, 80_000, 120_000] }, farm);
    w.noHeld = true;
    const older = await d.download(w);
    expect([older.done, older.equal]).toEqual([true, true]);
  }, 60_000);

  it('gets better in the middle of the file: noticed; gets worse: survived', async () => {
    const d = await device();
    const better = await d.download(new World({ rates: [[0, 6 * KB], [150_000, 3000 * KB]], cuts: [] }, farm));
    expect([better.done, better.equal, better.grown]).toEqual([true, true, 1]);
    expect(better.pulls[better.pulls.length - 1]).toBe(0);
    const worse = await d.download(new World({ rates: [[0, 3000 * KB], [500, 4 * KB]], cuts: [] }, farm));
    expect([worse.done, worse.equal]).toEqual([true, true]);
  }, 60_000);

  it('a server that is busy says nothing about the link', async () => {
    const d = await device();
    const w = new World(steady(2000 * KB), farm);
    w.busy = 4;
    const r = await d.download(w);
    expect([r.done, r.equal, r.sizes]).toEqual([true, true, [0]]);
  });

  it('a clock that jumps back does not make a slow link look fast', async () => {
    const d = await device();
    const w = new World(steady(5 * KB), farm);
    const passes = w.pull.bind(w);
    let jump = 0;
    w.pull = async function* (token, continuation) {
      for await (const chunk of passes(token, continuation)) {
        yield chunk;
        if (++jump % 3 === 0) world = Object.assign(Object.create(w) as World, { clock: w.clock - 3_600_000 });
        else world = w;
      }
    };
    const r = await d.download(w);
    expect([r.done, r.grown]).toEqual([true, 0]);
  });

  it('an app closed again and again on a bad link moves on: what it learned is not learned again', async () => {
    const d = await device();
    const w = new World(steady(4 * KB), farm);
    // Closed after 100 s each time: whole segments (75 s) never fit into what is left after learning from zero.
    let next = 100_000;
    const passes = w.pull.bind(w);
    w.pull = async function* (token, continuation) {
      if (w.killAt === Infinity) {
        w.killAt = next;
        next += 100_000;
      }
      yield* passes(token, continuation);
    };
    const r = await d.download(w, { maxRuns: 40 });
    expect([r.done, r.equal]).toEqual([true, true]);
    expect(r.seconds).toBeLessThan(2200); // 1,050 s at the link's own speed
  }, 60_000);

  it('random links, cuts, restarts, other builds, old servers: always the server’s file', async () => {
    const count = Number(process.env['G9SYNC_SIM'] ?? 250);
    let seed = Number(process.env['G9SYNC_SIM_SEED'] ?? 1);
    const files = [[build(3, 64), build(3, 64)], [build(8, 256), build(8, 256)], [build(10, 512), build(10, 512)], [build(1, 300), build(1, 300)], farm];
    const d = await device();
    let worst = 0;
    let runsMost = 0;
    let seconds = 0;
    let grown = 0;
    for (let n = 0; n < count; n++, seed++) {
      let state = seed * 2654435761;
      const random = (): number => {
        state = (Math.imul(state ^ (state >>> 15), 0x2c1b3c6d) + 0x9e3779b9) | 0;
        const t = Math.imul(state ^ (state >>> 12), 0x297a2d39);
        return ((t ^ (t >>> 15)) >>> 0) / 4294967296;
      };
      const pick = <T>(...of: T[]): T => of[Math.floor(random() * of.length)] as T;
      const speed = (): number => pick(0, 700, 2 * KB, 6 * KB, 15 * KB, 40 * KB, 200 * KB, 3000 * KB) * (0.5 + random());
      const rates: [number, number][] = [[0, speed()]];
      let at = 0;
      for (let i = Math.floor(random() * 12); i > 0; i--) rates.push([(at += random() * pick(2000, 20_000, 120_000)), speed()]);
      rates.push([at + 60_000, pick(3 * KB, 50 * KB, 2000 * KB)]); // in the end some link is there
      const cuts = Array.from({ length: Math.floor(random() * 25) }, () => random() * 600_000);
      const w = new World({ rates, cuts }, pick(...files), random() < 0.4);
      w.old = random() < 0.15 && rates[rates.length - 1]![1] > 40 * KB;
      w.noHeld = random() < 0.2;
      w.firstMs = pick(50, 1000, 15_000);
      if (random() < 0.3) w.busy = Math.floor(random() * 4);
      if (random() < 0.3) w.rebuildAt = random() * 300_000;
      if (random() < 0.4) w.killAt = random() * 300_000;
      const r = await d.download(w, { maxRuns: 80, phoneMs: pick(5, 40, 400) });
      if (!r.done || !r.equal) console.log(`seed ${seed}`, JSON.stringify({ rates, cuts, old: w.old, rebuildAt: w.rebuildAt, killAt: w.killAt, runs: r.runs, pulls: r.pulls.slice(0, 60) }));
      expect([seed, r.done, r.equal]).toEqual([seed, true, true]);
      for (const size of r.sizes) expect([0, 16, 32, 64, 128, 256].map((k) => k * KB)).toContain(size);
      expect(r.pulls.length).toBeLessThan(400);
      worst = Math.max(worst, r.pulls.length);
      runsMost = Math.max(runsMost, r.runs);
      seconds += r.seconds;
      grown += r.grown;
    }
    console.log(`${count} random links: at most ${worst} pulls and ${runsMost} runs for one file; ${Math.round(seconds / count)} s and ${(grown / count).toFixed(2)} growths each`);
  }, 1_800_000);
});
