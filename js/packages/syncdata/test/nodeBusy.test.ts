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

it.each(['commit', 'timeout', 'abort'])('Node SQLite atomic batch behind another writer: %s', async (ending) => {
  const dir = mkdtempSync(join(tmpdir(), 'g9-busy-'));
  const driver = nodeSqliteDriver();
  const path = join(dir, 'test.db');
  const a = await driver.open({ path, create: true, pragmas: { journalMode: 'wal' } });
  const b = await driver.open({ path, pragmas: { busyTimeoutMs: ending === 'timeout' ? 40 : 2000 } });
  let ticks = 0;
  const ticker = setInterval(() => ticks++, 5);
  try {
    await driver.run(a, [sql('CREATE TABLE t(x)')]);
    const holder = await driver.begin(a, 'immediate');
    await driver.run(a, [sql('INSERT INTO t VALUES (0)')], { tx: holder });
    const abort = new AbortController();
    // The read and the pragma pass before the lock is met: the replay must return each result once and stay asynchronous.
    const batch = driver.run(
      b,
      [sql('SELECT count(*) FROM t'), sql('PRAGMA busy_timeout'), sql('INSERT INTO t VALUES (1)'), sql('INSERT INTO t VALUES (2)')],
      { atomic: true, signal: abort.signal },
    );
    if (ending === 'commit') {
      const [results] = await Promise.all([batch, new Promise((resolve) => setTimeout(resolve, 100)).then(() => driver.commit(holder))]);
      expect(results.map((r) => r.rows)).toEqual([[[1]], [[2000]], [], []]);
      expect(ticks).toBeGreaterThan(2);
    } else {
      if (ending === 'abort') setTimeout(() => abort.abort(), 20);
      await expect(batch).rejects.toMatchObject({ code: ending === 'abort' ? 'cancelled' : 'busy' });
      expect(ticks).toBeGreaterThan(0);
      await driver.commit(holder);
      // No transaction is left open on the session.
      await driver.run(b, [sql('INSERT INTO t VALUES (3)')], { atomic: true });
    }
    expect((await driver.run(a, [sql('SELECT x FROM t ORDER BY x')]))[0]?.rows).toEqual(ending === 'commit' ? [[0], [1], [2]] : [[0], [3]]);
  } finally {
    clearInterval(ticker);
    await driver.close(b);
    await driver.close(a);
    rmSync(dir, { recursive: true, force: true });
  }
});

it('Node SQLite atomic batch refused inside a raw transaction leaves that transaction alone', async () => {
  const driver = nodeSqliteDriver();
  const session = await driver.open({ path: ':memory:' });
  try {
    await driver.run(session, [sql('CREATE TABLE t(x)'), sql('BEGIN'), sql('INSERT INTO t VALUES (1)')]);
    await expect(driver.run(session, [sql('INSERT INTO t VALUES (2)')], { atomic: true })).rejects.toThrow('within a transaction');
    await driver.run(session, [sql('COMMIT')]);
    expect((await driver.run(session, [sql('SELECT x FROM t')]))[0]?.rows).toEqual([[1]]);
  } finally {
    await driver.close(session);
  }
});
