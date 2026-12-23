/// <reference types="node" />
import { mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { expect, it } from 'vitest';
import { nodeSqliteDriver } from '../src/node/index.js';

const sql = (sql: string) => ({ sql, params: [] });

it.each(['begin', 'write', 'timeout'])('Node SQLite contention on %s', async (operation) => {
  const dir = mkdtempSync(join(tmpdir(), 'g9-busy-'));
  const driver = nodeSqliteDriver();
  const path = join(dir, 'test.db');
  const a = await driver.open({ path, create: true });
  const b = await driver.open({ path, pragmas: { busyTimeoutMs: 500 } });
  try {
    await driver.run(a, [sql('CREATE TABLE t(x)')]);
    if (operation === 'write') await driver.run(b, [sql('PRAGMA busy_timeout = 500')]);
    expect((await driver.run(b, [sql('PRAGMA busy_timeout')]))[0]?.rows).toEqual([[500]]);
    const holder = await driver.begin(a, 'immediate');
    if (operation === 'timeout') {
      await driver.run(b, [sql('PRAGMA busy_timeout = 20')]);
      expect((await driver.run(b, [sql('PRAGMA busy_timeout')]))[0]?.rows).toEqual([[20]]);
      const start = performance.now();
      await expect(driver.run(b, [sql('INSERT INTO t VALUES (1)')])).rejects.toMatchObject({ code: 'busy', sqliteCode: 5 });
      expect(performance.now() - start).toBeGreaterThanOrEqual(15);
      await driver.rollback(holder);
      return;
    }
    const release = new Promise<void>((resolve) => setTimeout(resolve, 20)).then(() => driver.commit(holder));
    const write = async () => {
      if (operation === 'begin') {
        const tx = await driver.begin(b, 'immediate');
        await driver.run(b, [sql('INSERT INTO t VALUES (1)')], { tx });
        await driver.commit(tx);
      } else {
        await driver.run(b, [sql('CREATE TEMP TABLE once_only(x)'), sql('INSERT INTO t VALUES (1)')]);
      }
    };
    await Promise.all([release, write()]);
    expect((await driver.run(a, [sql('SELECT x FROM t')]))[0]?.rows).toEqual([[1]]);
  } finally {
    await driver.close(b);
    await driver.close(a);
    rmSync(dir, { recursive: true, force: true });
  }
});
