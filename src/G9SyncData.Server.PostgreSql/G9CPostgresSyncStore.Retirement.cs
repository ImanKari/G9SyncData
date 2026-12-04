using System.Globalization;
using G9SyncData.Server.PostgreSql.Internal;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace G9SyncData.Server.PostgreSql;

/// <summary>Retiring the capture of tables that left the model (ADR-0088).</summary>
public sealed partial class G9CPostgresSyncStore
{
    private static readonly string[] CaptureFunctionSuffixes = ["__ins", "__upd", "__del", "__trunc"];

    /// <summary>
    ///     Retires the capture of registered tables that are NOT in this store's model: the library's triggers on the base table, then its
    ///     four capture functions, then its tracking and key-set tables, its cached key sets and its registration. The base table and its
    ///     rows are never touched. A dry run unless <see cref="G9CPostgresRetirementOptions.Apply" /> is set; one transaction per table, so
    ///     a table that cannot be retired now (a recently seen node, queued effects, a lock, permissions) is skipped and reported while the
    ///     others proceed. Running it again does nothing more. Never automatic.
    /// </summary>
    /// <remarks>
    ///     Stop or upgrade every server node of 1.5.29 or older whose model still has the table first: only 1.5.30+ nodes record what they
    ///     sync. A table registered again later is a NEW table - a new id, and a removal horizon that sends every older cursor through
    ///     reconcile or resync - because its writes while retired were not captured.
    /// </remarks>
    public async Task<G9CPostgresRetirementResult> RetireTablesOutsideModelAsync(G9CPostgresRetirementOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new G9CPostgresRetirementOptions();
        ArgumentOutOfRangeException.ThrowIfLessThan(options.QuietPeriod, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.LockTimeout, TimeSpan.Zero);
        EnsureInitialized();
        if (!_retirementInstalled)
        {
            throw new G9CSyncException(G9SyncErrorCodes.ModelInvalid,
                $"The install in schema {_schema} predates retirement (1.5.30). Re-apply the script from GenerateInstallScriptAsync, or start a node with AutoInstall on.");
        }

        var result = new G9CPostgresRetirementResult { Applied = options.Apply };
        var registered = new List<(int Id, string Schema, string Name)>();
        await using (var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        await using (var command = Command(connection, null, $"SELECT table_id, schema_name, table_name FROM {_schema}.tables ORDER BY table_id"))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) registered.Add((reader.GetInt32(0), reader.GetString(1), reader.GetString(2)));
        }

        var inModel = new HashSet<string>(_tables.Values.Select(t => t.Model.Schema + "." + t.Model.Name), StringComparer.Ordinal);
        var wanted = options.Tables is null ? null : new HashSet<string>(options.Tables, StringComparer.Ordinal);
        if (wanted is not null)
        {
            foreach (var name in wanted.Where(inModel.Contains).Order(StringComparer.Ordinal))
            {
                result.Tables.Add(new G9CPostgresRetiredTable
                {
                    Table = name, Outcome = G9EPostgresRetirementOutcome.SkippedInModel, Reason = "the table is in this store's model", BaseTableExists = true
                });
            }

            foreach (var name in wanted.Where(n => !inModel.Contains(n) && !registered.Any(r => r.Schema + "." + r.Name == n)).Order(StringComparer.Ordinal))
            {
                result.Tables.Add(new G9CPostgresRetiredTable
                {
                    Table = name, Outcome = G9EPostgresRetirementOutcome.NotRegistered, Reason = "no registered table has this name (already retired, or never captured)"
                });
            }
        }

        foreach (var (id, schema, name) in registered)
        {
            var logical = schema + "." + name;
            if (inModel.Contains(logical) || (wanted is not null && !wanted.Contains(logical))) continue;
            var entry = await RetireTableAsync(id, schema, name, options, cancellationToken).ConfigureAwait(false);
            result.Tables.Add(entry);
            if (!options.Apply) LogRetirementPlanned(_logger, entry.Table, entry.TableId, entry.Outcome, entry.Reason);
            else if (entry.Outcome == G9EPostgresRetirementOutcome.Retired) LogTableRetired(_logger, entry.Table, entry.TableId, entry.BaseTableExists, entry.Statements.Count);
            else LogRetirementSkipped(_logger, entry.Table, entry.TableId, entry.Outcome, entry.Reason);
        }

        return result;
    }

    private async Task<G9CPostgresRetiredTable> RetireTableAsync(int id, string schema, string name, G9CPostgresRetirementOptions options,
        CancellationToken cancellationToken)
    {
        var logical = schema + "." + name;
        var bare = PgNames.TrackingBare(schema, name);
        G9CPostgresRetiredTable Skip(G9EPostgresRetirementOutcome outcome, string reason, bool baseExists = false, DateTimeOffset? seen = null, long effects = 0,
            IReadOnlyList<string>? statements = null) =>
            new()
            {
                Table = logical, TableId = id, Outcome = outcome, Reason = reason, BaseTableExists = baseExists, LastSeenUtc = seen, PendingEffects = effects,
                Statements = statements ?? []
            };

        // Two registrations can derive the same object names (schema "a__b" + table "c" and schema "a" + table "b__c"): retiring one
        // would drop the capture of the other.
        if (_tables.Values.Any(t => string.Equals(t.TrackingBare, bare, StringComparison.Ordinal)))
        {
            return Skip(G9EPostgresRetirementOutcome.SkippedNameClash, $"its capture objects ({bare}) share their names with a table of the model");
        }

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        List<string> statements = [];
        var baseExists = false;
        DateTimeOffset? seen = null;
        try
        {
            if (options.Apply)
            {
                var timeout = Math.Max(1, (long)options.LockTimeout.TotalMilliseconds).ToString(CultureInfo.InvariantCulture);
                await ExecuteAsync(connection, transaction, $"SET LOCAL lock_timeout = '{timeout}ms'", cancellationToken).ConfigureAwait(false);

                // A node initialising holds this for its whole registration; never wait for it, and never run beside it.
                if (!await ScalarAsync<bool>(connection, transaction, "SELECT pg_try_advisory_xact_lock(hashtext(@g9_lock))", cancellationToken,
                        P("g9_lock", NpgsqlDbType.Text, "g9sync:install:" + _options.Schema)).ConfigureAwait(false))
                {
                    return Skip(G9EPostgresRetirementOutcome.SkippedBusy, "a server node is initialising; run again later");
                }
            }
            else
            {
                await ExecuteAsync(connection, transaction, "SET TRANSACTION READ ONLY", cancellationToken).ConfigureAwait(false);
            }

            double quietSeconds;
            await using (var command = Command(connection, transaction,
                             $"SELECT seen_at, extract(epoch FROM now() - seen_at)::float8 FROM {_schema}.tables WHERE table_id = @g9_id" +
                             (options.Apply ? " FOR UPDATE" : string.Empty)))
            {
                command.Parameters.Add(P("g9_id", NpgsqlDbType.Integer, id));
                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    return Skip(G9EPostgresRetirementOutcome.NotRegistered, "its registration was removed meanwhile");
                }

                seen = reader.GetFieldValue<DateTimeOffset>(0);
                quietSeconds = reader.GetDouble(1);
            }

            if (options.QuietPeriod > TimeSpan.Zero && quietSeconds < options.QuietPeriod.TotalSeconds)
            {
                return Skip(G9EPostgresRetirementOutcome.SkippedRecentlySeen,
                    $"a server node whose model has it was seen {FormatAge(quietSeconds)} ago, within the quiet period of {options.QuietPeriod}; " +
                    "stop or upgrade that node, or wait", seen: seen);
            }

            long effects;
            long failed;
            await using (var command = Command(connection, transaction,
                             $"SELECT count(*), count(*) FILTER (WHERE failed) FROM {_schema}.effects WHERE table_id = @g9_id"))
            {
                command.Parameters.Add(P("g9_id", NpgsqlDbType.Integer, id));
                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                effects = reader.GetInt64(0);
                failed = reader.GetInt64(1);
            }

            if (effects > 0)
            {
                return Skip(G9EPostgresRetirementOutcome.SkippedPendingWork,
                    $"{effects} upload effect(s) of it are queued ({failed} failed); they are never discarded - deliver or remove them first", seen: seen, effects: effects);
            }

            baseExists = await ScalarAsync<bool>(connection, transaction, "SELECT to_regclass(format('%I.%I', @g9_s::text, @g9_n::text)) IS NOT NULL",
                cancellationToken, P("g9_s", NpgsqlDbType.Text, schema), P("g9_n", NpgsqlDbType.Text, name)).ConfigureAwait(false);

            // Triggers first: whichever relation they are on, those whose function is one of this table's capture functions - so a trigger
            // of the application, or of another G9SyncData install in another schema, is never matched.
            var functions = CaptureFunctionSuffixes.Select(suffix => _schema + "." + PgNames.Quote(bare + suffix)).ToArray();
            await using (var command = Command(connection, transaction, """
                             SELECT t.tgname, n.nspname, c.relname
                             FROM pg_trigger AS t JOIN pg_class AS c ON c.oid = t.tgrelid JOIN pg_namespace AS n ON n.oid = c.relnamespace
                             WHERE NOT t.tgisinternal AND t.tgfoid IN (SELECT to_regprocedure(f || '()') FROM unnest(@g9_functions::text[]) AS f)
                             ORDER BY n.nspname, c.relname, t.tgname
                             """))
            {
                command.Parameters.Add(P("g9_functions", NpgsqlDbType.Array | NpgsqlDbType.Text, functions));
                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    statements.Add($"DROP TRIGGER {PgNames.Quote(reader.GetString(0))} ON {PgNames.Quote(reader.GetString(1))}.{PgNames.Quote(reader.GetString(2))}");
                }
            }

            foreach (var function in functions)
            {
                if (await ScalarAsync<bool>(connection, transaction, "SELECT to_regprocedure(@g9_f) IS NOT NULL", cancellationToken,
                        P("g9_f", NpgsqlDbType.Text, function + "()")).ConfigureAwait(false))
                {
                    statements.Add($"DROP FUNCTION {function}()");
                }
            }

            foreach (var table in new[] { _schema + "." + PgNames.Quote(bare), _schema + "." + PgNames.Quote(bare + "_keys") })
            {
                if (await ScalarAsync<bool>(connection, transaction, "SELECT to_regclass(@g9_t) IS NOT NULL", cancellationToken,
                        P("g9_t", NpgsqlDbType.Text, table)).ConfigureAwait(false))
                {
                    statements.Add($"DROP TABLE {table}");
                }
            }

            var idLiteral = id.ToString(CultureInfo.InvariantCulture);
            statements.Add($"DELETE FROM {_schema}.key_sets WHERE table_id = {idLiteral}");
            statements.Add($"DELETE FROM {_schema}.tables WHERE table_id = {idLiteral}");
            statements.Add($"INSERT INTO {_schema}.retired_tables (table_id, schema_name, table_name, base_table_existed, library_version) VALUES ({idLiteral}, " +
                           $"{PgNames.Literal(schema)}, {PgNames.Literal(name)}, {(baseExists ? "true" : "false")}, {PgNames.Literal(PgCaptureSql.LibraryVersion)})");

            if (!options.Apply)
            {
                return Skip(G9EPostgresRetirementOutcome.WouldRetire,
                    baseExists ? "outside the model, not seen recently, nothing queued; the base table keeps its rows" : "outside the model, not seen recently, nothing queued; the base table no longer exists",
                    baseExists, seen, 0, statements);
            }

            foreach (var statement in statements) await ExecuteAsync(connection, transaction, statement, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new G9CPostgresRetiredTable
            {
                Table = logical, TableId = id, Outcome = G9EPostgresRetirementOutcome.Retired, BaseTableExists = baseExists, LastSeenUtc = seen,
                Reason = baseExists ? "capture retired; the base table and its rows are untouched" : "capture retired; the base table no longer existed",
                Statements = statements
            };
        }
        catch (PostgresException exception) when (exception.SqlState is PostgresErrorCodes.LockNotAvailable)
        {
            return Skip(G9EPostgresRetirementOutcome.SkippedLockTimeout, $"a lock was not granted within {options.LockTimeout}; nothing changed, run again later",
                baseExists, seen, 0, statements);
        }
        catch (PostgresException exception) when (exception.SqlState is PostgresErrorCodes.InsufficientPrivilege)
        {
            return Skip(G9EPostgresRetirementOutcome.SkippedPermission, $"the role may not do it ({exception.MessageText}); nothing changed - the owner can run the statements",
                baseExists, seen, 0, statements);
        }
        catch (PostgresException exception)
        {
            return Skip(G9EPostgresRetirementOutcome.Failed, $"{exception.SqlState}: {exception.MessageText}; nothing changed", baseExists, seen, 0, statements);
        }
    }

    /// <summary>Records that this node syncs these tables now (ADR-0088). Skipped on an install that predates the column.</summary>
    private async Task RecordModelTablesSeenAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, int[] tableIds, CancellationToken cancellationToken)
    {
        if (!_retirementInstalled || tableIds.Length == 0) return;
        await ExecuteAsync(connection, transaction, $"UPDATE {_schema}.tables SET seen_at = now() WHERE table_id = ANY(@g9_ids)", cancellationToken,
            P("g9_ids", NpgsqlDbType.Array | NpgsqlDbType.Integer, tableIds)).ConfigureAwait(false);
    }

    private static string FormatAge(double seconds) =>
        seconds < 120 ? string.Create(CultureInfo.InvariantCulture, $"{seconds:0} s")
            : seconds < 7200 ? string.Create(CultureInfo.InvariantCulture, $"{seconds / 60:0} min")
            : string.Create(CultureInfo.InvariantCulture, $"{seconds / 3600:0.#} h");

    [LoggerMessage(EventId = 22040, Level = LogLevel.Information,
        Message = "G9SyncData retired the capture of {Table} (table id {TableId}, base table present: {BaseTableExists}, {Statements} statement(s))")]
    private static partial void LogTableRetired(ILogger logger, string table, int tableId, bool baseTableExists, int statements);

    [LoggerMessage(EventId = 22041, Level = LogLevel.Warning, Message = "G9SyncData kept the capture of {Table} (table id {TableId}): {Outcome} - {Reason}")]
    private static partial void LogRetirementSkipped(ILogger logger, string table, int tableId, G9EPostgresRetirementOutcome outcome, string reason);

    [LoggerMessage(EventId = 22042, Level = LogLevel.Information, Message = "G9SyncData retirement dry run: {Table} (table id {TableId}): {Outcome} - {Reason}")]
    private static partial void LogRetirementPlanned(ILogger logger, string table, int tableId, G9EPostgresRetirementOutcome outcome, string reason);
}
