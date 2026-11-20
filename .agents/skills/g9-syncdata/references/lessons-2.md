# Lessons LES-0046 … LES-0070

The TypeScript twin, the Lynx bridge, snapshot files, push ordering and refusals. How lessons are written: `lessons.md`.

| LES | Rule | Cause |
|---|---|---|
| 0046 | Formatting rules come from the golden vectors, never from memory | .NET writes a double in fixed notation up to exponent 16 (`1E+17`), not 14; a computed column's hash text would differ forever |
| 0047 | MessagePack (Nerdbank) writes PascalCase keys, every field (nulls and defaults), GUIDs as extension 2 (big-endian text order), `DateTime` as the timestamp extension; JSON is camelCase without nulls | no spec says it; golden hub messages pin both directions |
| 0048 | The TypeScript store reads REAL values with `CAST(col AS TEXT)` | SQLite prints 15 or 17 digits, never the shortest; the .NET push parses exactly that text |
| 0049 | Compare two stores' schemas with line endings normalised | trigger SQL carries the CRLF/LF of the checkout the store was built from |
| 0050 | Verify a Lynx native module with Lynx's own signature builder (`LynxBridgeSignatureTest`) and fix codegen output (`scripts/android-bridge-types.mjs --fix`); kapt needs `androidx.annotation` on the compile classpath | one `Object` parameter made every method `undefined`; a compile check is not a bridge check |
| 0051 | On a bridged driver count driver calls per row like queries per request; batch reads, decide in order, write with explicit `local_seq` | an unsubscribe of 25,000 rows took 850 s on Lynx; Node hides the cost |
| 0052 | Every ordering that feeds stored state needs a total order: subscriptions pull by creation, then slot, then key | two subscriptions in one millisecond pulled in GUID order on one machine |
| 0053 | Count the start-up path's calls too: provision every table from one bulk read and one batch | opening the store cost 296 bridge calls per app start |
| 0054 | State the exact ordering condition next to a slow path; a fast path usually fits inside it (`moveOutMany`) | move-outs cost ~34 ms each on Lynx in every reconcile |
| 0055 | Count calls per RUN: `saveHello` and per-table reads are one batch and one `UNION ALL` | a no-change sync cost 216 bridge calls |
| 0056 | Cache per object what cannot change for its life (journal mode, `synchronous`); stage a chunk in one driver call | a third of a first download was PRAGMAs |
| 0057 | Check `EXPLAIN QUERY PLAN` on a full-size database: `+tid IN (…)` keeps the partial `g9_rows_dirty` index | pushing one row scanned 486 k rows (16 s → 0.6 s) |
| 0058 | In a file meant for the wire, count the copies of the widest value first: version tables key by rowid | every key was stored three times (+16 % bytes) |
| 0059 | A cleanup deletes only names it wrote, tested among files it did not create; Lynx staging is per database | a `*.sqlite*` sweep could delete the app's database |
| 0060 | Every loop that uses a lazily initialised resource waits for it | effect delivery raced the store's initialisation |
| 0061 | Clear pending rows of a table negotiated download-only at Hello (event 20109) | an imported row in a table that can never push stayed pending forever |
| 0062 | Post-write authorisation runs when the whole push is applied, with a push-level retry for what still ends outside | a new row whose scope runs through a later table was refused (`CrossTableWriteScopeTests`) |
| 0063 | Stage and authorise every table first, apply deletes child-first, then upserts parent-first | deleting a parent with its child failed on the foreign key |
| 0064 | A retry budget counts failures WITHOUT durable progress, not drops | a long download failed at its sixth drop although each had moved it on |
| 0065 | Nothing that can fail for the same reason as the retried step belongs in its handler | a failed reconnect inside the catch ended the run with retries left |
| 0066 | "The connection is alive" says nothing about an answer coming: every call and stream has a limit (ADR-0074) | a proxy rewrote a binary Hello and the device sat at 89 % for 30 minutes |
| 0067 | A page bounded only by rows has no size: bound it by bytes (ADR-0073) | a 17.8 MB page outlived LongPolling's disconnect timeout |
| 0068 | A limit belongs to what the call DOES, not its shape (`PlanTimeout` 5 min) | a large site's first plan took 16 s under a 60 s Hello limit on a fast server |
| 0069 | Count failed statements, not only the outcome; an ordered table keeps device order through a row writer | the EF writer sorted a unit of work by key: a claim before its release, an error line every time |
| 0070 | A refused change needs a way out besides "send again": `RevertRejectedAsync` sets version −1 (never issued) and marks the holders for reconcile; refusals log at Warning | a version-0 sentinel equalled the most common server version, so the first revert reverted nothing |
