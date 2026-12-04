/// <reference types="node" />
import { mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { afterEach, describe, expect, it } from 'vitest';
import { G9EConflictPolicy, G9ESyncColumnType, G9ESyncDirection } from '../src/abstractions/enums.js';
import { G9SyncErrorCodes } from '../src/abstractions/errors.js';
import { G9SyncParameters } from '../src/abstractions/parameters.js';
import { G9SyncClientModelBuilder, type G9SyncClientModel } from '../src/client/model.js';
import { G9ESubscriptionState } from '../src/client/storeTypes.js';
import type { G9DtHelloResult, G9DtNegotiatedTable } from '../src/protocol/dtos.js';
import { nodeSqliteDriver } from '../src/node/index.js';
import { beginApply, endApply } from '../src/sqlite/apply.js';
import type { G9SqlValue } from '../src/sqlite/driver.js';
import { describeRetirement, G9ESqliteRetirementOutcome } from '../src/sqlite/retirement.js';
import { TID_TABLES } from '../src/sqlite/sql.js';
import { G9SqliteSyncStore } from '../src/sqlite/store.js';

// ADR-0088: retiring what the device store keeps for a table and subscriptions the model no longer has. The database is prepared the way a
// device reaches it: an app version synced Reading, the next one's model leaves it out. The C# twin: SqliteRetirementTests.

const T = G9ESyncColumnType;
const current = new G9SyncClientModelBuilder()
  .table('farm.Pot', 'Pot', (t) => t.key('Id').column('Code', T.String, false).column('Status', T.Int32, false).column('Note', T.String))
  .build();
const previous = new G9SyncClientModelBuilder()
  .table('farm.Pot', 'Pot', (t) => t.key('Id').column('Code', T.String, false).column('Status', T.Int32, false).column('Note', T.String))
  .table('farm.Reading', 'Reading', (t) => t.key('Id').column('Value', T.Int32, false))
  .build();

const POT = {
  tableId: 1,
  name: 'farm.Pot',
  keyColumn: 'Id',
  keyType: T.String,
  columns: [
    { name: 'Note', type: T.String, nullable: true },
    { name: 'Code', type: T.String, nullable: false },
    { name: 'Status', type: T.Int32, nullable: false },
  ],
  computedColumns: [],
  readOnlyColumns: [],
  missingColumns: [],
  typeMismatchColumns: [],
  direction: G9ESyncDirection.Bidirectional,
  conflictPolicy: G9EConflictPolicy.ColumnMerge,
} as unknown as G9DtNegotiatedTable;
const hello = {
  epoch: 'e1',
  serverTimeUtcMs: Date.now(),
  protocolVersion: 1,
  tables: [POT],
  unknownTables: [],
  definitions: [{ name: 'pots', parameters: [], dependsOn: [], ephemeral: false, ttlSeconds: 0, heavy: false }],
  subscriptions: [],
  maxPushRows: 1000,
  maxPushBytes: 1 << 20,
} as unknown as G9DtHelloResult;

const cleanups: (() => Promise<void>)[] = [];
afterEach(async () => {
  for (const cleanup of cleanups.splice(0)) await cleanup();
});

async function device(dirtyReading: boolean) {
  const dir = mkdtempSync(join(tmpdir(), 'g9sync-retire-'));
  const path = join(dir, 'device.db');
  const driver = nodeSqliteDriver();
  const events: number[] = [];
  const stores: G9SqliteSyncStore[] = [];
  const open = async (model: G9SyncClientModel) => {
    const store = new G9SqliteSyncStore({ driver, databasePath: path, logger: { log: (_l, id) => void events.push(id) } });
    await store.initialize(model);
    stores.push(store);
    return store;
  };
  const session = await driver.open({ path, create: true });
  cleanups.push(async () => {
    await driver.close(session);
    for (const store of stores) await store.dispose();
    rmSync(dir, { recursive: true, force: true });
  });
  const run = async (sql: string, params: G9SqlValue[] = []) => (await driver.run(session, [{ sql, params }]))[0]!.rows;
  const scalar = async (sql: string) => (await run(sql))[0]![0];

  const old = await open(previous);
  await run("INSERT INTO Pot (Id, Code, Status) VALUES ('p1', 'P1', 0), ('p2', 'P2', 0)");
  await run("INSERT INTO Reading (Id, Value) VALUES ('r1', 1), ('r2', 2), ('r3', 3)");
  await run('UPDATE g9_rows SET dirty = 0, dirty_mask = 0, server_ver = 1');
  if (dirtyReading) await run("UPDATE Reading SET Value = 10 WHERE Id = 'r1'");
  await old.dispose();
  events.length = 0;
  return { open, run, scalar, events };
}

const schemaOf = (run: (sql: string) => Promise<readonly (readonly G9SqlValue[])[]>) => run("SELECT type || ':' || name FROM sqlite_master ORDER BY 1");

async function hasForeignTriggers(store: G9SqliteSyncStore): Promise<boolean> {
  const connection = store.writer();
  let foreign = true;
  await store.writeLock.run(() =>
    connection.transaction('immediate', async () => {
      const context = await beginApply(store, connection, { skipTriggers: true });
      foreign = context.hasForeignTriggers;
      await endApply(context);
    }),
  );
  return foreign;
}

describe('retiring tables and subscriptions outside the model (ADR-0088)', () => {
  it('a dry run reports the table and the triggers it would free and changes nothing', async () => {
    const { open, run, scalar, events } = await device(false);
    const store = await open(current);
    const schema = await schemaOf(run);
    const foreign = await store.getForeignTriggers();
    expect(foreign.length).toBe(6); // capture + command triggers of Reading: the slow path today

    const result = await store.retireOutsideModel();

    expect(result.applied).toBe(false);
    expect(result.tables).toHaveLength(1);
    const table = result.tables[0]!;
    expect(table.outcome).toBe(G9ESqliteRetirementOutcome.WouldRetire);
    expect(table.localName).toBe('Reading');
    expect(table.trackedRows).toBe(3);
    expect([...table.triggers].sort()).toEqual([...foreign].sort());
    expect(result.foreignTriggersBefore).toEqual(foreign);
    expect(result.foreignTriggersAfter).toEqual([]);
    expect(events).toContain(20128);
    expect(events).not.toContain(20125);
    expect(describeRetirement(result)).toContain('WouldRetire');
    expect(await schemaOf(run)).toEqual(schema);
    expect(await scalar('SELECT count(*) FROM g9_rows')).toBe(5);
    expect(await scalar('SELECT count(*) FROM g9_tables')).toBe(2);
  });

  it('applied it removes the records and triggers, keeps the rows and restores the fast path', async () => {
    const { open, run, scalar, events } = await device(false);
    let store = await open(current);
    await store.saveHello(hello);
    expect(await hasForeignTriggers(store)).toBe(true);

    const result = await store.retireOutsideModel({ apply: true });

    expect(result.tables).toHaveLength(1);
    const table = result.tables[0]!;
    expect(table.outcome).toBe(G9ESqliteRetirementOutcome.Retired);
    expect(table.localTableDropped).toBe(false);
    expect(result.foreignTriggersAfter).toEqual([]);
    expect(await store.getForeignTriggers()).toEqual([]);
    expect(await hasForeignTriggers(store)).toBe(false);
    expect(events).toContain(20125);
    expect(await scalar("SELECT count(*) FROM g9_tables WHERE local_name = 'Reading'")).toBe(0);
    expect(await scalar("SELECT count(*) FROM sqlite_master WHERE type = 'trigger' AND name LIKE 'g9\\_Reading\\_%' ESCAPE '\\'")).toBe(0);
    for (const tidTable of TID_TABLES) expect(await scalar(`SELECT count(*) FROM ${tidTable} WHERE tid = ${table.tid}`)).toBe(0);

    // The local table and its rows stay, and the app writes to it freely; the model's table keeps its capture.
    expect(await scalar('SELECT count(*) FROM Reading')).toBe(3);
    await run("INSERT INTO Reading (Id, Value) VALUES ('r9', 9)");
    expect(await scalar(`SELECT count(*) FROM g9_rows WHERE tid = ${table.tid}`)).toBe(0);
    await run("UPDATE Pot SET Note = 'edited' WHERE Id = 'p1'");
    expect(await scalar("SELECT dirty FROM g9_rows WHERE pk = 'p1'")).toBe(1);

    // A fresh store sees no foreign trigger; running again does nothing.
    store = await open(current);
    expect(await hasForeignTriggers(store)).toBe(false);
    const again = await store.retireOutsideModel({ apply: true });
    expect(again.tables).toEqual([]);
    expect(again.subscriptions).toEqual([]);
  });

  it('a table with pending changes is kept whole', async () => {
    const { open, run, scalar, events } = await device(true);
    const store = await open(current);
    const schema = await schemaOf(run);

    const result = await store.retireOutsideModel({ apply: true, dropLocalTables: true });

    expect(result.tables).toHaveLength(1);
    const table = result.tables[0]!;
    expect(table.outcome).toBe(G9ESqliteRetirementOutcome.KeptPendingChanges);
    expect(table.dirtyRows).toBe(1);
    expect(events).toContain(20126);
    expect(await schemaOf(run)).toEqual(schema);
    expect(await scalar(`SELECT count(*) FROM g9_rows WHERE tid = ${table.tid}`)).toBe(3);
    expect(result.foreignTriggersAfter).toEqual(result.foreignTriggersBefore);
  });

  it('dropLocalTables drops the local table too', async () => {
    const { open, scalar } = await device(false);
    const store = await open(current);

    const result = await store.retireOutsideModel({ apply: true, dropLocalTables: true });

    expect(result.tables[0]!.localTableDropped).toBe(true);
    expect(await scalar("SELECT count(*) FROM sqlite_master WHERE name = 'Reading'")).toBe(0);
    expect(await scalar('SELECT count(*) FROM Pot')).toBe(2);
  });

  it('only a subscription the server answered unknown and no longer defines is removed, and its rows stay', async () => {
    const { open, run, scalar, events } = await device(false);
    const store = await open(current);
    await store.saveHello(hello); // defines "pots" only: "other-pots" is forbidden, not unknown
    const none = G9SyncParameters.fromValues(null);
    const stale = await store.ensureSubscription('site-readings', none, false, null, false);
    const forbidden = await store.ensureSubscription('other-pots', none, false, null, false);
    const pots = await store.ensureSubscription('pots', none, false, null, false);
    await store.updateSubscription(stale.key, { state: G9ESubscriptionState.Failed, errorCode: G9SyncErrorCodes.UnknownSubscription });
    await store.updateSubscription(forbidden.key, { state: G9ESubscriptionState.Failed, errorCode: G9SyncErrorCodes.SubscriptionForbidden });
    await store.updateSubscription(pots.key, { state: G9ESubscriptionState.Failed, errorCode: G9SyncErrorCodes.UnknownSubscription });
    await run(`UPDATE g9_rows SET subs = subs | ${2 ** stale.slot} WHERE pk = 'p1'`);

    const dryRun = await store.retireOutsideModel({ tables: [] });
    expect(dryRun.subscriptions.map((s) => s.outcome)).toEqual([G9ESqliteRetirementOutcome.WouldRetire]);
    expect(await store.getSubscriptions()).toHaveLength(3);

    const result = await store.retireOutsideModel({ apply: true, tables: [] });

    expect(result.subscriptions).toHaveLength(1);
    expect(result.subscriptions[0]!.key).toBe(stale.key);
    expect(result.subscriptions[0]!.outcome).toBe(G9ESqliteRetirementOutcome.Retired);
    expect(events).toContain(20127);
    expect((await store.getSubscriptions()).map((s) => s.name).sort()).toEqual(['other-pots', 'pots']);
    expect(await scalar('SELECT count(*) FROM Pot')).toBe(2); // Keep: the rows it held are still there
    expect(result.tables).toEqual([]);
  });

  it('the list of metadata tables per table id is complete', async () => {
    const { open, run } = await device(false);
    await open(current);

    const withTid = (
      await run(
        "SELECT m.name FROM sqlite_master AS m WHERE m.type = 'table' AND m.name LIKE 'g9\\_%' ESCAPE '\\' " +
          "AND m.name <> 'g9_tables' AND EXISTS (SELECT 1 FROM pragma_table_info(m.name) AS p WHERE p.name = 'tid') ORDER BY m.name",
      )
    ).map((r) => r[0]);

    expect(withTid).toEqual([...TID_TABLES].sort());
  });

  it('a table the model gains again gets a new id and adopts its rows', async () => {
    const { open, scalar } = await device(false);
    const store = await open(current);
    const old = (await store.retireOutsideModel({ apply: true })).tables[0]!;
    await store.dispose();

    const again = await open(previous);

    const tid = (await scalar("SELECT tid FROM g9_tables WHERE local_name = 'Reading'")) as number;
    expect(tid).toBeGreaterThan(old.tid);
    expect(await scalar(`SELECT count(*) FROM g9_rows WHERE tid = ${tid} AND dirty = 0`)).toBe(3);
    expect(await again.getForeignTriggers()).toEqual([]);
  });
});
