using G9SyncData.Client.Progress;
using G9SyncData.Client.Storage;
using G9SyncData.Protocol;
using G9SyncData.Protocol.RowBatch;
using Microsoft.Extensions.Logging;

namespace G9SyncData.Client;

/// <summary>
///     Rows given up for the server's copy (<see cref="RevertRejectedAsync" />, 1.5.32, ADR-0090), fetched BY KEY. A field report: one
///     refused row of a large farm, reverted, marked five subscriptions NeedsReconcile and the sync that followed applied 145,542 rows
///     in 11 minutes - the reconciliations ran before the pull, so they fetched key by key every row the server had changed since the
///     device's cursor. Now the row is fetched through one subscription holding it; no digest, no listing, no cursor change, and the
///     pull of the run brings everything else as a delta.
/// </summary>
public sealed partial class G9CSyncEngine
{
    /// <summary>
    ///     Fetches the reverted rows, each through the first persistent subscription holding it that this run did not reconcile and that
    ///     is neither waiting for a reconcile nor failed. They come back through <c>IG9SyncClientStore.ApplyReconcileAsync</c>
    ///     with their real version; a key the server no longer returns left that subscription and is moved out of it. A row with no such
    ///     holder waits for a later run; a failure that is not transient is logged and the rows are tried again by the next run (not a
    ///     subscription problem: a problem would keep the subscription out of this run's pull).
    /// </summary>
    private async Task<G9CApplyReport> FetchRevertedRowsAsync(IReadOnlyList<G9DtNegotiatedTable> negotiated,
        Dictionary<string, G9DtSubscriptionDefinition> definitions, Dictionary<string, G9DtSubscriptionState> states, IReadOnlySet<string> reconciledKeys,
        int serverMaxFetchKeys, Action<G9EReconcileStep, long, long, string?, string?, double> progress, CancellationToken ct)
    {
        var report = new G9CApplyReport();
        var started = System.Diagnostics.Stopwatch.StartNew();
        var eligible = new Dictionary<string, G9CSyncSubscriptionRecord>(StringComparer.Ordinal);
        foreach (var s in await _store.GetSubscriptionsAsync(ct).ConfigureAwait(false))
        {
            if (s.Ephemeral || reconciledKeys.Contains(s.Key) || !definitions.ContainsKey(s.Name)) continue;
            if (s.State is G9ESubscriptionState.NeedsReconcile or G9ESubscriptionState.Failed) continue;
            if (!states.TryGetValue(s.Key, out var state) ||
                state.Action is G9ESubscriptionAction.Unknown or G9ESubscriptionAction.InvalidParameters or G9ESubscriptionAction.Forbidden) continue;
            eligible[s.Key] = s;
        }

        // subscription key -> server table name -> keys; each row once, through its first eligible holder (slot order).
        var work = new Dictionary<string, Dictionary<string, List<string>>>(StringComparer.Ordinal);
        var seen = new HashSet<(string, string)>();
        long total = 0;
        foreach (var (subscriptionKey, table, key) in await _store.ReadRevertedRowsAsync(ct).ConfigureAwait(false))
        {
            if (!eligible.ContainsKey(subscriptionKey) || !seen.Add((table.ToUpperInvariant(), key))) continue;
            if (!work.TryGetValue(subscriptionKey, out var tables)) work[subscriptionKey] = tables = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            if (!tables.TryGetValue(table, out var keys)) tables[table] = keys = [];
            keys.Add(key);
            total++;
        }

        if (total == 0) return report;

        var fetchPerRequest = FetchKeysPerRequest(serverMaxFetchKeys);
        long done = 0;
        long left = 0;
        foreach (var (subscriptionKey, tables) in work)
        {
            var subscription = eligible[subscriptionKey];
            var definition = definitions[subscription.Name];
            try
            {
                foreach (var (tableName, keys) in tables)
                {
                    var table = negotiated.FirstOrDefault(t => string.Equals(t.Name, tableName, StringComparison.OrdinalIgnoreCase));
                    if (table is null || table.Direction == G9ESyncDirection.UploadOnly) continue;
                    foreach (var page in keys.Chunk(fetchPerRequest))
                    {
                        progress(G9EReconcileStep.Fetching, done, total, table.Name, subscriptionKey, (double)done / total);
                        var fetchRequest = new G9DtFetchRowsRequest
                        {
                            ClientId = _clientId,
                            Subscription = subscription.ToReference(),
                            TableId = table.TableId,
                            Keys = page.ToList(),
                            Columns = table.Columns.Select(c => c.Name).ToList(),
                            FrameVersion = _options.MaxFrameVersion
                        };
                        var frames = new List<byte[]>();
                        var returned = new HashSet<string>(StringComparer.Ordinal);
                        for (var failures = 0;; failures++)
                        {
                            try
                            {
                                frames.Clear();
                                returned.Clear();
                                await EnsureConnectedAsync(ct).ConfigureAwait(false);
                                await foreach (var chunk in Watch(_transport.FetchRowsAsync(fetchRequest, ct), ct).ConfigureAwait(false))
                                {
                                    if (chunk.IsFinal || chunk.Payload is null) continue;
                                    frames.Add(chunk.Payload);
                                    using var reader = G9CRowBatchReader.Open(chunk.Payload, _options.MaxDecodedFrameBytes);
                                    while (reader.NextSection())
                                    {
                                        while (reader.ReadRow()) returned.Add(reader.Key);
                                    }
                                }

                                break;
                            }
                            catch (Exception exception) when (!ct.IsCancellationRequested && G9CSyncErrors.IsTransient(exception) && failures < _options.MaxRetries)
                            {
                                LogRetry(_logger, "reverted rows fetch", failures + 1, exception.Message);
                                await BackoffAsync(exception, failures, ct).ConfigureAwait(false);
                            }
                        }

                        // A key the server did not return is no longer this subscription's: it leaves it (another holder may keep the row).
                        var moveOut = page.Where(k => !returned.Contains(k)).ToList();
                        left += moveOut.Count;
                        progress(G9EReconcileStep.Applying, done, total, table.Name, subscriptionKey, (double)done / total);
                        report.Merge(await _store.ApplyReconcileAsync(subscriptionKey, table, frames, [], moveOut, definition.MoveOutPolicy, ct).ConfigureAwait(false));
                        done += page.Length;
                        progress(G9EReconcileStep.Applying, done, total, table.Name, subscriptionKey, (double)done / total);
                    }
                }
            }
            catch (G9CSyncException exception) when (!exception.Retryable && exception.Code != G9SyncErrorCodes.Canceled)
            {
                LogRevertedFetchFailed(_logger, subscriptionKey, exception.Code, exception.Message);
            }
        }

        LogRevertedRowsFetched(_logger, done, work.Count, (long)started.Elapsed.TotalMilliseconds, left);
        // A by-key fetch is a repair's fetch + apply: it teaches the repair's cost too (1.5.35, ADR-0093; 22,835 rows in 31.5 s taught nothing).
        if (done >= ReconcileCostSampleRows)
        {
            await _store.RecordPhaseStatisticsAsync(new Dictionary<string, double>
            {
                [StatReconcileFetchPerKRow] = started.Elapsed.TotalMilliseconds / (done / 1000d)
            }, CancellationToken.None).ConfigureAwait(false);
        }

        return report;
    }

    [LoggerMessage(EventId = 20034, Level = LogLevel.Information,
        Message = "Fetched {Rows} reverted row(s) by key through {Subscriptions} subscription(s) in {Ms} ms; {Left} no longer in the subscription they were fetched through")]
    private static partial void LogRevertedRowsFetched(ILogger logger, long rows, int subscriptions, long ms, long left);

    [LoggerMessage(EventId = 20035, Level = LogLevel.Warning,
        Message = "Fetching reverted rows through {Subscription} failed ({Code}); they are tried again by the next run: {Message}")]
    private static partial void LogRevertedFetchFailed(ILogger logger, string subscription, string code, string message);
}
