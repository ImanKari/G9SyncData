/// <reference types="node" />
import { mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { HubConnectionState } from '@microsoft/signalr';
import type { G9Client } from '@g9tm/signalr-supernetcore-client';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { G9ESyncColumnType } from '../src/abstractions/enums.js';
import { G9SyncEngine, stageGeneration } from '../src/client/engine.js';
import { G9SyncClientModelBuilder } from '../src/client/model.js';
import { G9ESyncOutcome } from '../src/client/runs.js';
import { nodeSqliteDriver } from '../src/node/index.js';
import type { G9DtHelloResult } from '../src/protocol/dtos.js';
import { G9WireEncoded, readHelloResult, toMessagePackNames } from '../src/protocol/wire.js';
import { createSyncMessagePackProtocol } from '../src/signalr/protocols.js';
import { G9SignalRSyncTransport } from '../src/signalr/transport.js';
import { missingNames } from '../src/sqlite/internals.js';
import { G9SqliteSyncStore } from '../src/sqlite/store.js';

// ADR-0100: what every run derives from an unchanged model is derived once. Same bytes, same generation, same state; only the work goes.

const EPOCH = '0f8fad5b-d9cb-469f-a165-70867728950e';
const directories: string[] = [];
afterEach(() => {
  vi.unstubAllGlobals();
  for (const d of directories.splice(0)) {
    try {
      rmSync(d, { recursive: true, force: true });
    } catch {
      // Still open on Windows.
    }
  }
});

function databasePath(): string {
  const directory = mkdtempSync(join(tmpdir(), 'g9runcost-'));
  directories.push(directory);
  return join(directory, 'client.db');
}

const invocation = (argument: unknown) => ({ type: 1, invocationId: '1', target: 'PlanPull', arguments: [argument] }) as never;
const bytesOf = (written: unknown) => Array.from(new Uint8Array(written as ArrayBuffer));
const column = (name: string) => ({ name, type: G9ESyncColumnType.String, nullable: true });
const wideTables = Array.from({ length: 30 }, (_, i) => ({ tableId: i + 1, columns: Array.from({ length: 12 }, (_c, c) => `Column${c}Of${i}`) }));

/** A server over the real MessagePack bytes; `columns` decides the negotiated model and its hash. */
function hub(columns: () => string[], hashes = true) {
  const protocol = createSyncMessagePackProtocol();
  const requests: { target: string; argument: { [name: string]: unknown }; tables: unknown }[] = [];
  const connection = {
    state: HubConnectionState.Connected,
    connectionId: 'c1',
    stop: async () => undefined,
    onreconnected: () => undefined,
    invoke: async (target: string, argument: { [name: string]: unknown }) => {
      const message = protocol.parseMessages(protocol.writeMessage({ type: 1, invocationId: '1', target, arguments: [argument] } as never) as ArrayBuffer, null as never)[0] as unknown as {
        arguments: [{ [name: string]: unknown }];
      };
      const received = message.arguments[0];
      requests.push({ target, argument: received, tables: argument.Tables });
      if (target !== 'Hello') return { Token: 't', Parts: [], TotalRows: 0, EstimatedBytes: 0, Skipped: [], Cursors: [] };
      const hash = hashes ? columns().join() : null;
      const same = hash !== null && received.KnownTablesHash === hash;
      return {
        Epoch: EPOCH,
        ServerTimeUtc: new Date(),
        ModelHash: 'M',
        TablesHash: hash,
        DefinitionsHash: hashes ? 'D' : null,
        TablesUnchanged: same,
        DefinitionsUnchanged: hashes && received.KnownDefinitionsHash === 'D',
        Tables: same ? [] : [{ TableId: 1, Name: 'farm.Note', KeyColumn: 'Id', KeyType: 7, Columns: columns().map((n) => ({ Name: n, Type: 1, Nullable: true })) }],
        Definitions: hashes && received.KnownDefinitionsHash === 'D' ? [] : [{ Name: 'notes', Tables: ['farm.Note'], DefinitionHash: 'd' }],
        Subscriptions: [],
        UnknownTables: [],
      };
    },
    stream: () => ({
      subscribe: (observer: { next(item: unknown): void; complete(): void }) => {
        setTimeout(() => {
          observer.next({ Sequence: 0, RowCount: 0, IsFinal: true });
          observer.complete();
        }, 0);
        return { dispose: () => undefined };
      },
    }),
  };
  const client = { connection, on: () => undefined, start: async () => undefined, stop: async () => undefined } as unknown as G9Client;
  return { client, requests };
}

const model = new G9SyncClientModelBuilder()
  .table('farm.Note', 'Note', (t) => t.key('Id').column('Text', G9ESyncColumnType.String).column('Extra', G9ESyncColumnType.String))
  .build();

describe('a part of a request kept as bytes', () => {
  it.each([true, false])('writes the same message as the plain request, the first time and after (TextEncoder: %s)', (textEncoder) => {
    if (!textEncoder) vi.stubGlobal('TextEncoder', undefined);
    const protocol = createSyncMessagePackProtocol();
    const request = { clientId: EPOCH, subscriptions: [{ name: 'notes', parameters: { site: 'é-1' } }], tables: wideTables, backfills: [], frameVersion: 2 };
    const plain = bytesOf(createSyncMessagePackProtocol().writeMessage(invocation(toMessagePackNames(request))));
    const encoded = new G9WireEncoded(toMessagePackNames(wideTables));
    const kept = () => bytesOf(protocol.writeMessage(invocation(toMessagePackNames({ ...request, tables: encoded }))));

    expect(kept()).toEqual(plain);
    expect(encoded.bytes).not.toBeNull();
    expect(kept()).toEqual(plain);
  });

  it('writes long strings the same without TextEncoder: every header size, and other characters anywhere', () => {
    const texts = [63, 64, 255, 256, 5000, 65535, 65536].map((n) => 'a'.repeat(n));
    texts.push('é' + 'a'.repeat(300), 'a'.repeat(300) + 'é', 'a'.repeat(200) + '😀' + 'b'.repeat(200), 'سلام '.repeat(60));
    const before = texts.map((t) => bytesOf(createSyncMessagePackProtocol().writeMessage(invocation([t, 'after']))));
    vi.stubGlobal('TextEncoder', undefined);
    const protocol = createSyncMessagePackProtocol();
    expect(texts.map((t) => bytesOf(protocol.writeMessage(invocation([t, 'after']))))).toEqual(before);
  });
});

describe('repeated runs of an unchanged model', () => {
  async function engineOver(server: ReturnType<typeof hub>) {
    const store = new G9SqliteSyncStore({ driver: nodeSqliteDriver(), databasePath: databasePath() });
    const generations: string[] = [];
    const original = store.getStagedPullForGeneration.bind(store);
    store.getStagedPullForGeneration = (generation: string) => {
      generations.push(generation);
      return original(generation);
    };
    const engine = new G9SyncEngine(store, new G9SignalRSyncTransport({ url: 'https://sync.example/g9sync', createClient: () => server.client }), model);
    await engine.initialize();
    await engine.subscribe('notes');
    const run = async () => expect((await engine.run({}).completion).outcome).toBe(G9ESyncOutcome.Succeeded);
    const expected = async (columns: string[]) => {
      const hello = readHelloResult({ epoch: EPOCH, tables: [{ tableId: 1, columns: columns.map(column) }] }) as G9DtHelloResult;
      return stageGeneration(hello, await store.getSubscriptions(), {}, hello.tables);
    };
    return { store, engine, generations, run, expected };
  }

  it('sends the plan tables from one kept encoding, and drops it with the generation when the server changes the model', async () => {
    let columns = ['Text'];
    const server = hub(() => columns);
    const { store, engine, generations, run, expected } = await engineOver(server);
    await run();
    await run();
    await run();
    columns = ['Text', 'Extra'];
    await run();
    await run();

    const plans = server.requests.filter((r) => r.target === 'PlanPull');
    expect(plans.map((p) => p.argument.Tables)).toEqual([['Text'], ['Text'], ['Text'], ['Text', 'Extra'], ['Text', 'Extra']].map((c) => [{ TableId: 1, Columns: c }]));
    expect(plans[1]?.tables).toBe(plans[0]?.tables);
    expect(plans[2]?.tables).toBe(plans[0]?.tables);
    expect(plans[3]?.tables).not.toBe(plans[0]?.tables);
    expect(plans[4]?.tables).toBe(plans[3]?.tables);
    const [one, two] = [await expected(['Text']), await expected(['Text', 'Extra'])];
    expect(generations).toEqual([one, one, one, two, two]);
    expect((await store.getServerState()).tables[0]?.columns.map((c) => c.name)).toEqual(['Text', 'Extra']);
    await engine.dispose();
  });

  it('follows a new subscription in the generation', async () => {
    const { engine, generations, run } = await engineOver(hub(() => ['Text']));
    await run();
    await engine.subscribe('more');
    await run();
    expect(generations[1]).not.toBe(generations[0]);
    await engine.dispose();
  });

  it('works the same with a server that names no hashes (another array every run)', async () => {
    const server = hub(() => ['Text'], false);
    const { engine, generations, run, expected } = await engineOver(server);
    await run();
    await run();
    expect(generations).toEqual([await expected(['Text']), await expected(['Text'])]);
    await engine.dispose();
  });
});

describe('the server state and the backfills', () => {
  const hello = (columns: string[]) => readHelloResult({ epoch: EPOCH, tables: [{ tableId: 1, name: 'farm.Note', columns: columns.map(column) }], definitions: [{ name: 'notes', tables: ['farm.Note'] }] });

  it('parses an unchanged state once, gives every caller its own list, and sees a write of another connection', async () => {
    const path = databasePath();
    const store = new G9SqliteSyncStore({ driver: nodeSqliteDriver(), databasePath: path });
    const other = new G9SqliteSyncStore({ driver: nodeSqliteDriver(), databasePath: path });
    await store.initialize(model);
    expect(await store.getServerState()).toEqual({ epoch: null, lastHelloUtcMs: null, serverClockOffsetMs: 0, definitions: [], tables: [] });
    await store.saveHello(hello(['Text']));
    const one = await store.getServerState();
    const two = await store.getServerState();
    expect(two).toEqual(one);
    expect(two.tables[0]).toBe(one.tables[0]);
    expect(two.definitions[0]).toBe(one.definitions[0]);
    one.tables.length = 0;
    expect((await store.getServerState()).tables).toHaveLength(1);

    await other.initialize(model);
    await other.saveHello(hello(['Text', 'Extra']));
    expect((await store.getServerState()).tables[0]?.columns).toHaveLength(2);
  });

  it('lists the backfill of a column added while rows are held, again on every call', async () => {
    const store = new G9SqliteSyncStore({ driver: nodeSqliteDriver(), databasePath: databasePath() });
    await store.initialize(model);
    await store.saveHello(hello(['Text']));
    expect(await store.getPendingBackfills()).toEqual([]);
    await store.writer().exec("INSERT INTO Note (Id, Text) VALUES ('6f9619ff-8b86-d011-b42d-00c04fc964ff', 'x')");
    await store.saveHello(hello(['Text', 'Extra']));
    const first = await store.getPendingBackfills();
    expect(first).toEqual([{ tableId: 1, columns: ['Extra'] }]);
    first[0]?.columns.push('mine');
    expect(await store.getPendingBackfills()).toEqual([{ tableId: 1, columns: ['Extra'] }]);
  });

  it('compares column names ignoring case', () => expect(missingNames(['A', 'b', 'C'], ['a', 'B'])).toEqual(['C']));
});
