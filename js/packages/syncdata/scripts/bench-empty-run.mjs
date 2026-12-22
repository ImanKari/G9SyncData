// What one run that moves NOTHING costs the JS thread: the real engine, SQLite store and MessagePack hub protocol, 55 tables with
// 591 columns, a scripted hub that answers "unchanged". Run after a build, in the interpreter only (the closest to PrimJS here):
//   node --jitless scripts/bench-empty-run.mjs [runs] [token characters]
// `--cpu-prof` works on top. TextEncoder/TextDecoder are removed first: Lynx's background thread has neither.
import { mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';

delete globalThis.TextEncoder;
delete globalThis.TextDecoder;
const { G9SyncClientModelBuilder, G9SyncEngine } = await import('../dist/index.js');
const { G9SqliteSyncStore } = await import('../dist/sqlite/index.js');
const { G9SignalRSyncTransport, createSyncMessagePackProtocol } = await import('../dist/signalr/index.js');
const { nodeSqliteDriver } = await import('../dist/node/index.js');

const RUNS = Number(process.argv[2] ?? 40);
const TOKEN = 'eyJjbGllbnRJZCI6'.repeat(Math.ceil(Number(process.argv[3] ?? 6000) / 16));
const TABLES = 55;
const COLUMNS = 591;

const builder = new G9SyncClientModelBuilder();
const serverTables = [];
let left = COLUMNS;
for (let i = 0; i < TABLES; i++) {
  const count = Math.floor(left / (TABLES - i));
  left -= count;
  const names = Array.from({ length: count }, (_, c) => `ColumnNumber${c}Of${i}`);
  builder.table(`Operation.Table${i}`, `Table${i}`, (t) => {
    t.key('Id');
    for (const n of names) t.column(n, 1);
  });
  serverTables.push({ TableId: i + 1, Name: `Operation.Table${i}`, KeyColumn: 'Id', KeyType: 7, Columns: names.map((n) => ({ Name: n, Type: 1, Nullable: true })), Direction: 0, ConflictPolicy: 0 });
}
const model = builder.build();
const definitions = [{ Name: 'task-details', Parameters: [], DependsOn: [], Tables: serverTables.slice(0, 12).map((t) => t.Name), DefinitionHash: 'd1' }];

const protocol = createSyncMessagePackProtocol();
const wire = (message) => protocol.parseMessages(protocol.writeMessage(message), null)[0];
let sentBytes = 0;
const connection = {
  state: 'Connected',
  connectionId: 'c1',
  onreconnected: () => undefined,
  stop: async () => undefined,
  invoke: async (target, ...args) => {
    const bytes = protocol.writeMessage({ type: 1, invocationId: '1', target, arguments: args });
    sentBytes += bytes.byteLength;
    if (target === 'Hello') {
      const known = args[0].KnownTablesHash === 'T';
      return wire({ type: 3, invocationId: '1', result: {
        ProtocolVersion: 1, ServerTimeUtc: new Date(), Epoch: '0f8fad5b-d9cb-469f-a165-70867728950e', ModelHash: 'M', TablesHash: 'T', DefinitionsHash: 'D',
        TablesUnchanged: known, DefinitionsUnchanged: known, Tables: known ? [] : serverTables, Definitions: known ? [] : definitions, UnknownTables: [],
        Subscriptions: [{ Key: args[0].Subscriptions[0].Key, Action: 0, DefinitionHash: 'd1', AuthHash: 'a' }],
      } }).result;
    }
    return wire({ type: 3, invocationId: '1', result: { Token: TOKEN, Parts: [], TotalRows: 0, EstimatedBytes: 0, Skipped: [], Cursors: [] } }).result;
  },
  stream: (target, ...args) => ({
    subscribe: (observer) => {
      sentBytes += protocol.writeMessage({ type: 4, invocationId: '2', target, arguments: args }).byteLength;
      setImmediate(() => {
        observer.next(wire({ type: 2, invocationId: '2', item: { Sequence: 0, RowCount: 0, IsFinal: true } }).item);
        observer.complete();
      });
      return { dispose: () => undefined };
    },
  }),
};
const client = { connection, on: () => undefined, start: async () => undefined, stop: async () => undefined };

const directory = mkdtempSync(join(tmpdir(), 'g9bench-'));
const store = new G9SqliteSyncStore({ driver: nodeSqliteDriver(), databasePath: join(directory, 'b.db') });
const engine = new G9SyncEngine(store, new G9SignalRSyncTransport({ url: 'https://sync.example/g9sync', createClient: () => client }), model);
const median = (values) => values.sort((a, b) => a - b)[values.length >> 1];
try {
  await engine.initialize();
  await engine.subscribe('task-details');
  const run = async () => {
    const result = await engine.run({}).completion;
    if (result.outcome !== 0) throw result.error ?? new Error(`outcome ${result.outcome}`);
  };
  for (let i = 0; i < 3; i++) await run();
  const runs = [];
  sentBytes = 0;
  for (let i = 0; i < RUNS; i++) {
    const t = performance.now();
    await run();
    runs.push(performance.now() - t);
  }
  const perRun = Math.round(sentBytes / RUNS);
  const states = [];
  for (let i = 0; i < RUNS; i++) {
    const t = performance.now();
    await store.getServerState();
    states.push(performance.now() - t);
  }
  console.log(`empty run ${median(runs).toFixed(2)} ms, ${perRun} bytes sent; getServerState ${median(states).toFixed(2)} ms (medians of ${RUNS})`);
} finally {
  await engine.dispose?.();
  try { rmSync(directory, { recursive: true, force: true }); } catch { /* a file still open on Windows */ }
}
