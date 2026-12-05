using G9SyncData.Client.Progress;
using G9SyncData.Client.Storage;
using G9SyncData.Protocol;
using G9SyncData.Protocol.RowBatch;
using Microsoft.Extensions.Logging;

namespace G9SyncData.Client;

/// <summary>
///     Reconciliation (D-07): compare 256 bucket digests with the server, list keys only for buckets that differ, fetch
///     rows that are missing or different, add membership for rows that already match, move out rows the server no longer
///     includes. Replaces reinitialize and every "re-pull" workaround; moves only the difference.
/// </summary>
public sealed partial class G9CSyncEngine
{
    /// <summary>Memberships and move-outs one reconciliation group carries (1.5.28): a transaction per group, not a fetch.</summary>
    private const int ReconcileMarkRows = 200_000;

    /// <summary>Reports a reconciliation's step: the step, its counts (done / total, 0 = unknown), the table, and 0..1 of the subscription.</summary>
    internal delegate void ReconcileProgress(G9EReconcileStep step, long done, long total, string? table, double fraction);

    private async Task<G9CApplyReport> ReconcileSubscriptionAsync(G9CSyncSubscriptionRecord subscription, G9DtSubscriptionDefinition definition,
        IReadOnlyList<G9DtNegotiatedTable> negotiated, int serverMaxFetchKeys, ReconcileProgress? progress, CancellationToken ct, bool handOverAtOnce = false,
        G9CApplyReport? into = null)
    {
        // One report across the attempts of a retried reconciliation (1.5.29): the groups an interrupted attempt committed are applied rows too.
        into ??= new G9CApplyReport();
        var tables = definition.Tables
            .Select(name => negotiated.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)))
            .OfType<G9DtNegotiatedTable>()
            .Where(t => t.Direction != G9ESyncDirection.UploadOnly)   // the device's own rows: nothing on the server to compare them with
            .ToList();

        // A store that can confirm a snapshot's rows lets the server hand a large difference over (ADR-0083); an ephemeral subscription
        // shares its membership bit, so it is always repaired key by key.
        var request = new G9DtReconcileRequest
        {
            ClientId = _clientId, Subscription = subscription.ToReference(), FrameVersion = _options.MaxFrameVersion,
            HandOver = _store.SupportsSnapshotHandOver && !subscription.Ephemeral
        };
        if (request.HandOver && handOverAtOnce)
        {
            // Another database (the epoch changed) and the server asks for a resync: every version differs, so a digest would only say
            // "download". Hand over without one - the device's rows wait for the snapshot of this run to confirm them (1.5.26).
            progress?.Invoke(G9EReconcileStep.HandedOver, 0, 0, null, 1);
            var started = System.Diagnostics.Stopwatch.StartNew();
            var marked = await _store.MarkForSnapshotAsync(subscription.Key, tables, ct).ConfigureAwait(false);
            LogHandedOverOnNewEpoch(_logger, subscription.Key, marked, (long)started.Elapsed.TotalMilliseconds);
            await _store.UpdateSubscriptionAsync(subscription.Key, new G9CSubscriptionUpdate
            {
                ClearCursor = true, State = G9ESubscriptionState.Active, ClearError = true, Reconciled = true
            }, ct).ConfigureAwait(false);
            return into;
        }

        // Where the time went (1.5.31, ADR-0089): the device's digest and listing, and the server's part of the listing.
        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < tables.Count; i++)
        {
            progress?.Invoke(G9EReconcileStep.Digesting, i, tables.Count, tables[i].Name, 0.1 * i / Math.Max(1, tables.Count));
            request.Tables.Add(await _store.ComputeDigestAsync(subscription.Key, tables[i], ct).ConfigureAwait(false));
        }

        var digestMs = (long)watch.Elapsed.TotalMilliseconds;
        var serverRows = new Dictionary<int, Dictionary<string, (long Version, long Hash)>>();
        G9DtReconcileSummary? summary = null;
        long listed = 0;
        progress?.Invoke(G9EReconcileStep.Listing, 0, 0, null, 0.1);
        await foreach (var chunk in Watch(_transport.ReconcileAsync(request, ct), ct).ConfigureAwait(false))
        {
            if (chunk.IsFinal)
            {
                summary = chunk.ReconcileSummary;
                break;
            }

            // No payload: a heartbeat while the server's query runs (ADR-0083).
            if (chunk.Payload is null) continue;
            using var reader = G9CRowBatchReader.Open(chunk.Payload, _options.MaxDecodedFrameBytes);
            while (reader.NextSection())
            {
                if (!serverRows.TryGetValue(reader.TableId, out var rows)) serverRows[reader.TableId] = rows = new Dictionary<string, (long, long)>(StringComparer.Ordinal);
                while (reader.ReadRow())
                {
                    rows[reader.Key] = (reader.Version, reader.RowHash);
                    listed++;
                }
            }

            progress?.Invoke(G9EReconcileStep.Listing, listed, 0, null, 0.1);
        }

        if (summary is null) throw new G9CSyncException(G9SyncErrorCodes.NetworkFailure, "The reconcile stream ended before its summary.");
        var listingMs = (long)watch.Elapsed.TotalMilliseconds - digestMs;
        var serverMs = summary.StartMs + summary.DigestMs + summary.ListingMs;
        LogReconcileTiming(_logger, subscription.Key, digestMs, listingMs, listed, summary.StartMs, summary.DigestMs, summary.CachedTables, tables.Count,
            summary.ListingMs, serverMs > 0 ? Math.Max(0, listingMs - serverMs) : -1);

        var report = into;
        if (summary.HandOver && request.HandOver)
        {
            // The server judged it a download (ADR-0083): it listed nothing, so every member row of the subscription's tables waits for the
            // snapshot that follows in this run to confirm it, and what that snapshot does not deliver is moved out after it.
            var differing = summary.Differences.Sum(d => d.Differing);
            var rows = summary.Differences.Sum(d => d.Rows);
            progress?.Invoke(G9EReconcileStep.HandedOver, differing, rows, null, 1);
            var marked = await _store.MarkForSnapshotAsync(subscription.Key, tables, ct).ConfigureAwait(false);
            LogServerHandedOver(_logger, subscription.Key, differing, rows, marked);
            await _store.UpdateSubscriptionAsync(subscription.Key, new G9CSubscriptionUpdate
            {
                ClearCursor = true, State = G9ESubscriptionState.Active, ClearError = true, Reconciled = true
            }, ct).ConfigureAwait(false);
            return report;
        }

        var handedToSnapshot = false;
        var fetchPerRequest = FetchKeysPerRequest(serverMaxFetchKeys);
        var mismatches = summary.Mismatched.Where(m => tables.Any(t => t.TableId == m.TableId)).ToList();
        for (var tableIndex = 0; tableIndex < mismatches.Count; tableIndex++)
        {
            var mismatch = mismatches[tableIndex];
            var table = tables.First(t => t.TableId == mismatch.TableId);
            var tableStart = 0.25 + 0.75 * tableIndex / mismatches.Count;
            var tableSpan = 0.75 / mismatches.Count;
            var server = serverRows.GetValueOrDefault(table.TableId) ?? new Dictionary<string, (long Version, long Hash)>(StringComparer.Ordinal);
            var buckets = mismatch.Buckets.ToHashSet();
            var local = await _store.ReadLocalEntriesAsync(subscription.Key, table, buckets, server.Keys, ct).ConfigureAwait(false);
            var localByKey = new Dictionary<string, G9CLocalRowEntry>(StringComparer.Ordinal);
            foreach (var entry in local) localByKey[entry.Key] = entry;

            // The work per BUCKET (ADR-0083): a group applies whole buckets, so a reconciliation interrupted after some groups finds those
            // buckets equal at its next digest and lists, compares and fetches only the rest.
            var work = new SortedDictionary<int, BucketWork>();
            BucketWork At(int bucket) => work.TryGetValue(bucket, out var w) ? w : work[bucket] = new BucketWork();
            var fetchCount = 0;
            var adoptCount = 0;
            var moveOutCount = 0;
            foreach (var (key, (_, hash)) in server)
            {
                if (!localByKey.TryGetValue(key, out var entry))
                {
                    At(G9CSyncDigest.GetBucket(key)).Fetch.Add(key);
                    fetchCount++;
                }
                else if (entry.Dirty)
                {
                    // A pending local change is never overwritten here; a row visible again still gets its membership back.
                    if (entry.Member) continue;
                    At(entry.Bucket).Adopt.Add(key);
                    adoptCount++;
                }
                else if (entry.Hash != hash)
                {
                    At(entry.Bucket).Fetch.Add(key);
                    fetchCount++;
                }
                else if (!entry.Member)
                {
                    At(entry.Bucket).Adopt.Add(key);
                    adoptCount++;
                }
            }

            foreach (var entry in local)
            {
                // Rows with pending changes are released too: the store's revocation policy decides (by default it quarantines them,
                // so the app stops showing them and the user's change survives - ADR-0026).
                if (!entry.Member || !buckets.Contains(entry.Bucket) || server.ContainsKey(entry.Key)) continue;
                At(entry.Bucket).MoveOut.Add(entry.Key);
                moveOutCount++;
            }

            // A difference this large is a download, not a repair (ADR-0066) - the client's own rule, for a server that does not decide it
            // (ADR-0083 makes it the fallback). What only a reconcile can do - memberships and move-outs - is done here, and the rows are
            // left to a snapshot by clearing the cursor. Rows that are already right cost that snapshot nothing but the bytes.
            if (_options.ReconcileSnapshotThreshold > 0 && fetchCount >= _options.ReconcileSnapshotThreshold)
            {
                var released = await _store.ApplyReconcileAsync(subscription.Key, table, [],
                        work.Values.SelectMany(w => w.Adopt).ToList(), work.Values.SelectMany(w => w.MoveOut).ToList(), definition.MoveOutPolicy, ct)
                    .ConfigureAwait(false);
                report.Merge(released);
                handedToSnapshot = true;
                LogReconcileHandedToSnapshot(_logger, subscription.Key, table.Name, fetchCount, _options.ReconcileSnapshotThreshold);
                continue;
            }

            // Fetched and applied in groups (ADR-0066) of whole buckets (ADR-0083). Each group is a committed transaction of real server
            // rows; the subscription's cursor only moves when every group of every table is in. Memberships and move-outs fetch nothing
            // and are set statements: they ride with the fetched rows up to ReconcileMarkRows (1.5.28, ADR-0086) - their keys are spread
            // over every page, so each committed group rewrites most of the database.
            var groupRows = Math.Max(fetchPerRequest, _options.ReconcileApplyRows);
            long fetchedRows = 0;
            long appliedRows = 0;
            progress?.Invoke(G9EReconcileStep.Fetching, 0, fetchCount, table.Name, tableStart);
            var pending = new BucketWork();
            foreach (var (_, bucketWork) in work)
            {
                pending.Add(bucketWork);
                if (pending.Fetch.Count < groupRows && pending.Adopt.Count + pending.MoveOut.Count < ReconcileMarkRows) continue;
                (fetchedRows, appliedRows) = await RepairGroupAsync(subscription, definition, table, pending, localByKey, fetchPerRequest, report, fetchCount,
                    fetchedRows, appliedRows, progress, tableStart, tableSpan, ct).ConfigureAwait(false);
                pending = new BucketWork();
            }

            if (pending.Fetch.Count + pending.Adopt.Count + pending.MoveOut.Count > 0)
            {
                await RepairGroupAsync(subscription, definition, table, pending, localByKey, fetchPerRequest, report, fetchCount, fetchedRows, appliedRows,
                    progress, tableStart, tableSpan, ct).ConfigureAwait(false);
            }

            LogReconciledTable(_logger, subscription.Key, table.Name, mismatch.Buckets.Count, fetchCount, adoptCount, moveOutCount);
        }

        await _store.UpdateSubscriptionAsync(subscription.Key, handedToSnapshot
            ? new G9CSubscriptionUpdate
            {
                // No cursor: the plan step of this same run sees an initial pull and stages a snapshot. The hashes are left as they
                // are - the snapshot's apply writes the new ones together with its cursor, atomically with the rows.
                ClearCursor = true,
                State = G9ESubscriptionState.Active,
                ClearError = true,
                Reconciled = true
            }
            : new G9CSubscriptionUpdate
            {
                Cursor = summary.Cursor,
                DefinitionHash = summary.DefinitionHash,
                AuthHash = summary.AuthHash,
                State = G9ESubscriptionState.Active,
                ClearError = true,
                Reconciled = true
            }, ct).ConfigureAwait(false);
        return report;
    }

    /// <summary>Fetches one group's rows and applies them with the group's memberships and move-outs, in one transaction.</summary>
    private async Task<(long Fetched, long Applied)> RepairGroupAsync(G9CSyncSubscriptionRecord subscription, G9DtSubscriptionDefinition definition,
        G9DtNegotiatedTable table, BucketWork group, Dictionary<string, G9CLocalRowEntry> localByKey, int fetchPerRequest, G9CApplyReport report,
        long fetchTotal, long fetched, long applied, ReconcileProgress? progress, double tableStart, double tableSpan, CancellationToken ct)
    {
        double Fraction(long done) => tableStart + tableSpan * (fetchTotal == 0 ? 1 : Math.Min(1, done / (2.0 * fetchTotal)));
        var frames = new List<byte[]>();
        var returned = new HashSet<string>(StringComparer.Ordinal);
        foreach (var keys in group.Fetch.Chunk(fetchPerRequest))
        {
            var fetchRequest = new G9DtFetchRowsRequest
            {
                ClientId = _clientId,
                Subscription = subscription.ToReference(),
                TableId = table.TableId,
                Keys = keys.ToList(),
                Columns = table.Columns.Select(c => c.Name).ToList(),
                FrameVersion = _options.MaxFrameVersion
            };
            await foreach (var chunk in Watch(_transport.FetchRowsAsync(fetchRequest, ct), ct).ConfigureAwait(false))
            {
                // No payload: the final chunk, or a heartbeat while the server's query runs (ADR-0083).
                if (chunk.IsFinal || chunk.Payload is null) continue;
                frames.Add(chunk.Payload);
                using var reader = G9CRowBatchReader.Open(chunk.Payload, _options.MaxDecodedFrameBytes);
                while (reader.NextSection())
                {
                    while (reader.ReadRow()) returned.Add(reader.Key);
                }

                progress?.Invoke(G9EReconcileStep.Fetching, fetched + returned.Count, fetchTotal, table.Name, Fraction(fetched + returned.Count + applied));
            }
        }

        // A key listed but not returned left the subscription between listing and fetch.
        var moveOut = group.Fetch.Where(k => !returned.Contains(k) && localByKey.TryGetValue(k, out var e) && e.Member).ToList();
        moveOut.AddRange(group.MoveOut);
        fetched += group.Fetch.Count;
        progress?.Invoke(G9EReconcileStep.Applying, applied, fetchTotal, table.Name, Fraction(fetched + applied));
        report.Merge(await _store.ApplyReconcileAsync(subscription.Key, table, frames, group.Adopt, moveOut, definition.MoveOutPolicy, ct).ConfigureAwait(false));
        applied += group.Fetch.Count;
        progress?.Invoke(G9EReconcileStep.Applying, applied, fetchTotal, table.Name, Fraction(fetched + applied));
        return (fetched, applied);
    }

    /// <summary>Keys per FetchRows request: the option, within what the server announced (an older server announces nothing: 2,000).</summary>
    private int FetchKeysPerRequest(int serverMaxFetchKeys) =>
        Math.Max(1, Math.Min(_options.FetchKeysPerRequest, serverMaxFetchKeys > 0 ? serverMaxFetchKeys : 2000));

    private sealed class BucketWork
    {
        public List<string> Fetch { get; } = [];
        public List<string> Adopt { get; } = [];
        public List<string> MoveOut { get; } = [];

        public void Add(BucketWork other)
        {
            Fetch.AddRange(other.Fetch);
            Adopt.AddRange(other.Adopt);
            MoveOut.AddRange(other.MoveOut);
        }
    }

    [LoggerMessage(EventId = 20024, Level = LogLevel.Information,
        Message = "Reconciling {Subscription} / {Table} would fetch {Rows} rows (threshold {Threshold}): released what left, and leaving the rows to a staged snapshot pull")]
    private static partial void LogReconcileHandedToSnapshot(ILogger logger, string subscription, string table, int rows, int threshold);

    [LoggerMessage(EventId = 20027, Level = LogLevel.Information,
        Message = "The server handed the reconciliation of {Subscription} over to a snapshot pull: ~{Differing} of {Rows} rows differ; {Marked} held rows wait for the snapshot to confirm them")]
    private static partial void LogServerHandedOver(ILogger logger, string subscription, long differing, long rows, long marked);

    [LoggerMessage(EventId = 20028, Level = LogLevel.Information,
        Message = "The server's epoch changed: {Subscription} handed over to a snapshot pull without a digest; {Marked} held rows wait for the snapshot to confirm them (marked in {Ms} ms)")]
    private static partial void LogHandedOverOnNewEpoch(ILogger logger, string subscription, long marked, long ms);

    [LoggerMessage(EventId = 20033, Level = LogLevel.Information,
        Message = "Reconcile of {Subscription}: digest {DigestMs} ms, listing {ListingMs} ms ({Listed} keys); the server: start {StartMs} ms, digests {ServerDigestMs} ms " +
                  "({Cached} of {Tables} tables from its digest cache), listing {ServerListingMs} ms; network and waiting {NetworkMs} ms (-1 = a server before 1.5.31)")]
    private static partial void LogReconcileTiming(ILogger logger, string subscription, long digestMs, long listingMs, long listed, long startMs, long serverDigestMs,
        int cached, int tables, long serverListingMs, long networkMs);

    [LoggerMessage(EventId = 20020, Level = LogLevel.Information, Message = "Reconciled {Subscription} / {Table}: {Buckets} buckets differed, fetched {Fetched}, adopted {Adopted}, moved out {MovedOut}")]
    private static partial void LogReconciledTable(ILogger logger, string subscription, string table, int buckets, int fetched, int adopted, int movedOut);
}
