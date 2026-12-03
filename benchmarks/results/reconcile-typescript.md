# Large reconciliation, TypeScript client (ADR-0083)

Run 2026-12-03 · `js/packages/syncdata/test/interop/reconcileBench.test.ts` (`G9SYNC_RECONCILE_BENCH=1`) · Node 22, node:sqlite,
the .NET sample server (Debug) over SignalR MessagePack, PostgreSQL 18 on loopback · three sites of 99,000 pots (297,003 rows,
each subscription under the 1.5.24 client's 100,000-row hand-over) · server versions changed with the values unchanged, the
tracking table vacuumed after the change. "before" = 1.5.24 (`d6d37ba`), "after" = 1.5.25. Driver calls are what a Lynx device
pays as bridge calls; statements are what SQLite runs.

The machine was shared: the same scenario varied by up to 2-3× between runs (every after-run is listed).

| Scenario | Library | Run | Driver calls | Statements | Rows read |
|---|---|---|---|---|---|
| every version changed | before | 27.5 / 29.1 / 33.1 / 33.7 s | 752 | 741,259 | 594,448 |
| every version changed | after | 5.6 / 9.3 / 13.4 / 13.9 / 18.6 s (hand-over: listing 1.1 s, mark + plan 1.9-5.9 s, snapshot download + apply 2.2-6.4 s) | 298 | 347 | 2,355 |
| 1 % changed | before | 7.3 / 8.9 / 10.5 / 11.2 s | 144 | 7,116 – 7,524 | 594,278 |
| 1 % changed (hashes cached) | after | 5.5 / 5.7 / 7.6 / 9.1 / 9.2 s | 154 | 7,267 – 7,591 | ~287,000 |
| nothing changed, first digest | before | 2.0 – 2.5 s | 95 | 122 | 297,223 |
| nothing changed, first digest (fills the hash cache once) | after | 6.8 s (the fill alone: 2.5 s per 300k rows in a store test; 0.24 s per digest afterwards) | 136 | 163 | 299,210 |

## Another environment (1.5.26, ADR-0084) - 2026-12-04, a shared machine under load (antivirus, another session), alternating runs

The server gets a new epoch, every version changes and 10 % of the pots are deleted; the device keeps its database from before. Columns as above (scenario, wall, phases and steps, applied, driver calls, statements, rows).

### TypeScript reconciliation (1.5.25)
| another environment (new epoch, every version, 10 % gone) | 15.1 s | Connecting 0.0 s, Reconciling 4.0 s, Planning 0.4 s, Downloading 1.8 s, Applying 8.8 s; digesting 0.4 s, listing 0.4 s, handed over 3.2 s | 297000 | 346 | 30421 | 122498 | subscriptions 4 |
### TypeScript reconciliation (1.5.25 #1)
| another environment (new epoch, every version, 10 % gone) | 40.1 s | Connecting 0.0 s, Reconciling 20.3 s, Planning 0.8 s, Downloading 6.5 s, Applying 12.3 s; digesting 0.4 s, listing 0.4 s, handed over 19.5 s | 297000 | 346 | 29797 | 120006 | subscriptions 4 |
### TypeScript reconciliation (1.5.26 #1)
| another environment (new epoch, every version, 10 % gone) | 19.8 s | Connecting 0.0 s, Reconciling 7.6 s, Planning 0.4 s, Downloading 3.4 s, Applying 8.3 s; handed over 7.6 s | 297003 | 333 | 400 | 89135 | subscriptions 4 |
### TypeScript reconciliation (1.5.25 #2)
| another environment (new epoch, every version, 10 % gone) | 23.2 s | Connecting 0.0 s, Reconciling 9.0 s, Planning 0.4 s, Downloading 5.0 s, Applying 8.7 s; digesting 0.4 s, listing 0.4 s, handed over 8.2 s | 297000 | 346 | 30037 | 120960 | subscriptions 4 |
### TypeScript reconciliation (1.5.26 #2)
| another environment (new epoch, every version, 10 % gone) | 20.6 s | Connecting 0.1 s, Reconciling 5.6 s, Planning 0.4 s, Downloading 4.2 s, Applying 10.3 s; handed over 5.6 s | 297003 | 333 | 400 | 89192 | subscriptions 4 |
