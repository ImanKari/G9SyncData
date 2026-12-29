// Writes store-1.8.1.db.gz with the PUBLISHED 1.8.1 package: 63 persistent subscriptions with shared rows, one edit, one insert and one
// delete not sent. Run in an empty folder after `npm install @g9tm/syncdata@1.8.1`:  node make-1.8.1.mjs <out.gz> [rows]
import { readFileSync, rmSync, writeFileSync } from 'node:fs';
import { gzipSync } from 'node:zlib';
import { createRequire } from 'node:module';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';
const root = join(process.cwd(), 'node_modules/@g9tm/syncdata');
const load = (p) => import(pathToFileURL(join(root, 'dist', p)).href);
const { version } = createRequire(import.meta.url)(join(root, 'package.json'));
if (version !== '1.8.1') throw new Error('1.8.1 is needed, not ' + version);
const { G9SyncClientModelBuilder, G9SyncParameters, G9ESyncColumnType: T } = await load('index.js');
const { G9SqliteSyncStore } = await load('sqlite/index.js');
const { nodeSqliteDriver } = await load('node/index.js');
const { G9RowBatchWriter } = await load('protocol/rowBatch/writer.js');
const { readHelloResult } = await load('protocol/wire.js');
const out = process.argv[2];
const ROWS = Number(process.argv[3] ?? 400);
const plain = !out.endsWith('.gz');
const path = plain ? out : out + '.tmp.db';
const model = new G9SyncClientModelBuilder().table('farm.Tree', 'Tree', (t) => t.key('Id').column('Text', T.String)).table('farm.Note', 'Note', (t) => t.key('Id').column('Text', T.String)).build();
const tables = ['Tree', 'Note'].map((n, i) => ({ tableId: i + 1, name: 'farm.' + n, keyColumn: 'Id', keyType: T.Guid, columns: [{ name: 'Text', type: T.String, nullable: true }] }));
const hello = readHelloResult({ epoch: '0f8fad5b-d9cb-469f-a165-70867728950e', tables, definitions: [{ name: 'farm', tables: ['farm.Tree', 'farm.Note'] }] });
const guid = (i) => `00000000-0000-4000-8000-${i.toString(16).padStart(12, '0')}`;
const driver = nodeSqliteDriver();
const store = new G9SqliteSyncStore({ driver, databasePath: path });
await store.initialize(model);
await store.saveHello(hello);
for (let f = 0; f < 63; f++) {
  const { key } = await store.ensureSubscription('farm', new G9SyncParameters().setString('Farm', String(f)), false, null, false);
  for (const table of [1, 2]) {
    // A row in seven is in the next farm too.
    const mine = [];
    for (let i = 0; i < ROWS; i++) if (i % 63 === f || (i % 7 === 0 && (i + 1) % 63 === f)) mine.push(i);
    for (let from = 0; from < mine.length; from += 5000) {
      const w = new G9RowBatchWriter();
      w.beginSection(1, table, T.Guid, [T.String]);
      for (const i of mine.slice(from, from + 5000)) {
        w.beginRow(guid(i), 1 + i);
        w.writeString(`row ${i} of table ${table}` + (plain ? ' ' + 'x'.repeat(120) : ''));
        w.endRow();
      }
      w.endSection();
      await store.applyReconcile(key, hello.tables[table - 1], [w.toFrame()], [], [], 0);
    }
  }
  await store.updateSubscription(key, { cursor: 'cursor-' + f });
}
const app = await driver.open({ path, create: true });
await driver.run(app, [
  { sql: "UPDATE Tree SET Text = 'edited, not sent' WHERE Id = ?1", params: [guid(10)] },
  { sql: "INSERT INTO Tree (Id, Text) VALUES (?1, 'new, not sent')", params: [guid(ROWS + 100000000)] },
  { sql: 'DELETE FROM Note WHERE Id = ?1', params: [guid(11)] },
  { sql: 'PRAGMA wal_checkpoint(TRUNCATE)', params: [] },
]);
await driver.close(app);
await store.dispose();
if (!plain) {
  writeFileSync(out, gzipSync(readFileSync(path), { level: 9 }));
  for (const end of ['', '-wal', '-shm']) rmSync(path + end, { force: true });
}
