using System.Runtime.ExceptionServices;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using G9SyncData.Client.Progress;
using G9SyncData.Client.Runs;
using G9SyncData.Client.Storage;
using G9SyncData.Protocol;
using Microsoft.Extensions.Logging;

namespace G9SyncData.Client;

public sealed partial class G9CSyncEngine
{
    private const string StatConnecting = "Connecting";
    private const string StatPlanning = "Planning";
    private const string StatPushPerKRow = "PushPerKRow";
    private const string StatReconcilePerSubscription = "ReconcilePerSubscription";

    private async Task ExecuteRunAsync(G9CSyncRun run)
    {
        var request = run.Request;
        var startedUtc = DateTime.UtcNow;
        var stopwatch = Stopwatch.StartNew();
        var changes = new G9CApplyReport();
        var problems = new List<G9DtSubscriptionState>();
        List<G9CSyncModelProblem> modelProblems = [];
        var synced = new List<string>();
        int pushed = 0, accepted = 0, rejected = 0, conflicts = 0;
        long downloaded = 0, downloadedBytes = 0, reconciled = 0;
        G9CSyncException? error = null;
        var outcome = G9ESyncOutcome.Succeeded;

        using var tracker = new G9CSyncProgressTracker(run.RunId, run.Publish, () => QueuedRuns, _options.ProgressMaxHz, _options.LinkSlowAfter,
            _options.MaxRetries);
        _link = tracker;
        _connectedThisRun = false;
        using var linkScope = new LinkScope(this, tracker);

        if (request.Priority == G9ESyncPriority.Background && IsBackgroundSuppressed)
        {
            tracker.Complete(G9ESyncPhase.Canceled);
            run.Complete(new G9CSyncRunResult
            {
                RunId = run.RunId, Outcome = G9ESyncOutcome.Canceled,
                Error = new G9CSyncException(G9SyncErrorCodes.Canceled, "Background sync is suppressed.")
            });
            return;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(run.Cancellation.Token, _lifetime.Token);
        var ct = linked.Token;
        using var cancelRegistration = ct.Register(tracker.SetCancelPending);
        IAsyncDisposable? hostScope = null;

        try
        {
            var history = await _store.GetPhaseStatisticsAsync(ct).ConfigureAwait(false);
            var pending = request.Push ? await _store.GetPendingSummaryAsync(ct).ConfigureAwait(false) : null;
            PlanPhases(tracker, history, request, pending?.TotalRows ?? 0);
            if (_hooks is not null) hostScope = await _hooks.BeginRunAsync(run, ct).ConfigureAwait(false);

            // ---------------------------------------------------------------- 1. connect + hello
            tracker.Enter(G9ESyncPhase.Connecting);
            // The first connect has the retries of every later one (ADR-0105).
            await WithRetryAsync<bool>(null, ct).ConfigureAwait(false);
            await _store.CollectExpiredEphemeralAsync(DateTime.UtcNow, ct).ConfigureAwait(false);
            var subscriptions = await _store.GetSubscriptionsAsync(ct).ConfigureAwait(false);
            var helloMidpoint = DateTime.UtcNow;
            var known = Volatile.Read(ref _lastAnswer);
            var hello = await WithRetryAsync(async token =>
            {
                // The round trip of the attempt that answered: its midpoint is the local time of the server's clock reading (LES-0075).
                var sent = DateTime.UtcNow;
                var answer = await _transport.HelloAsync(new G9DtHelloRequest
                {
                    ClientId = _clientId,
                    AppVersion = _options.AppVersion,
                    Tables = WireTables,
                    Subscriptions = subscriptions.Select(s => s.ToReference()).ToList(),
                    KnownTablesHash = known?.TablesHash,
                    KnownDefinitionsHash = known?.DefinitionsHash
                }, token).ConfigureAwait(false);
                var received = DateTime.UtcNow;
                helloMidpoint = sent + ((received - sent) / 2);
                return answer;
            }, ct).ConfigureAwait(false);
            if (hello.Error is not null) throw hello.Error.ToException();
            RestoreUnchanged(hello, known);
            // The epoch the device last saw: a different one means its rows came from another database (1.5.26).
            _knownEpoch ??= new KnownEpoch((await _store.GetServerStateAsync(ct).ConfigureAwait(false)).Epoch);
            var epochChanged = _knownEpoch.Value is { } previous && previous != hello.Epoch;
            await _store.SaveHelloAsync(hello, helloMidpoint, ct).ConfigureAwait(false);
            _knownEpoch = new KnownEpoch(hello.Epoch);
            RememberAnswer(hello);
            if (hello.UnknownTables.Count > 0) LogUnknownTables(_logger, string.Join(", ", hello.UnknownTables));

            // A column declared with the wrong type is dropped from the negotiation and syncs in NEITHER direction (ADR-0061). That used
            // to happen without a word anywhere, and it has cost production data: say it, on every run's result, and once per distinct
            // set in the log - it is a build defect, not an event.
            modelProblems = hello.Tables
                .SelectMany(table => table.TypeMismatchColumns.Select(column =>
                    new G9CSyncModelProblem(G9SyncErrorCodes.ModelTypeMismatch, table.Name, column.Name, column.ClientType, column.ServerType)))
                .ToList();
            if (modelProblems.Count > 0)
            {
                var described = string.Join("; ", modelProblems.Select(p => p.ToString()));
                if (!string.Equals(Interlocked.Exchange(ref _reportedModelProblems, described), described, StringComparison.Ordinal))
                {
                    LogModelTypeMismatch(_logger, modelProblems.Count, described);
                }

                if (_options.FailOnTypeMismatch)
                {
                    throw new G9CSyncException(G9SyncErrorCodes.ModelTypeMismatch,
                        "The client model declares column types the server does not have; those columns would not sync: " + described);
                }
            }

            var negotiated = hello.Tables;
            var definitions = hello.Definitions.ToDictionary(d => d.Name, StringComparer.Ordinal);
            var states = new Dictionary<string, G9DtSubscriptionState>(StringComparer.Ordinal);
            foreach (var state in hello.Subscriptions) states[state.Key] = state;

            // ---------------------------------------------------------------- 2. push
            //
            // ⛔ A FAILED PUSH MUST NOT COST THE PULL. This used to be a bare await, so anything the push threw left the method
            // before `if (request.Pull)` and the device stopped RECEIVING data as well as sending it. A push retries, so the
            // failure repeated every run and the device stayed dark until someone changed the server.
            //
            // That is not hypothetical: a server-side upload hook that threw on ONE unresolvable row - an observation whose tree
            // no longer had a current placement - took a tablet off the air completely, downloads included. The pull does not
            // depend on the push (it reads the negotiation and subscription states from the same hello), so there is no
            // correctness reason to skip it.
            //
            // The failure is re-thrown after the pull, NOT swallowed: the run still reports Failed, the rows stay pending, and
            // the caller retries exactly as before. All that changes is that the device keeps receiving while it does.
            ExceptionDispatchInfo? pushFailure = null;
            if (request.Push && (pending is { TotalRows: > 0 } || pending is { PendingCommands: > 0 }))
            {
                tracker.Enter(G9ESyncPhase.Pushing, pending.TotalRows + pending.PendingCommands);
                try
                {
                    (pushed, accepted, rejected, conflicts) = await PushAllAsync(negotiated, subscriptions, hello.MaxPushRows, hello.MaxPushBytes, tracker, changes, ct)
                        .ConfigureAwait(false);
                }
                catch (Exception exception) when (!ct.IsCancellationRequested)
                {
                    LogPushFailedPullContinues(_logger, exception, run.RunId);
                    pushFailure = ExceptionDispatchInfo.Capture(exception);
                }
            }

            if (request.Pull)
            {
                // ------------------------------------------------------------ 3. select subscriptions (+ dependencies)
                var selected = await SelectSubscriptionsAsync(request, subscriptions, definitions, problems, ct).ConfigureAwait(false);
                var usable = new List<G9CSyncSubscriptionRecord>();
                foreach (var subscription in selected)
                {
                    if (states.TryGetValue(subscription.Key, out var state) &&
                        state.Action is G9ESubscriptionAction.Unknown or G9ESubscriptionAction.InvalidParameters or G9ESubscriptionAction.Forbidden)
                    {
                        problems.Add(state);
                        await _store.UpdateSubscriptionAsync(subscription.Key, new G9CSubscriptionUpdate
                        {
                            State = G9ESubscriptionState.Failed, ErrorCode = ActionCode(state.Action)
                        }, ct).ConfigureAwait(false);

                        // Forbidden is the server stating these rows are no longer this caller's to hold - not a failure to refresh them.
                        // Leaving them in place would keep revoked data readable on the device indefinitely (ADR-0048).
                        if (state.Action == G9ESubscriptionAction.Forbidden)
                        {
                            var released = await _store.ReleaseSubscriptionRowsAsync(subscription.Key, ct).ConfigureAwait(false);
                            changes.Merge(released);
                            if (released.Total > 0)
                            {
                                LogSubscriptionRevoked(_logger, subscription.Key, released.RevokedDeleted, released.RevokedQuarantined, released.RevokedRetained);
                                RaiseRowsApplied(released, G9ESyncPhase.Reconciling);
                            }
                        }

                        continue;
                    }

                    usable.Add(subscription);
                }

                // ------------------------------------------------------------ 4. reconcile
                var now = DateTime.UtcNow;
                var toReconcile = usable.Where(s => NeedsReconcile(s, request, states, definitions, now)).ToList();
                // A subscription handed over to the snapshot is swept after the apply: the bar keeps a tail of the Applying span for it.
                var handedOver = false;
                // Rows given up for the server's copy (1.5.32, ADR-0090) are fetched by key after the reconciliations: one more slot.
                var hasReverted = (await _store.ReadRevertedRowsAsync(ct).ConfigureAwait(false)).Count > 0;
                var slots = toReconcile.Count + (hasReverted ? 1 : 0);
                tracker.Expect(G9ESyncPhase.Reconciling, slots * History(history, StatReconcilePerSubscription, 2500));
                if (slots > 0) tracker.Enter(G9ESyncPhase.Reconciling, slots);
                if (toReconcile.Count > 0)
                {
                    var done = 0;
                    foreach (var subscription in toReconcile)
                    {
                        try
                        {
                            // Real counts inside the step (ADR-0083): the bar moves by the subscription's share, the app shows the counts.
                            var index = done;
                            var atOnce = epochChanged && _options.ReconcileHandOverOnNewEpoch
                                                      && states.TryGetValue(subscription.Key, out var subscriptionState)
                                                      && subscriptionState.Action == G9ESubscriptionAction.ResyncRequired;
                            // A lost connection is retried like a call (1.5.29, ADR-0087): the link says retrying, the backoff counts down, the
                            // connection is opened again and the subscription reconciled again - its committed groups made their buckets equal,
                            // so the next digest lists only what is left; the subscriptions done before it in this run are not repeated.
                            var report = new G9CApplyReport();
                            for (var failures = 0;; failures++)
                            {
                                try
                                {
                                    await EnsureConnectedAsync(ct).ConfigureAwait(false);
                                    await ReconcileSubscriptionAsync(subscription, definitions[subscription.Name], negotiated, hello.MaxFetchKeys,
                                        (step, stepDone, stepTotal, table, fraction) =>
                                        {
                                            if (step == G9EReconcileStep.HandedOver) handedOver = true;
                                            tracker.ReportReconcile(step, stepDone, stepTotal, (index + fraction) / slots, table, subscription.Key);
                                        }, ct, atOnce, report, history).ConfigureAwait(false);
                                    break;
                                }
                                catch (Exception exception) when (!ct.IsCancellationRequested && G9CSyncErrors.IsTransient(exception) && failures < _options.MaxRetries)
                                {
                                    LogRetry(_logger, "reconcile", failures + 1, exception.Message);
                                    await BackoffAsync(exception, failures, ct).ConfigureAwait(false);
                                }
                            }

                            changes.Merge(report);
                            reconciled += report.Total;
                            if (report.Total > 0) RaiseRowsApplied(report, G9ESyncPhase.Reconciling);
                        }
                        catch (G9CSyncException exception) when (!exception.Retryable && exception.Code != G9SyncErrorCodes.Canceled)
                        {
                            problems.Add(new G9DtSubscriptionState { Key = subscription.Key, Action = G9ESubscriptionAction.Reconcile, Message = exception.Message });
                            await _store.UpdateSubscriptionAsync(subscription.Key, new G9CSubscriptionUpdate
                            {
                                State = G9ESubscriptionState.Failed, ErrorCode = exception.Code
                            }, ct).ConfigureAwait(false);
                        }

                        tracker.Report(++done, subscriptionKey: subscription.Key);
                    }
                }

                if (hasReverted)
                {
                    var reconciledKeys = toReconcile.Select(s => s.Key).ToHashSet(StringComparer.Ordinal);
                    var report = await FetchRevertedRowsAsync(negotiated, definitions, states, reconciledKeys, hello.MaxFetchKeys,
                        (step, stepDone, stepTotal, table, key, fraction) =>
                            tracker.ReportReconcile(step, stepDone, stepTotal, (toReconcile.Count + fraction) / slots, table, key), ct).ConfigureAwait(false);
                    changes.Merge(report);
                    reconciled += report.Total;
                    if (report.Total > 0) RaiseRowsApplied(report, G9ESyncPhase.Reconciling);
                    tracker.Report(slots);
                }

                // ------------------------------------------------------------ 5. plan (or resume a staged pull)
                tracker.Enter(G9ESyncPhase.Planning);
                var failedKeys = problems.Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
                var current = (await _store.GetSubscriptionsAsync(ct).ConfigureAwait(false)).ToDictionary(s => s.Key, StringComparer.Ordinal);
                var plannable = usable.Where(s => !failedKeys.Contains(s.Key) && current.ContainsKey(s.Key)).Select(s => current[s.Key]).ToList();

                // A stage is kept PER GENERATION (ADR-0060). The generation names the subscription set, so a run for other
                // subscriptions simply does not see this one - it used to find "a stage of a different generation" and delete it,
                // which for an application that syncs one scope per run meant an interrupted site download never survived the next
                // sync of anything else. Age alone never made a stage safe (ADR-0046): what makes one resumable is that the epoch,
                // permissions, columns AND the cursors it was planned from are all still exactly what they were.
                var generation = StageGeneration(hello, plannable, states, negotiated);
                var pruned = await _store.PruneStagedPullsAsync(DateTime.UtcNow - _options.StagedPullMaxAge, _options.StagedPullsMaxBytes, generation, ct)
                    .ConfigureAwait(false);
                if (pruned > 0) LogStagesPruned(_logger, pruned);

                // Snapshot files are offered unless a file already failed in this run (ADR-0072): a file is a faster way to the same
                // rows, never the only one, so a file the server cannot build or the device rejects costs one replan as rows - not the run.
                var allowFiles = _options.AcceptSnapshotFiles;
                // A pull token the server no longer accepts (its signing key changed under a restart or a deploy without
                // TokenSigningKey, or the token outlived TokenLifetime) costs ONE replan from the same cursors before it fails the run:
                // nothing of a staged pull is applied before its download completes, so only the download is lost (ADR-0099).
                var tokenReplanned = false;
                var pulledAgain = false;
                for (var attempt = 0; ; attempt++)
                {
                    var problemsBefore = problems.Count;
                    var syncedBefore = synced.Count;
                    string? runId = null;
                    var resumed = false;
                    try
                    {
                        var staged = await _store.GetStagedPullAsync(generation, ct).ConfigureAwait(false);
                        G9DtPullPlan plan;
                        if (staged is not null && staged.CreatedUtc > DateTime.UtcNow - _options.StagedPullMaxAge)
                        {
                            plan = staged.Plan;
                            runId = staged.RunId;
                            resumed = true;
                            LogResumingPull(_logger, runId, plan.TotalRows);
                        }
                        else
                        {
                            var backfills = await _store.GetPendingBackfillsAsync(plannable.Select(s => s.Key).ToList(), ct).ConfigureAwait(false);
                            var files = allowFiles ? _store.DescribeSnapshotFiles(negotiated) : null;
                            plan = await WithRetryAsync(token => _transport.PlanPullAsync(new G9DtPullRequest
                            {
                                ClientId = _clientId,
                                Subscriptions = plannable.Select(s => s.ToReference()).ToList(),
                                Tables = negotiated.Select(t => new G9DtTableColumns { TableId = t.TableId, Columns = t.Columns.Select(c => c.Name).ToList() }).ToList(),
                                Backfills = backfills.ToList(),
                                FrameVersion = _options.MaxFrameVersion,
                                SnapshotFiles = files
                            }, token), ct).ConfigureAwait(false);
                            if (plan.Error is not null) throw plan.Error.ToException();
                            runId = Guid.NewGuid().ToString("N");
                            await _store.BeginStagedPullAsync(
                                    new G9CStagedPull
                                    {
                                        RunId = runId, Plan = plan, CreatedUtc = DateTime.UtcNow, Backfills = backfills, Generation = generation,
                                        PlannedFromCursors = plannable.ToDictionary(s => s.Key, s => s.Cursor, StringComparer.Ordinal)
                                    }, ct)
                                .ConfigureAwait(false);
                        }

                        foreach (var skipped in plan.Skipped)
                        {
                            problems.Add(skipped);
                            if (skipped.Action is G9ESubscriptionAction.Reconcile or G9ESubscriptionAction.ResyncRequired)
                            {
                                await _store.UpdateSubscriptionAsync(skipped.Key, new G9CSubscriptionUpdate { State = G9ESubscriptionState.NeedsReconcile }, ct)
                                    .ConfigureAwait(false);
                            }
                        }

                        synced.AddRange(plan.Cursors.Select(c => c.Key).Where(k => !synced.Contains(k)).ToList());
                        var fileParts = plan.Parts.Count(p => p.Kind == G9EPullPartKind.SnapshotFile);
                        if (fileParts > 0) LogSnapshotFilesPlanned(_logger, fileParts, plan.Parts.Where(p => p.Kind == G9EPullPartKind.SnapshotFile).Sum(p => p.Rows));
                        tracker.Expect(G9ESyncPhase.Downloading, Math.Max(200, DownloadCost.Expected(history, plan.TotalRows)));
                        tracker.Expect(G9ESyncPhase.Applying, Math.Max(100, ApplyCost.Expected(history, plan.TotalRows)));

                        // ------------------------------------------------------------ 6. download (resumable)
                        tracker.Enter(G9ESyncPhase.Downloading, plan.TotalRows, plan.EstimatedBytes);
                        var (rows, bytes) = await DownloadAsync(runId, plan, tracker, ct).ConfigureAwait(false);
                        downloaded += rows;
                        downloadedBytes += bytes;

                        // ------------------------------------------------------------ 7. apply (atomic, or in committed slices)
                        if (handedOver) tracker.ReserveApplyTail(0.1);
                        tracker.Enter(G9ESyncPhase.Applying, rows);

                        // Each slice is committed and readable when it is announced, so the application can draw those rows immediately
                        // instead of waiting for the whole pull (ADR-0053). Without slicing configured, exactly one slice arrives at the end.
                        var applied = await _store.ApplyStagedPullAsync(runId, new G9CApplyProgress(tracker),
                            new G9CInlineProgress<G9CApplySlice>(slice =>
                            {
                                if (slice.Report.Total > 0) RaiseRowsApplied(slice.Report, G9ESyncPhase.Applying, slice);
                            }), ct).ConfigureAwait(false);
                        changes.Merge(applied);
                        if (!resumed || pulledAgain) break;

                        // A resumed pull ends where ITS plan was made, up to StagedPullMaxAge ago. "Succeeded" means up to date now, so the run
                        // pulls once more from the cursors that plan brought (ADR-0109) - once, whatever that pull finds. Cut in between,
                        // the first one stays.
                        LogPullingAgain(_logger);
                        pulledAgain = true;
                        handedOver = false;
                        tracker.Enter(G9ESyncPhase.Planning);
                        failedKeys = problems.Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
                        current = (await _store.GetSubscriptionsAsync(ct).ConfigureAwait(false)).ToDictionary(s => s.Key, StringComparer.Ordinal);
                        plannable = usable.Where(s => !failedKeys.Contains(s.Key) && current.ContainsKey(s.Key)).Select(s => current[s.Key]).ToList();
                        generation = StageGeneration(hello, plannable, states, negotiated);
                        allowFiles = _options.AcceptSnapshotFiles;
                        tokenReplanned = false;
                        attempt = -1;
                    }
                    catch (G9CSyncException exception) when (attempt == 0 && !ct.IsCancellationRequested
                                                              && exception.Code is G9SyncErrorCodes.SnapshotFileUnavailable or G9SyncErrorCodes.SnapshotFileCorrupt)
                    {
                        LogSnapshotFileFallback(_logger, exception, exception.Code);
                        if (runId is not null) await _store.DiscardStagedPullAsync(runId, CancellationToken.None).ConfigureAwait(false);
                        problems.RemoveRange(problemsBefore, problems.Count - problemsBefore);
                        synced.RemoveRange(syncedBefore, synced.Count - syncedBefore);
                        allowFiles = false;
                        tracker.Enter(G9ESyncPhase.Planning);
                    }
                    catch (G9CSyncException exception) when (!tokenReplanned && !ct.IsCancellationRequested
                                                              && exception.Code is G9SyncErrorCodes.TokenInvalid or G9SyncErrorCodes.TokenExpired)
                    {
                        LogTokenReplan(_logger, exception, exception.Code);
                        if (runId is not null) await _store.DiscardStagedPullAsync(runId, CancellationToken.None).ConfigureAwait(false);
                        problems.RemoveRange(problemsBefore, problems.Count - problemsBefore);
                        synced.RemoveRange(syncedBefore, synced.Count - syncedBefore);
                        tokenReplanned = true;
                        tracker.Enter(G9ESyncPhase.Planning);
                    }
                }
            }

            // ---------------------------------------------------------------- 8. post steps
            foreach (var step in request.PostSteps)
            {
                tracker.Enter(G9ESyncPhase.PostStep, name: step.Name);
                await step.Action(new G9CSyncPostStepContext
                {
                    Run = run, Changes = changes, Progress = new G9CInlineProgress<double>(tracker.ReportFraction)
                }, ct).ConfigureAwait(false);
            }

            // Rows retained after revocation by a RetainWhile rule are re-checked once per run (ADR-0026).
            changes.RevokedDeleted += await _store.ReevaluateRetainedAsync(ct).ConfigureAwait(false);

            // The pull has been applied and its cursors committed; now let the push failure decide the run's fate.
            pushFailure?.Throw();

            outcome = rejected > 0 || problems.Count > 0 ? G9ESyncOutcome.CompletedWithRejections : G9ESyncOutcome.Succeeded;
            tracker.Complete(G9ESyncPhase.Completed);
        }
        catch (Exception exception) when (ct.IsCancellationRequested)
        {
            outcome = G9ESyncOutcome.Canceled;
            error = new G9CSyncException(G9SyncErrorCodes.Canceled,
                run.Preempted ? "Pre-empted by a higher-priority sync." : "The sync was canceled.", exception);
            tracker.Complete(G9ESyncPhase.Canceled);
        }
        catch (Exception exception)
        {
            error = G9CSyncErrors.Normalize(exception);
            outcome = G9ESyncOutcome.Failed;
            tracker.Complete(G9ESyncPhase.Failed);
            LogRunFailed(_logger, error, run.RunId, error.Code);
        }
        finally
        {
            if (hostScope is not null)
            {
                try
                {
                    await hostScope.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    LogHandlerFailed(_logger, exception, "host scope");
                }
            }
        }

        stopwatch.Stop();
        var result = new G9CSyncRunResult
        {
            RunId = run.RunId,
            Outcome = outcome,
            Error = error,
            Pushed = pushed,
            Accepted = accepted,
            Rejected = rejected,
            Conflicts = conflicts,
            Downloaded = downloaded,
            Applied = changes.Total,
            Duration = stopwatch.Elapsed,
            Subscriptions = synced,
            Problems = problems,
            ModelProblems = modelProblems,
            Changes = changes,
            PhaseMs = tracker.Durations.ToDictionary(d => d.Key, d => (long)d.Value, StringComparer.Ordinal)
        };

        try
        {
            await PersistRunAsync(run, result, tracker.Durations, startedUtc, downloadedBytes, reconciled).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogHandlerFailed(_logger, exception, "run report");
        }

        LogRunCompleted(_logger, run.RunId, outcome, pushed, downloaded, changes.Total, stopwatch.ElapsedMilliseconds);
        run.Complete(result);
        try
        {
            RunCompleted?.Invoke(this, new G9CSyncRunCompletedEventArgs(result));
        }
        catch (Exception exception)
        {
            LogHandlerFailed(_logger, exception, nameof(RunCompleted));
        }
    }

    private static void PlanPhases(G9CSyncProgressTracker tracker, IReadOnlyDictionary<string, double> history, G9CSyncRequest request, int pendingRows)
    {
        var connecting = History(history, StatConnecting, 800);
        var pushing = request.Push && pendingRows > 0 ? Math.Max(300, pendingRows / 1000d * History(history, StatPushPerKRow, 1200)) : 0;
        var planning = request.Pull ? History(history, StatPlanning, 700) : 0;
        var downloading = request.Pull ? 2000 : 0;
        var applying = request.Pull ? 1500 : 0;

        tracker.Plan(G9ESyncPhase.Connecting, connecting);
        if (pushing > 0) tracker.Plan(G9ESyncPhase.Pushing, pushing);
        if (request.Pull)
        {
            tracker.Plan(G9ESyncPhase.Reconciling, 0);
            tracker.Plan(G9ESyncPhase.Planning, planning);
            tracker.Plan(G9ESyncPhase.Downloading, downloading);
            tracker.Plan(G9ESyncPhase.Applying, applying);
        }

        var core = connecting + pushing + planning + downloading + applying;
        foreach (var step in request.PostSteps)
        {
            var hint = step.WeightHint;
            tracker.Plan(G9ESyncPhase.PostStep, History(history, "PostStep:" + step.Name, hint >= 0.9 ? core * 9 : core * hint / (1 - hint)), step.Name);
        }
    }

    private static double History(IReadOnlyDictionary<string, double> history, string key, double fallback) =>
        history.TryGetValue(key, out var value) && value > 0 ? value : fallback;

    private static bool NeedsReconcile(G9CSyncSubscriptionRecord subscription, G9CSyncRequest request, Dictionary<string, G9DtSubscriptionState> states,
        Dictionary<string, G9DtSubscriptionDefinition> definitions, DateTime now)
    {
        if (subscription.State == G9ESubscriptionState.NeedsReconcile) return true;
        if (states.TryGetValue(subscription.Key, out var state) && state.Action is G9ESubscriptionAction.Reconcile or G9ESubscriptionAction.ResyncRequired) return true;
        if (subscription.Cursor is null) return false;
        if (request.ForceReconcile) return true;
        return definitions.TryGetValue(subscription.Name, out var definition) && definition.ReconcileIntervalMinutes > 0 &&
               (subscription.LastReconcileUtc ?? subscription.LastSuccessUtc ?? subscription.CreatedUtc) < now.AddMinutes(-definition.ReconcileIntervalMinutes);
    }

    /// <summary>
    ///     Everything a staged pull's rows depend on, so that a resumed stage can be proven to still describe the world it was planned
    ///     for (ADR-0046): the server's epoch, the exact set of subscriptions and their definition and authorisation hashes, and the
    ///     negotiated columns the frames were encoded against. A change in any of them replans instead of applying stale rows.
    /// </summary>
    private static string StageGeneration(G9DtHelloResult hello, IReadOnlyList<G9CSyncSubscriptionRecord> plannable,
        Dictionary<string, G9DtSubscriptionState> states, IReadOnlyList<G9DtNegotiatedTable> negotiated)
    {
        var builder = new StringBuilder();
        builder.Append(hello.Epoch.ToString("N")).Append('\n');
        foreach (var subscription in plannable.OrderBy(s => s.Key, StringComparer.Ordinal))
        {
            // The server's view when it exists; the stored one otherwise, so a subscription the server did not report still takes part.
            var state = states.GetValueOrDefault(subscription.Key);
            // The cursor is deliberately NOT part of it (ADR-0060). A cursor is a database snapshot and moves on practically every
            // pull, and a dependency (a site list every site subscription depends on) is pulled by other runs all the time: with the
            // cursor in the hash no stage that has a dependency would ever match again. What a moved cursor needs is handled where
            // it matters, at apply: the stage records the cursors it was planned from and never moves one that has moved since.
            builder.Append(subscription.Key).Append('').Append(state?.DefinitionHash ?? subscription.DefinitionHash)
                .Append('').Append(state?.AuthHash ?? subscription.AuthHash).Append('\n');
        }

        builder.Append('\n');
        foreach (var table in negotiated.OrderBy(t => t.TableId))
        {
            builder.Append(table.TableId).Append('').Append(string.Join(',', table.Columns.Select(c => c.Name))).Append('\n');
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    private static string ActionCode(G9ESubscriptionAction action) => action switch
    {
        G9ESubscriptionAction.Unknown => G9SyncErrorCodes.UnknownSubscription,
        G9ESubscriptionAction.Forbidden => G9SyncErrorCodes.SubscriptionForbidden,
        _ => G9SyncErrorCodes.InvalidParameters
    };

    private async Task<List<G9CSyncSubscriptionRecord>> SelectSubscriptionsAsync(G9CSyncRequest request, IReadOnlyList<G9CSyncSubscriptionRecord> all,
        Dictionary<string, G9DtSubscriptionDefinition> definitions, List<G9DtSubscriptionState> problems, CancellationToken ct)
    {
        var byKey = all.ToDictionary(s => s.Key, StringComparer.Ordinal);
        var roots = request.Subscriptions is null
            ? all.ToList()
            : all.Where(s => request.Subscriptions.Contains(s.Key, StringComparer.Ordinal) || request.Subscriptions.Contains(s.Name, StringComparer.Ordinal)).ToList();
        if (request.Priority == G9ESyncPriority.Background && request.Subscriptions is null)
        {
            roots = roots.Where(s => !(definitions.TryGetValue(s.Name, out var definition) && definition.Heavy)).ToList();
        }

        var ordered = new List<G9CSyncSubscriptionRecord>();
        var visiting = new HashSet<string>(StringComparer.Ordinal);
        var done = new HashSet<string>(StringComparer.Ordinal);

        async Task VisitAsync(G9CSyncSubscriptionRecord record)
        {
            if (done.Contains(record.Key) || !visiting.Add(record.Key)) return;
            if (definitions.TryGetValue(record.Name, out var definition))
            {
                foreach (var dependency in definition.DependsOn)
                {
                    if (!definitions.TryGetValue(dependency.Name, out var parentDefinition))
                    {
                        if (dependency.Required)
                        {
                            problems.Add(new G9DtSubscriptionState
                            {
                                Key = record.Key, Action = G9ESubscriptionAction.Unknown, Message = $"Required dependency '{dependency.Name}' is not available."
                            });
                        }

                        continue;
                    }

                    if (!byKey.TryGetValue(dependency.Name, out var parent))
                    {
                        parent = await _store.EnsureSubscriptionAsync(dependency.Name, new G9CSyncParameters(), parentDefinition.Ephemeral,
                            parentDefinition.Ephemeral ? TimeSpan.FromSeconds(parentDefinition.TtlSeconds) : null, false, ct).ConfigureAwait(false);
                        byKey[parent.Key] = parent;
                    }

                    await VisitAsync(parent).ConfigureAwait(false);
                }
            }

            done.Add(record.Key);
            ordered.Add(record);
        }

        // Creation order. Two subscriptions created in the same millisecond keep it through their slots (handed out lowest
        // free first), then the key — never the order the store happened to list them in (by key: a random GUID decided
        // which site's rows came first, LES-0052). The TypeScript engine sorts the same way.
        foreach (var root in roots.OrderBy(r => r.CreatedUtc).ThenBy(r => r.Slot).ThenBy(r => r.Key, StringComparer.Ordinal))
        {
            await VisitAsync(root).ConfigureAwait(false);
        }
        return ordered;
    }

    /// <summary>
    ///     Pushes every pending row. A push is ONE set-based transaction on the server, whatever its size (ADR-0017): its cost is per
    ///     push, not per row, so the number of round trips is what decides how long an upload takes.
    ///     <para>
    ///         ⛔ <b>A row's scope can depend on a row that travels LATER (ADR-0080).</b> A batch is a prefix of the queue, so a new tree
    ///         can go in one push and the placement that puts it in a farm in the next: alone, the tree is outside every scope
    ///         (<c>G9S-REJ-LEAVES-SCOPE</c>) and its placement then lacks its parent (23503). Such refusals - leaves/outside scope and
    ///         a missing parent - from a batch that a later, ACCEPTED batch followed get ONE more push in this run, now with the rows
    ///         they depended on already on the server. Refused again, they stay parked. Rows parked in an earlier run are not touched.
    ///     </para>
    /// </summary>
    private async Task<(int Pushed, int Accepted, int Rejected, int Conflicts)> PushAllAsync(IReadOnlyList<G9DtNegotiatedTable> negotiated,
        IReadOnlyList<G9CSyncSubscriptionRecord> subscriptions, int serverMaxRows, long serverMaxBytes, G9CSyncProgressTracker tracker, G9CApplyReport changes,
        CancellationToken ct)
    {
        var deferred = new List<(int TableId, string Key)>();
        var first = await PushRoundAsync(negotiated, subscriptions, serverMaxRows, serverMaxBytes, tracker, changes, deferred, 0, 0, ct).ConfigureAwait(false);
        if (deferred.Count == 0 || ct.IsCancellationRequested) return first;

        var rearmed = await _store.RetryRejectedRowsAsync(deferred, ct).ConfigureAwait(false);
        if (rearmed == 0) return first;
        LogPushDeferredResent(_logger, rearmed);
        // The re-armed rows are exactly the ones that need each other: they travel in ONE push when the server allows that many rows
        // (they are the oldest pending rows, so they are the head of the queue), or a batch boundary could part them again.
        var second = await PushRoundAsync(negotiated, subscriptions, serverMaxRows, serverMaxBytes, tracker, changes, null, first.Pushed, rearmed, ct)
            .ConfigureAwait(false);
        return (first.Pushed + second.Pushed, first.Accepted + second.Accepted, first.Rejected - rearmed + second.Rejected, first.Conflicts + second.Conflicts);
    }

    /// <summary>A refusal that a row pushed LATER may cure (ADR-0080): the row ends outside every scope, or its parent was missing.</summary>
    internal static bool MayBeCuredByLaterRows(G9DtRowRejection rejection) =>
        rejection.Code is G9SyncErrorCodes.RejectLeavesScope or G9SyncErrorCodes.RejectOutsideScope
        || string.Equals(rejection.SqlState, "23503", StringComparison.Ordinal);

    private async Task<(int Pushed, int Accepted, int Rejected, int Conflicts)> PushRoundAsync(IReadOnlyList<G9DtNegotiatedTable> negotiated,
        IReadOnlyList<G9CSyncSubscriptionRecord> subscriptions, int serverMaxRows, long serverMaxBytes, G9CSyncProgressTracker tracker, G9CApplyReport changes,
        List<(int TableId, string Key)>? deferred, int pushedBefore, int minBatchRows, CancellationToken ct)
    {
        int pushed = 0, accepted = 0, rejected = 0, conflicts = 0;
        // Every refusal of this round a later row may cure, and whether another batch came after one of them (it may have carried
        // what the refused row lacked). When one did, ALL of them go round once more - not only those before it: a placement refused
        // for its missing tree in the LAST batch is cured by the very tree the second round sends with it. Refusals of the last batch
        // alone are not: nothing was sent after them that could have changed the verdict.
        var waiting = new List<(int TableId, string Key)>();
        var cureSeen = false;
        var references = subscriptions.Select(s => s.ToReference()).ToList();

        // The server's limits win over the device's preference: a batch the server refuses would be refused on every retry. Bytes keep a
        // margin for the frame header and compression variance (the budget is estimated from values before encoding).
        var wantedRows = Math.Max(_options.PushBatchRows, minBatchRows);
        var targetRows = Math.Max(1, serverMaxRows > 0 ? Math.Min(wantedRows, serverMaxRows) : wantedRows);
        var batchRows = targetRows;
        var batchBytes = serverMaxBytes > 0 ? (long)(serverMaxBytes * 0.9) : long.MaxValue;
        while (true)
        {
            var batch = await _store.BuildPushBatchAsync(negotiated, batchRows, batchBytes, ct).ConfigureAwait(false);
            if (batch is null) break;
            rejected += batch.RejectedLocally;
            if (batch.RowCount == 0 && batch.Commands.Count == 0) break;   // only rows that can never be uploaded were left

            var request = new G9DtPushRequest
            {
                ClientId = _clientId, BatchId = batch.BatchId, Subscriptions = references, Tables = batch.Tables.ToList(), Commands = batch.Commands.ToList(),
                // Canonical rows come back in the columns the DEVICE holds, which include read-only and computed columns a push never
                // carries: without them the frame cannot be applied (LES-0035). With commands, canonical rows can also be for tables
                // the batch does not carry, so every table is described.
                HeldTables = negotiated
                    .Where(t => batch.Commands.Count > 0 || batch.Tables.Any(pushed => pushed.TableId == t.TableId))
                    .Select(t => new G9DtTableColumns { TableId = t.TableId, Columns = t.Columns.Select(c => c.Name).ToList() })
                    .ToList(),
                FrameVersion = _options.MaxFrameVersion
            };
            // From the send to the applied answer, a pre-emption waits (ADR-0097): the server commits a batch it has received, so a run
            // cancelled here only makes the next run upload the whole batch again to be answered «already applied». An explicit
            // cancel still stops at once. Released at the end of this iteration, before the next batch is built.
            using var preemptionHold = Volatile.Read(ref _current)?.HoldPreemption();
            G9DtPushResult result;
            try
            {
                result = await WithRetryAsync(token => _transport.PushAsync(request, ToChunks(batch), token), ct).ConfigureAwait(false);
                if (result.Error is { Code: G9SyncErrorCodes.RejectTooMany } && result.Rejections.Count > 0)
                {
                    // The server rolled the push back for the rejection cap AND said which rows it refused (ADR-0078, 1.5.22): park
                    // exactly those and send the rest again at once. Nothing of the push was committed - the rows not named stay
                    // pending. Halving down to the bad rows cost one full push per halving and parked 29 rows per two pushes.
                    var parked = await _store.ApplyPushResultAsync(batch, result, ct).ConfigureAwait(false);
                    if (parked.Rejected > 0)
                    {
                        rejected += (int)parked.Rejected;
                        LogPushRefusalsParked(_logger, batch.BatchId, batch.RowCount, (int)parked.Rejected);
                        if (deferred is not null)
                        {
                            if (waiting.Count > 0) cureSeen = true;
                            waiting.AddRange(result.Rejections.Where(MayBeCuredByLaterRows).Select(r => (r.TableId, r.Key)));
                        }

                        continue;
                    }
                }

                if (result.Error is not null) throw result.Error.ToException();
            }
            catch (G9CSyncException exception) when (exception.Code == G9SyncErrorCodes.RejectTooMany && batchRows > 1 && batch.RowCount > 1)
            {
                // The server rolled the WHOLE push back: more rows were rejected than it accepts in one push, and (a server before
                // 1.5.22) did not say which. Sent again unchanged it fails the same way on every run, forever - one bad import and the
                // device never uploads anything again (ADR-0063). Halve and send the smaller prefix under the same batch id (nothing of
                // it was committed). ⛔ This is the SLOW path: every halving is a full push the server applies and rolls back, and a
                // prefix under the limit parks at most 50 rows per push - a server from 1.5.22 names the refused rows instead (above).
                batchRows = Math.Max(1, Math.Min(batchRows, batch.RowCount) / 2);
                LogPushSplit(_logger, batch.BatchId, batch.RowCount, batchRows);
                continue;
            }

            var report = await _store.ApplyPushResultAsync(batch, result, ct).ConfigureAwait(false);
            changes.Merge(report);
            if (report.Upserts + report.Deletes > 0) RaiseRowsApplied(report, G9ESyncPhase.Pushing);

            pushed += batch.RowCount + batch.Commands.Count;
            // What the server TOOK, from its acknowledgement as applied here - not "sent minus refused": a row refused on the device
            // (too large) is in `rejected` but was never sent, so a subtraction would hide rows the server did accept.
            accepted += (int)(report.Accepted + report.CommandsCompleted);
            // A conflict the device lost is kept on it as a rejection (LES-0072): refused work the operator must decide on.
            rejected += result.Rejections.Count + (int)report.ConflictsKept;
            conflicts += result.Conflicts.Count;
            tracker.Report(pushedBefore + pushed);
            LogPushed(_logger, batch.BatchId, batch.RowCount, result.Rejections.Count, result.Conflicts.Count, result.AlreadyApplied);
            if (deferred is not null)
            {
                // A batch after curable refusals may have carried what they lacked (ADR-0080): one more push is worth it.
                if (waiting.Count > 0) cureSeen = true;
                waiting.AddRange(result.Rejections.Where(MayBeCuredByLaterRows).Select(r => (r.TableId, r.Key)));
            }

            if (report.Accepted + report.Rejected + report.Conflicts + report.CommandsCompleted == 0 && !result.AlreadyApplied)
            {
                LogPushStalled(_logger, batch.BatchId);
                break;
            }

            if (batch.RowCount < batchRows && batch.Commands.Count < batchRows && !batch.Truncated && !result.AlreadyApplied) break;

            // A batch that went through after a split: grow back towards the normal size, so a queue with one bad patch in it does not
            // crawl to the end in tiny pushes. Another bad patch simply halves it again.
            if (batchRows < targetRows) batchRows = Math.Min(targetRows, batchRows * 2);
        }

        if (deferred is not null && cureSeen) deferred.AddRange(waiting.Distinct());
        return (pushed, accepted, rejected, conflicts);
    }

    private static async IAsyncEnumerable<G9DtSyncChunk> ToChunks(G9CPushBatch batch, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var sequence = 0;
        foreach (var frame in batch.Frames)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return new G9DtSyncChunk { Sequence = sequence++, Payload = frame, RowCount = 0 };
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    private async Task<(long Rows, long Bytes)> DownloadAsync(string runId, G9DtPullPlan plan, G9CSyncProgressTracker tracker, CancellationToken ct)
    {
        // MaxRetries counts failures in a row WITHOUT progress, not failures per download: a long download over a flaky link that
        // drops six times but moves on between the drops must not fail at the sixth. Progress is the DURABLE resume point moving (rows
        // staged, a snapshot-file checkpoint) - not a chunk arriving: segments after the last checkpoint are written again on resume,
        // so a link that always drops before the next checkpoint still runs out of retries.
        var failures = 0;
        // Parts of a segment that are held for the next stream (ADR-0112) are progress too: that stream goes on behind them.
        G9CResumePoint? lastFailedAt = null;
        var lastHeld = 0;
        var sizes = _options.AdaptFileMessages && plan.Parts.Exists(p => p.Kind == G9EPullPartKind.SnapshotFile)
            ? await FileMessageSizeAsync(ct).ConfigureAwait(false)
            : null;
        if (_fileParts?.RunId != runId) _fileParts = new G9CFileSegmentParts(runId);
        var parts = _fileParts;

        // After a break every segment is durable at once: a link that breaks often must not cost what came since the last checkpoint.
        var broke = false;
        var carry = true;
        var expected = new G9CDownloadTotal(plan.Parts);
        while (true)
        {
            var resume = await _store.GetResumePointAsync(runId, ct).ConfigureAwait(false);
            var rows = resume.StagedRows;
            var bytes = resume.StagedBytes;
            if (resume.Complete)
            {
                tracker.FinishRows(rows, bytes);
                return (rows, bytes);
            }

            if (lastFailedAt is not null && (resume.StagedRows > lastFailedAt.StagedRows || resume.StagedBytes > lastFailedAt.StagedBytes || parts.Bytes > lastHeld)) failures = 0;
            var from = resume.Continuation ?? new G9DtPullContinuation();
            tracker.SetRowsTotal(expected.At(from.PartIndex, rows));
            tracker.Report(rows, bytes);
            // The message that never came may be a file's first, right after the rows of a small part: what counts is that a file is still to come.
            var fileToCome = plan.Parts.Skip(from.PartIndex).Any(p => p.Kind == G9EPullPartKind.SnapshotFile);
            var held = sizes is not null && carry ? parts.Held(SegmentOf(from.AfterKey)) : null;
            if (held is null) parts.Clear();
            var heldBytes = parts.Bytes;
            sizes?.Begin();

            try
            {
                // Inside the try: a reconnect that fails because the network is still down is one more transient failure, retried
                // like the drop itself. In the catch below it escaped the retry loop and failed the whole run at the first attempt -
                // a real phone that lost its network for 25 s mid-download (2026-10-12) failed 22 s in with four retries unused.
                await EnsureConnectedAsync(ct).ConfigureAwait(false);
                var continuation = sizes is not null && (sizes.Bytes > 0 || held is not null)
                    ? new G9DtPullContinuation
                    {
                        PartIndex = from.PartIndex, AfterKey = from.AfterKey, NextSequence = from.NextSequence, FileMessageBytes = sizes.Bytes, FileHeld = held
                    }
                    : resume.Continuation;
                var larger = false;
                var part = from.PartIndex;
                var asked = Stopwatch.GetTimestamp();
                await foreach (var chunk in Watch(_transport.PullAsync(plan.Token, continuation, ct), ct).ConfigureAwait(false))
                {
                    if (chunk.Continuation is { } next) fileToCome = plan.Parts.Skip(next.PartIndex).Any(p => p.Kind == G9EPullPartKind.SnapshotFile);
                    var received = chunk.Payload?.Length ?? 0;
                    if (chunk.File is not null) sizes?.Arrived(received, Stopwatch.GetElapsedTime(asked).TotalMilliseconds);
                    var inParts = chunk.File is { Parts: > 1 };
                    var whole = parts.Join(chunk);
                    if (whole is not null)
                    {
                        if (whole.File is { } file && sizes is not null && (broke || sizes.Bytes > 0)) file.Parts = Math.Max(1, file.Parts);
                        try
                        {
                            await _store.StageChunkAsync(runId, whole, ct).ConfigureAwait(false);
                        }
                        catch (G9CSyncException exception) when (parts.Carried && exception.Code == G9SyncErrorCodes.SnapshotFileCorrupt)
                        {
                            // Joined from two streams and not the segment: the second server compressed it differently. Asked for again as one.
                            carry = false;
                            throw new G9CSyncException(G9SyncErrorCodes.NetworkFailure,
                                "A snapshot-file segment joined from two streams failed its check; it is asked for again.", exception) { Retryable = true };
                        }
                    }

                    if (chunk.IsFinal)
                    {
                        sizes?.Finished();
                        await KeepFileMessageSizeAsync(sizes).ConfigureAwait(false);
                        _fileParts = null;
                        tracker.FinishRows(rows, bytes);
                        return (rows, bytes);
                    }

                    rows += chunk.RowCount;
                    bytes += received;
                    if (chunk.Continuation is { } reached) part = reached.PartIndex;
                    tracker.SetRowsTotal(expected.At(part, rows));
                    tracker.Report(rows, bytes, subscriptionKey: chunk.SubscriptionKey);

                    // The link carries more than was asked: the segment is on disk, so the rest of the file is asked for again in larger messages.
                    if (inParts && whole is { Continuation.AfterKey: not null } && sizes?.Better is { } better)
                    {
                        LogFileMessagesLarger(_logger, (sizes.Rate ?? 0) / 1024, better);
                        sizes.Grow(better);
                        await KeepFileMessageSizeAsync(sizes).ConfigureAwait(false);
                        larger = true;
                        break;
                    }

                    asked = Stopwatch.GetTimestamp();
                }

                if (larger) continue;

                throw new G9CSyncException(G9SyncErrorCodes.NetworkFailure, "The pull stream ended before its final chunk.");
            }
            catch (G9CSyncException exception) when (exception.Code is G9SyncErrorCodes.TokenExpired or G9SyncErrorCodes.TokenInvalid
                                                          or G9SyncErrorCodes.ResyncEpoch or G9SyncErrorCodes.ResyncAuthChanged)
            {
                await _store.DiscardStagedPullAsync(runId, CancellationToken.None).ConfigureAwait(false);
                throw;
            }
            catch (Exception exception) when (!ct.IsCancellationRequested && G9CSyncErrors.IsTransient(exception))
            {
                // Only a link that failed says something about the size: a server that is busy or failed itself does not.
                if (sizes is not null && fileToCome) broke = true;
                if (sizes is not null && fileToCome && carry && exception is G9CSyncException { Code: G9SyncErrorCodes.NetworkFailure })
                {
                    var before = sizes.Bytes;
                    sizes.Failed();
                    await KeepFileMessageSizeAsync(sizes).ConfigureAwait(false);
                    if (sizes.Bytes != before) LogFileMessagesSmaller(_logger, sizes.Bytes);
                }

                if (failures >= _options.MaxRetries) throw;
                LogRetry(_logger, "pull", failures + 1, exception.Message);
                await BackoffAsync(exception, failures, ct).ConfigureAwait(false);
                failures++;
                lastFailedAt = resume;
                lastHeld = heldBytes;
            }
        }
    }

    /// <summary>The segment a resume point starts at (<c>seg:{sha256}:{index}</c>); 0 at the start of a file.</summary>
    private static int SegmentOf(string? afterKey) =>
        afterKey is not null && afterKey.StartsWith("seg:", StringComparison.Ordinal)
        && int.TryParse(afterKey.AsSpan(afterKey.LastIndexOf(':') + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var index)
            ? index
            : 0;

    /// <summary>The size of this link's messages; the first time with what an earlier life of the app learned (ADR-0112).</summary>
    private async Task<G9CFileMessageSize> FileMessageSizeAsync(CancellationToken ct)
    {
        if (_fileMessages is not null) return _fileMessages;
        var kept = await _store.GetFileMessageBytesAsync(ct).ConfigureAwait(false);
        var sizes = new G9CFileMessageSize();
        sizes.Restore(kept);
        _keptFileMessageBytes = kept ?? 0;
        return _fileMessages = sizes;
    }

    /// <summary>Best effort: a size that could not be kept is learned again.</summary>
    private async Task KeepFileMessageSizeAsync(G9CFileMessageSize? sizes)
    {
        if (sizes is null || sizes.Bytes == _keptFileMessageBytes) return;
        try
        {
            await _store.SetFileMessageBytesAsync(sizes.Bytes, CancellationToken.None).ConfigureAwait(false);
            _keptFileMessageBytes = sizes.Bytes;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            LogFileMessagesNotKept(_logger, exception.Message);
        }
    }

    /// <summary>Runs a call with the engine's retries; a null <paramref name="operation" /> only connects.</summary>
    private async Task<T> WithRetryAsync<T>(Func<CancellationToken, Task<T>>? operation, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await EnsureConnectedAsync(ct).ConfigureAwait(false);
                if (operation is null) return default!;
                var link = _link;
                link?.LinkWait();
                try
                {
                    var answer = await operation(ct).ConfigureAwait(false);
                    link?.LinkData();
                    return answer;
                }
                catch
                {
                    link?.LinkIdle();
                    throw;
                }
            }
            catch (Exception exception) when (!ct.IsCancellationRequested && G9CSyncErrors.IsTransient(exception) && attempt < _options.MaxRetries)
            {
                LogRetry(_logger, "call", attempt + 1, exception.Message);
                await BackoffAsync(exception, attempt, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    ///     The backoff before retry <paramref name="attempt" /> + 1: the link says Retrying with the failure's reason and counts the wait down;
    ///     when it is over the attempt runs, still Retrying until its first data (1.5.27).
    /// </summary>
    private async Task BackoffAsync(Exception exception, int attempt, CancellationToken ct)
    {
        var wait = Backoff(attempt);
        _link?.LinkRetrying(LinkReasonOf(exception), attempt + 1, wait);
        await Task.Delay(wait, ct).ConfigureAwait(false);
        _link?.LinkAttempt();
    }

    /// <summary>The link's reason for a transient failure (1.5.27): a time limit, a connection that broke, or anything else.</summary>
    private static G9ESyncLinkReason LinkReasonOf(Exception exception)
    {
        var sync = G9CSyncErrors.Normalize(exception);
        if (sync.TimedOut) return G9ESyncLinkReason.Timeout;
        return sync.Code == G9SyncErrorCodes.NetworkFailure ? G9ESyncLinkReason.ConnectionLost : G9ESyncLinkReason.NoAnswer;
    }

    /// <summary>
    ///     A server stream as the link sees it (1.5.27): waiting while the next chunk has not come, data on a chunk that is not a heartbeat
    ///     (sequence -1, no payload, ADR-0083).
    /// </summary>
    private async IAsyncEnumerable<G9DtSyncChunk> Watch(IAsyncEnumerable<G9DtSyncChunk> source, [EnumeratorCancellation] CancellationToken ct)
    {
        var link = _link;
        var enumerator = source.GetAsyncEnumerator(ct);
        try
        {
            while (true)
            {
                link?.LinkWait();
                bool more;
                try
                {
                    more = await enumerator.MoveNextAsync().ConfigureAwait(false);
                }
                catch
                {
                    link?.LinkIdle();
                    throw;
                }

                if (!more) yield break;
                var chunk = enumerator.Current;
                if (chunk.IsFinal || chunk.Payload is not null || chunk.Sequence != -1) link?.LinkData();
                yield return chunk;
            }
        }
        finally
        {
            // The end, a failure or the caller stopping: the wait is over (a heartbeat alone never ends it).
            link?.LinkIdle();
            await enumerator.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Clears the engine's link when the run ends.</summary>
    private sealed class LinkScope(G9CSyncEngine engine, G9CSyncProgressTracker tracker) : IDisposable
    {
        public void Dispose() => Interlocked.CompareExchange(ref engine._link, null, tracker);
    }

    private TimeSpan Backoff(int attempt) =>
        TimeSpan.FromMilliseconds(Math.Min(30_000, _options.RetryBaseDelay.TotalMilliseconds * Math.Pow(2, attempt)) * (0.85 + (Random.Shared.NextDouble() * 0.3)));

    private async Task EnsureConnectedAsync(CancellationToken ct)
    {
        if (_transport.IsConnected)
        {
            _connectedThisRun = true;
            return;
        }

        var link = _link;
        if (_connectedThisRun) link?.LinkReconnecting();
        // A connect is a wait (Slow after LinkSlowAfter), but not data: a retry stays Retrying until its first answer.
        link?.LinkWait();
        try
        {
            await _transport.ConnectAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            link?.LinkIdle();
        }

        _connectedThisRun = true;
    }

    private async Task PersistRunAsync(G9CSyncRun run, G9CSyncRunResult result, IReadOnlyDictionary<string, double> durations, DateTime startedUtc,
        long downloadedBytes, long reconciledRows)
    {
        var report = new G9CSyncRunReport
        {
            RunId = run.RunId,
            StartedUtc = startedUtc,
            DurationMs = (long)result.Duration.TotalMilliseconds,
            Outcome = result.Outcome.ToString(),
            Priority = run.Request.Priority.ToString(),
            ErrorCode = result.Error?.Code,
            ErrorMessage = result.Error?.Message,
            Pushed = result.Pushed,
            Rejected = result.Rejected,
            Conflicts = result.Conflicts,
            Downloaded = result.Downloaded,
            Applied = result.Applied,
            DownloadedBytes = downloadedBytes,
            Subscriptions = result.Subscriptions.ToList()
        };
        foreach (var (phase, ms) in durations) report.PhaseMs[phase] = (long)ms;

        // Which of the large-download optimisations engaged (ADR-0058): without this a run report says an apply took 16 s and
        // cannot say whether that was the hardware or a trigger that silently kept every optimisation off.
        var diagnostics = result.Changes.Diagnostics;
        report.TriggersSkipped = diagnostics.TriggersSkipped;
        report.ForeignTriggers = diagnostics.ForeignTriggers.ToList();
        report.ApplyTransactions = diagnostics.Transactions;
        report.IndexesDeferred = diagnostics.DeferredIndexCount;
        report.IndexRebuildMs = diagnostics.IndexRebuildMs;
        report.LiveIndexReasons = new Dictionary<string, string>(diagnostics.LiveIndexReasons, StringComparer.OrdinalIgnoreCase);
        report.UnchangedRows = result.Changes.UnchangedRows;
        await _store.SaveRunReportAsync(report, _options.KeepRunReports, CancellationToken.None).ConfigureAwait(false);

        if (!result.IsSuccess) return;
        var samples = new Dictionary<string, double>(StringComparer.Ordinal);
        if (durations.TryGetValue(nameof(G9ESyncPhase.Connecting), out var connecting)) samples[StatConnecting] = connecting;
        if (durations.TryGetValue(nameof(G9ESyncPhase.Planning), out var planning)) samples[StatPlanning] = planning;
        if (result.Pushed >= 100 && durations.TryGetValue(nameof(G9ESyncPhase.Pushing), out var pushingMs)) samples[StatPushPerKRow] = pushingMs / (result.Pushed / 1000d);
        // A fixed part and a rate, learned apart (1.5.35, ADR-0093): they are what the repair-or-download rule weighs.
        if (result.Downloaded > 0)
        {
            var history = await _store.GetPhaseStatisticsAsync(CancellationToken.None).ConfigureAwait(false);
            if (durations.TryGetValue(nameof(G9ESyncPhase.Downloading), out var downloadingMs)) DownloadCost.Sample(samples, history, result.Downloaded, downloadingMs);
            if (durations.TryGetValue(nameof(G9ESyncPhase.Applying), out var applyingMs)) ApplyCost.Sample(samples, history, result.Downloaded, applyingMs);
        }

        if (durations.TryGetValue(nameof(G9ESyncPhase.Reconciling), out var reconcilingMs) && reconciledRows >= 0 && run.Request.Pull)
        {
            var count = Math.Max(1, result.Subscriptions.Count);
            samples[StatReconcilePerSubscription] = reconcilingMs / count;
        }

        foreach (var step in run.Request.PostSteps)
        {
            if (durations.TryGetValue("PostStep:" + step.Name, out var stepMs)) samples["PostStep:" + step.Name] = stepMs;
        }

        if (samples.Count > 0) await _store.RecordPhaseStatisticsAsync(samples, CancellationToken.None).ConfigureAwait(false);
        if (result.Applied > 0) await _store.PurgeDeletedFeedAsync(_options.KeepDeletedFeedEntries, CancellationToken.None).ConfigureAwait(false);
    }

    [LoggerMessage(EventId = 20010, Level = LogLevel.Information, Message = "Run {RunId} finished {Outcome}: pushed {Pushed}, downloaded {Downloaded}, applied {Applied} in {ElapsedMs} ms")]
    private static partial void LogRunCompleted(ILogger logger, Guid runId, G9ESyncOutcome outcome, int pushed, long downloaded, long applied, long elapsedMs);

    [LoggerMessage(EventId = 20011, Level = LogLevel.Warning, Message = "Run {RunId} failed with {Code}")]
    private static partial void LogRunFailed(ILogger logger, Exception exception, Guid runId, string code);

    // 20019, not 20013: the two messages shared an id until ADR-0058, and an operator filtering on "transient retry" got push failures too.
    [LoggerMessage(EventId = 20019, Level = LogLevel.Warning,
        Message = "Run {RunId}: the push failed; continuing to the pull so the device keeps receiving, then reporting the failure")]
    private static partial void LogPushFailedPullContinues(ILogger logger, Exception exception, Guid runId);

    [LoggerMessage(EventId = 20012, Level = LogLevel.Information, Message = "Resuming staged pull {StagedRunId} ({Rows} rows planned)")]
    private static partial void LogResumingPull(ILogger logger, string stagedRunId, long rows);

    [LoggerMessage(EventId = 20040, Level = LogLevel.Information,
        Message = "The link carries {KilobytesPerSecond:0} KB/s: the rest of the snapshot file comes in messages of {Bytes} bytes (0 = whole segments)")]
    private static partial void LogFileMessagesLarger(ILogger logger, double kilobytesPerSecond, int bytes);

    [LoggerMessage(EventId = 20042, Level = LogLevel.Debug, Message = "The size of the snapshot-file messages could not be kept: {Reason}")]
    private static partial void LogFileMessagesNotKept(ILogger logger, string reason);

    [LoggerMessage(EventId = 20041, Level = LogLevel.Information, Message = "The link broke in a snapshot file: it is asked for in messages of {Bytes} bytes now")]
    private static partial void LogFileMessagesSmaller(ILogger logger, int bytes);

    [LoggerMessage(EventId = 20039, Level = LogLevel.Information, Message = "The resumed pull is applied; pulling once more for what changed since it was planned")]
    private static partial void LogPullingAgain(ILogger logger);

    [LoggerMessage(EventId = 20013, Level = LogLevel.Warning, Message = "Transient {Operation} failure, retry {Attempt}: {Message}")]
    private static partial void LogRetry(ILogger logger, string operation, int attempt, string message);

    [LoggerMessage(EventId = 20014, Level = LogLevel.Debug, Message = "Pushed batch {BatchId}: {Rows} rows, {Rejected} rejected, {Conflicts} conflicts, replayed {AlreadyApplied}")]
    private static partial void LogPushed(ILogger logger, long batchId, int rows, int rejected, int conflicts, bool alreadyApplied);

    [LoggerMessage(EventId = 20023, Level = LogLevel.Warning,
        Message = "Push batch {BatchId} of {Rows} rows was rolled back for too many rejections; sending it again as {SmallerRows} rows so the valid rows get through")]
    private static partial void LogPushSplit(ILogger logger, long batchId, int rows, int smallerRows);

    [LoggerMessage(EventId = 20031, Level = LogLevel.Warning,
        Message = "Push batch {BatchId} of {Rows} rows was rolled back for too many rejections; parked the {Parked} refused row(s) the server named and sending the rest again")]
    private static partial void LogPushRefusalsParked(ILogger logger, long batchId, int rows, int parked);

    [LoggerMessage(EventId = 20032, Level = LogLevel.Information,
        Message = "{Count} row(s) refused for a scope or a missing parent that later rows of this run may provide are pushed once more")]
    private static partial void LogPushDeferredResent(ILogger logger, int count);

    [LoggerMessage(EventId = 20015, Level = LogLevel.Warning, Message = "Push batch {BatchId} changed no row state; stopping the push loop for this run")]
    private static partial void LogPushStalled(ILogger logger, long batchId);

    [LoggerMessage(EventId = 20016, Level = LogLevel.Warning, Message = "The server does not know these client tables (they will not sync): {Tables}")]
    private static partial void LogUnknownTables(ILogger logger, string tables);

    [LoggerMessage(EventId = 20018, Level = LogLevel.Warning,
        Message = "Subscription {SubscriptionKey} is forbidden; released its rows ({Deleted} deleted, {Quarantined} quarantined, {Retained} retained)")]
    private static partial void LogSubscriptionRevoked(ILogger logger, string subscriptionKey, long deleted, long quarantined, long retained);

    // 20017 ("Staged pull {StagedRunId} was planned for a different epoch, permission set or schema; replanning") is retired with
    // ADR-0060: a stage of another generation is no longer found and discarded, it is simply not this run's. The id is not reused.
    [LoggerMessage(EventId = 20022, Level = LogLevel.Warning,
        Message = "The client model declares {Count} column(s) with a type the server does not have; they sync in NEITHER direction until the model is fixed: {Columns}")]
    private static partial void LogModelTypeMismatch(ILogger logger, int count, string columns);

    [LoggerMessage(EventId = 20021, Level = LogLevel.Information, Message = "Removed {Count} staged pull(s) past their age or the byte cap")]
    private static partial void LogStagesPruned(ILogger logger, int count);

    [LoggerMessage(EventId = 20025, Level = LogLevel.Information, Message = "The pull carries {Files} snapshot file(s) for {Rows} row(s)")]
    private static partial void LogSnapshotFilesPlanned(ILogger logger, int files, long rows);

    [LoggerMessage(EventId = 20026, Level = LogLevel.Warning,
        Message = "A snapshot file failed ({Code}); the staged download was discarded and the pull is planned again as rows")]
    private static partial void LogSnapshotFileFallback(ILogger logger, Exception exception, string code);

    [LoggerMessage(EventId = 20037, Level = LogLevel.Warning,
        Message = "The server refused the pull token ({Code}); the staged download was discarded and the pull is planned again once")]
    private static partial void LogTokenReplan(ILogger logger, Exception exception, string code);
}
