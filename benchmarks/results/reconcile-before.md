# Large reconciliation (before)

Run 2026-12-03 16:35 UTC · nine tables, 300,000 rows of one farm (and 10 % as many of another) · .NET client, SQLite file, in-memory transport
- **Machine:** X64, 24 logical cores
- **OS / runtime:** Microsoft Windows 10.0.26200 / .NET 10.0.15
- **PostgreSQL:** 18.6 (Debian 18.6-1.pgdg13+2) (loopback, same machine)

First download: 4.4 s.

| Scenario | Run | Reconciling | Planning | Downloading | Applying | Rows applied |
|---|---|---|---|---|---|---|
| every version changed (the server moved databases) | 8.4 s | 8.4 s | 0.0 s | 0.0 s | 0.0 s | 300,000 |
| 1 % of the rows changed | 4.9 s | 4.8 s | 0.0 s | 0.0 s | 0.0 s | 2,909 |
