# Orphan reconciliation — 2026-12-04 (ADR-0086)

`G9SYNC_ORPHAN_BENCH=1 npx vitest run --config vitest.interop.config.ts test/interop/orphanBench.test.ts --pool=forks --execArgv=--no-opt --execArgv=--no-sparkplug --execArgv=--no-maglev`
(V8 with no JIT tier, a stand-in for a phone's interpreter; LES-0097). One site of 150,000 pots from the sample server; 30,000 of them
removed on the server without a trace (capture off), then a forced reconciliation. 1.5.27 from a worktree of 52bc574 with this
benchmark copied in, alternating with the 1.5.28 candidate, three runs each, on a shared Windows machine. Driver calls, statements
and rows read are the bridge's cost on a phone.

# Orphan reconciliation (1.5.27 run 1; --no-opt --no-sparkplug --no-maglev)
| Scenario | Wall | Phases | Driver calls | Statements | Rows |
|---|---|---|---|---|---|
| first download (150002 rows) | 3.4 s | | 207 | 273 | 5260 |
| nothing changed, first digest | 5.7 s | Reconciling 5.7 s | 114 | 141 | 150945 |
| nothing changed, hashes cached | 0.5 s | Reconciling 0.5 s | 98 | 125 | 944 |
| 30000 orphans, hashes cached | 3.5 s | Reconciling 3.4 s | 152 | 189 | 240977 |
|  | 20020 Reconciled site-pots?SiteId=<site> / farm.Pot: 256 buckets differed, fetched 0, adopted 0, moved out 30000 | | | | |
| 30000 orphans, no cached hash | 8.6 s | Reconciling 8.5 s | 168 | 205 | 390978 |
|  | 20020 Reconciled site-pots?SiteId=<site> / farm.Pot: 256 buckets differed, fetched 0, adopted 0, moved out 30000 | | | | |
|  | server holds 120000 pots of the site after the orphans went | | | | |

# Orphan reconciliation (1.5.28c run 1; --no-opt --no-sparkplug --no-maglev)
| Scenario | Wall | Phases | Driver calls | Statements | Rows |
|---|---|---|---|---|---|
| first download (150002 rows) | 4.5 s | | 209 | 275 | 5264 |
| nothing changed, first digest | 1.5 s | Reconciling 1.4 s | 99 | 126 | 935 |
|  | 20124 Digest of Site: hashed 2 rows whose cached hash was stale in 3 ms, aggregated in 1 ms | | | | |
|  | 20020 Reconciled sites in steps: digest 5 ms, listing 23 ms (0 keys), local read 0 ms (0 rows), compare 0 ms, fetch 0 ms, apply 0 ms | | | | |
|  | 20124 Digest of Pot: hashed 0 rows whose cached hash was stale in 14 ms, aggregated in 104 ms | | | | |
|  | 20020 Reconciled site-pots?SiteId=<site> in steps: digest 118 ms, listing 485 ms (0 keys), local read 0 ms (0 rows), compare 0 ms, fetch 0 ms, apply 0 ms | | | | |
| nothing changed, hashes cached | 0.7 s | Reconciling 0.7 s | 98 | 125 | 934 |
|  | 20124 Digest of Site: hashed 0 rows whose cached hash was stale in 0 ms, aggregated in 1 ms | | | | |
|  | 20020 Reconciled sites in steps: digest 1 ms, listing 5 ms (0 keys), local read 0 ms (0 rows), compare 0 ms, fetch 0 ms, apply 0 ms | | | | |
|  | 20124 Digest of Pot: hashed 0 rows whose cached hash was stale in 17 ms, aggregated in 125 ms | | | | |
|  | 20020 Reconciled site-pots?SiteId=<site> in steps: digest 142 ms, listing 500 ms (0 keys), local read 0 ms (0 rows), compare 0 ms, fetch 0 ms, apply 0 ms | | | | |
| 30000 orphans, hashes cached | 4.0 s | Reconciling 3.9 s | 128 | 161 | 155954 |
|  | 20124 Digest of Site: hashed 0 rows whose cached hash was stale in 0 ms, aggregated in 1 ms | | | | |
|  | 20020 Reconciled sites in steps: digest 1 ms, listing 3 ms (0 keys), local read 0 ms (0 rows), compare 0 ms, fetch 0 ms, apply 0 ms | | | | |
|  | 20124 Digest of Pot: hashed 0 rows whose cached hash was stale in 15 ms, aggregated in 107 ms | | | | |
|  | 20020 Reconciled site-pots?SiteId=<site> / farm.Pot: 256 buckets differed, fetched 0, adopted 0, moved out 30000; local read 451 ms (150000 rows), compare 130 ms, fetch 1 ms, apply 2069 ms | | | | |
|  | 20020 Reconciled site-pots?SiteId=<site> in steps: digest 122 ms, listing 1109 ms (120000 keys), local read 451 ms (150000 rows), compare 130 ms, fetch 1 ms, apply 2069 ms | | | | |
| 30000 orphans, no cached hash | 6.9 s | Connecting 0.1 s, Reconciling 6.8 s | 144 | 177 | 305955 |
|  | 20124 Digest of Site: hashed 2 rows whose cached hash was stale in 4 ms, aggregated in 0 ms | | | | |
|  | 20020 Reconciled sites in steps: digest 4 ms, listing 7 ms (0 keys), local read 0 ms (0 rows), compare 0 ms, fetch 0 ms, apply 0 ms | | | | |
|  | 20124 Digest of Pot: hashed 150000 rows whose cached hash was stale in 3356 ms, aggregated in 106 ms | | | | |
|  | 20020 Reconciled site-pots?SiteId=<site> / farm.Pot: 256 buckets differed, fetched 0, adopted 0, moved out 30000; local read 467 ms (150000 rows), compare 109 ms, fetch 1 ms, apply 1658 ms | | | | |
|  | 20020 Reconciled site-pots?SiteId=<site> in steps: digest 3462 ms, listing 1110 ms (120000 keys), local read 467 ms (150000 rows), compare 109 ms, fetch 1 ms, apply 1658 ms | | | | |
|  | server holds 120000 pots of the site after the orphans went | | | | |

# Orphan reconciliation (1.5.27 run 2; --no-opt --no-sparkplug --no-maglev)
| Scenario | Wall | Phases | Driver calls | Statements | Rows |
|---|---|---|---|---|---|
| first download (150002 rows) | 3.4 s | | 207 | 273 | 5260 |
| nothing changed, first digest | 5.8 s | Reconciling 5.8 s | 114 | 141 | 150929 |
| nothing changed, hashes cached | 0.5 s | Reconciling 0.5 s | 98 | 125 | 928 |
| 30000 orphans, hashes cached | 3.4 s | Reconciling 3.4 s | 152 | 189 | 240961 |
|  | 20020 Reconciled site-pots?SiteId=<site> / farm.Pot: 256 buckets differed, fetched 0, adopted 0, moved out 30000 | | | | |
| 30000 orphans, no cached hash | 8.5 s | Reconciling 8.5 s | 168 | 205 | 390962 |
|  | 20020 Reconciled site-pots?SiteId=<site> / farm.Pot: 256 buckets differed, fetched 0, adopted 0, moved out 30000 | | | | |
|  | server holds 120000 pots of the site after the orphans went | | | | |

# Orphan reconciliation (1.5.28c run 2; --no-opt --no-sparkplug --no-maglev)
| Scenario | Wall | Phases | Driver calls | Statements | Rows |
|---|---|---|---|---|---|
| first download (150002 rows) | 4.2 s | | 209 | 275 | 5264 |
| nothing changed, first digest | 0.6 s | Reconciling 0.5 s | 99 | 126 | 942 |
|  | 20124 Digest of Site: hashed 2 rows whose cached hash was stale in 4 ms, aggregated in 1 ms | | | | |
|  | 20020 Reconciled sites in steps: digest 6 ms, listing 24 ms (0 keys), local read 0 ms (0 rows), compare 0 ms, fetch 0 ms, apply 0 ms | | | | |
|  | 20124 Digest of Pot: hashed 0 rows whose cached hash was stale in 14 ms, aggregated in 104 ms | | | | |
|  | 20020 Reconciled site-pots?SiteId=<site> in steps: digest 119 ms, listing 361 ms (0 keys), local read 0 ms (0 rows), compare 0 ms, fetch 0 ms, apply 0 ms | | | | |
| nothing changed, hashes cached | 0.6 s | Reconciling 0.5 s | 98 | 125 | 941 |
|  | 20124 Digest of Site: hashed 0 rows whose cached hash was stale in 0 ms, aggregated in 0 ms | | | | |
|  | 20020 Reconciled sites in steps: digest 1 ms, listing 5 ms (0 keys), local read 0 ms (0 rows), compare 0 ms, fetch 0 ms, apply 0 ms | | | | |
|  | 20124 Digest of Pot: hashed 0 rows whose cached hash was stale in 17 ms, aggregated in 108 ms | | | | |
|  | 20020 Reconciled site-pots?SiteId=<site> in steps: digest 126 ms, listing 380 ms (0 keys), local read 0 ms (0 rows), compare 0 ms, fetch 0 ms, apply 0 ms | | | | |
| 30000 orphans, hashes cached | 3.2 s | Reconciling 3.2 s | 128 | 161 | 155961 |
|  | 20124 Digest of Site: hashed 0 rows whose cached hash was stale in 0 ms, aggregated in 0 ms | | | | |
|  | 20020 Reconciled sites in steps: digest 1 ms, listing 4 ms (0 keys), local read 0 ms (0 rows), compare 0 ms, fetch 0 ms, apply 0 ms | | | | |
|  | 20124 Digest of Pot: hashed 0 rows whose cached hash was stale in 15 ms, aggregated in 104 ms | | | | |
|  | 20020 Reconciled site-pots?SiteId=<site> / farm.Pot: 256 buckets differed, fetched 0, adopted 0, moved out 30000; local read 447 ms (150000 rows), compare 141 ms, fetch 5 ms, apply 1358 ms | | | | |
|  | 20020 Reconciled site-pots?SiteId=<site> in steps: digest 119 ms, listing 1112 ms (120000 keys), local read 447 ms (150000 rows), compare 141 ms, fetch 5 ms, apply 1358 ms | | | | |
| 30000 orphans, no cached hash | 6.5 s | Reconciling 6.4 s | 144 | 177 | 305962 |
|  | 20124 Digest of Site: hashed 2 rows whose cached hash was stale in 2 ms, aggregated in 0 ms | | | | |
|  | 20020 Reconciled sites in steps: digest 4 ms, listing 4 ms (0 keys), local read 0 ms (0 rows), compare 0 ms, fetch 0 ms, apply 0 ms | | | | |
|  | 20124 Digest of Pot: hashed 150000 rows whose cached hash was stale in 3383 ms, aggregated in 107 ms | | | | |
|  | 20020 Reconciled site-pots?SiteId=<site> / farm.Pot: 256 buckets differed, fetched 0, adopted 0, moved out 30000; local read 498 ms (150000 rows), compare 132 ms, fetch 1 ms, apply 1156 ms | | | | |
|  | 20020 Reconciled site-pots?SiteId=<site> in steps: digest 3490 ms, listing 1141 ms (120000 keys), local read 498 ms (150000 rows), compare 132 ms, fetch 1 ms, apply 1156 ms | | | | |
|  | server holds 120000 pots of the site after the orphans went | | | | |

# Orphan reconciliation (1.5.27 run 3; --no-opt --no-sparkplug --no-maglev)
| Scenario | Wall | Phases | Driver calls | Statements | Rows |
|---|---|---|---|---|---|
| first download (150002 rows) | 3.3 s | | 207 | 273 | 5260 |
| nothing changed, first digest | 5.8 s | Reconciling 5.8 s | 114 | 141 | 150936 |
| nothing changed, hashes cached | 0.5 s | Reconciling 0.5 s | 98 | 125 | 935 |
| 30000 orphans, hashes cached | 3.9 s | Reconciling 3.8 s | 152 | 189 | 240968 |
|  | 20020 Reconciled site-pots?SiteId=<site> / farm.Pot: 256 buckets differed, fetched 0, adopted 0, moved out 30000 | | | | |
| 30000 orphans, no cached hash | 9.5 s | Reconciling 9.5 s | 168 | 205 | 390969 |
|  | 20020 Reconciled site-pots?SiteId=<site> / farm.Pot: 256 buckets differed, fetched 0, adopted 0, moved out 30000 | | | | |
|  | server holds 120000 pots of the site after the orphans went | | | | |

# Orphan reconciliation (1.5.28c run 3; --no-opt --no-sparkplug --no-maglev)
| Scenario | Wall | Phases | Driver calls | Statements | Rows |
|---|---|---|---|---|---|
| first download (150002 rows) | 4.0 s | | 209 | 275 | 5264 |
| nothing changed, first digest | 0.7 s | Reconciling 0.7 s | 99 | 126 | 935 |
|  | 20124 Digest of Site: hashed 2 rows whose cached hash was stale in 3 ms, aggregated in 1 ms | | | | |
|  | 20020 Reconciled sites in steps: digest 5 ms, listing 26 ms (0 keys), local read 0 ms (0 rows), compare 0 ms, fetch 0 ms, apply 0 ms | | | | |
|  | 20124 Digest of Pot: hashed 0 rows whose cached hash was stale in 15 ms, aggregated in 106 ms | | | | |
|  | 20020 Reconciled site-pots?SiteId=<site> in steps: digest 121 ms, listing 501 ms (0 keys), local read 0 ms (0 rows), compare 0 ms, fetch 0 ms, apply 0 ms | | | | |
| nothing changed, hashes cached | 0.6 s | Reconciling 0.5 s | 98 | 125 | 934 |
|  | 20124 Digest of Site: hashed 0 rows whose cached hash was stale in 0 ms, aggregated in 0 ms | | | | |
|  | 20020 Reconciled sites in steps: digest 1 ms, listing 5 ms (0 keys), local read 0 ms (0 rows), compare 0 ms, fetch 0 ms, apply 0 ms | | | | |
|  | 20124 Digest of Pot: hashed 0 rows whose cached hash was stale in 15 ms, aggregated in 108 ms | | | | |
|  | 20020 Reconciled site-pots?SiteId=<site> in steps: digest 124 ms, listing 383 ms (0 keys), local read 0 ms (0 rows), compare 0 ms, fetch 0 ms, apply 0 ms | | | | |
| 30000 orphans, hashes cached | 3.1 s | Reconciling 3.1 s | 128 | 161 | 155954 |
|  | 20124 Digest of Site: hashed 0 rows whose cached hash was stale in 0 ms, aggregated in 0 ms | | | | |
|  | 20020 Reconciled sites in steps: digest 1 ms, listing 4 ms (0 keys), local read 0 ms (0 rows), compare 0 ms, fetch 0 ms, apply 0 ms | | | | |
|  | 20124 Digest of Pot: hashed 0 rows whose cached hash was stale in 15 ms, aggregated in 104 ms | | | | |
|  | 20020 Reconciled site-pots?SiteId=<site> / farm.Pot: 256 buckets differed, fetched 0, adopted 0, moved out 30000; local read 556 ms (150000 rows), compare 161 ms, fetch 1 ms, apply 1096 ms | | | | |
|  | 20020 Reconciled site-pots?SiteId=<site> in steps: digest 119 ms, listing 1117 ms (120000 keys), local read 556 ms (150000 rows), compare 161 ms, fetch 1 ms, apply 1096 ms | | | | |
| 30000 orphans, no cached hash | 6.2 s | Reconciling 6.2 s | 144 | 177 | 305955 |
|  | 20124 Digest of Site: hashed 2 rows whose cached hash was stale in 2 ms, aggregated in 1 ms | | | | |
|  | 20020 Reconciled sites in steps: digest 4 ms, listing 5 ms (0 keys), local read 0 ms (0 rows), compare 0 ms, fetch 0 ms, apply 0 ms | | | | |
|  | 20124 Digest of Pot: hashed 150000 rows whose cached hash was stale in 3307 ms, aggregated in 107 ms | | | | |
|  | 20020 Reconciled site-pots?SiteId=<site> / farm.Pot: 256 buckets differed, fetched 0, adopted 0, moved out 30000; local read 479 ms (150000 rows), compare 113 ms, fetch 1 ms, apply 1077 ms | | | | |
|  | 20020 Reconciled site-pots?SiteId=<site> in steps: digest 3414 ms, listing 1078 ms (120000 keys), local read 479 ms (150000 rows), compare 113 ms, fetch 1 ms, apply 1077 ms | | | | |
|  | server holds 120000 pots of the site after the orphans went | | | | |
