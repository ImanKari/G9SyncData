# Push by held subscriptions (ADR-0116): latest

2026-12-30 00:51 UTC, 220 sites, 660,000 pots and trees; ms, median of 3 (1 above 5 s).

| Push | 1 | 30 | 100 | 220 |
|---|---|---|---|---|
| 200 edits of Tree | 78 | 126 | 208 | 410 |
| 2,000 edits of Tree | 428 | 255 | 356 | 464 |
| 200 edits of Pot | 101 | 146 | 164 | 275 |
| 2,000 edits of Pot | 261 | 233 | 276 | 373 |
| 200 new trees with their placements | 153 | 319 | 406 | 726 |
| 180 edits of Pot, 20 of a site not held | 89 | 127 | 223 | - |

Before (1.9.0), the same machine and data (a value above 5 s is a single run):

| Push | 1 | 30 | 100 | 220 |
|---|---|---|---|---|
| 200 edits of Tree | 61 | 251 | 4,061 | 8,860 |
| 2,000 edits of Tree | 180 | 1,758 | 5,639 | 14,374 |
| 200 edits of Pot | 64 | 199 | 2,696 | 5,976 |
| 2,000 edits of Pot | 187 | 1,151 | 3,677 | 8,840 |
| 200 new trees with their placements | 89 | 504 | 8,778 | 24,991 |
| 180 edits of Pot, 20 of a site not held | 55 | 194 | 2,937 | - |

JIT off alone: 987, 6,367, 627, 3,017 and 1,205 ms at 220.
