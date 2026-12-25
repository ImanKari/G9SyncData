/// <reference types="node" />
// ADR-0109 (1.6.2) against the real .NET sample server: a run that resumes a cut download also brings what changed since that download was
// planned - as rows and as a snapshot file. Twin of SnapshotFileSyncTests.A_run_that_resumes_a_download_also_brings_what_changed_*.
import { mkdtempSync, existsSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { describe, expect, it } from 'vitest';
import { G9SyncParameters } from '../../src/abstractions/parameters.js';
import { G9SyncEngine } from '../../src/client/engine.js';
import { G9ESyncOutcome } from '../../src/client/runs.js';
import { nodeSnapshotFileSink, nodeSqliteDriver, useNodeBrotli } from '../../src/node/index.js';
import { G9ESyncHubProtocol, G9SignalRSyncTransport } from '../../src/signalr/transport.js';
import { G9SqliteSyncStore } from '../../src/sqlite/store.js';
import { G9ETransportOperation, G9FaultInjectingTransport } from '../../src/testing/index.js';
import { postgresAvailable, run, startServer, testServer, withServerLog, type SampleServer } from './harness.js';
import { sampleModel } from './scenario.js';

useNodeBrotli();
const skip = await postgresAvailable();

async function psql(server: SampleServer, sql: string): Promise<string> {
  const parts = testServer();
  const path = process.env.G9SYNC_PSQL || (existsSync('D:\\Apps\\pgsql\\bin\\psql.exe') ? 'D:\\Apps\\pgsql\\bin\\psql.exe' : 'psql');
  return run(path, ['-h', parts.host ?? 'localhost', '-p', parts.port ?? '5432', '-U', parts.username ?? 'postgres', '-d', server.database, '-v', 'ON_ERROR_STOP=1', '-At', '-c', sql], {
    env: { ...process.env, PGPASSWORD: parts.password ?? process.env.PGPASSWORD ?? '' },
  });
}

describe.skipIf(skip !== null)('a run that resumes a download (ADR-0109), against the sample server', () => {
  it('brings what changed since the plan: rows and a snapshot file', async () => {
    const server = await startServer();
    const folder = mkdtempSync(join(tmpdir(), 'g9sync-js-resumed-'));
    try {
      await withServerLog(server, async () => {
        const site = (await psql(server, `SELECT "Id" FROM farm."Site" ORDER BY "Name" LIMIT 1`)).trim();
        const pots = (await psql(server, `SELECT "Id" FROM farm."Pot" WHERE "SiteId" = '${site}' ORDER BY "Id" LIMIT 2`)).trim().split(/\r?\n/);
        for (const [index, files] of [false, true].entries()) {
          const driver = nodeSqliteDriver();
          const path = join(folder, `d${index}.db`);
          const store = new G9SqliteSyncStore({ driver, databasePath: path, snapshotFiles: files ? nodeSnapshotFileSink(join(folder, 'files')) : null });
          const transport = new G9FaultInjectingTransport(new G9SignalRSyncTransport({ url: server.hubUrl, protocol: G9ESyncHubProtocol.MessagePack, client: { transport: 'websockets', logLevel: 'none' } }));
          const lines: string[] = [];
          const engine = new G9SyncEngine(store, transport, sampleModel(), { appVersion: 'resumed', pullOnChangesAvailable: false, maxRetries: 0, logger: { log: (_l, id, m) => void lines.push(`${id} ${m}`) } });
          const session = await driver.open({ path, create: true });
          const one = async (sql: string) => (await driver.run(session, [{ sql, params: [] }]))[0]!.rows[0]![0];
          try {
            await engine.initialize();
            await engine.subscribe('sites'); // a dependency added inside the first run changes the stage's generation (limitations.md)
            await engine.subscribe('site-pots', new G9SyncParameters().setGuid('SiteId', site));
            transport.faults.breakStreamAfter(G9ETransportOperation.Pull, 2);
            expect((await engine.sync()).outcome).toBe(G9ESyncOutcome.Failed);
            await psql(server, `UPDATE farm."Pot" SET "Note" = 'since ${index}' WHERE "Id" = '${pots[index]}'`);

            const resumed = await engine.sync();
            expect(resumed.error?.message ?? null).toBeNull();
            expect(lines.some((l) => l.startsWith('20012')) && lines.some((l) => l.startsWith('20039')), `files ${files}: ` + lines.join('\n')).toBe(true);
            expect(lines.some((l) => l.startsWith('20025'))).toBe(files);
            expect(Number(await one(`SELECT count(*) FROM Pot WHERE Note = 'since ${index}'`))).toBe(1);
            expect((await engine.sync()).downloaded).toBe(0);
          } finally {
            await driver.close(session);
            await engine.dispose();
            await transport.dispose();
            await store.dispose();
          }
        }
      });
    } finally {
      await server.stop();
      try {
        rmSync(folder, { recursive: true, force: true });
      } catch {
        // a late SQLite handle on Windows; the temp folder is disposable
      }
    }
  }, 600_000);
});
