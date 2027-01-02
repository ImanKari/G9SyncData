using System.Diagnostics;
using G9SyncData.Server.Capture;
using G9SyncData.Server.Model;
using G9SyncData.Server.PostgreSql.Capture;
using G9SyncData.Server.PostgreSql.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Npgsql.Replication;
using NpgsqlTypes;

namespace G9SyncData.Server.PostgreSql;

/// <summary>
///     Write-ahead-log capture mode (ADR-0028). The tracking model is unchanged; this file adds its other writers:
///     <list type="bullet">
///         <item>the WAL consumer, recording changes made outside G9SyncData;</item>
///         <item>the push pre-check, recording the current state of the rows a push is about to check;</item>
///         <item>seeding (a baseline for rows that were never tracked) and rescans (recovery after a capture gap).</item>
///     </list>
///     All of them use one statement shape - "record each key's CURRENT state, skip it if nothing synced changed" - so
///     they are idempotent, commutative and cannot disagree.
/// </summary>
public sealed partial class G9CPostgresSyncStore
{
    private const int WalPageSize = 5_000;

    internal bool IsWalMode => _options.CaptureMode == G9EPostgresCaptureMode.WriteAheadLog;

    internal G9CPostgresSyncOptions Options => _options;

    internal G9CSyncServerModel Model => _model;

    /// <summary>
    ///     The replication connection string. <see cref="G9CPostgresWalOptions.ReplicationConnectionString" /> when set;
    ///     otherwise the data source's own string, which must then carry credentials the role can replicate with.
    /// </summary>
    internal string ReplicationConnectionString => _options.Wal.ReplicationConnectionString ?? _dataSource.ConnectionString;

    // ================================================================ startup

    /*
     * Entering WAL capture (ADR-0117). A table is TRANSITIONAL first - triggers that record every writer and keep the column hashes - and
     * GUARDED only once the slot exists, its baseline is complete and no transaction older than the publication runs. The slot covers a
     * change, or a trigger does; there is no moment at which neither does, and a process killed anywhere leaves a state the next start
     * goes on from. A capture GAP - no healthy slot while a guarded table exists - is written down BEFORE the new slot is created.
     */

    /// <summary>Guarded, Transitional: THIS build's script of that stage is installed. Neither: another build has replaced it since.</summary>
    private sealed record WalTableState(bool Seeded, string[]? OldColumns, bool Guarded, bool Transitional);

    /// <summary>Everything that would make WAL capture impossible, checked before a single object is changed.</summary>
    private async Task CheckWalPrerequisitesAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        var walLevel = await ScalarAsync<string>(connection, null, "SELECT current_setting('wal_level')", cancellationToken).ConfigureAwait(false);
        if (!string.Equals(walLevel, "logical", StringComparison.Ordinal))
        {
            throw new G9CSyncException(G9SyncErrorCodes.ModelInvalid,
                $"CaptureMode is WriteAheadLog but the server runs wal_level={walLevel}. Set wal_level=logical (a restart is " +
                "required) or use CaptureMode.Triggers. Nothing was changed. See .agents/skills/g9-syncdata-host/references/postgresql-setup.md.");
        }

        // The minor releases of May 2025 redistribute invalidation messages exponentially while decoding; every push creates temp tables, which
        // send such messages (LES-0123). Fixed in the next minor release of each.
        if (connection.PostgreSqlVersion is { Major: 13, Minor: 21 } or { Major: 14, Minor: 18 } or { Major: 15, Minor: 13 } or { Major: 16, Minor: 9 } or { Major: 17, Minor: 5 })
        {
            LogSlowDecoding(_logger, connection.PostgreSqlVersion.ToString());
        }

        await ReadSlotAsync(connection, _options.Wal.SlotName, cancellationToken).ConfigureAwait(false);

        // A slot of this database can still belong to another installation: two of them on one slot would each see half of the changes.
        var others = new List<string>();
        await using (var command = Command(connection, null, """
                         SELECT n.nspname::text FROM pg_class AS c JOIN pg_namespace AS n ON n.oid = c.relnamespace
                         JOIN pg_attribute AS a ON a.attrelid = c.oid AND a.attname = 'wal_slot' AND NOT a.attisdropped
                         WHERE c.relname = 'install' AND c.relkind = 'r' AND n.nspname <> @g9_schema
                           AND has_schema_privilege(n.oid, 'USAGE') AND has_table_privilege(c.oid, 'SELECT')
                         """))
        {
            command.Parameters.Add(P("g9_schema", NpgsqlDbType.Text, _options.Schema));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) others.Add(reader.GetString(0));
        }

        foreach (var other in others)
        {
            var slot = await NullableTextAsync(connection, $"SELECT wal_slot FROM {PgNames.Quote(other)}.install WHERE id = 1", cancellationToken).ConfigureAwait(false);
            if (string.Equals(slot, _options.Wal.SlotName, StringComparison.Ordinal))
            {
                throw new G9CSyncException(G9SyncErrorCodes.ModelInvalid,
                    $"Replication slot '{slot}' belongs to the G9SyncData installation in schema '{other}' of this database. Give this one its own " +
                    "Wal.SlotName and Wal.PublicationName. Nothing was changed.");
            }
        }
    }

    /// <summary>Whether the install has the columns a change of capture mode is written down in (1.10.0). AutoInstall adds them.</summary>
    private async Task CheckWalInstalledAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        _walInstalled = await ScalarAsync<bool>(connection, transaction,
            "SELECT count(*) = 3 FROM information_schema.columns WHERE table_schema = @g9_schema AND (table_name, column_name) IN " +
            "(('install', 'wal_rescan_seq'), ('install', 'wal_drop_slots'), ('tables', 'wal_old_columns'))", cancellationToken,
            P("g9_schema", NpgsqlDbType.Text, _options.Schema)).ConfigureAwait(false);
        if (IsWalMode && !_walInstalled)
        {
            throw new G9CSyncException(G9SyncErrorCodes.ModelInvalid,
                $"The capture installed in schema {_schema} is older than this library and WAL capture needs its new columns. Apply the script from GenerateInstallScriptAsync.");
        }
    }

    private bool _walInstalled;

    /// <summary>Every transaction from this one on is decoded with the publication of this model; older ones may leave its new tables out.</summary>
    private string? _publishedFrom;

    /// <summary>Another process read the slot since this one started. It may be another build, whose hashes describe other columns.</summary>
    private bool _readByOthers;

    private async Task InitializeWalAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        var states = await ReadTableStatesAsync(connection, cancellationToken).ConfigureAwait(false);
        var tables = _tables.Values.OrderBy(t => t.Model.Order).ToList();

        // A table whose other writers only the slot records: a missing slot, or a table missing from the publication, is a gap for it.
        var dependent = tables.Where(t => states[t.TableId].Guarded || states[t.TableId].OldColumns is not null).ToList();
        await EnsurePublicationAsync(connection, dependent, cancellationToken).ConfigureAwait(false);
        await EnsureSlotAsync(connection, dependent.Count > 0, starting: true, cancellationToken).ConfigureAwait(false);
        if (states.Values.All(s => s.Guarded)) return;

        // Decoding a transaction that was running when the publication changed may still leave the new tables out.
        _publishedFrom = await CurrentTransactionAsync(connection, cancellationToken).ConfigureAwait(false);

        var gap = false;
        if (tables.Any(t => states[t.TableId].OldColumns is not null))
        {
            // Their hashes were made by another script and say nothing any more. The slot still names what changed before it was replaced.
            gap = await IsRescanPendingAsync(connection, cancellationToken).ConfigureAwait(false);
            if (!gap && !await DrainSlotAsync(connection, _options.Wal.SlotName, cancellationToken).ConfigureAwait(false))
            {
                await ExecuteAsync(connection, null, RequestRescanSql, cancellationToken).ConfigureAwait(false);
                gap = true;
            }
        }

        foreach (var table in tables.Where(t => states[t.TableId] is { Guarded: false, Seeded: false }))
        {
            var old = states[table.TableId].OldColumns;
            await SeedTableAsync(connection, table, gap ? old : null, baseline: !gap || old is null, cancellationToken).ConfigureAwait(false);
            await ExecuteAsync(connection, null, $"UPDATE {_schema}.tables SET wal_seeded = true, wal_old_columns = NULL WHERE table_id = @g9_id", cancellationToken,
                P("g9_id", NpgsqlDbType.Integer, table.TableId)).ConfigureAwait(false);
        }

        // The guard is not this start's to put on: who reads the slot now, or comes back to it in a moment, may be the build before this one
        // (ADR-0118). The process that reads the slot does it: GuardTransitionalAsync.
        var next = _options.AutoInstall
            ? "until a node of this build reads the slot"
            : "apply the script GenerateInstallScriptAsync gives now to leave it to the slot";
        foreach (var table in tables.Where(t => !states[t.TableId].Guarded)) LogStillTransitional(_logger, table.Model.LogicalName, next);
    }

    private string[] OwnHashes(bool transitional) => _tables.Values.Select(t => HashOf(PgCaptureSql.Capture(t, _schema, _options, transitional))).ToArray();

    /// <summary>
    ///     Called before this process takes its first transaction from the slot: a table another build left to the slot - one this build does
    ///     not know, or knows with other columns - is read past here. It is marked as having no baseline, and the next reader that knows it
    ///     compares it (<see cref="TakeOverAsync" />, ADR-0118). Nodes of one build have the same scripts and mark nothing; a node that only
    ///     stands by must not mark either, because the reader knows the table.
    /// </summary>
    private Task MarkUnknownAsync(NpgsqlConnection connection, CancellationToken cancellationToken) =>
        ExecuteAsync(connection, null, $"""
            UPDATE {_schema}.tables AS t SET wal_seeded = false WHERE t.wal_seeded AND t.capture_hash <> ALL (@g9_hashes)
              AND EXISTS (SELECT 1 FROM pg_trigger AS g WHERE g.tgrelid = to_regclass(format('%I.%I', t.schema_name, t.table_name)) AND g.tgname = @g9_trigger AND g.tgqual IS NOT NULL)
            """, cancellationToken,
            P("g9_hashes", NpgsqlDbType.Array | NpgsqlDbType.Text, (string[])[.. OwnHashes(transitional: false), .. OwnHashes(transitional: true)]),
            P("g9_trigger", NpgsqlDbType.Text, _options.Schema + "_ins"));

    /// <summary>
    ///     This process reads the slot now. Its own tables that were left to the slot without a complete record - another build read past
    ///     them, or a build before ADR-0117 died between guard and baseline - get a rescan.
    /// </summary>
    internal async Task TakeOverAsync(CancellationToken cancellationToken)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(connection, null,
            $"WITH u AS (UPDATE {_schema}.tables SET wal_seeded = true WHERE NOT wal_seeded AND capture_hash = ANY (@g9_hashes) RETURNING 1) {RequestRescanSql} AND EXISTS (SELECT 1 FROM u)",
            cancellationToken, P("g9_hashes", NpgsqlDbType.Array | NpgsqlDbType.Text, OwnHashes(transitional: false))).ConfigureAwait(false);
    }

    private Task<string> CurrentTransactionAsync(NpgsqlConnection connection, CancellationToken cancellationToken) =>
        ScalarAsync<string>(connection, null, "SELECT pg_current_xact_id()::text", cancellationToken);

    /// <summary>This process reads the slot: nobody else can, and what it does not know is not skipped by anybody.</summary>
    internal async Task<bool> IsReadByAsync(G9CLogicalReplicationChangeSource source, CancellationToken cancellationToken)
    {
        if (source.IsStreaming) return true;
        if (source.ProcessId is not { } process) return false;
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await ScalarAsync<bool>(connection, null, "SELECT EXISTS (SELECT 1 FROM pg_replication_slots WHERE slot_name = @g9_slot AND active_pid = @g9_pid)", cancellationToken,
            P("g9_slot", NpgsqlDbType.Text, _options.Wal.SlotName), P("g9_pid", NpgsqlDbType.Integer, process)).ConfigureAwait(false);
    }

    /// <summary>
    ///     Leaves the transitional tables to the slot; true when none is left. Only for the process that reads the slot, and only tables that
    ///     still have its own script: a newer build's stay transitional until that build reads (ADR-0118). One short attempt a call: the
    ///     caller comes back.
    /// </summary>
    internal async Task<bool> GuardTransitionalAsync(CancellationToken cancellationToken)
    {
        if (!_options.AutoInstall) return true;   // the second script does it
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        if (!(await ReadTableStatesAsync(connection, cancellationToken).ConfigureAwait(false)).Values.Any(s => s.Transitional)) return true;

        await using var transition = await LockTransitionAsync(connection, cancellationToken).ConfigureAwait(false);
        var states = await ReadTableStatesAsync(connection, cancellationToken).ConfigureAwait(false);

        // A node of another build that started meanwhile made the publication its own.
        var dependent = _tables.Values.Where(t => states[t.TableId].Guarded || states[t.TableId].OldColumns is not null).ToList();
        if (await EnsurePublicationAsync(connection, dependent, cancellationToken).ConfigureAwait(false) || _publishedFrom is null)
        {
            _publishedFrom = await CurrentTransactionAsync(connection, cancellationToken).ConfigureAwait(false);
        }

        if (await IsOlderTransactionOpenAsync(connection, _publishedFrom, cancellationToken).ConfigureAwait(false)) return false;
        var done = true;
        foreach (var table in _tables.Values.Where(t => states[t.TableId] is { Transitional: true, Seeded: true, OldColumns: null }).OrderBy(t => t.Model.Order))
        {
            if (_readByOthers) await SeedTableAsync(connection, table, oldColumns: null, baseline: false, cancellationToken).ConfigureAwait(false);
            done &= await GuardTableAsync(connection, table, cancellationToken).ConfigureAwait(false);
        }

        return done && !await IsRescanPendingAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sets the flag and counts the request, so a rescan already running does not clear one that came after it.</summary>
    private string RequestRescanSql => $"UPDATE {_schema}.install SET wal_rescan_pending = true, wal_rescan_seq = wal_rescan_seq + 1 WHERE id = 1";

    private Task<bool> IsRescanPendingAsync(NpgsqlConnection connection, CancellationToken cancellationToken) =>
        ScalarAsync<bool>(connection, null, $"SELECT wal_rescan_pending FROM {_schema}.install WHERE id = 1", cancellationToken);

    private async Task<Dictionary<int, WalTableState>> ReadTableStatesAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        var guarded = _tables.Values.ToDictionary(t => t.TableId, t => HashOf(PgCaptureSql.Capture(t, _schema, _options)));
        var transitional = _tables.Values.ToDictionary(t => t.TableId, t => HashOf(PgCaptureSql.Capture(t, _schema, _options, transitional: true)));
        var states = new Dictionary<int, WalTableState>();
        await using var command = Command(connection, null, $"SELECT table_id, wal_seeded, wal_old_columns, capture_hash FROM {_schema}.tables");
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var id = reader.GetInt32(0);
            if (!guarded.TryGetValue(id, out var hash)) continue;
            var installed = reader.IsDBNull(3) || !IsWalMode ? null : reader.GetString(3);
            states[id] = new WalTableState(reader.GetBoolean(1), reader.IsDBNull(2) ? null : reader.GetFieldValue<string[]>(2),
                string.Equals(installed, hash, StringComparison.Ordinal), string.Equals(installed, transitional[id], StringComparison.Ordinal));
        }

        return states;
    }

    /// <summary>Used by the install script: the table's baseline is complete and one of this model's two scripts is installed.</summary>
    private async Task<bool> IsSeededAsync(NpgsqlConnection connection, PgTable table, string[] hashes, CancellationToken cancellationToken) =>
        await ScalarAsync<bool>(connection, null, "SELECT to_regclass(@g9_name) IS NOT NULL", cancellationToken,
            P("g9_name", NpgsqlDbType.Text, _schema + ".tables")).ConfigureAwait(false)
        && await ScalarAsync<bool>(connection, null,
            $"SELECT EXISTS (SELECT 1 FROM {_schema}.tables WHERE schema_name = @g9_schema AND table_name = @g9_table AND wal_seeded AND capture_hash = ANY (@g9_hashes))",
            cancellationToken, P("g9_schema", NpgsqlDbType.Text, table.Model.Schema), P("g9_table", NpgsqlDbType.Text, table.Model.Name),
            P("g9_hashes", NpgsqlDbType.Array | NpgsqlDbType.Text, hashes)).ConfigureAwait(false);

    /// <summary>
    ///     Leaves the table's other writers to the slot. The lock this takes on the table waits for writers in flight, so each of them is
    ///     recorded by the old triggers or decoded after them. False when somebody holds the table: it stays transitional, which is complete.
    /// </summary>
    private async Task<bool> GuardTableAsync(NpgsqlConnection connection, PgTable table, CancellationToken cancellationToken)
    {
        var capture = PgCaptureSql.Capture(table, _schema, _options);
        try
        {
            await InstallAsync(connection, 1, async transaction =>
            {
                await ExecuteAsync(connection, transaction, $"LOCK TABLE {table.BaseName} IN ACCESS EXCLUSIVE MODE", cancellationToken).ConfigureAwait(false);
                await ExecuteAsync(connection, transaction, capture, cancellationToken).ConfigureAwait(false);
                await ExecuteAsync(connection, transaction, $"UPDATE {_schema}.tables SET capture_hash = @g9_hash, updated_at = now() WHERE table_id = @g9_id", cancellationToken,
                    P("g9_hash", NpgsqlDbType.Text, HashOf(capture)), P("g9_id", NpgsqlDbType.Integer, table.TableId)).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);
            LogTableLive(_logger, table.Model.LogicalName);
            return true;
        }
        catch (PostgresException exception) when (exception.SqlState is PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.DeadlockDetected)
        {
            LogStillTransitional(_logger, table.Model.LogicalName, "a long transaction holds the table; it is tried again");
            return false;
        }
    }

    /// <summary>A transaction of this database that began writing before <paramref name="xid" /> is still open.</summary>
    private Task<bool> IsOlderTransactionOpenAsync(NpgsqlConnection connection, string xid, CancellationToken cancellationToken) =>
        // pg_locks shows every session's transaction to every role; a transaction that wrote here also holds a lock in this database.
        ScalarAsync<bool>(connection, null, """
            SELECT EXISTS (SELECT 1 FROM pg_locks AS x WHERE x.locktype = 'transactionid' AND x.granted AND x.mode = 'ExclusiveLock'
                             AND age(x.transactionid) > age((@g9_xid::text)::xid8::xid)
                             AND EXISTS (SELECT 1 FROM pg_locks AS d WHERE d.virtualtransaction = x.virtualtransaction
                                           AND d.database = (SELECT oid FROM pg_database WHERE datname = current_database())))
            """, cancellationToken, P("g9_xid", NpgsqlDbType.Text, xid));

    // ================================================================ back to triggers

    /// <summary>
    ///     Trigger mode after WAL mode (ADR-0117). The full triggers are installed by now, so nothing new is missed; what other writers
    ///     changed before them is still only in the slot. It is read to its end, or - when that is impossible - every table is compared
    ///     with its tracking. Only then is WAL mode forgotten and the slot dropped, because an unread slot retains WAL until the disk fills.
    /// </summary>
    private async Task LeaveWalAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        if (!_walInstalled) return;
        var states = await ReadTableStatesAsync(connection, cancellationToken).ConfigureAwait(false);
        var slot = await NullableTextAsync(connection, $"SELECT wal_slot FROM {_schema}.install WHERE id = 1", cancellationToken).ConfigureAwait(false);
        var pending = await IsRescanPendingAsync(connection, cancellationToken).ConfigureAwait(false);
        var left = _tables.Values.Where(t => states[t.TableId].OldColumns is not null).OrderBy(t => t.Model.Order).ToList();

        if (left.Count > 0)
        {
            var recovered = false;
            if (slot is not null && !pending)
            {
                recovered = await DrainSlotAsync(connection, slot, cancellationToken).ConfigureAwait(false);
            }

            if (!recovered)
            {
                foreach (var table in left)
                {
                    var old = states[table.TableId].OldColumns!;
                    if (!old.SequenceEqual(table.Model.PhysicalColumns.Select(c => c.Name), StringComparer.Ordinal))
                    {
                        await SeedTableAsync(connection, table, old, baseline: false, cancellationToken).ConfigureAwait(false);
                    }
                }

                await RescanAsync(connection, left, cancellationToken).ConfigureAwait(false);
            }

            LogWalDisabled(_logger, slot ?? "-", recovered ? "reading it to its end" : "comparing every table");
        }

        if (slot is not null || pending || left.Count > 0)
        {
            // One statement: the slot is remembered as one to drop in the moment it stops being the installation's.
            await ExecuteAsync(connection, null,
                $"WITH t AS (UPDATE {_schema}.tables SET wal_seeded = false, wal_old_columns = NULL WHERE wal_seeded OR wal_old_columns IS NOT NULL) " +
                $"UPDATE {_schema}.install SET wal_rescan_pending = false, wal_slot = NULL, " +
                "wal_drop_slots = CASE WHEN wal_slot IS NULL THEN wal_drop_slots ELSE array_append(array_remove(wal_drop_slots, wal_slot), wal_slot) END WHERE id = 1",
                cancellationToken).ConfigureAwait(false);
        }

        await DropListedSlotsAsync(connection, TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     Reads the slot up to now and records what it holds. When another process reads it, that one does the work and this waits for its
    ///     answer. False when neither is possible or nothing moved for <see cref="G9CPostgresWalOptions.SyncPointTimeout" />.
    /// </summary>
    private async Task<bool> DrainSlotAsync(NpgsqlConnection connection, string slot, CancellationToken cancellationToken)
    {
        var nonce = Guid.NewGuid();
        await ExecuteAsync(connection, null, "SELECT pg_logical_emit_message(false, @g9_prefix, @g9_nonce)", cancellationToken,
            P("g9_prefix", NpgsqlDbType.Text, G9CChangeMessages.SyncPointPrefix), P("g9_nonce", NpgsqlDbType.Text, nonce.ToString())).ConfigureAwait(false);

        var quiet = Stopwatch.StartNew();
        string? position = null;
        try
        {
            while (quiet.Elapsed < _options.Wal.SyncPointTimeout)
            {
                if (await ScalarAsync<bool>(connection, null, $"SELECT EXISTS (SELECT 1 FROM {_schema}.wal_sync_points WHERE nonce = @g9_nonce)", cancellationToken,
                        P("g9_nonce", NpgsqlDbType.Uuid, nonce)).ConfigureAwait(false))
                {
                    return true;
                }

                var state = await ReadSlotAsync(connection, slot, cancellationToken).ConfigureAwait(false);
                if (state is not { Healthy: true }) return false;
                if (!string.Equals(position, state.Position, StringComparison.Ordinal))
                {
                    position = state.Position;
                    quiet.Restart();
                }

                if (!state.Active && await ReadUpToAsync(slot, nonce, cancellationToken).ConfigureAwait(false)) return true;
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogDrainFailed(_logger, exception, slot);
            return false;
        }

        LogDrainFailed(_logger, null, slot);
        return false;
    }

    private async Task<bool> ReadUpToAsync(string slot, Guid nonce, CancellationToken cancellationToken)
    {
        using var stalled = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stalled.CancelAfter(_options.Wal.SyncPointTimeout);
        await using var source = OpenSource(slot, NullLogger<G9CLogicalReplicationChangeSource>.Instance);
        try
        {
            await foreach (var batch in source.ReadAsync(G9CChangePosition.Start, stalled.Token).ConfigureAwait(false))
            {
                await ConsumeAsync(source, batch, cancellationToken).ConfigureAwait(false);
                if (batch.SyncPoint == nonce) return true;
                stalled.CancelAfter(_options.Wal.SyncPointTimeout);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // nothing came for the whole timeout
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.ObjectInUse)
        {
            // another process was faster: it answers the sync point
        }

        return false;
    }

    /// <summary>The slot's stream. Only the store creates slots, because only it can tell a first start from a gap.</summary>
    internal G9CLogicalReplicationChangeSource OpenSource(string slot, ILogger<G9CLogicalReplicationChangeSource> logger) => new(_model,
        new G9CLogicalReplicationOptions
        {
            ConnectionString = ReplicationConnectionString, PublicationName = _options.Wal.PublicationName, SlotName = slot, CreateSlotIfMissing = false
        }, logger);

    /// <summary>What every reader of the slot does with a batch: record it, then - and only then (LES-0015) - confirm it.</summary>
    internal async Task ConsumeAsync(G9CLogicalReplicationChangeSource source, G9CChangeBatch batch, CancellationToken cancellationToken)
    {
        if (batch.IsSyncPoint)
        {
            await source.ConfirmAsync(batch.Position, cancellationToken).ConfigureAwait(false);
            await RecordSyncPointAsync(batch.SyncPoint!.Value, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!source.HasConfirmed)
        {
            await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await MarkUnknownAsync(connection, cancellationToken).ConfigureAwait(false);
        }

        if (batch.OriginClientId.HasValue)
        {
            // Tracked synchronously by the push's own guarded triggers - recording it again would bump every
            // version and make the pushing device download its own rows back.
            G9CPostgresWalTelemetry.PushTransactionsSkipped.Add(1);
        }
        else
        {
            var rows = await ApplyWalBatchAsync(batch, cancellationToken).ConfigureAwait(false);
            G9CPostgresWalTelemetry.TransactionsApplied.Add(1);
            G9CPostgresWalTelemetry.RowsApplied.Add(rows);
        }

        await source.ConfirmAsync(batch.Position, cancellationToken).ConfigureAwait(false);
    }

    // ================================================================ publication and slot

    /// <summary>Makes the publication name this model's tables; true when it had to be changed.</summary>
    private async Task<bool> EnsurePublicationAsync(NpgsqlConnection connection, IReadOnlyList<PgTable> dependent, CancellationToken cancellationToken)
    {
        var publication = _options.Wal.PublicationName;
        var names = _tables.Values.OrderBy(t => t.TableId).Select(t => t.BaseName).ToArray();
        var tableList = string.Join(", ", names);
        var exists = await ScalarAsync<bool>(connection, null, "SELECT EXISTS (SELECT 1 FROM pg_publication WHERE pubname = @g9_name)",
            cancellationToken, P("g9_name", NpgsqlDbType.Text, publication)).ConfigureAwait(false);
        if (!exists && !_options.AutoInstall)
        {
            throw new G9CSyncException(G9SyncErrorCodes.ModelInvalid,
                $"Publication '{publication}' does not exist and AutoInstall is off. Create it with: CREATE PUBLICATION {PgNames.Quote(publication)} FOR TABLE {tableList};");
        }

        // Compared first: an unchanged list needs no DDL. pg_publication_tables covers what the DBA made with ALL TABLES or a schema; its
        // names are looked up in the catalog, because to_regclass refuses a schema this role may not use.
        var missing = await ReadTextsAsync(connection, null, """
            SELECT n FROM unnest(@g9_tables::text[]) AS n WHERE to_regclass(n)::oid NOT IN (
                SELECT r.prrelid FROM pg_publication_rel AS r JOIN pg_publication AS p ON p.oid = r.prpubid WHERE p.pubname = @g9_name
                UNION SELECT c.oid FROM pg_publication_tables AS t JOIN pg_namespace AS s ON s.nspname = t.schemaname
                      JOIN pg_class AS c ON c.relnamespace = s.oid AND c.relname = t.tablename WHERE t.pubname = @g9_name)
            """, cancellationToken, P("g9_tables", NpgsqlDbType.Array | NpgsqlDbType.Text, names), P("g9_name", NpgsqlDbType.Text, publication)).ConfigureAwait(false);
        if (!_options.AutoInstall)
        {
            if (missing.Count == 0) return false;
            throw new G9CSyncException(G9SyncErrorCodes.ModelInvalid,
                $"Publication '{publication}' lacks {string.Join(", ", missing)}: their changes would never arrive. AutoInstall is off; run: " +
                $"ALTER PUBLICATION {PgNames.Quote(publication)} ADD TABLE {string.Join(", ", missing)};");
        }

        // A table another build registered stays until it is retired (ADR-0118): that build may be reading the slot beside this start.
        var surplus = await ReadTextsAsync(connection, null,
            "SELECT format('%I.%I', s.nspname, c.relname) FROM pg_publication_rel AS r JOIN pg_publication AS p ON p.oid = r.prpubid JOIN pg_class AS c ON c.oid = r.prrelid " +
            $"JOIN pg_namespace AS s ON s.oid = c.relnamespace WHERE p.pubname = @g9_name AND NOT EXISTS (SELECT 1 FROM {_schema}.tables AS t WHERE t.schema_name = s.nspname AND t.table_name = c.relname)",
            cancellationToken, P("g9_name", NpgsqlDbType.Text, publication)).ConfigureAwait(false);
        if (exists && missing.Count == 0 && surplus.Count == 0) return false;

        // Explicit table list, never FOR ALL TABLES (.agents/skills/g9-syncdata-host/references/postgresql-setup.md "Settings reference").
        var ddl = exists
            ? (missing.Count == 0 ? string.Empty : $"ALTER PUBLICATION {PgNames.Quote(publication)} ADD TABLE {string.Join(", ", missing)};") +
              (surplus.Count == 0 ? string.Empty : $"ALTER PUBLICATION {PgNames.Quote(publication)} DROP TABLE {string.Join(", ", surplus)};")
            : $"CREATE PUBLICATION {PgNames.Quote(publication)} FOR TABLE {tableList}";
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            // A guarded table that was not published had nobody to record its other writers.
            if (dependent.Any(t => missing.Contains(t.BaseName, StringComparer.Ordinal)))
            {
                await ExecuteAsync(connection, transaction, RequestRescanSql, cancellationToken).ConfigureAwait(false);
            }

            await ExecuteAsync(connection, transaction, ddl, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        LogPublicationReady(_logger, publication, _tables.Count);
        return true;
    }

    /// <summary>The slot as this database sees it, or null when there is none of that name. Throws when the name belongs to somebody else.</summary>
    private async Task<G9CPostgresSlot?> ReadSlotAsync(NpgsqlConnection connection, string slot, CancellationToken cancellationToken)
    {
        await using var command = Command(connection, null,
            "SELECT plugin::text, database::text, current_database()::text, active, wal_status, confirmed_flush_lsn::text FROM pg_replication_slots WHERE slot_name = @g9_slot");
        command.Parameters.Add(P("g9_slot", NpgsqlDbType.Text, slot));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;
        G9CPostgresSlot.Check(slot, reader.IsDBNull(0) ? null : reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetString(2));
        return new G9CPostgresSlot(reader.GetBoolean(3), reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5));
    }

    /// <summary>
    ///     Makes sure the slot exists, is this installation's and has not lost WAL. When it is not the healthy one this installation
    ///     recorded, changes of guarded tables may be in no slot: the rescan that repairs it, the slot's name and the old slot to drop are
    ///     committed first, so a process that dies right after creating the slot hides nothing.
    /// </summary>
    private async Task EnsureSlotAsync(NpgsqlConnection connection, bool dependent, bool starting, CancellationToken cancellationToken)
    {
        var slot = _options.Wal.SlotName;
        var recorded = await NullableTextAsync(connection, $"SELECT wal_slot FROM {_schema}.install WHERE id = 1", cancellationToken).ConfigureAwait(false);
        var same = string.Equals(recorded, slot, StringComparison.Ordinal);
        if (!starting && !same)
        {
            throw new G9CSyncException(G9SyncErrorCodes.ModelInvalid,
                $"Another node changed this installation's capture to {(recorded is null ? "triggers" : $"slot '{recorded}'")}; this process was started with slot '{slot}'. " +
                "Restart it with the same settings. Its pushes go on; it no longer records other writers.");
        }

        var state = await ReadSlotAsync(connection, slot, cancellationToken).ConfigureAwait(false);
        _readByOthers |= state is { Active: true };

        // A slot somebody reads is for that reader to judge (ADR-0118): one that fell behind ('unreserved') may still catch up, and PostgreSQL
        // ends the reader of a slot it invalidates, which then comes back here.
        if (same && state is { Healthy: true } or { Active: true }) return;

        await ExecuteAsync(connection, null,
            $"UPDATE {_schema}.install SET wal_rescan_pending = wal_rescan_pending OR @g9_gap, wal_rescan_seq = wal_rescan_seq + CASE WHEN @g9_gap THEN 1 ELSE 0 END, " +
            "wal_drop_slots = array_remove(CASE WHEN wal_slot IS NULL THEN wal_drop_slots ELSE array_append(array_remove(wal_drop_slots, wal_slot), wal_slot) END, @g9_slot), " +
            "wal_slot = @g9_slot WHERE id = 1", cancellationToken,
            P("g9_gap", NpgsqlDbType.Boolean, dependent), P("g9_slot", NpgsqlDbType.Text, slot)).ConfigureAwait(false);
        if (state is { Healthy: true }) return;

        if (state is not null && await DropSlotAsync(connection, slot, TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false) is { } reason)
        {
            // 'unreserved' or 'lost': the WAL it needed is gone.
            throw new G9CSyncException(G9SyncErrorCodes.ServerError, $"Replication slot '{slot}' is '{state.WalStatus}' and could not be replaced: {reason}.");
        }

        await using (var replication = new LogicalReplicationConnection(ReplicationConnectionString))
        {
            await replication.Open(cancellationToken).ConfigureAwait(false);
            await replication.CreatePgOutputReplicationSlot(slot, cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        LogSlotCreated(_logger, slot, dependent);
    }

    /// <summary>
    ///     Drops a slot of THIS database; null when it is gone, else why not. Through the replication connection, whose role has the
    ///     REPLICATION attribute anyway; the application's role is only tried after it.
    /// </summary>
    private async Task<string?> DropSlotAsync(NpgsqlConnection connection, string slot, TimeSpan patience, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            // By database, never by name alone: a restored copy remembers the slot of the database it was made from.
            bool? active = null;
            await using (var command = Command(connection, null, "SELECT active FROM pg_replication_slots WHERE slot_name = @g9_slot AND database = current_database()"))
            {
                command.Parameters.Add(P("g9_slot", NpgsqlDbType.Text, slot));
                active = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as bool?;
            }

            if (active is null) return null;
            var reason = "another process is reading it";
            if (active == false)
            {
                try
                {
                    await using var replication = new LogicalReplicationConnection(ReplicationConnectionString);
                    await replication.Open(cancellationToken).ConfigureAwait(false);
                    await replication.DropReplicationSlot(slot, wait: false, cancellationToken).ConfigureAwait(false);
                    LogSlotDropped(_logger, slot);
                    return null;
                }
                catch (PostgresException exception) when (exception.SqlState is PostgresErrorCodes.ObjectInUse or PostgresErrorCodes.UndefinedObject)
                {
                    reason = exception.MessageText;
                }
                catch (Exception exception) when (exception is NpgsqlException or System.Net.Sockets.SocketException or TimeoutException or ArgumentException or InvalidOperationException)
                {
                    try
                    {
                        await ExecuteAsync(connection, null, "SELECT pg_drop_replication_slot(@g9_slot)", cancellationToken, P("g9_slot", NpgsqlDbType.Text, slot)).ConfigureAwait(false);
                        LogSlotDropped(_logger, slot);
                        return null;
                    }
                    catch (PostgresException second)
                    {
                        return $"the replication connection failed ({exception.Message}) and the application's role may not ({second.MessageText})";
                    }
                }
            }

            if (stopwatch.Elapsed >= patience) return reason;
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     The slot holds changes older than the publication: somebody dropped the publication and it was made again. PostgreSQL before 18
    ///     fails on them for ever, so the slot is given up as a gap (ADR-0118); the next attach makes a new one and rescans.
    /// </summary>
    internal async Task GiveUpUndecodableSlotAsync(CancellationToken cancellationToken)
    {
        var slot = _options.Wal.SlotName;
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transition = await LockTransitionAsync(connection, cancellationToken).ConfigureAwait(false);
        var ours = await ScalarAsync<bool>(connection, null,
            $"SELECT EXISTS (SELECT 1 FROM {_schema}.install WHERE id = 1 AND wal_slot = @g9_slot) AND EXISTS (SELECT 1 FROM pg_publication WHERE pubname = @g9_name)", cancellationToken,
            P("g9_slot", NpgsqlDbType.Text, slot), P("g9_name", NpgsqlDbType.Text, _options.Wal.PublicationName)).ConfigureAwait(false);
        if (!ours || await ReadSlotAsync(connection, slot, cancellationToken).ConfigureAwait(false) is null) return;

        await ExecuteAsync(connection, null, RequestRescanSql, cancellationToken).ConfigureAwait(false);
        LogSlotUndecodable(_logger, slot, _options.Wal.PublicationName);
        if (await DropSlotAsync(connection, slot, TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false) is { } reason) LogSlotNotDropped(_logger, slot, reason);
    }

    /// <summary>Drops the slots this installation stopped using; returns how many are left, because a process still reads them.</summary>
    private async Task<int> DropListedSlotsAsync(NpgsqlConnection connection, TimeSpan patience, CancellationToken cancellationToken)
    {
        var slots = await ReadTextsAsync(connection, null, $"SELECT s FROM {_schema}.install, unnest(wal_drop_slots) AS s WHERE id = 1 AND s IS DISTINCT FROM wal_slot", cancellationToken)
            .ConfigureAwait(false);
        var left = 0;
        foreach (var slot in slots)
        {
            if (await DropSlotAsync(connection, slot, patience, cancellationToken).ConfigureAwait(false) is { } reason)
            {
                LogSlotNotDropped(_logger, slot, reason);
                left++;
                continue;
            }

            await ExecuteAsync(connection, null, $"UPDATE {_schema}.install SET wal_drop_slots = array_remove(wal_drop_slots, @g9_slot) WHERE id = 1", cancellationToken,
                P("g9_slot", NpgsqlDbType.Text, slot)).ConfigureAwait(false);
        }

        return left;
    }

    /// <summary>The background's turn at <see cref="DropListedSlotsAsync" />.</summary>
    internal async Task<int> DropOldSlotsAsync(CancellationToken cancellationToken)
    {
        EnsureInitialized();
        if (!_walInstalled) return 0;
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        if (await ScalarAsync<bool>(connection, null, $"SELECT wal_drop_slots = '{{}}' FROM {_schema}.install WHERE id = 1", cancellationToken).ConfigureAwait(false)) return 0;
        await using var transition = await LockTransitionAsync(connection, cancellationToken).ConfigureAwait(false);
        return await DropListedSlotsAsync(connection, TimeSpan.Zero, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Completes when <see cref="InitializeAsync" /> has succeeded.</summary>
    internal Task WaitUntilReadyAsync(CancellationToken cancellationToken) => _ready.Task.WaitAsync(cancellationToken);

    /// <summary>
    ///     One node at a time changes how this installation captures. A session lock, because the change spans many transactions; polled, so
    ///     waiting for a node that seeds large tables meets no command timeout. It ends with the session when the process dies.
    /// </summary>
    private async Task<TransitionLock> LockTransitionAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        var name = "g9sync:transition:" + _options.Schema;
        for (var attempt = 0; ; attempt++)
        {
            if (await ScalarAsync<bool>(connection, null, "SELECT pg_try_advisory_lock(hashtext(@g9_lock))", cancellationToken, P("g9_lock", NpgsqlDbType.Text, name))
                    .ConfigureAwait(false))
            {
                return new TransitionLock(connection, name);
            }

            if (attempt == 50) LogTransitionWaits(_logger, _options.Schema);
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class TransitionLock(NpgsqlConnection connection, string name) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            // Explicit: the pool resets a session only when it is used again. A broken connection has already released it.
            if (connection.FullState != System.Data.ConnectionState.Open) return;
            try
            {
                await using var command = new NpgsqlCommand("SELECT pg_advisory_unlock(hashtext(@g9_lock))", connection);
                command.Parameters.Add(P("g9_lock", NpgsqlDbType.Text, name));
                await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (NpgsqlException)
            {
                NpgsqlConnection.ClearPool(connection);
            }
        }
    }

    // ================================================================ seeding and rescans

    /// <summary>
    ///     Column hashes for tracked rows that lack them or have another script's, and - with <paramref name="baseline" /> - a baseline for
    ///     rows that were never tracked. Versions do not move and nothing is delivered: the baseline describes rows devices already hold at
    ///     version 0. Without it, a device's first edit of such a row would look like a conflict to the push pre-check. Triggers record
    ///     every writer while this runs, so a row somebody changes meanwhile is theirs. <paramref name="oldColumns" />: see
    ///     <see cref="PgCaptureSql.WalRehashRange" />.
    /// </summary>
    private async Task SeedTableAsync(NpgsqlConnection connection, PgTable table, string[]? oldColumns, bool baseline, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var rows = 0L;
        string? after = null;
        var key = table.Key.Quoted;

        while (true)
        {
            string? upto;
            await using (var page = Command(connection, null,
                             // No max() aggregate exists for uuid, so the page's last key is taken by ordering.
                             $"SELECT p.key_value::text FROM (SELECT t.{key} AS key_value FROM {table.BaseName} AS t " +
                             $"WHERE (@g9_after::text IS NULL OR t.{key} > @g9_after) ORDER BY t.{key} LIMIT {WalPageSize}) AS p " +
                             "ORDER BY p.key_value DESC LIMIT 1"))
            {
                page.Parameters.Add(KeyParameterOrNull("g9_after", table, after));
                upto = await page.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
            }

            if (upto is null) break;
            var first = after;

            var last = upto;
            rows += await YieldingAsync(connection, async transaction =>
            {
                var written = 0;

                // Lock, then read in a new statement - as every writer of tracking rows does (RecordKeysAsync).
                string[] steps = baseline
                    ? [PgCaptureSql.WalLockRange(table), PgCaptureSql.WalRehashRange(table, oldColumns), PgCaptureSql.WalSeedRange(table, _schema)]
                    : [PgCaptureSql.WalLockRange(table), PgCaptureSql.WalRehashRange(table, oldColumns)];
                foreach (var step in steps)
                {
                    await using var command = Command(connection, transaction, step);
                    command.Parameters.Add(KeyParameterOrNull("g9_after", table, first));
                    command.Parameters.Add(KeyParameter("g9_upto", table, last));
                    written += Math.Max(0, await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false));
                }

                return written;
            }, cancellationToken).ConfigureAwait(false);

            after = upto;
        }

        LogTableSeeded(_logger, table.Model.LogicalName, rows, stopwatch.ElapsedMilliseconds);
    }

    /// <summary>
    ///     Recovery after a capture gap: records the current state of every key, so rows changed, added or deleted while no
    ///     slot was recording reach devices through ordinary pulls. Unchanged rows are skipped by their hashes, so only the
    ///     gap moves - no device has to resynchronise everything. A gap reported while this ran is repaired by another round.
    /// </summary>
    internal async Task<long> RescanPendingAsync(CancellationToken cancellationToken)
    {
        EnsureInitialized();
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var recorded = 0L;
        while (await IsRescanPendingAsync(connection, cancellationToken).ConfigureAwait(false))
        {
            var request = await ScalarAsync<long>(connection, null, $"SELECT wal_rescan_seq FROM {_schema}.install WHERE id = 1", cancellationToken).ConfigureAwait(false);
            recorded += await RescanAsync(connection, _tables.Values.OrderBy(t => t.Model.Order), cancellationToken).ConfigureAwait(false);
            await ExecuteAsync(connection, null, $"UPDATE {_schema}.install SET wal_rescan_pending = false WHERE id = 1 AND wal_rescan_seq = @g9_seq", cancellationToken,
                P("g9_seq", NpgsqlDbType.Bigint, request)).ConfigureAwait(false);
        }

        return recorded;
    }

    private async Task<long> RescanAsync(NpgsqlConnection connection, IEnumerable<PgTable> tables, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        long recorded = 0;
        foreach (var table in tables)
        {
            var key = table.Key.Quoted;
            string? after = null;
            while (true)
            {
                // Each side is limited BEFORE the union (LES-0122): without that every page sorted all the keys that were left.
                var keys = await ReadTextsAsync(connection, null,
                    $"SELECT u.key_value::text FROM ((SELECT t.{key} AS key_value FROM {table.BaseName} AS t WHERE (@g9_after::text IS NULL OR t.{key} > @g9_after) ORDER BY t.{key} LIMIT {WalPageSize}) " +
                    $"UNION (SELECT k.{key} FROM {table.TrackingName} AS k WHERE NOT k.deleted AND (@g9_after::text IS NULL OR k.{key} > @g9_after) ORDER BY k.{key} LIMIT {WalPageSize})) AS u " +
                    $"ORDER BY u.key_value LIMIT {WalPageSize}", cancellationToken, KeyParameterOrNull("g9_after", table, after)).ConfigureAwait(false);
                if (keys.Count == 0) break;

                // Compared without a lock; only what differs is locked and recorded.
                var differing = await ReadTextsAsync(connection, null, PgCaptureSql.WalDifferingKeys(table), cancellationToken,
                    P("g9_keys", NpgsqlDbType.Array | NpgsqlDbType.Text, keys.ToArray())).ConfigureAwait(false);
                if (differing.Count > 0) recorded += await RecordKeysAsync(table, differing, DateTime.UtcNow, cancellationToken).ConfigureAwait(false);
                after = keys[^1];
                if (keys.Count < WalPageSize) break;
            }
        }

        LogRescanned(_logger, recorded, stopwatch.ElapsedMilliseconds);
        G9CPostgresWalTelemetry.Rescans.Add(1);
        return recorded;
    }

    /// <summary>
    ///     Called by the consumer before every attach: re-creates a missing or invalidated slot and, when that means changes
    ///     went unrecorded, schedules a rescan. Idempotent and cheap when the slot is healthy.
    /// </summary>
    internal async Task EnsureSlotForConsumerAsync(CancellationToken cancellationToken)
    {
        EnsureInitialized();
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transition = await LockTransitionAsync(connection, cancellationToken).ConfigureAwait(false);
        var states = await ReadTableStatesAsync(connection, cancellationToken).ConfigureAwait(false);
        await EnsureSlotAsync(connection, states.Values.Any(s => s.Guarded || s.OldColumns is not null), starting: false, cancellationToken).ConfigureAwait(false);
    }

    // ================================================================ readiness

    /// <summary>The last failure of this process's consumer or rescan; null while it streams.</summary>
    internal string? ConsumerError { get; set; }

    /// <summary>
    ///     How capture is doing, for a host's health check and for "is it safe to go on" after a start (ADR-0117). Answers from the
    ///     database, so every node gives the same answer whichever of them reads the slot. Never throws because the store has not started:
    ///     it is then simply not ready.
    /// </summary>
    public async Task<G9CPostgresCaptureStatus> GetCaptureStatusAsync(CancellationToken cancellationToken = default)
    {
        var status = new G9CPostgresCaptureStatus
        {
            Mode = _options.CaptureMode, IsInitialized = _ready.Task.IsCompletedSuccessfully, SlotName = IsWalMode ? _options.Wal.SlotName : null, LastConsumerError = ConsumerError
        };
        if (!_initialized || !_walInstalled) return status with { IsReady = status.IsInitialized && !IsWalMode };

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (var command = Command(connection, null, $"""
                         SELECT i.wal_rescan_pending, i.wal_drop_slots,
                                ARRAY(SELECT t.schema_name || '.' || t.table_name FROM {_schema}.tables AS t WHERE t.table_id = ANY (@g9_ids) AND NOT t.wal_seeded ORDER BY 1),
                                s.slot_name IS NOT NULL, coalesce(s.active, false), s.wal_status,
                                pg_wal_lsn_diff(pg_current_wal_lsn(), s.restart_lsn)::bigint, s.safe_wal_size
                         FROM {_schema}.install AS i
                         LEFT JOIN pg_replication_slots AS s ON s.slot_name = @g9_slot AND s.database = current_database()
                         WHERE i.id = 1
                         """))
        {
            command.Parameters.Add(P("g9_ids", NpgsqlDbType.Array | NpgsqlDbType.Integer, IsWalMode ? _byId.Keys.ToArray() : []));
            command.Parameters.Add(P("g9_slot", NpgsqlDbType.Text, status.SlotName));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            status = status with
            {
                IsRescanPending = reader.GetBoolean(0),
                SlotsToDrop = reader.GetFieldValue<string[]>(1),
                TablesWithoutBaseline = reader.GetFieldValue<string[]>(2),
                SlotExists = reader.GetBoolean(3),
                IsSlotActive = reader.GetBoolean(4),
                WalStatus = reader.IsDBNull(5) ? null : reader.GetString(5),
                RetainedWalBytes = reader.IsDBNull(6) ? null : reader.GetInt64(6),
                SafeWalBytes = reader.IsDBNull(7) ? null : reader.GetInt64(7)
            };
        }

        return status with
        {
            IsReady = status.IsInitialized && (!IsWalMode || (status is { SlotExists: true, IsSlotActive: true, IsRescanPending: false, WalStatus: "reserved" or "extended" }
                                     && status.TablesWithoutBaseline.Count == 0))
        };
    }

    // ================================================================ the consumer's write

    /// <summary>
    ///     Records one source transaction's changes and announces them. The caller confirms the WAL position only after this
    ///     returns (LES-0015). The event KIND is deliberately not used - see <see cref="RecordKeysAsync" />.
    /// </summary>
    internal async Task<int> ApplyWalBatchAsync(G9CChangeBatch batch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(batch);
        EnsureInitialized();
        if (batch.Rows.Count == 0) return 0;

        var byTable = new Dictionary<PgTable, List<string>>();
        foreach (var row in batch.Rows)
        {
            if (!_byLogical.TryGetValue(row.TableLogicalName, out var table)) continue;
            if (!byTable.TryGetValue(table, out var keys)) byTable[table] = keys = [];
            keys.Add(row.Key);
        }

        var written = 0;
        foreach (var (table, keys) in byTable.OrderBy(pair => pair.Key.Model.Order))
        {
            written += await RecordKeysAsync(table, keys, batch.CommitTimestampUtc, cancellationToken).ConfigureAwait(false);
        }

        return written;
    }

    /// <summary>
    ///     Records each key's CURRENT state - present or deleted, with its column hashes - and skips keys whose synced columns
    ///     did not change. That makes redelivery idempotent, folds a later change already visible in the table into this one,
    ///     and skips updates that touched no synced column, exactly as the triggers do.
    ///     <para>
    ///         The tracking rows are locked FIRST and the state is read by the next statement (ADR-0117). In one statement the image could be
    ///         older than a push that committed while it waited for the row: it put the old hashes over the push's, or a live row over the
    ///         push's delete - for good, because the consumer skips the push's own transaction. Keys nobody tracked yet are inserted in a
    ///         transaction of their own and yield to whoever was faster; those are then recorded like the others.
    ///     </para>
    /// </summary>
    private async Task<int> RecordKeysAsync(PgTable table, IReadOnlyList<string> keys, DateTime changedAtUtc, CancellationToken cancellationToken)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var (changed, tracked) = await RecordTrackedKeysAsync(connection, table, keys, changedAtUtc, cancellationToken).ConfigureAwait(false);
        var untracked = keys.Except(tracked, StringComparer.Ordinal).ToArray();
        if (untracked.Length == 0) return changed;

        var inserted = await YieldingAsync(connection, transaction =>
            RecordAsync(connection, transaction, table, PgCaptureSql.WalRecordNewKeys(table, _schema), untracked, changedAtUtc, cancellationToken), cancellationToken).ConfigureAwait(false);

        if (inserted < untracked.Length)
        {
            var (late, _) = await RecordTrackedKeysAsync(connection, table, untracked, changedAtUtc, cancellationToken).ConfigureAwait(false);
            changed += late;
        }

        return changed + inserted;
    }

    /// <summary>Locks the keys that have a tracking row and records their current state; returns how many changed and which were tracked.</summary>
    private Task<(int Changed, IReadOnlyList<string> Tracked)> RecordTrackedKeysAsync(NpgsqlConnection connection, PgTable table, IReadOnlyList<string> keys,
        DateTime changedAtUtc, CancellationToken cancellationToken) => YieldingAsync<(int, IReadOnlyList<string>)>(connection, async transaction =>
    {
        var tracked = await ReadTextsAsync(connection, transaction, PgCaptureSql.WalLockKeys(table), cancellationToken,
            P("g9_keys", NpgsqlDbType.Array | NpgsqlDbType.Text, keys.ToArray())).ConfigureAwait(false);
        var changed = tracked.Count == 0
            ? 0
            : await RecordAsync(connection, transaction, table, PgCaptureSql.WalRecordKeys(table, _schema), tracked, changedAtUtc, cancellationToken).ConfigureAwait(false);
        return (changed, tracked);
    }, cancellationToken);

    /// <summary>
    ///     A transaction that locks many tracking rows beside writers that lock them in any order. It gives way: it never waits for one of them
    ///     longer than PostgreSQL's deadlock check takes (1 s by default), so in a deadlock the victim is always this transaction, which
    ///     simply runs again, and never the application's (LES-0120).
    /// </summary>
    private async Task<T> YieldingAsync<T>(NpgsqlConnection connection, Func<NpgsqlTransaction, Task<T>> work, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                await ExecuteAsync(connection, transaction, "SET LOCAL lock_timeout = '300ms'", cancellationToken).ConfigureAwait(false);
                var result = await work(transaction).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return result;
            }
            catch (PostgresException exception) when (exception.SqlState is PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.DeadlockDetected)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(1000, 20 * attempt)), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<int> RecordAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, PgTable table, string sql, IReadOnlyList<string> keys,
        DateTime changedAtUtc, CancellationToken cancellationToken)
    {
        int changed;
        await using (var command = Command(connection, transaction, sql))
        {
            command.Parameters.Add(P("g9_keys", NpgsqlDbType.Array | NpgsqlDbType.Text, keys.ToArray()));
            command.Parameters.Add(P("g9_changed_at", NpgsqlDbType.TimestampTz, DateTime.SpecifyKind(changedAtUtc, DateTimeKind.Utc)));
            changed = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (changed > 0)
        {
            // Same channel and payload as the triggers, so devices are poked exactly as in trigger mode.
            await ExecuteAsync(connection, transaction, "SELECT pg_notify(@g9_channel, @g9_table)", cancellationToken,
                P("g9_channel", NpgsqlDbType.Text, _options.NotificationChannel),
                P("g9_table", NpgsqlDbType.Text, table.Model.LogicalName)).ConfigureAwait(false);
        }

        return changed;
    }

    private async Task<List<string>> ReadTextsAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql, CancellationToken cancellationToken,
        params NpgsqlParameter[] parameters)
    {
        await using var command = Command(connection, transaction, sql);
        command.Parameters.AddRange(parameters);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var keys = new List<string>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) keys.Add(reader.GetString(0));
        return keys;
    }

    // ================================================================ the push's pre-check

    /// <summary>
    ///     Marks this transaction as a G9SyncData push in the WAL, so the consumer skips rows the push already tracked. An
    ///     optimisation only: the consumer would find their hashes equal and skip them anyway.
    /// </summary>
    private async Task EmitPushMarkerAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid clientId, CancellationToken ct)
    {
        await ExecuteAsync(connection, transaction, "SELECT pg_logical_emit_message(true, @g9_prefix, @g9_client)", ct,
            P("g9_prefix", NpgsqlDbType.Text, G9CChangeMessages.PushPrefix),
            P("g9_client", NpgsqlDbType.Text, clientId.ToString())).ConfigureAwait(false);
    }

    /// <summary>
    ///     Locks the rows the push will check and records their current state in its own transaction (ADR-0028). After this the
    ///     tracking rows the conflict check reads describe every committed change to those rows - whether or not the consumer
    ///     has reached it - and nothing can change them until the push finishes. Push correctness therefore never waits for, or
    ///     depends on, the consumer.
    /// </summary>
    private async Task LockAndRecordCurrentStateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, PgTable table, string stage,
        CancellationToken ct)
    {
        await LockStagedRowsAsync(connection, transaction, table, stage, ct).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, PgCaptureSql.WalRecordStaged(table, _schema, stage), ct,
            P("g9_changed_at", NpgsqlDbType.TimestampTz, DateTime.UtcNow)).ConfigureAwait(false);
    }

    /// <summary>
    ///     Locks the existing rows a push is about to check, in key order (LES-0073). Sorted, so two pushes - and a push and the WAL
    ///     consumer - never deadlock on the rows of one table. <c>FOR NO KEY UPDATE</c>: it waits for, and then excludes, every other
    ///     writer of these rows (an update holds the same lock, a delete a stronger one), but not a push inserting rows that merely
    ///     reference them - a foreign-key check takes only <c>FOR KEY SHARE</c>, which this lock does not block.
    /// </summary>
    private Task LockStagedRowsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, PgTable table, string stage, CancellationToken ct) =>
        LockRowsAsync(connection, transaction, table, [stage], ct);

    /// <summary>Locks the existing rows of <paramref name="table" /> named by any of <paramref name="stages" />, in ONE key order.</summary>
    private async Task LockRowsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, PgTable table, IReadOnlyList<string> stages, CancellationToken ct)
    {
        if (stages.Count == 0) return;
        var key = table.Key.Quoted;
        var keys = string.Join(" UNION ALL ", stages.Select(stage => $"SELECT s.g9_key FROM {stage} AS s WHERE s.g9_action = 1"));
        await ExecuteAsync(connection, transaction,
            $"SELECT 1 FROM {table.BaseName} AS t WHERE t.{key} IN ({keys}) ORDER BY t.{key} FOR NO KEY UPDATE OF t", ct).ConfigureAwait(false);
    }

    // ================================================================ waiting for capture (applications and tests)

    /// <summary>
    ///     Waits until the WAL consumer has recorded every transaction committed before this call, and until no capture gap waits for its
    ///     rescan. Useful after a server-side
    ///     write whose rows should reach devices on the very next pull; pushes never need it. Returns immediately in trigger
    ///     mode, where committed means tracked.
    /// </summary>
    /// <exception cref="TimeoutException">The consumer did not confirm within <paramref name="timeout" />.</exception>
    public async Task WaitForCaptureAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (!IsWalMode) return;
        EnsureInitialized();

        var stopwatch = Stopwatch.StartNew();
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var nonces = new List<Guid>();
        var guarded = OwnHashes(transitional: false);
        while (stopwatch.Elapsed < timeout)
        {
            // Re-emit per attempt, so a consumer that attaches late still answers one of them. ANY answer counts: all were written after this
            // call began. Waiting for the newest alone never ended while the consumer was further behind than one attempt (LES-0121).
            var nonce = Guid.NewGuid();
            nonces.Add(nonce);
            await ExecuteAsync(connection, null, "SELECT pg_logical_emit_message(false, @g9_prefix, @g9_nonce)", cancellationToken,
                P("g9_prefix", NpgsqlDbType.Text, G9CChangeMessages.SyncPointPrefix),
                P("g9_nonce", NpgsqlDbType.Text, nonce.ToString())).ConfigureAwait(false);

            var attemptEnds = stopwatch.Elapsed + TimeSpan.FromMilliseconds(750);
            var delay = TimeSpan.FromMilliseconds(2);
            while (stopwatch.Elapsed < attemptEnds && stopwatch.Elapsed < timeout)
            {
                if (await ScalarAsync<bool>(connection, null, $"SELECT EXISTS (SELECT 1 FROM {_schema}.wal_sync_points WHERE nonce = ANY (@g9_nonces))",
                        cancellationToken, P("g9_nonces", NpgsqlDbType.Array | NpgsqlDbType.Uuid, nonces.ToArray())).ConfigureAwait(false)
                    && !await ScalarAsync<bool>(connection, null,
                        $"SELECT wal_rescan_pending OR EXISTS (SELECT 1 FROM {_schema}.tables WHERE NOT wal_seeded AND capture_hash = ANY (@g9_hashes)) FROM {_schema}.install WHERE id = 1",
                        cancellationToken, P("g9_hashes", NpgsqlDbType.Array | NpgsqlDbType.Text, guarded)).ConfigureAwait(false))
                {
                    G9CPostgresWalTelemetry.CaptureWait.Record(stopwatch.Elapsed.TotalMilliseconds);
                    return;
                }

                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                delay = TimeSpan.FromMilliseconds(Math.Min(50, delay.TotalMilliseconds * 2));
            }
        }

        throw new TimeoutException($"The G9SyncData WAL consumer did not confirm capture within {timeout.TotalSeconds:0.#} s. " +
                                   "GetCaptureStatusAsync tells whether the slot is read and whether a rescan is still pending.");
    }

    /// <summary>Answers a sync point. Idempotent: a redelivered marker is simply recorded again.</summary>
    internal async Task RecordSyncPointAsync(Guid nonce, CancellationToken cancellationToken)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(connection, null,
            $"INSERT INTO {_schema}.wal_sync_points (nonce) VALUES (@g9_nonce) ON CONFLICT (nonce) DO NOTHING", cancellationToken,
            P("g9_nonce", NpgsqlDbType.Uuid, nonce)).ConfigureAwait(false);
    }

    internal async Task<int> PurgeSyncPointsAsync(TimeSpan retention, CancellationToken cancellationToken)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Command(connection, null, $"DELETE FROM {_schema}.wal_sync_points WHERE seen_at < now() - @g9_age");
        command.Parameters.Add(P("g9_age", NpgsqlDbType.Interval, retention));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads a text value that may be NULL (the store's ScalarAsync helper rejects DBNull by design).</summary>
    private async Task<string?> NullableTextAsync(NpgsqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = Command(connection, null, sql);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
    }

    /// <summary>A key parameter that may be NULL. The NULL must still carry the key's type, or a comparison with the key column fails to resolve.</summary>
    private static NpgsqlParameter KeyParameterOrNull(string name, PgTable table, string? key) =>
        key is not null
            ? KeyParameter(name, table, key)
            : new NpgsqlParameter(name, table.KeyStagingDbType) { Value = DBNull.Value };

    [LoggerMessage(EventId = 7310, Level = LogLevel.Information, Message = "G9SyncData publication '{Publication}' covers {TableCount} table(s)")]
    private static partial void LogPublicationReady(ILogger logger, string publication, int tableCount);

    [LoggerMessage(EventId = 7311, Level = LogLevel.Warning,
        Message = "G9SyncData created replication slot '{SlotName}' (capture gap: {Gap}); a gap is repaired by a rescan")]
    private static partial void LogSlotCreated(ILogger logger, string slotName, bool gap);

    [LoggerMessage(EventId = 7312, Level = LogLevel.Information, Message = "G9SyncData seeded {Table}: {Rows} row(s) in {ElapsedMs} ms")]
    private static partial void LogTableSeeded(ILogger logger, string table, long rows, long elapsedMs);

    [LoggerMessage(EventId = 7313, Level = LogLevel.Warning, Message = "G9SyncData rescan after a capture gap recorded {Rows} changed row(s) in {ElapsedMs} ms")]
    private static partial void LogRescanned(ILogger logger, long rows, long elapsedMs);

    [LoggerMessage(EventId = 7314, Level = LogLevel.Warning, Message = "G9SyncData runs in trigger mode again; what slot '{SlotName}' still held was recorded by {How}")]
    private static partial void LogWalDisabled(ILogger logger, string slotName, string how);

    [LoggerMessage(EventId = 7315, Level = LogLevel.Information, Message = "G9SyncData dropped replication slot '{SlotName}', which this installation no longer uses")]
    private static partial void LogSlotDropped(ILogger logger, string slotName);

    [LoggerMessage(EventId = 7316, Level = LogLevel.Warning,
        Message = "G9SyncData could not drop replication slot '{SlotName}': {Reason}. It stays listed and is tried again; until then it retains WAL")]
    private static partial void LogSlotNotDropped(ILogger logger, string slotName, string reason);

    [LoggerMessage(EventId = 7317, Level = LogLevel.Warning,
        Message = "G9SyncData keeps recording every writer of {Table} through triggers: {Reason}")]
    private static partial void LogStillTransitional(ILogger logger, string table, string reason);

    [LoggerMessage(EventId = 7318, Level = LogLevel.Information, Message = "G9SyncData waits for another node that is changing the capture mode of schema {Schema}")]
    private static partial void LogTransitionWaits(ILogger logger, string schema);

    [LoggerMessage(EventId = 7319, Level = LogLevel.Warning, Message = "G9SyncData could not read slot '{SlotName}' to its end; the tables are compared instead")]
    private static partial void LogDrainFailed(ILogger logger, Exception? exception, string slotName);

    [LoggerMessage(EventId = 7325, Level = LogLevel.Warning,
        Message = "G9SyncData gives up replication slot '{SlotName}': publication '{Publication}' was dropped and made again, and the changes before it cannot be decoded. A new slot and a rescan repair it")]
    private static partial void LogSlotUndecodable(ILogger logger, string slotName, string publication);

    [LoggerMessage(EventId = 7324, Level = LogLevel.Warning,
        Message = "PostgreSQL {Version} has a defect that makes logical decoding very slow, or run out of memory, when many devices push at once. Update to the next minor release before using WAL capture in production")]
    private static partial void LogSlowDecoding(ILogger logger, string version);

    [LoggerMessage(EventId = 7323, Level = LogLevel.Information, Message = "G9SyncData captures {Table} through the write-ahead log")]
    private static partial void LogTableLive(ILogger logger, string table);
}
