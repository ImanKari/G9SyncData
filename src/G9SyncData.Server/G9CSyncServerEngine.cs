using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using G9SyncData.Protocol;
using G9SyncData.Server.Auth;
using G9SyncData.Server.Diagnostics;
using G9SyncData.Server.Engine;
using G9SyncData.Server.Hosting;
using G9SyncData.Server.Model;
using G9SyncData.Server.Pipeline;
using G9SyncData.Server.SnapshotFiles;
using G9SyncData.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace G9SyncData.Server;

/// <summary>
///     The transport-neutral protocol engine. A transport (the SignalR hub, or the in-memory test transport) translates
///     its calls into these methods and nothing else; all protocol rules live here and in the store.
/// </summary>
public sealed partial class G9CSyncServerEngine
{
    private readonly G9CSyncServerModel _model;
    private readonly IG9SyncServerStore _store;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly G9CSyncServerOptions _options;
    private readonly IG9SyncAuthContextProvider _authProvider;
    private readonly IG9SyncConnectGate[] _gates;
    private readonly ILogger<G9CSyncServerEngine> _logger;
    private readonly G9CSyncTokenService _tokens;
    private readonly SemaphoreSlim? _pullSlots;
    private readonly SemaphoreSlim? _pushSlots;
    private readonly SemaphoreSlim? _planSlots;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly IG9SnapshotFileService? _files;
    private volatile bool _initialized;

    public G9CSyncServerEngine(
        G9CSyncServerModel model,
        IG9SyncServerStore store,
        IServiceScopeFactory scopeFactory,
        IOptions<G9CSyncServerOptions> options,
        IG9SyncAuthContextProvider authProvider,
        IEnumerable<IG9SyncConnectGate> gates,
        ILogger<G9CSyncServerEngine> logger,
        IG9SnapshotFileService? snapshotFiles = null)
    {
        _files = snapshotFiles;
        ArgumentNullException.ThrowIfNull(options);
        _model = model;
        _store = store;
        _scopeFactory = scopeFactory;
        _options = options.Value;
        _authProvider = authProvider;
        _gates = gates.ToArray();
        _logger = logger;
        _tokens = new G9CSyncTokenService(_options.TokenSigningKey, _options.TokenLifetime, [.. _options.PreviousTokenSigningKeys], _options.RequireTokenSigningKey);
        _pullSlots = _options.MaxConcurrentPulls > 0 ? new SemaphoreSlim(_options.MaxConcurrentPulls, _options.MaxConcurrentPulls) : null;
        _pushSlots = _options.MaxConcurrentPushes > 0 ? new SemaphoreSlim(_options.MaxConcurrentPushes, _options.MaxConcurrentPushes) : null;
        _planSlots = _options.MaxConcurrentPlans > 0 ? new SemaphoreSlim(_options.MaxConcurrentPlans, _options.MaxConcurrentPlans) : null;
    }

    /// <summary>
    ///     Takes one of the engine's concurrency slots, or refuses with the retryable <c>G9S-SRV-BUSY</c> after
    ///     <see cref="G9CSyncServerOptions.AdmissionWait" /> (ADR-0062). The slot is released when the result is disposed.
    /// </summary>
    private async ValueTask<AdmissionSlot> AdmitAsync(SemaphoreSlim? slots, string operation, CancellationToken cancellationToken)
    {
        if (slots is null) return default;
        if (await slots.WaitAsync(_options.AdmissionWait, cancellationToken).ConfigureAwait(false)) return new AdmissionSlot(slots);

        G9CSyncServerTelemetry.Refused.Add(1, new KeyValuePair<string, object?>("operation", operation));
        LogBusy(_logger, operation);
        throw new G9CSyncException(G9SyncErrorCodes.ServerBusy, $"The server is at its limit of concurrent {operation} requests; try again shortly.");
    }

    private readonly struct AdmissionSlot(SemaphoreSlim? slots) : IDisposable
    {
        public void Dispose() => slots?.Release();
    }

    public G9CSyncServerModel Model => _model;

    public IG9SyncServerStore Store => _store;

    /// <summary>How many effects wait, how many failed for good, and how old the oldest waiting one is (ADR-0065).</summary>
    public async Task<G9CEffectQueueStatus> GetEffectQueueStatusAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        return await _store.GetEffectQueueStatusAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Effects that exhausted their attempts, oldest first, with the error of their last attempt.</summary>
    public async Task<IReadOnlyList<G9CPendingEffect>> GetFailedEffectsAsync(int max = 100, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        return await _store.GetFailedEffectsAsync(max, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     Puts failed effects back in the queue with a fresh allowance of attempts; null requeues all of them (ADR-0065). Run it after
    ///     fixing the handler that failed them: an effect is work a COMMITTED push owes, and until it is requeued that work stays undone
    ///     however correct the handler has become. Handlers are idempotent by contract (ADR-0052), so requeueing one that had in fact
    ///     partly run is safe.
    /// </summary>
    public async Task<int> RequeueFailedEffectsAsync(IReadOnlyCollection<Guid>? effectIds = null, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var requeued = await _store.RequeueFailedEffectsAsync(effectIds, cancellationToken).ConfigureAwait(false);
        if (requeued > 0) LogEffectsRequeued(_logger, requeued);
        return requeued;
    }

    /// <summary>Initialises the store once. Safe to call concurrently.</summary>
    public async Task EnsureInitializedAsync(CancellationToken cancellationToken = default)
    {
        if (_initialized) return;
        await _initLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized) return;
            var stopwatch = Stopwatch.StartNew();
            await _store.InitializeAsync(cancellationToken).ConfigureAwait(false);
            _initialized = true;
            LogInitialized(_logger, _model.Tables.Count, _model.Subscriptions.Count, _store.Epoch, stopwatch.ElapsedMilliseconds);

            // Said at every start, because the consequence is invisible until it hurts (ADR-0064): with a random key every restart
            // and every deploy invalidates the pulls in flight, and a second instance rejects the first one's tokens.
            if (_tokens.IsEphemeralKey) LogEphemeralSigningKey(_logger);
            else LogConfiguredSigningKey(_logger, _options.PreviousTokenSigningKeys.Count);
        }
        finally
        {
            _initLock.Release();
        }
    }

    // ================================================================ Hello

    public Task<G9DtHelloResult> HelloAsync(G9CSyncCaller caller, G9DtHelloRequest request, CancellationToken cancellationToken = default) =>
        HelloAsync(caller, request, null, cancellationToken);

    /// <summary>
    ///     Hello, telling <paramref name="onNegotiated" /> the tables it negotiated - also when the answer leaves them out because the client
    ///     holds them (<see cref="G9DtHelloResult.TablesUnchanged" />): the SignalR hub joins the connection to their poke groups from it.
    /// </summary>
    public async Task<G9DtHelloResult> HelloAsync(G9CSyncCaller caller, G9DtHelloRequest request, Action<IReadOnlyList<G9DtNegotiatedTable>>? onNegotiated,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(request);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        using var slot = await AdmitAsync(_planSlots, "hello", cancellationToken).ConfigureAwait(false);
        G9CSyncServerTelemetry.Hellos.Add(1);

        var result = new G9DtHelloResult
        {
            // A push frame carries one table and the device fills it up to this budget: never past what one decoded frame may be, or the
            // push could never be read (a merged column's bases double its bytes, ADR-0082).
            Epoch = _store.Epoch, ServerTimeUtc = DateTime.UtcNow, MaxPushRows = _options.MaxPushRows,
            MaxPushBytes = Math.Min((long)_options.MaxPushBytes, _options.MaxDecodedFrameBytes), MaxFetchKeys = _options.MaxFetchKeys
        };
        if (request.ProtocolVersion != G9SyncProtocol.Version)
        {
            result.Error = new G9DtSyncError
            {
                Code = G9SyncErrorCodes.ProtocolMismatch,
                Message = $"Server speaks protocol {G9SyncProtocol.Version}, client sent {request.ProtocolVersion}."
            };
            return result;
        }

        foreach (var gate in _gates)
        {
            var error = await gate.CheckAsync(caller, request, cancellationToken).ConfigureAwait(false);
            if (error is null) continue;
            result.Error = error;
            return result;
        }

        // The model: sent on a connection's first Hello, named by its id after that (1.5.21, TR-0069). A server that lost it (restart)
        // asks for it again before doing anything else - nothing of this answer is used then.
        G9CNegotiatedModel? model;
        if (request.Tables.Count == 0 && !string.IsNullOrEmpty(request.ModelHash))
        {
            if (!_models.TryGetValue(request.ModelHash, out model))
            {
                result.ModelRequired = true;
                return result;
            }
        }
        else
        {
            model = NegotiateModel(request.Tables);
        }

        var auth = await _authProvider.ResolveAsync(caller, cancellationToken).ConfigureAwait(false);

        result.ModelHash = model.ModelHash;
        result.TablesHash = model.TablesHash;
        if (string.Equals(request.KnownTablesHash, model.TablesHash, StringComparison.Ordinal))
        {
            result.TablesUnchanged = true;
        }
        else
        {
            result.Tables.AddRange(model.Tables);
            result.UnknownTables.AddRange(model.UnknownTables);
        }

        if (request.ClientId != Guid.Empty)
        {
            await _store.TouchClientAsync(request.ClientId, auth.UserId, request.AppVersion, cancellationToken).ConfigureAwait(false);
        }

        var definitions = _model.Subscriptions.Where(s => auth.IsSubscriptionAllowed(s.Name)).Select(ToDto).ToList();
        result.DefinitionsHash = G9CNegotiatedModel.Hash(JsonSerializer.SerializeToUtf8Bytes(definitions, G9SyncJsonContext.Default.ListG9DtSubscriptionDefinition));
        if (string.Equals(request.KnownDefinitionsHash, result.DefinitionsHash, StringComparison.Ordinal)) result.DefinitionsUnchanged = true;
        else result.Definitions = definitions;
        result.Subscriptions.AddRange(await DecideAllAsync(request.Subscriptions, auth, cancellationToken).ConfigureAwait(false));

        // Last, and from the database (LES-0075): the device takes the midpoint of its round trip as the moment of this stamp, and
        // last-writer-wins compares its edit times with change times the DATABASE stamped. The app server's clock used to be sent:
        // with the two on different machines, whatever they disagree by was added to every device edit.
        result.ServerTimeUtc = await _store.GetClockAsync(cancellationToken).ConfigureAwait(false);
        onNegotiated?.Invoke(model.Tables);
        return result;
    }

    /// <summary>
    ///     The negotiation of one client model, kept by its id: every device of one app build sends the same model, so it is negotiated
    ///     once per server process, not once per Hello. Bounded: a server that saw more distinct models than this starts over.
    /// </summary>
    private G9CNegotiatedModel NegotiateModel(List<G9DtClientTableModel> clientTables)
    {
        var modelHash = G9CNegotiatedModel.Hash(JsonSerializer.SerializeToUtf8Bytes(clientTables, G9SyncJsonContext.Default.ListG9DtClientTableModel));
        if (_models.TryGetValue(modelHash, out var known)) return known;

        var tables = new List<G9DtNegotiatedTable>();
        var unknown = new List<string>();
        foreach (var clientTable in clientTables)
        {
            var table = _model.FindTable(clientTable.Name);
            if (table is null
                || !string.Equals(table.KeyColumn, clientTable.KeyColumn, StringComparison.OrdinalIgnoreCase)
                || table.KeyType != clientTable.KeyType)
            {
                unknown.Add(clientTable.Name);
                continue;
            }

            tables.Add(Negotiate(table, clientTable));
        }

        var model = new G9CNegotiatedModel(modelHash, tables, unknown);
        if (_models.Count >= MaxKnownModels) _models.Clear();
        _models[modelHash] = model;
        return model;
    }

    /// <summary>How many distinct client models a server keeps negotiated (an app build is one; tests make many).</summary>
    private const int MaxKnownModels = 64;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, G9CNegotiatedModel> _models = new(StringComparer.Ordinal);

    // ================================================================ PlanPull / Pull

    public async Task<G9DtPullPlan> PlanPullAsync(G9CSyncCaller caller, G9DtPullRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(request);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        using var slot = await AdmitAsync(_planSlots, "plan", cancellationToken).ConfigureAwait(false);
        using var activity = G9CSyncServerTelemetry.ActivitySource.StartActivity("G9Sync.PlanPull");
        activity?.SetTag("g9sync.client_id", request.ClientId.ToString());
        var auth = await _authProvider.ResolveAsync(caller, cancellationToken).ConfigureAwait(false);

        var plan = new G9DtPullPlan();
        var shapes = ResolveShapes(request.Tables, writableOnly: false);
        var snapshot = await _store.GetCurrentSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var payload = new G9DtPullTokenPayload
        {
            ClientId = request.ClientId, UserId = auth.UserId, Epoch = _store.Epoch, NewSnapshot = snapshot,
            FrameVersion = G9SyncProtocol.NegotiateFrameVersion(request.FrameVersion)
        };
        var resolvedList = new List<G9CResolvedSubscription>();

        // A part the snapshot-file planner already estimated keeps its estimate here (null = estimate below), aligned with payload.Parts.
        var estimated = new List<G9DtPlannedPart?>();

        // Every cursor checked in one store call (TR-0069), then the plan is built in the request's order as before.
        var decided = await ResolveAndCheckAsync(request.Subscriptions, auth, cancellationToken).ConfigureAwait(false);
        for (var referenceIndex = 0; referenceIndex < request.Subscriptions.Count; referenceIndex++)
        {
            var reference = request.Subscriptions[referenceIndex];
            var (resolved, failure, check) = decided[referenceIndex];
            if (resolved is null)
            {
                plan.Skipped.Add(failure!);
                continue;
            }

            string? previous = null;
            if (!string.IsNullOrEmpty(reference.Cursor))
            {
                if (check is not null)
                {
                    plan.Skipped.Add(State(resolved, check.Value.Action, check.Value.Message));
                    continue;
                }

                if (HashesDiffer(reference, resolved))
                {
                    plan.Skipped.Add(State(resolved, G9ESubscriptionAction.Reconcile, "Definition or authorisation changed; reconcile first."));
                    continue;
                }

                G9CSyncCursor.TryParse(reference.Cursor, out _, out previous);
            }

            var subscriptionIndex = payload.Subscriptions.Count;
            payload.Subscriptions.Add(new G9DtTokenSubscription
            {
                Name = resolved.Definition.Name,
                Parameters = new Dictionary<string, string>(resolved.Parameters.Values, StringComparer.Ordinal),
                AuthHash = resolved.AuthHash
            });
            resolvedList.Add(resolved);

            if (previous is null
                && await TryPlanSnapshotFileAsync(request, resolved, subscriptionIndex, shapes, payload, estimated, cancellationToken).ConfigureAwait(false))
            {
                plan.Cursors.Add(new G9DtSubscriptionCursor
                {
                    Key = resolved.Key,
                    Cursor = G9CSyncCursor.Format(_store.Epoch, snapshot),
                    DefinitionHash = resolved.Definition.DefinitionHash,
                    AuthHash = resolved.AuthHash
                });
                continue;
            }

            foreach (var include in resolved.Definition.Tables)
            {
                // An upload-only table's rows belong to the devices that write them: the server never sends them back.
                if (include.Table.Direction == G9ESyncDirection.UploadOnly) continue;
                if (!shapes.TryGetValue(_store.GetTableId(include.Table), out var shape)) continue;
                payload.Parts.Add(new G9DtTokenPart
                {
                    Subscription = subscriptionIndex,
                    Table = include.Table.LogicalName,
                    Kind = previous is null ? G9EPullPartKind.Snapshot : G9EPullPartKind.Delta,
                    PreviousSnapshot = previous,
                    Columns = shape.Columns.Select(c => c.Name).ToList()
                });
                estimated.Add(null);
            }

            plan.Cursors.Add(new G9DtSubscriptionCursor
            {
                Key = resolved.Key,
                Cursor = G9CSyncCursor.Format(_store.Epoch, snapshot),
                DefinitionHash = resolved.Definition.DefinitionHash,
                AuthHash = resolved.AuthHash
            });
        }

        foreach (var backfill in request.Backfills)
        {
            var table = _store.FindTable(backfill.TableId);
            if (table is null) continue;
            var columns = backfill.Columns.Select(table.FindColumn).OfType<G9CSyncServerColumn>().DistinctBy(c => c.Name).ToList();
            if (columns.Count == 0) continue;
            for (var i = 0; i < resolvedList.Count; i++)
            {
                if (resolvedList[i].Definition.FindTable(table) is null) continue;
                payload.Parts.Add(new G9DtTokenPart
                {
                    Subscription = i, Table = table.LogicalName, Kind = G9EPullPartKind.Backfill, Columns = columns.Select(c => c.Name).ToList()
                });
                estimated.Add(null);
            }
        }

        await DropQuietDeltasAsync(payload, estimated, snapshot, cancellationToken).ConfigureAwait(false);

        await EstimatePartsAsync(payload, estimated, resolvedList, cancellationToken).ConfigureAwait(false);
        foreach (var planned in estimated)
        {
            plan.Parts.Add(planned!);
            plan.TotalRows += planned!.Rows;
            plan.EstimatedBytes += planned.EstimatedBytes;
        }

        plan.Token = _tokens.Create(payload);
        G9CSyncServerTelemetry.PullPlans.Add(1);
        G9CSyncServerTelemetry.PlannedRows.Add(plan.TotalRows);
        activity?.SetTag("g9sync.rows", plan.TotalRows);
        LogPlanned(_logger, request.ClientId, plan.Parts.Count, plan.TotalRows, plan.Skipped.Count);
        return plan;
    }

    public async IAsyncEnumerable<G9DtSyncChunk> PullAsync(G9CSyncCaller caller, string token, G9DtPullContinuation? continuation,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(caller);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var payload = _tokens.Read(token);
        if (payload.Epoch != _store.Epoch) throw new G9CSyncException(G9SyncErrorCodes.ResyncEpoch, "The server epoch changed since the pull was planned.");
        // A first pull that only names its message size starts at the beginning like one without a continuation.
        if (continuation is null or { PartIndex: 0, AfterKey: null, NextSequence: 0 } && await _store.IsSnapshotAheadAsync(payload.NewSnapshot, cancellationToken).ConfigureAwait(false))
        {
            // Checked once per pull, not per resumed page: the database cannot go back in time between two pages of one stream
            // without also losing the connection, and the resumed call re-reads the token anyway.
            throw new G9CSyncException(G9SyncErrorCodes.ResyncEpoch, "The pull was planned against a newer state of the database (restore or failover).");
        }

        var auth = await _authProvider.ResolveAsync(caller, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(payload.UserId, auth.UserId, StringComparison.Ordinal))
        {
            throw new G9CSyncException(G9SyncErrorCodes.TokenInvalid, "The pull token was issued to a different user.");
        }

        var resolved = new List<G9CResolvedSubscription>(payload.Subscriptions.Count);
        foreach (var subscription in payload.Subscriptions)
        {
            var reference = new G9DtSubscriptionRef { Name = subscription.Name, Parameters = subscription.Parameters };
            if (!G9CSubscriptionResolver.TryResolve(_model, reference, auth, out var item, out var failure))
            {
                throw new G9CSyncException(G9CSubscriptionResolver.FailureCode(failure), failure.Message ?? "Subscription is no longer valid.");
            }

            if (!string.Equals(item.AuthHash, subscription.AuthHash, StringComparison.Ordinal))
            {
                throw new G9CSyncException(G9SyncErrorCodes.ResyncAuthChanged, $"Authorisation for '{item.Key}' changed since the pull was planned.");
            }

            resolved.Add(item);
        }

        // Held for the whole stream: a slot is a database connection and a page of rows in memory (ADR-0062). Taken after the token
        // and the caller were checked, so a request that was never going to be served does not occupy one.
        using var slot = await AdmitAsync(_pullSlots, "pull", cancellationToken).ConfigureAwait(false);

        var sequence = continuation?.NextSequence ?? 0;
        var after = continuation?.AfterKey;
        for (var index = Math.Max(0, continuation?.PartIndex ?? 0); index < payload.Parts.Count; index++)
        {
            var part = payload.Parts[index];
            if (part.Kind == G9EPullPartKind.SnapshotFile)
            {
                var resume = after;
                after = null;
                await foreach (var chunk in StreamSnapshotFileAsync(part, index, resolved[part.Subscription], payload, resume, sequence,
                                   continuation?.FileMessageBytes ?? 0, continuation?.FileHeld, cancellationToken).ConfigureAwait(false))
                {
                    sequence = chunk.Sequence + 1;
                    yield return chunk;
                }

                continue;
            }

            var partRequest = BuildPartRequest(part, payload, resolved[part.Subscription], after);
            after = null;
            await foreach (var page in _store.ReadPartAsync(partRequest, cancellationToken).ConfigureAwait(false))
            {
                G9CSyncServerTelemetry.PulledRows.Add(page.RowCount);
                yield return new G9DtSyncChunk
                {
                    Sequence = sequence,
                    Payload = page.Frame,
                    RowCount = page.RowCount,
                    SubscriptionKey = resolved[part.Subscription].Key,
                    Continuation = new G9DtPullContinuation
                    {
                        PartIndex = page.IsLast ? index + 1 : index,
                        AfterKey = page.IsLast ? null : page.LastKey,
                        NextSequence = sequence + 1
                    }
                };
                sequence++;
            }
        }

        yield return new G9DtSyncChunk
        {
            Sequence = sequence,
            IsFinal = true,
            Continuation = new G9DtPullContinuation { PartIndex = payload.Parts.Count, NextSequence = sequence + 1 }
        };
    }

    // ================================================================ Push

    public async Task<G9DtPushResult> PushAsync(G9CSyncCaller caller, G9DtPushRequest request, IAsyncEnumerable<G9DtSyncChunk> chunks,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(chunks);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        using var activity = G9CSyncServerTelemetry.ActivitySource.StartActivity("G9Sync.Push");
        activity?.SetTag("g9sync.client_id", request.ClientId.ToString());
        activity?.SetTag("g9sync.batch_id", request.BatchId);
        var stopwatch = Stopwatch.StartNew();

        // Who is calling, and whether there is room, BEFORE a byte of the upload is held (ADR-0062). This used to drain the whole
        // stream first - up to MaxPushBytes, 128 MiB, per caller - and only then ask who the caller was: memory committed to a
        // request the server might refuse, with nothing limiting how many did it at once.
        if (request.ClientId == Guid.Empty) throw new G9CSyncException(G9SyncErrorCodes.InvalidParameters, "A push requires a client id.");
        var auth = await _authProvider.ResolveAsync(caller, cancellationToken).ConfigureAwait(false);
        var authMs = stopwatch.ElapsedMilliseconds;
        using var slot = await AdmitAsync(_pushSlots, "push", cancellationToken).ConfigureAwait(false);
        var slotMs = stopwatch.ElapsedMilliseconds - authMs;

        var frames = new List<byte[]>();
        long bytes = 0;
        await foreach (var chunk in chunks.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (chunk.Payload is not { Length: > 0 } frame) continue;
            bytes += frame.Length;
            if (bytes > _options.MaxPushBytes)
            {
                throw new G9CSyncException(G9SyncErrorCodes.RejectTooMany, $"The push exceeds {_options.MaxPushBytes} bytes; send smaller batches.");
            }

            frames.Add(frame);
        }

        var receiveMs = stopwatch.ElapsedMilliseconds - authMs - slotMs;

        var subscriptions = new List<G9CResolvedSubscription>();
        foreach (var reference in request.Subscriptions)
        {
            if (G9CSubscriptionResolver.TryResolve(_model, reference, auth, out var resolved, out _)) subscriptions.Add(resolved);
        }

        var shapes = ResolveShapes(request.Tables, writableOnly: true);

        await using var scope = _scopeFactory.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var pipeline = new G9CSyncPipeline
        {
            Validators = services.GetServices<IG9UploadValidator>().ToArray(),
            Transformers = services.GetServices<IG9UploadTransformer>().ToArray(),
            DeleteHandlers = services.GetServices<IG9DeleteHandler>().ToArray(),
            ConflictResolvers = services.GetServices<IG9ConflictResolver>().ToArray(),
            PostCommitHandlers = services.GetServices<IG9PostCommitHandler>().ToArray(),
            EffectHandlers = services.GetServices<IG9EffectHandler>().ToArray(),
            RowWriters = services.GetServices<IG9RowWriter>().ToArray(),
            CommandHandlers = services.GetServices<IG9CommandHandler>().ToArray()
        };

        var applyStarted = stopwatch.ElapsedMilliseconds;
        var result = await _store.ApplyPushAsync(new G9CStorePushRequest
        {
            ClientId = request.ClientId,
            BatchId = request.BatchId,
            Caller = caller,
            Auth = auth,
            Frames = frames,
            Tables = shapes,
            Commands = request.Commands.OrderBy(c => c.Sequence).ToList(),
            HeldTables = request.HeldTables.Count == 0 ? new Dictionary<int, G9CPushTableShape>() : ResolveShapes(request.HeldTables, writableOnly: false),
            Subscriptions = subscriptions,
            Pipeline = pipeline,
            Services = services,
            MaxRejections = _options.MaxRejectionsPerPush,
            MaxRows = _options.MaxPushRows,
            MaxDecodedFrameBytes = _options.MaxDecodedFrameBytes,
            MaxDecodedPushBytes = _options.MaxDecodedPushBytes,
            FrameVersion = G9SyncProtocol.NegotiateFrameVersion(request.FrameVersion)
        }, cancellationToken).ConfigureAwait(false);
        var applyMs = stopwatch.ElapsedMilliseconds - applyStarted;

        if (!result.AlreadyApplied && result.Error is null && pipeline.PostCommitHandlers.Count > 0)
        {
            await RunPostCommitHandlersAsync(caller, auth, request, result, pipeline, services).ConfigureAwait(false);
        }

        // The effects are already durable; this only saves them waiting for the next poll (ADR-0052).
        if (!result.AlreadyApplied && result.Error is null && pipeline.EffectHandlers.Count > 0 && result.Accepted.Count > 0)
        {
            services.GetService<G9CSyncEffectDispatcher>()?.Nudge();
        }

        var accepted = result.Accepted.Sum(a => a.Keys.Count);
        RecordPush(result, accepted, stopwatch.Elapsed.TotalMilliseconds, activity);
        var elapsedMs = stopwatch.ElapsedMilliseconds;
        LogPushed(_logger, request.ClientId, request.BatchId, bytes, accepted, result.Rejections.Count,
            result.Conflicts.Count, result.AlreadyApplied, result.Error?.Code ?? "none", elapsedMs, authMs, slotMs, receiveMs, applyMs,
            elapsedMs - applyStarted - applyMs);
        return result;
    }

    private static void RecordPush(G9DtPushResult result, int accepted, double elapsedMs, Activity? activity)
    {
        G9CSyncServerTelemetry.Pushes.Add(1, new KeyValuePair<string, object?>("already_applied", result.AlreadyApplied));
        if (accepted > 0) G9CSyncServerTelemetry.PushRows.Add(accepted, new KeyValuePair<string, object?>("result", "accepted"));
        if (result.Rejections.Count > 0) G9CSyncServerTelemetry.PushRows.Add(result.Rejections.Count, new KeyValuePair<string, object?>("result", "rejected"));
        if (result.Conflicts.Count > 0) G9CSyncServerTelemetry.PushRows.Add(result.Conflicts.Count, new KeyValuePair<string, object?>("result", "conflict"));
        G9CSyncServerTelemetry.PushDuration.Record(elapsedMs);
        if (activity is null) return;
        activity.SetTag("g9sync.accepted", accepted);
        activity.SetTag("g9sync.rejected", result.Rejections.Count);
        activity.SetTag("g9sync.conflicts", result.Conflicts.Count);
        activity.SetTag("g9sync.already_applied", result.AlreadyApplied);
    }

    // ================================================================ Reconcile / FetchRows

    /// <summary>
    ///     Reconciliation (D-07). While a query runs the stream carries a heartbeat chunk (no payload) every
    ///     <see cref="G9CSyncServerOptions.StreamHeartbeatInterval" />, so a client's idle watchdog fires only on a dead server (ADR-0083).
    /// </summary>
    public IAsyncEnumerable<G9DtSyncChunk> ReconcileAsync(G9CSyncCaller caller, G9DtReconcileRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(request);
        return G9CStreamHeartbeats.With(ct => ReconcileCoreAsync(caller, request, ct), _options.StreamHeartbeatInterval, cancellationToken);
    }

    private async IAsyncEnumerable<G9DtSyncChunk> ReconcileCoreAsync(G9CSyncCaller caller, G9DtReconcileRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var arrived = Stopwatch.GetTimestamp();
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var auth = await _authProvider.ResolveAsync(caller, cancellationToken).ConfigureAwait(false);
        if (!G9CSubscriptionResolver.TryResolve(_model, request.Subscription, auth, out var resolved, out var failure))
        {
            throw new G9CSyncException(G9CSubscriptionResolver.FailureCode(failure), failure.Message ?? "Invalid subscription.");
        }

        using var slot = await AdmitAsync(_pullSlots, "reconcile", cancellationToken).ConfigureAwait(false);
        var started = Stopwatch.GetTimestamp();
        // Before the store starts: initialisation, the caller's authorisation, the subscription and the wait for a pull slot.
        var startMs = (long)Stopwatch.GetElapsedTime(arrived, started).TotalMilliseconds;
        var tables = new List<G9CStoreReconcileTable>();
        foreach (var digest in request.Tables)
        {
            var table = _store.FindTable(digest.TableId);
            var include = table is null ? null : resolved.Definition.FindTable(table);
            if (table is null || include is null || table.Direction == G9ESyncDirection.UploadOnly) continue;
            if (digest.Digests is not { Length: G9CSyncDigest.BucketCount } || digest.Counts is not { Length: G9CSyncDigest.BucketCount })
            {
                throw new G9CSyncException(G9SyncErrorCodes.InvalidParameters, $"Digest for table {digest.TableId} must have {G9CSyncDigest.BucketCount} buckets.");
            }

            var computed = digest.ComputedColumns.Select(table.FindColumn).OfType<G9CSyncServerColumn>().Where(c => c.IsComputed).ToArray();
            tables.Add(new G9CStoreReconcileTable(table, include, digest, computed));
        }

        // A cursor the server cannot continue (another epoch, unreadable, beyond the tombstone horizon) waives the share rule (ADR-0083).
        var resync = request.HandOver && await CursorNeedsResyncAsync(request.Subscription.Cursor, resolved, cancellationToken).ConfigureAwait(false);
        List<G9DtTableDifference> differences = [];
        Func<IReadOnlyList<G9CStoreTableDigest>, bool>? handOver = request.HandOver
            ? server =>
            {
                var decision = G9CReconcileEstimate.Decide(tables.Select(t => t.Digest).ToList(), server, resync, _options);
                differences = decision.Differences;
                if (decision.HandOver) LogHandedOver(_logger, resolved.Key, decision.Differing, decision.Rows, decision.Differences.Count, resync);
                return decision.HandOver;
            }
            : null;

        var sequence = 0;
        var mismatchedBuckets = 0;
        long digestMs = 0, listingMs = 0;
        var cachedTables = 0;
        await foreach (var item in _store.ReconcileAsync(new G9CStoreReconcileRequest
                           {
                               Subscription = resolved, Tables = tables, PageRows = Math.Max(_options.PageRows, 5000),
                               FrameVersion = G9SyncProtocol.NegotiateFrameVersion(request.FrameVersion), HandOver = handOver
                           }, cancellationToken).ConfigureAwait(false))
        {
            if (!item.IsFinal)
            {
                yield return new G9DtSyncChunk { Sequence = sequence++, Payload = item.Frame, RowCount = item.RowCount, SubscriptionKey = resolved.Key };
                continue;
            }

            mismatchedBuckets = item.Mismatched.Sum(m => m.Buckets.Count);
            digestMs = item.DigestMilliseconds;
            cachedTables = item.CachedTables;
            // After the digests: the key listing and its stream (including the time the device took to read the pages).
            listingMs = Math.Max(0, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds - digestMs);
            G9CSyncServerTelemetry.Reconciles.Add(1);
            G9CSyncServerTelemetry.MismatchedBuckets.Add(mismatchedBuckets);
            // Before the final chunk: a reader that stops at it never resumes this method (1.5.40 - the line was lost in-process).
            LogReconciled(_logger, resolved.Key, tables.Count, mismatchedBuckets, startMs, digestMs, item.CachedTables, listingMs,
                string.IsNullOrEmpty(item.DigestSources) ? "not reported" : item.DigestSources);
            yield return new G9DtSyncChunk
            {
                Sequence = sequence++,
                IsFinal = true,
                SubscriptionKey = resolved.Key,
                ReconcileSummary = new G9DtReconcileSummary
                {
                    Cursor = G9CSyncCursor.Format(_store.Epoch, item.Snapshot ?? throw new InvalidOperationException("Store returned no snapshot.")),
                    DefinitionHash = resolved.Definition.DefinitionHash,
                    AuthHash = resolved.AuthHash,
                    Mismatched = item.Mismatched.ToList(),
                    HandOver = item.HandedOver,
                    Differences = differences,
                    StartMs = startMs,
                    DigestMs = digestMs,
                    ListingMs = listingMs,
                    CachedTables = cachedTables
                }
            };
        }
    }

    /// <summary>Whether a device's cursor is one the server would answer <see cref="G9ESubscriptionAction.ResyncRequired" /> for.</summary>
    private async Task<bool> CursorNeedsResyncAsync(string? cursor, G9CResolvedSubscription resolved, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(cursor)) return false;
        if (!G9CSyncCursor.TryParse(cursor, out var epoch, out var snapshot) || epoch != _store.Epoch) return true;
        var verdicts = await _store.CheckCursorsAsync([new G9CStoreCursorCheck(snapshot, resolved.Definition.Tables.Select(t => t.Table).ToArray())],
            cancellationToken).ConfigureAwait(false);
        return verdicts.Count > 0 && verdicts[0] is G9EStoreCursorVerdict.Ahead or G9EStoreCursorVerdict.BeyondHorizon;
    }

    /// <summary>
    ///     Rows by key for a reconciliation's repair. Each page leaves as soon as it is read, and a heartbeat chunk keeps the stream alive
    ///     while a query runs (ADR-0083).
    /// </summary>
    public IAsyncEnumerable<G9DtSyncChunk> FetchRowsAsync(G9CSyncCaller caller, G9DtFetchRowsRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(request);
        return G9CStreamHeartbeats.With(ct => FetchRowsCoreAsync(caller, request, ct), _options.StreamHeartbeatInterval, cancellationToken);
    }

    private async IAsyncEnumerable<G9DtSyncChunk> FetchRowsCoreAsync(G9CSyncCaller caller, G9DtFetchRowsRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var arrived = Stopwatch.GetTimestamp();
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var auth = await _authProvider.ResolveAsync(caller, cancellationToken).ConfigureAwait(false);
        if (!G9CSubscriptionResolver.TryResolve(_model, request.Subscription, auth, out var resolved, out var failure))
        {
            throw new G9CSyncException(G9CSubscriptionResolver.FailureCode(failure), failure.Message ?? "Invalid subscription.");
        }

        var table = _store.FindTable(request.TableId)
                    ?? throw new G9CSyncException(G9SyncErrorCodes.UnknownTable, $"Unknown table id {request.TableId}.");
        var include = resolved.Definition.FindTable(table)
                      ?? throw new G9CSyncException(G9SyncErrorCodes.InvalidParameters, $"'{table.LogicalName}' is not part of '{resolved.Definition.Name}'.");
        if (table.Direction == G9ESyncDirection.UploadOnly)
        {
            throw new G9CSyncException(G9SyncErrorCodes.RejectDirection, $"'{table.LogicalName}' is upload-only: its rows are never sent to devices.");
        }
        if (request.Keys.Count > _options.MaxFetchKeys)
        {
            throw new G9CSyncException(G9SyncErrorCodes.InvalidParameters, $"At most {_options.MaxFetchKeys} keys per fetch.");
        }

        using var slot = await AdmitAsync(_pullSlots, "fetch", cancellationToken).ConfigureAwait(false);
        var keys = new List<string>(request.Keys.Count);
        foreach (var key in request.Keys)
        {
            if (G9CSyncKey.TryNormalize(table.KeyType, key, out var canonical)) keys.Add(canonical);
        }

        var columns = request.Columns.Select(table.FindColumn).OfType<G9CSyncServerColumn>().DistinctBy(c => c.Name).ToArray();
        var sequence = 0;
        if (keys.Count > 0)
        {
            await foreach (var page in _store.FetchRowsAsync(new G9CStoreFetchRequest
                               {
                                   Table = table, Include = include, Columns = columns, Subscription = resolved, Keys = keys, PageRows = _options.PageRows, MaxPageBytes = _options.MaxPageBytes,
                                   FrameVersion = G9SyncProtocol.NegotiateFrameVersion(request.FrameVersion)
                               }, cancellationToken).ConfigureAwait(false))
            {
                yield return new G9DtSyncChunk { Sequence = sequence++, Payload = page.Frame, RowCount = page.RowCount, SubscriptionKey = resolved.Key };
            }
        }

        yield return new G9DtSyncChunk { Sequence = sequence, IsFinal = true, SubscriptionKey = resolved.Key };
    }

    // ================================================================ snapshot files (ADR-0072)

    /// <summary>
    ///     Plans a subscription's first download as a snapshot file when the device offered one, the subscription allows it and the snapshot
    ///     is large enough - reusing a file already built for the same identity when the rows changed since are few, and otherwise asking
    ///     for one at this plan's snapshot. Adds the token parts (file + the deltas that bring a reused file up to date) with their estimates
    ///     and returns true; or, when a file is not worth it after all, adds the ordinary snapshot parts it already estimated and returns
    ///     true too. False = nothing was added; plan the subscription as rows.
    /// </summary>
    private async Task<bool> TryPlanSnapshotFileAsync(G9DtPullRequest request, G9CResolvedSubscription resolved, int subscriptionIndex,
        Dictionary<int, G9CPushTableShape> shapes, G9DtPullTokenPayload payload, List<G9DtPlannedPart?> estimated, CancellationToken cancellationToken)
    {
        if (_files is null || request.SnapshotFiles is not { } offer || offer.FormatVersion < 1) return false;
        if (resolved.Definition.Ephemeral || resolved.Definition.SnapshotFilePolicy == G9ESnapshotFilePolicy.Never) return false;
        var maxFiles = offer.MaxFiles > 0 ? offer.MaxFiles : 8;
        if (payload.Parts.Count(p => p.Kind == G9EPullPartKind.SnapshotFile) >= maxFiles) return false;

        var tables = new List<(G9CSyncSubscriptionTable Include, int TableId, G9CPushTableShape Columns, G9DtSnapshotFileTable Shape)>();
        foreach (var include in resolved.Definition.Tables)
        {
            if (include.Table.Direction == G9ESyncDirection.UploadOnly) continue;
            var tableId = _store.GetTableId(include.Table);
            if (!shapes.TryGetValue(tableId, out var columns)) continue;

            // A table the device cannot describe cannot go in a file it will read: rows, for the whole subscription.
            var shape = offer.Tables.FirstOrDefault(t => t.TableId == tableId);
            if (shape is null) return false;
            tables.Add((include, tableId, columns, shape));
        }

        if (tables.Count == 0) return false;
        var policy = _files.Policy;
        var minRows = Math.Max(policy.MinRows, offer.MinRows);
        var identity = SnapshotFileIdentity(resolved, offer.Storage, tables.Select(t => (t.Include.Table.LogicalName, t.Columns, t.Shape)));

        // A file already built (or being built) for exactly these rows, at a snapshot the deltas can still reach.
        var candidate = _files.FindLatest(identity);
        if (candidate is not null && candidate.Epoch == _store.Epoch && DateTime.UtcNow - candidate.SnapshotUtc <= policy.MaxAge
            && (offer.MaxBytes <= 0 || candidate.RawBytes <= offer.MaxBytes)
            && !await _store.IsSnapshotAheadAsync(candidate.Snapshot, cancellationToken).ConfigureAwait(false)
            && !await _store.IsBeyondTombstoneHorizonAsync(candidate.Snapshot, tables.Select(t => t.Include.Table).ToArray(), cancellationToken).ConfigureAwait(false))
        {
            var deltas = new List<(G9DtTokenPart Part, G9DtPlannedPart Planned)>();
            long deltaRows = 0;
            foreach (var table in tables)
            {
                var part = new G9DtTokenPart
                {
                    Subscription = subscriptionIndex, Table = table.Include.Table.LogicalName, Kind = G9EPullPartKind.Delta,
                    PreviousSnapshot = candidate.Snapshot, Columns = table.Columns.Columns.Select(c => c.Name).ToList()
                };
                var estimate = await _store.EstimatePartAsync(BuildPartRequest(part, payload, resolved, afterKey: null), cancellationToken).ConfigureAwait(false);
                part.Keys = estimate.DeltaKeys?.ToList();
                deltas.Add((part, new G9DtPlannedPart
                {
                    SubscriptionKey = resolved.Key, TableId = table.TableId, Kind = G9EPullPartKind.Delta, Rows = estimate.Rows, EstimatedBytes = estimate.EstimatedBytes
                }));
                deltaRows += estimate.Rows;
            }

            if (!candidate.Ready || deltaRows <= policy.MaxDeltaRatio * Math.Max(candidate.Rows, minRows))
            {
                AddFilePart(candidate.FileId, candidate.Snapshot, candidate.SnapshotUtc, candidate.Ready ? candidate.RowsByTable : null,
                    candidate.Ready ? candidate.CompressedBytes : 0, null);
                foreach (var (part, planned) in deltas)
                {
                    payload.Parts.Add(part);
                    estimated.Add(planned);
                }

                G9CSyncServerTelemetry.SnapshotFilesPlanned.Add(1, new KeyValuePair<string, object?>("source", candidate.Ready ? "reused" : "building"));
                LogSnapshotFileReused(_logger, resolved.Key, candidate.FileId, deltaRows);
                return true;
            }
        }

        // No usable file: what would the snapshot be as rows?
        var snapshotParts = new List<(G9DtTokenPart Part, G9DtPlannedPart Planned)>();
        long rows = 0;
        foreach (var table in tables)
        {
            var part = new G9DtTokenPart
            {
                Subscription = subscriptionIndex, Table = table.Include.Table.LogicalName, Kind = G9EPullPartKind.Snapshot,
                Columns = table.Columns.Columns.Select(c => c.Name).ToList()
            };
            var estimate = await _store.EstimatePartAsync(BuildPartRequest(part, payload, resolved, afterKey: null), cancellationToken).ConfigureAwait(false);
            snapshotParts.Add((part, new G9DtPlannedPart
            {
                SubscriptionKey = resolved.Key, TableId = table.TableId, Kind = G9EPullPartKind.Snapshot, Rows = estimate.Rows, EstimatedBytes = estimate.EstimatedBytes
            }));
            rows += estimate.Rows;
        }

        var snapshotUtc = DateTime.UtcNow;
        var fileId = SnapshotFileId(identity, payload.NewSnapshot);
        if (rows >= minRows && _files.Prepare(BuildSnapshotFile(fileId, identity, payload.NewSnapshot, snapshotUtc, offer.Storage, resolved,
                tables.Select(t => new G9DtTokenFileTable
                {
                    Table = t.Include.Table.LogicalName, Columns = t.Columns.Columns.Select(c => c.Name).ToList(), Shape = t.Shape
                }).ToList(), payload.FrameVersion)))
        {
            AddFilePart(fileId, payload.NewSnapshot, snapshotUtc, snapshotParts.ToDictionary(p => p.Planned.TableId, p => p.Planned.Rows),
                snapshotParts.Sum(p => p.Planned.EstimatedBytes), snapshotParts);
            G9CSyncServerTelemetry.SnapshotFilesPlanned.Add(1, new KeyValuePair<string, object?>("source", "built"));
            LogSnapshotFilePlanned(_logger, resolved.Key, fileId, rows);
            return true;
        }

        // Rows after all - with the estimates just made, so nothing is estimated twice.
        foreach (var (part, planned) in snapshotParts)
        {
            payload.Parts.Add(part);
            estimated.Add(planned);
        }

        return true;

        void AddFilePart(string id, string fileSnapshot, DateTime fileSnapshotUtc, IReadOnlyDictionary<int, long>? rowsByTable, long bytes,
            List<(G9DtTokenPart Part, G9DtPlannedPart Planned)>? estimates)
        {
            var fileTables = tables.Select(t => new G9DtTokenFileTable
            {
                Table = t.Include.Table.LogicalName, Columns = t.Columns.Columns.Select(c => c.Name).ToList(), Shape = t.Shape
            }).ToList();
            payload.Parts.Add(new G9DtTokenPart
            {
                Subscription = subscriptionIndex,
                Kind = G9EPullPartKind.SnapshotFile,
                File = new G9DtTokenFile
                {
                    FileId = id, Identity = identity, Snapshot = fileSnapshot, SnapshotUtc = fileSnapshotUtc, Storage = offer.Storage, Tables = fileTables
                }
            });

            // A file still being built has no exact counts yet: its upper bound is the snapshot estimate, made now if it was not.
            var plannedTables = tables.Select(t => new G9DtPlannedFileTable
            {
                TableId = t.TableId,
                Rows = rowsByTable?.GetValueOrDefault(t.TableId) ?? estimates?.FirstOrDefault(e => e.Planned.TableId == t.TableId).Planned?.Rows ?? 0
            }).ToList();
            estimated.Add(new G9DtPlannedPart
            {
                SubscriptionKey = resolved.Key,
                TableId = 0,
                Kind = G9EPullPartKind.SnapshotFile,
                Rows = plannedTables.Sum(t => t.Rows),
                EstimatedBytes = bytes,
                File = new G9DtPlannedFile { FileId = id, SnapshotUtc = fileSnapshotUtc, Tables = plannedTables }
            });
        }
    }

    /// <summary>The bytes of <paramref name="segment" /> the device says it holds; 0 when it names another file or segment, or nothing would be left to send.</summary>
    private static int HeldBytes(string? held, G9CSnapshotFileSegment segment)
    {
        var parts = held?.Split(':');
        return parts is { Length: 3 }
               && string.Equals(parts[0], segment.Manifest.Sha256, StringComparison.Ordinal)
               && int.TryParse(parts[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var index) && index == segment.Segment.Index
               && int.TryParse(parts[2], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var bytes) && bytes < segment.Compressed.Length
            ? bytes
            : 0;
    }

    /// <summary>The smallest message a device may ask a snapshot file in: below it the envelope would be most of the traffic.</summary>
    private const int MinFileMessageBytes = 4096;

    /// <summary>Streams a file part's segments as chunks; the continuation of each names the file's hash and the next segment.</summary>
    private async IAsyncEnumerable<G9DtSyncChunk> StreamSnapshotFileAsync(G9DtTokenPart part, int partIndex, G9CResolvedSubscription subscription,
        G9DtPullTokenPayload payload, string? resume, int sequence, int messageBytes, string? held, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (_files is null)
        {
            throw new G9CSyncException(G9SyncErrorCodes.SnapshotFileUnavailable,
                "This server instance has no snapshot files (UseSnapshotFiles) and cannot serve a pull planned with one.") { Retryable = false };
        }

        var file = part.File ?? throw new G9CSyncException(G9SyncErrorCodes.TokenInvalid, "A snapshot-file part without its file.");
        var build = BuildSnapshotFile(file.FileId, file.Identity, file.Snapshot, file.SnapshotUtc, file.Storage, subscription, file.Tables, payload.FrameVersion);
        ParseFileResume(resume, out var fromSegment, out var expectedSha);

        var first = true;
        await foreach (var segment in _files.ReadAsync(build, fromSegment, expectedSha, cancellationToken).ConfigureAwait(false))
        {
            var last = segment.Segment.Index == segment.Manifest.Segments - 1;
            var info = new G9DtFileSegment
            {
                FileId = segment.Segment.FileId, Index = segment.Segment.Index, Offset = segment.Segment.Offset, Length = segment.Segment.Length,
                Sha256 = segment.Segment.Sha256, Manifest = first ? segment.Manifest : null
            };

            // What the device holds of the first segment is not sent again (ADR-0112) - when it is a piece of exactly this file.
            var body = segment.Compressed.AsMemory(first ? HeldBytes(held, segment) : 0);
            info.At = segment.Compressed.Length - body.Length;
            first = false;
            G9CSyncServerTelemetry.SnapshotFileBytes.Add(body.Length);
            G9CSyncServerTelemetry.PulledRows.Add(segment.Rows);

            // The device asked for smaller messages (ADR-0111): all parts but the last go here, the last is the chunk below with the rows and
            // the resume point. The file, its segments and its manifest are the same for every device.
            var payloadOfLast = info.At == 0 ? segment.Compressed : body.ToArray();
            if (messageBytes > 0 && body.Length > Math.Max(MinFileMessageBytes, messageBytes))
            {
                var size = Math.Max(MinFileMessageBytes, messageBytes);
                var parts = (body.Length + size - 1) / size;
                for (var i = 0; i < parts - 1; i++)
                {
                    yield return new G9DtSyncChunk
                    {
                        Sequence = sequence++,
                        Payload = body.Slice(i * size, size).ToArray(),
                        SubscriptionKey = subscription.Key,
                        File = new G9DtFileSegment
                        {
                            FileId = info.FileId, Index = info.Index, Offset = info.Offset, Length = info.Length, Sha256 = info.Sha256,
                            Manifest = i == 0 ? info.Manifest : null, Part = i, Parts = parts, At = info.At
                        }
                    };
                }

                payloadOfLast = body[((parts - 1) * size)..].ToArray();
                (info.Part, info.Parts, info.Manifest) = (parts - 1, parts, null);
            }

            yield return new G9DtSyncChunk
            {
                Sequence = sequence,
                Payload = payloadOfLast,
                RowCount = segment.Rows,
                SubscriptionKey = subscription.Key,
                File = info,
                Continuation = new G9DtPullContinuation
                {
                    PartIndex = last ? partIndex + 1 : partIndex,
                    AfterKey = last ? null : FileResumePrefix + segment.Manifest.Sha256 + ":" + (segment.Segment.Index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture),
                    NextSequence = sequence + 1
                }
            };
            sequence++;
        }
    }

    private const string FileResumePrefix = "seg:";

    private static void ParseFileResume(string? resume, out int fromSegment, out string? sha)
    {
        fromSegment = 0;
        sha = null;
        if (resume is null || !resume.StartsWith(FileResumePrefix, StringComparison.Ordinal)) return;
        var colon = resume.LastIndexOf(':');
        if (colon <= FileResumePrefix.Length
            || !int.TryParse(resume.AsSpan(colon + 1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var next))
        {
            return;
        }

        fromSegment = next;
        sha = resume[FileResumePrefix.Length..colon];
    }

    /// <summary>The build of a file: the device's shapes and storage, and each table's snapshot rows read at the file's snapshot.</summary>
    private G9CSnapshotFileBuild BuildSnapshotFile(string fileId, string identity, string snapshot, DateTime snapshotUtc, G9DtSnapshotFileStorage storage,
        G9CResolvedSubscription subscription, IReadOnlyList<G9DtTokenFileTable> tables, int frameVersion)
    {
        var sources = new List<G9CSnapshotFileTableSource>(tables.Count);
        foreach (var table in tables)
        {
            var model = _model.FindTable(table.Table) ?? throw new G9CSyncException(G9SyncErrorCodes.TokenInvalid, $"Unknown table '{table.Table}' in token.");
            var columns = table.Columns
                .Select(name => model.FindColumn(name) ?? throw new G9CSyncException(G9SyncErrorCodes.TokenInvalid, $"Unknown column '{name}' in token."))
                .ToArray();
            var part = new G9DtTokenPart { Table = table.Table, Kind = G9EPullPartKind.Snapshot, Columns = table.Columns };
            var reader = new G9DtPullTokenPayload { NewSnapshot = snapshot, FrameVersion = frameVersion };
            sources.Add(new G9CSnapshotFileTableSource
            {
                TableId = _store.GetTableId(model),
                ServerName = model.LogicalName,
                Shape = table.Shape,
                FrameColumns = columns.Select(c => new G9DtColumnModel { Name = c.Name, Type = c.Type, Nullable = c.Nullable }).ToList(),
                ReadAsync = ct => _store.ReadPartAsync(BuildPartRequest(part, reader, subscription, afterKey: null), ct)
            });
        }

        return new G9CSnapshotFileBuild
        {
            FileId = fileId, Identity = identity, Snapshot = snapshot, Epoch = _store.Epoch, SnapshotUtc = snapshotUtc, SubscriptionKey = subscription.Key,
            Storage = storage, Tables = sources
        };
    }

    /// <summary>
    ///     What a file holds, independent of when: the format, the server epoch, the subscription (key, definition, the caller's server
    ///     parameters), the device's storage forms and, per table, the columns sent and the device's shape. Two plans with the same identity
    ///     would build byte-identical files from the same rows, so they share one.
    /// </summary>
    private string SnapshotFileIdentity(G9CResolvedSubscription subscription, G9DtSnapshotFileStorage storage,
        IEnumerable<(string Table, G9CPushTableShape Columns, G9DtSnapshotFileTable Shape)> tables)
    {
        var text = new System.Text.StringBuilder("g9snap|").Append(G9SyncProtocol.SnapshotFileFormatVersion).Append('|').Append(_store.Epoch.ToString("N"))
            .Append('|').Append(subscription.Key).Append('|').Append(subscription.Definition.DefinitionHash).Append('|').Append(subscription.AuthHash)
            .Append("|s:").Append(storage.DateTimeAsTicks).Append(':').Append(storage.DateTimeFormat).Append(':').Append(storage.DecimalAsText);
        foreach (var (table, columns, shape) in tables)
        {
            text.Append("|t:").Append(table).Append(':');
            foreach (var column in columns.Columns) text.Append(column.Name).Append(',').Append((int)column.Type).Append(';');
            text.Append("|l:").Append(shape.LocalName).Append(':').Append(shape.KeyColumn).Append(':').Append((int)shape.KeyType).Append(':');
            foreach (var column in shape.Columns) text.Append(column.Name).Append(',').Append((int)column.Type).Append(',').Append(column.Nullable).Append(';');
            foreach (var index in shape.Indexes) text.Append("ix:").Append(index.Name).Append(',').Append(index.Unique).Append(',').AppendJoin(',', index.Columns).Append(';');
        }

        return G9CHash.Sha256Hex(text.ToString());
    }

    private static string SnapshotFileId(string identity, string snapshot) => G9CHash.Sha256Hex(identity + "|" + snapshot)[..32];

    // ================================================================ helpers

    private G9DtNegotiatedTable Negotiate(G9CSyncServerTable table, G9DtClientTableModel client)
    {
        var clientColumns = new Dictionary<string, G9DtColumnModel>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in client.Columns) clientColumns.TryAdd(column.Name, column);

        var negotiated = new G9DtNegotiatedTable
        {
            TableId = _store.GetTableId(table),
            Name = table.LogicalName,
            KeyColumn = table.KeyColumn,
            KeyType = table.KeyType,
            Direction = table.Direction,
            ConflictPolicy = table.ConflictPolicy
        };

        foreach (var column in table.Columns)
        {
            if (!clientColumns.Remove(column.Name, out var clientColumn)) continue;
            if (clientColumn.Type != column.Type)
            {
                // Its own list, and said in the server's log too (ADR-0061). Filed under MissingColumns this was indistinguishable from
                // "a newer client asked for a column this server does not have yet", nothing on either side read that list, and a
                // column declared Guid over a varchar simply stopped syncing in both directions - in production, for weeks.
                negotiated.TypeMismatchColumns.Add(new G9DtColumnTypeMismatch { Name = clientColumn.Name, ClientType = clientColumn.Type, ServerType = column.Type });
                LogColumnTypeMismatch(_logger, table.LogicalName, clientColumn.Name, clientColumn.Type, column.Type);
                continue;
            }

            negotiated.Columns.Add(new G9DtColumnModel { Name = column.Name, Type = column.Type, Nullable = column.Nullable });
            if (column.IsComputed) negotiated.ComputedColumns.Add(column.Name);
            if (column.IsReadOnly) negotiated.ReadOnlyColumns.Add(column.Name);
            else if (column.Merge is not null) negotiated.MergeColumns.Add(column.Name);
        }

        negotiated.MissingColumns.AddRange(clientColumns.Keys);
        return negotiated;
    }

    private G9DtSubscriptionDefinition ToDto(G9CSyncSubscriptionDefinition definition) => new()
    {
        Name = definition.Name,
        Parameters = definition.ClientParameters
            .Select(p => new G9DtParameterDefinition { Name = p.Name, Type = p.Type, Required = p.Required, IsList = p.IsList }).ToList(),
        DependsOn = definition.DependsOn.Select(d => new G9DtSubscriptionDependency { Name = d.Name, Required = d.Required }).ToList(),
        Tables = definition.Tables.Select(t => t.Table.LogicalName).ToList(),
        Ephemeral = definition.Ephemeral,
        TtlSeconds = (int)Math.Min(int.MaxValue, definition.Ttl.TotalSeconds),
        Heavy = definition.Heavy,
        MoveOutPolicy = definition.MoveOutPolicy,
        ReconcileIntervalMinutes = (int)Math.Min(int.MaxValue, definition.ReconcileInterval.TotalMinutes),
        DefinitionHash = definition.DefinitionHash
    };

    /// <summary>
    ///     Counts the parts not counted yet, several at a time while the server has room (<see cref="G9CSyncServerOptions.PlanParallelism" />),
    ///     and removes the deltas that turned out empty: the changes since the cursor are other subscriptions' rows. The cursor advances with
    ///     the plan, exactly as an empty part would have advanced it (ADR-0106).
    /// </summary>
    private async Task EstimatePartsAsync(G9DtPullTokenPayload payload, List<G9DtPlannedPart?> estimated, List<G9CResolvedSubscription> subscriptions,
        CancellationToken cancellationToken)
    {
        var pending = Enumerable.Range(0, payload.Parts.Count).Where(i => estimated[i] is null).ToList();
        var empty = new bool[payload.Parts.Count];
        var extra = 0;
        try
        {
            while (extra + 1 < Math.Min(_options.PlanParallelism, pending.Count))
            {
                if (_planSlots is not null && (_planSlots.CurrentCount <= _options.MaxConcurrentPlans / 2 || !_planSlots.Wait(0, CancellationToken.None))) break;
                extra++;
            }

            await Parallel.ForEachAsync(pending, new ParallelOptions { MaxDegreeOfParallelism = extra + 1, CancellationToken = cancellationToken }, async (index, ct) =>
            {
                var part = payload.Parts[index];
                var request = BuildPartRequest(part, payload, subscriptions[part.Subscription], afterKey: null);
                var estimate = await _store.EstimatePartAsync(request, ct).ConfigureAwait(false);
                part.Keys = estimate.DeltaKeys?.ToList();
                empty[index] = part.Kind == G9EPullPartKind.Delta && estimate.DeltaKeys is { Count: 0 };
                estimated[index] = new G9DtPlannedPart
                {
                    SubscriptionKey = subscriptions[part.Subscription].Key,
                    TableId = _store.GetTableId(request.Table),
                    Kind = part.Kind,
                    Rows = estimate.Rows,
                    EstimatedBytes = estimate.EstimatedBytes
                };
            }).ConfigureAwait(false);
        }
        finally
        {
            if (extra > 0) _planSlots?.Release(extra);
        }

        for (var i = payload.Parts.Count - 1; i >= 0; i--)
        {
            if (!empty[i]) continue;
            payload.Parts.RemoveAt(i);
            estimated.RemoveAt(i);
        }
    }

    /// <summary>
    ///     Removes every delta part whose table recorded no change since the part's cursor (<see cref="IG9SyncServerStore.HasChangesAsync" />,
    ///     TR-0069): it would be estimated as 0 rows and read as 0 rows, a query each, for every table of every subscription of every sync.
    ///     The subscription's cursor still advances (it is in the plan's cursors, not in its parts), exactly as an empty delta advances it.
    ///     Backfills and snapshots are never dropped.
    /// </summary>
    private async Task DropQuietDeltasAsync(G9DtPullTokenPayload payload, List<G9DtPlannedPart?> estimated, string snapshot, CancellationToken cancellationToken)
    {
        var deltas = new List<int>();
        var probes = new List<G9CStoreChangeProbe>();
        for (var i = 0; i < payload.Parts.Count; i++)
        {
            var part = payload.Parts[i];
            if (estimated[i] is not null || part.Kind != G9EPullPartKind.Delta || part.PreviousSnapshot is null) continue;
            var table = _model.FindTable(part.Table);
            if (table is null) continue;
            deltas.Add(i);
            probes.Add(new G9CStoreChangeProbe(table, part.PreviousSnapshot));
        }

        if (probes.Count == 0) return;
        var changed = await _store.HasChangesAsync(probes, snapshot, cancellationToken).ConfigureAwait(false);
        var dropped = 0;
        for (var k = deltas.Count - 1; k >= 0; k--)
        {
            if (changed[k]) continue;
            payload.Parts.RemoveAt(deltas[k]);
            estimated.RemoveAt(deltas[k]);
            dropped++;
        }

        if (dropped > 0) LogQuietDeltasDropped(_logger, dropped, probes.Count);
    }

    /// <summary>Hello's state of every subscription the device holds, in the order it sent them.</summary>
    private async Task<List<G9DtSubscriptionState>> DecideAllAsync(IReadOnlyList<G9DtSubscriptionRef> references, G9CSyncAuthContext auth, CancellationToken cancellationToken)
    {
        var decided = await ResolveAndCheckAsync(references, auth, cancellationToken).ConfigureAwait(false);
        var states = new List<G9DtSubscriptionState>(references.Count);
        for (var i = 0; i < references.Count; i++)
        {
            var (resolved, failure, check) = decided[i];
            if (resolved is null) states.Add(failure!);
            else if (check is not null) states.Add(State(resolved, check.Value.Action, check.Value.Message));
            else
            {
                states.Add(HashesDiffer(references[i], resolved)
                    ? State(resolved, G9ESubscriptionAction.Reconcile, "The subscription definition or the caller's authorisation changed.")
                    : State(resolved, G9ESubscriptionAction.Ok, null));
            }
        }

        return states;
    }

    /// <summary>
    ///     Resolves every reference and checks every cursor, the database part for ALL of them in one store call
    ///     (<see cref="IG9SyncServerStore.CheckCursorsAsync" />, TR-0069) - until 1.5.21 two round trips per subscription. For each
    ///     reference: the resolved subscription or the refusal, and the cursor's problem (null = a valid cursor; a missing cursor is
    ///     <see cref="G9ESubscriptionAction.Initial" />). The checks and their order are the single path's, unchanged.
    /// </summary>
    private async Task<(G9CResolvedSubscription? Resolved, G9DtSubscriptionState? Failure, (G9ESubscriptionAction Action, string Message)? Check)[]> ResolveAndCheckAsync(
        IReadOnlyList<G9DtSubscriptionRef> references, G9CSyncAuthContext auth, CancellationToken cancellationToken)
    {
        var decided = new (G9CResolvedSubscription? Resolved, G9DtSubscriptionState? Failure, (G9ESubscriptionAction Action, string Message)? Check)[references.Count];
        var asked = new List<int>();
        var checks = new List<G9CStoreCursorCheck>();
        for (var i = 0; i < references.Count; i++)
        {
            if (!G9CSubscriptionResolver.TryResolve(_model, references[i], auth, out var resolved, out var failure))
            {
                decided[i] = (null, failure, null);
                continue;
            }

            var cursor = references[i].Cursor;
            if (string.IsNullOrEmpty(cursor)) decided[i] = (resolved, null, (G9ESubscriptionAction.Initial, "No cursor: initial snapshot."));
            else if (!G9CSyncCursor.TryParse(cursor, out var epoch, out var snapshot))
                decided[i] = (resolved, null, (G9ESubscriptionAction.ResyncRequired, "The cursor is unreadable."));
            else if (epoch != _store.Epoch)
                decided[i] = (resolved, null, (G9ESubscriptionAction.ResyncRequired, "The server epoch changed (database restored or copied, or capture reinstalled)."));
            else
            {
                decided[i] = (resolved, null, null);
                asked.Add(i);
                checks.Add(new G9CStoreCursorCheck(snapshot, resolved.Definition.Tables.Select(t => t.Table).ToArray()));
            }
        }

        if (checks.Count == 0) return decided;
        var verdicts = await _store.CheckCursorsAsync(checks, cancellationToken).ConfigureAwait(false);
        for (var k = 0; k < asked.Count; k++)
        {
            var i = asked[k];
            decided[i].Check = verdicts[k] switch
            {
                G9EStoreCursorVerdict.Ahead => (G9ESubscriptionAction.ResyncRequired, "The cursor is newer than the database (point-in-time restore or failover)."),
                G9EStoreCursorVerdict.BeyondHorizon => (G9ESubscriptionAction.ResyncRequired, "The cursor is older than the tombstone horizon."),
                _ => null
            };
        }

        return decided;
    }

    private static bool HashesDiffer(G9DtSubscriptionRef reference, G9CResolvedSubscription resolved) =>
        !string.Equals(reference.DefinitionHash, resolved.Definition.DefinitionHash, StringComparison.Ordinal)
        || !string.Equals(reference.AuthHash ?? string.Empty, resolved.AuthHash, StringComparison.Ordinal);

    private static G9DtSubscriptionState State(G9CResolvedSubscription resolved, G9ESubscriptionAction action, string? message) => new()
    {
        Key = resolved.Key,
        Action = action,
        DefinitionHash = resolved.Definition.DefinitionHash,
        AuthHash = resolved.AuthHash,
        Message = message
    };

    private Dictionary<int, G9CPushTableShape> ResolveShapes(IEnumerable<G9DtTableColumns> tables, bool writableOnly)
    {
        var shapes = new Dictionary<int, G9CPushTableShape>();
        foreach (var requested in tables)
        {
            var table = _store.FindTable(requested.TableId);
            if (table is null) continue;
            var columns = new List<G9CSyncServerColumn>(requested.Columns.Count);
            var valid = true;
            foreach (var name in requested.Columns)
            {
                var column = table.FindColumn(name);
                if (column is null || (writableOnly && !column.IsWritable))
                {
                    valid = false;
                    break;
                }

                columns.Add(column);
            }

            if (!valid) continue;
            // Merge bases (ADR-0082): every named column must be a pushed column that declares a merge; otherwise the bases are ignored
            // and the push is judged as before - a model changed between Hello and push must never fail it.
            var merges = new List<G9CSyncServerColumn>(requested.MergeColumns.Count);
            foreach (var name in requested.MergeColumns)
            {
                var column = columns.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
                if (column?.Merge is null || merges.Contains(column))
                {
                    merges.Clear();
                    break;
                }

                merges.Add(column);
            }

            shapes[requested.TableId] = new G9CPushTableShape(table, columns) { MergeColumns = merges };
        }

        return shapes;
    }

    private G9CStorePartRequest BuildPartRequest(G9DtTokenPart part, G9DtPullTokenPayload payload, G9CResolvedSubscription subscription, string? afterKey)
    {
        var table = _model.FindTable(part.Table) ?? throw new G9CSyncException(G9SyncErrorCodes.TokenInvalid, $"Unknown table '{part.Table}' in token.");
        var include = subscription.Definition.FindTable(table)
                      ?? throw new G9CSyncException(G9SyncErrorCodes.TokenInvalid, $"'{part.Table}' is no longer part of '{subscription.Definition.Name}'.");
        var columns = part.Columns
            .Select(name => table.FindColumn(name) ?? throw new G9CSyncException(G9SyncErrorCodes.TokenInvalid, $"Unknown column '{name}' in token."))
            .ToArray();
        return new G9CStorePartRequest
        {
            Table = table,
            Include = include,
            Kind = part.Kind,
            Columns = columns,
            Subscription = subscription,
            PreviousSnapshot = part.PreviousSnapshot,
            NewSnapshot = payload.NewSnapshot,
            DeltaKeys = part.Keys,
            AfterKey = afterKey,
            PageRows = _options.PageRows,
            MaxPageBytes = _options.MaxPageBytes,
            FrameVersion = G9SyncProtocol.NegotiateFrameVersion(payload.FrameVersion)
        };
    }

    private async Task RunPostCommitHandlersAsync(G9CSyncCaller caller, G9CSyncAuthContext auth, G9DtPushRequest request, G9DtPushResult result,
        G9CSyncPipeline pipeline, IServiceProvider services)
    {
        foreach (var accepted in result.Accepted)
        {
            var table = _store.FindTable(accepted.TableId);
            if (table is null) continue;
            var upserted = new List<string>();
            var deleted = new List<string>();
            for (var i = 0; i < accepted.Keys.Count; i++)
            {
                (i < accepted.Deleted.Count && accepted.Deleted[i] ? deleted : upserted).Add(accepted.Keys[i]);
            }

            var context = new G9CPostCommitContext
            {
                Table = table,
                ClientId = request.ClientId,
                BatchId = request.BatchId,
                Caller = caller,
                Auth = auth,
                UpsertedKeys = upserted,
                DeletedKeys = deleted,
                Services = services
            };

            foreach (var handler in pipeline.PostCommitHandlers)
            {
                if (!handler.AppliesTo(table)) continue;
                try
                {
                    // Deliberately not cancellable: the transaction already committed.
                    await handler.HandleAsync(context, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    LogPostCommitFailed(_logger, ex, handler.GetType().Name, table.LogicalName, request.ClientId, request.BatchId);
                }
            }
        }
    }

    [LoggerMessage(EventId = 21001, Level = LogLevel.Information, Message = "G9SyncData server initialised: {Tables} tables, {Subscriptions} subscriptions, epoch {Epoch}, {ElapsedMs} ms")]
    private static partial void LogInitialized(ILogger logger, int tables, int subscriptions, Guid epoch, long elapsedMs);

    [LoggerMessage(EventId = 21002, Level = LogLevel.Debug, Message = "Pull planned for client {ClientId}: {Parts} parts, {Rows} rows, {Skipped} skipped subscriptions")]
    private static partial void LogPlanned(ILogger logger, Guid clientId, int parts, long rows, int skipped);

    /// <summary>
    ///     One line per push with WHERE its time went (1.5.22): a push costs the same whether it carries 59 rows or 954 when the time is
    ///     fixed overhead, and only the split tells authorisation, waiting for a push slot, receiving, applying and the post-commit
    ///     handlers apart.
    /// </summary>
    [LoggerMessage(EventId = 21003, Level = LogLevel.Information,
        Message = "Push from client {ClientId} batch {BatchId}: {Bytes} bytes, {Accepted} accepted, {Rejected} rejected, {Conflicts} conflicts, already applied {AlreadyApplied}, error {Error}, {ElapsedMs} ms (auth {AuthMs}, slot {SlotMs}, receive {ReceiveMs}, apply {ApplyMs}, after commit {PostCommitMs})")]
    private static partial void LogPushed(ILogger logger, Guid clientId, long batchId, long bytes, int accepted, int rejected, int conflicts, bool alreadyApplied,
        string error, long elapsedMs, long authMs, long slotMs, long receiveMs, long applyMs, long postCommitMs);

    [LoggerMessage(EventId = 21004, Level = LogLevel.Information,
        Message = "Reconciled {Subscription}: {Tables} tables, {Buckets} mismatched buckets; start (authorisation, pull slot) {StartMs} ms, digests {DigestMs} ms ({Cached} from the digest cache), listing {ListingMs} ms; digest sources: {DigestSources}")]
    private static partial void LogReconciled(ILogger logger, string subscription, int tables, int buckets, long startMs, long digestMs, int cached, long listingMs,
        string digestSources);

    [LoggerMessage(EventId = 21030, Level = LogLevel.Information,
        Message = "Reconcile of {Subscription} handed over to a snapshot pull: ~{Differing} of {Rows} rows differ in {Tables} table(s) (cursor needs a resync: {Resync})")]
    private static partial void LogHandedOver(ILogger logger, string subscription, long differing, long rows, int tables, bool resync);

    [LoggerMessage(EventId = 21005, Level = LogLevel.Error, Message = "Post-commit handler {Handler} failed for {Table}, client {ClientId} batch {BatchId}")]
    private static partial void LogPostCommitFailed(ILogger logger, Exception exception, string handler, string table, Guid clientId, long batchId);

    [LoggerMessage(EventId = 21007, Level = LogLevel.Warning,
        Message = "G9SyncData signs pull tokens with a RANDOM key: no TokenSigningKey is configured. Every restart or deploy invalidates the pulls in flight, " +
                  "and a second instance rejects this one's tokens. Configure at least 32 random bytes from the secret store")]
    private static partial void LogEphemeralSigningKey(ILogger logger);

    [LoggerMessage(EventId = 21008, Level = LogLevel.Information, Message = "G9SyncData pull tokens: signing key configured, {PreviousKeys} previous key(s) still accepted")]
    private static partial void LogConfiguredSigningKey(ILogger logger, int previousKeys);

    [LoggerMessage(EventId = 21013, Level = LogLevel.Information, Message = "Requeued {Count} failed effect(s) for delivery")]
    private static partial void LogEffectsRequeued(ILogger logger, int count);

    [LoggerMessage(EventId = 21009, Level = LogLevel.Warning, Message = "Refused a {Operation} request: the concurrency limit was reached and no slot came free in time")]
    private static partial void LogBusy(ILogger logger, string operation);

    [LoggerMessage(EventId = 21027, Level = LogLevel.Information, Message = "Snapshot file {FileId} reused for {Subscription}; {DeltaRows} row(s) changed since it was built")]
    private static partial void LogSnapshotFileReused(ILogger logger, string subscription, string fileId, long deltaRows);

    [LoggerMessage(EventId = 21028, Level = LogLevel.Information, Message = "Snapshot file {FileId} planned for {Subscription}: about {Rows} row(s)")]
    private static partial void LogSnapshotFilePlanned(ILogger logger, string subscription, string fileId, long rows);

    [LoggerMessage(EventId = 21029, Level = LogLevel.Debug, Message = "Pull plan: {Dropped} of {Probed} delta part(s) had no change since their cursor and were not planned")]
    private static partial void LogQuietDeltasDropped(ILogger logger, int dropped, int probed);

    // Debug here, Warning on the device: every connecting client of a wrong build repeats it, and the device is where the model is fixed.
    [LoggerMessage(EventId = 21006, Level = LogLevel.Debug,
        Message = "A client declares {Table}.{Column} as {ClientType}; the server's column is {ServerType}. The column is not negotiated and syncs in neither direction")]
    private static partial void LogColumnTypeMismatch(ILogger logger, string table, string column, G9ESyncColumnType clientType, G9ESyncColumnType serverType);
}
