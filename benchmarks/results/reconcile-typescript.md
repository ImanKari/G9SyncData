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
