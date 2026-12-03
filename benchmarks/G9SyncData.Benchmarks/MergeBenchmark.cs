using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using G9SyncData.Client;
using G9SyncData.Client.Model;
using G9SyncData.Client.Runs;
using G9SyncData.Client.Sqlite;
using G9SyncData.Protocol;
using G9SyncData.Protocol.RowBatch;
using G9SyncData.Server;
using G9SyncData.Server.Auth;
using G9SyncData.Server.Model;
using G9SyncData.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using SQLitePCL;

namespace G9SyncData.Benchmarks;

/// <summary>
///     ADR-0082: what a declared merge costs. A 2,000-row push of a JSON list column - 10, 100 and 1,000 elements - where 0%, 1% or 100% of
///     the rows were also changed by the office in the same interval, pushed to a merged table and to the same table under today's
///     ColumnMerge (no merge: an overlapping row is a conflict). Server time only (<c>PushAsync</c> on prebuilt frames), p50/p95 over
///     several pushes. Then the device side: the cost of the merge-base trigger on a local 2,000-row edit.
///     <c>dotnet run -c Release --project benchmarks/G9SyncData.Benchmarks -- --merge</c> (G9SYNC_BENCH_PG: a disposable PostgreSQL).
/// </summary>
internal static class MergeBenchmark
{
    private const int Rows = 2_000;
    private const int DeviceListSize = 100;

    private static void ConfigureServer(G9CSyncModelBuilder model) => model
        .Table("bench", "TaskMerged", t => t
            .Key("Id")
            .Column("Title", G9ESyncColumnType.String, nullable: false)
            .Column("CheckList", G9ESyncColumnType.String, configure: c => c.Merge(G9CSyncMerge.ListByKey("Id", "Title")))
            .Conflicts(G9EConflictPolicy.ColumnMerge))
        .Table("bench", "TaskPlain", t => t
            .Key("Id")
            .Column("Title", G9ESyncColumnType.String, nullable: false)
            .Column("CheckList", G9ESyncColumnType.String)
            .Conflicts(G9EConflictPolicy.ColumnMerge))
        .Subscription("tasks", s => s.Include("bench.TaskMerged").Include("bench.TaskPlain"));

    private static readonly G9CSyncClientModel Client = new G9CSyncClientModelBuilder()
        .Table("bench.TaskMerged", "TaskMerged", t => t.Key("Id").Column("Title", G9ESyncColumnType.String, nullable: false).Column("CheckList", G9ESyncColumnType.String))
        .Table("bench.TaskPlain", "TaskPlain", t => t.Key("Id").Column("Title", G9ESyncColumnType.String, nullable: false).Column("CheckList", G9ESyncColumnType.String))
        .Build();

    public static async Task RunAsync(string resultsDirectory, int repetitions)
    {
        var adminConnection = Environment.GetEnvironmentVariable("G9SYNC_BENCH_PG") is { Length: > 0 } configured
            ? configured
            : "Host=localhost;Port=15433;Username=postgres;Database=postgres";
        var database = "g9bench_" + Guid.NewGuid().ToString("N")[..12];
        var report = new StringBuilder();
        string pgVersion;
        await using (var admin = new NpgsqlConnection(adminConnection))
        {
            await admin.OpenAsync();
            await using var version = new NpgsqlCommand("SHOW server_version", admin);
            pgVersion = (string)(await version.ExecuteScalarAsync())!;
            await using var create = new NpgsqlCommand($"CREATE DATABASE {database} TEMPLATE template0", admin);
            await create.ExecuteNonQueryAsync();
        }

        var dataSource = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(adminConnection) { Database = database }.ConnectionString);
        ServiceProvider? services = null;
        try
        {
            await ExecAsync(dataSource, """
                CREATE SCHEMA bench;
                CREATE TABLE bench."TaskMerged" ("Id" uuid PRIMARY KEY, "Title" text NOT NULL, "CheckList" jsonb NULL);
                CREATE TABLE bench."TaskPlain" ("Id" uuid PRIMARY KEY, "Title" text NOT NULL, "CheckList" jsonb NULL);
                """);
            var collection = new ServiceCollection();
            collection.AddLogging(logging => logging.AddSimpleConsole(o => o.SingleLine = true).SetMinimumLevel(LogLevel.Warning));
            collection.AddG9SyncDataServer(ConfigureServer, options =>
                {
                    options.InitializeOnStartup = false;
                    options.EnableChangeNotifications = false;
                })
                .UsePostgreSql(dataSource);
            services = collection.BuildServiceProvider();
            var engine = services.GetRequiredService<G9CSyncServerEngine>();
            await engine.EnsureInitializedAsync();

            var clientId = Guid.NewGuid();
            var hello = await engine.HelloAsync(G9CSyncCaller.Anonymous, new G9DtHelloRequest { ClientId = clientId, Tables = Client.Tables.Select(t => t.ToWire()).ToList() });
            var tableIds = hello.Tables.ToDictionary(t => t.Name, t => t.TableId, StringComparer.Ordinal);

            report.AppendLine("# Merge benchmark (ADR-0082)").AppendLine()
                .AppendLine($"Run {DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC · {Rows:N0}-row pushes · {repetitions} measured pushes per cell (after 2 warm-up)").AppendLine()
                .AppendLine($"- **Machine:** {Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? RuntimeInformation.ProcessArchitecture.ToString()}, {Environment.ProcessorCount} logical cores")
                .AppendLine($"- **OS / runtime:** {RuntimeInformation.OSDescription} / {RuntimeInformation.FrameworkDescription}")
                .AppendLine($"- **PostgreSQL:** {pgVersion} (loopback, same machine)").AppendLine()
                .AppendLine("Server time to push the 2,000 rows (`PushAsync`, each batch one transaction; batches split by the Hello's byte budget as the device")
                .AppendLine("splits them). \"Today\" is the same table under ColumnMerge without a merge: an overlapping row is a G9S-CON-COLUMNS conflict there;")
                .AppendLine("with the merge it is merged and returned as a canonical row.").AppendLine()
                .AppendLine("| List | Overlap | Today p50 / p95 | Merge p50 / p95 | Merged rows | Frame bytes today / merge | Pushes today / merge |")
                .AppendLine("|---|---|---|---|---|---|---|");

            foreach (var size in new[] { 10, 100, 1000 })
            {
                await SeedAsync(dataSource, "TaskMerged", size);
                await SeedAsync(dataSource, "TaskPlain", size);
                foreach (var overlap in new[] { 0.0, 0.01, 1.0 })
                {
                    var reps = size == 1000 && overlap == 1.0 ? Math.Min(repetitions, 5) : repetitions;
                    var plain = new List<double>();
                    var merged = new List<double>();
                    long mergedRows = 0, plainBytes = 0, mergeBytes = 0;
                    int plainPushes = 0, mergePushes = 0;
                    for (var rep = 0; rep < reps + 2; rep++)
                    {
                        foreach (var withMerge in new[] { false, true })
                        {
                            var table = withMerge ? "TaskMerged" : "TaskPlain";
                            var pushes = await PreparePushAsync(dataSource, table, tableIds["bench." + table], overlap, withMerge, clientId, rep, hello.MaxPushBytes);
                            var conflicts = 0;
                            var stopwatch = Stopwatch.StartNew();
                            foreach (var push in pushes)
                            {
                                var result = await engine.PushAsync(G9CSyncCaller.Anonymous, push.Request, Chunks(push.Frame));
                                if (result.Error is not null || result.Rejections.Count > 0) throw new InvalidOperationException($"Push failed: {result.Error?.Code} {result.Rejections.FirstOrDefault()?.Code}");
                                conflicts += result.Conflicts.Count;
                            }

                            var ms = stopwatch.Elapsed.TotalMilliseconds;
                            var expectedConflicts = withMerge ? 0 : (int)Math.Round(Rows * overlap);
                            if (conflicts != expectedConflicts) throw new InvalidOperationException($"{table}: {conflicts} conflicts, expected {expectedConflicts}.");
                            if (rep < 2) continue;
                            (withMerge ? merged : plain).Add(ms);
                            var bytes = pushes.Sum(p => (long)p.Frame.Length);
                            if (withMerge) (mergedRows, mergeBytes, mergePushes) = ((long)Math.Round(Rows * overlap), bytes, pushes.Count);
                            else (plainBytes, plainPushes) = (bytes, pushes.Count);
                        }
                    }

                    var line = $"| {size:N0} | {overlap:P0} | {Ms(Percentile(plain, 0.5))} / {Ms(Percentile(plain, 0.95))} | {Ms(Percentile(merged, 0.5))} / {Ms(Percentile(merged, 0.95))} | {mergedRows:N0} | {Bytes(plainBytes)} / {Bytes(mergeBytes)} | {plainPushes} / {mergePushes} |";
                    report.AppendLine(line);
                    Console.WriteLine(line);
                }
            }

            report.AppendLine();
            await SeedAsync(dataSource, "TaskMerged", DeviceListSize);
            await SeedAsync(dataSource, "TaskPlain", DeviceListSize);
            await DeviceAsync(engine, report, repetitions);
            Directory.CreateDirectory(resultsDirectory);
            var file = Path.Combine(resultsDirectory, "merge-latest.md");
            await File.WriteAllTextAsync(file, report.ToString());
            Console.WriteLine("Report written to " + file);
        }
        finally
        {
            if (services is not null) await services.DisposeAsync();
            await dataSource.DisposeAsync();
            NpgsqlConnection.ClearAllPools();
            await using var admin = new NpgsqlConnection(adminConnection);
            await admin.OpenAsync();
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS {database} WITH (FORCE)", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }

    /// <summary>2,000 rows, each a list of <paramref name="size"/> checklist items (Id, Title, Done).</summary>
    private static Task SeedAsync(NpgsqlDataSource dataSource, string table, int size) => ExecAsync(dataSource, $"""
        TRUNCATE bench."{table}";
        INSERT INTO bench."{table}" ("Id", "Title", "CheckList")
        SELECT gen_random_uuid(), 'Task ' || g,
               (SELECT jsonb_agg(jsonb_build_object('Id', 'i' || i, 'Title', 'Item ' || i, 'Done', false)) FROM generate_series(1, {size}) AS i)
          FROM generate_series(1, {Rows}) AS g;
        """);

    private sealed record Push(G9DtPushRequest Request, byte[] Frame);

    /// <summary>
    ///     The device is in step (it holds every row as the server has it now); then the office ticks the first item of the overlapping rows,
    ///     and the device toggles the last item of every row. The push carries the device's base for the merged table.
    /// </summary>
    private static long _batchId;

    private static async Task<List<Push>> PreparePushAsync(NpgsqlDataSource dataSource, string table, int tableId, double overlap, bool withMerge, Guid clientId,
        int rep, long maxPushBytes)
    {
        var rows = new List<(Guid Id, string Title, string CheckList, long Ver)>(Rows);
        var tracking = $"g9sync.\"bench__{table}\"";
        await using (var select = dataSource.CreateCommand($"""SELECT t."Id", t."Title", t."CheckList"::text, k.ver FROM bench."{table}" t JOIN {tracking} k ON k."Id" = t."Id" ORDER BY t."Id" """))
        await using (var reader = await select.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync()) rows.Add((reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3)));
        }

        if (rows.Count != Rows) throw new InvalidOperationException($"{table}: {rows.Count} tracked rows.");
        var hlc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 1;   // the office edit below is newer: an item both changed keeps the office's
        var overlapping = (int)Math.Round(Rows * overlap);
        if (overlapping > 0)
        {
            await ExecAsync(dataSource, $"""
                UPDATE bench."{table}" SET "CheckList" = jsonb_set("CheckList", ARRAY['0','Done'], to_jsonb(NOT ("CheckList" -> 0 ->> 'Done')::boolean))
                 WHERE "Id" IN (SELECT "Id" FROM bench."{table}" ORDER BY "Id" LIMIT {overlapping})
                """);
        }

        // As the device does: batches filled up to the server's byte budget (values and bases counted), one frame per batch.
        var pushes = new List<Push>();
        var sequence = (long)rep * Rows;
        for (var from = 0; from < rows.Count;)
        {
            var batch = new List<(Guid Id, string Title, string Value, string Base, long Ver)>();
            long budget = 0;
            for (; from < rows.Count; from++)
            {
                var row = rows[from];
                var list = JsonNode.Parse(row.CheckList)!.AsArray();
                var last = list[^1]!.AsObject();
                last["Done"] = !(bool)last["Done"]!;
                var value = list.ToJsonString();
                var bytes = 48 + 36 + 10 + row.Title.Length + value.Length + (withMerge ? 48 + 5 + row.CheckList.Length : 0);
                if (batch.Count > 0 && budget + bytes > maxPushBytes) break;
                batch.Add((row.Id, row.Title, value, row.CheckList, row.Ver));
                budget += bytes;
            }

            var writer = new G9CRowBatchWriter();
            writer.BeginSection(G9ERowBatchOp.Push, tableId, G9ESyncColumnType.Guid, [G9ESyncColumnType.String, G9ESyncColumnType.String]);
            foreach (var row in batch)
            {
                writer.BeginPushRow(G9CSyncKey.FromGuid(row.Id), G9EPushRowOp.Upsert, ++sequence, row.Ver, 0b10, hlc);
                writer.WriteString(row.Title);
                writer.WriteString(row.Value);
                writer.EndRow();
            }

            writer.EndSection();
            var columns = new G9DtTableColumns { TableId = tableId, Columns = ["Title", "CheckList"] };
            if (withMerge)
            {
                writer.BeginSection(G9ERowBatchOp.Upsert, tableId, G9ESyncColumnType.Guid, [G9ESyncColumnType.String]);
                foreach (var row in batch)
                {
                    writer.BeginRow(G9CSyncKey.FromGuid(row.Id), 1);
                    writer.WriteString(row.Base);
                    writer.EndRow();
                }

                writer.EndSection();
                columns.MergeColumns = ["CheckList"];
            }

            var request = new G9DtPushRequest
            {
                ClientId = clientId,
                BatchId = ++_batchId,
                Subscriptions = [new G9DtSubscriptionRef { Name = "tasks" }],
                Tables = [columns],
                FrameVersion = 2,
            };
            pushes.Add(new Push(request, writer.ToFrame()));
        }

        return pushes;
    }

    private static async IAsyncEnumerable<G9DtSyncChunk> Chunks(byte[] frame)
    {
        await Task.Yield();
        yield return new G9DtSyncChunk { Sequence = 0, Payload = frame, RowCount = Rows, IsFinal = true };
    }

    /// <summary>The device side: a local edit of every row's list, on the merged table (the trigger keeps 2,000 bases) and on the plain one.</summary>
    private static async Task DeviceAsync(G9CSyncServerEngine engine, StringBuilder report, int repetitions)
    {
        var path = Path.Combine(Path.GetTempPath(), "g9bench-merge-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            var store = new G9CSqliteSyncStore(new G9CSqliteSyncStoreOptions { DatabasePath = path });
            await using (var client = new G9CSyncEngine(store, new G9CInMemorySyncTransport(engine), Client, new G9CSyncEngineOptions { PullOnChangesAvailable = false }))
            {
                await client.InitializeAsync();
                await client.SubscribeAsync("tasks");
                var first = await client.SyncAsync(new G9CSyncRequest { Priority = G9ESyncPriority.UserInteractive });
                if (!first.IsSuccess) throw new InvalidOperationException($"Device sync failed: {first.Error?.Code}");

                var plain = new List<double>();
                var merged = new List<double>();
                for (var rep = 0; rep < repetitions + 2; rep++)
                {
                    foreach (var table in new[] { "TaskPlain", "TaskMerged" })
                    {
                        raw.sqlite3_open_v2(path, out var local, raw.SQLITE_OPEN_READWRITE, null);
                        raw.sqlite3_busy_timeout(local, 30_000);
                        var stopwatch = Stopwatch.StartNew();
                        var rc = raw.sqlite3_exec(local, $"UPDATE {table} SET CheckList = json_set(CheckList, '$[0].Done', json('{(rep % 2 == 0 ? "true" : "false")}'))");
                        var ms = stopwatch.Elapsed.TotalMilliseconds;
                        raw.sqlite3_close_v2(local);
                        local.Dispose();
                        if (rc != raw.SQLITE_OK) throw new InvalidOperationException($"Local edit failed: {rc}");
                        if (rep >= 2) (table == "TaskMerged" ? merged : plain).Add(ms);
                    }
                }

                raw.sqlite3_open_v2(path, out var check, raw.SQLITE_OPEN_READONLY, null);
                var bases = 0;
                raw.sqlite3_prepare_v2(check, "SELECT count(*) FROM g9_merge_base", out var statement);
                if (raw.sqlite3_step(statement) == raw.SQLITE_ROW) bases = raw.sqlite3_column_int(statement, 0);
                raw.sqlite3_finalize(statement);
                raw.sqlite3_close_v2(check);
                check.Dispose();

                // Everything edited so far goes up; then each table alone: one local edit of every row, one sync (push + canonical rows back).
                var flushed = await client.SyncAsync(new G9CSyncRequest { Priority = G9ESyncPriority.UserInteractive });
                if (!flushed.IsSuccess) throw new InvalidOperationException($"Device push failed: {flushed.Error?.Code}");
                var plainSync = new List<double>();
                var mergedSync = new List<double>();
                for (var round = 0; round < 3; round++)
                {
                    foreach (var table in new[] { "TaskPlain", "TaskMerged" })
                    {
                        raw.sqlite3_open_v2(path, out var local, raw.SQLITE_OPEN_READWRITE, null);
                        raw.sqlite3_busy_timeout(local, 30_000);
                        raw.sqlite3_exec(local, $"UPDATE {table} SET CheckList = json_set(CheckList, '$[1].Done', json('{(round % 2 == 0 ? "true" : "false")}'))");
                        raw.sqlite3_close_v2(local);
                        local.Dispose();
                        var run = Stopwatch.StartNew();
                        var pushed = await client.SyncAsync(new G9CSyncRequest { Priority = G9ESyncPriority.UserInteractive });
                        var elapsed = run.Elapsed.TotalMilliseconds;
                        if (!pushed.IsSuccess || pushed.Pushed != Rows) throw new InvalidOperationException($"Device push failed: {pushed.Error?.Code}, {pushed.Pushed} pushed");
                        (table == "TaskMerged" ? mergedSync : plainSync).Add(elapsed);
                    }
                }

                report.AppendLine($"Device (.NET SQLite store, this machine): a local `UPDATE` of every row's list (2,000 rows, {DeviceListSize:N0}-element lists), the")
                    .AppendLine("capture triggers included. The merged table also keeps each row's base, once.").AppendLine()
                    .AppendLine("| Local edit of 2,000 rows | p50 / p95 |").AppendLine("|---|---|")
                    .AppendLine($"| Plain table | {Ms(Percentile(plain, 0.5))} / {Ms(Percentile(plain, 0.95))} |")
                    .AppendLine($"| Merged table (bases kept: {bases:N0}) | {Ms(Percentile(merged, 0.5))} / {Ms(Percentile(merged, 0.95))} |").AppendLine()
                    .AppendLine("| Sync pushing those 2,000 rows (push, answer, canonical rows), median of 3 | |").AppendLine("|---|---|")
                    .AppendLine($"| Plain table | {Ms(Percentile(plainSync, 0.5))} |")
                    .AppendLine($"| Merged table (bases uploaded; nothing overlaps) | {Ms(Percentile(mergedSync, 0.5))} |");
                Console.WriteLine($"device: edit plain {Ms(Percentile(plain, 0.5))}, merged {Ms(Percentile(merged, 0.5))}, bases {bases}; sync plain {Ms(Percentile(plainSync, 0.5))}, merged {Ms(Percentile(mergedSync, 0.5))}");
            }

            await store.DisposeAsync();
        }
        finally
        {
            foreach (var file in new[] { path, path + "-wal", path + "-shm" })
            {
                try
                {
                    if (File.Exists(file)) File.Delete(file);
                }
                catch (IOException)
                {
                    // a temp file
                }
            }
        }
    }

    private static double Percentile(List<double> values, double p)
    {
        if (values.Count == 0) return 0;
        var sorted = values.Order().ToArray();
        return sorted[Math.Clamp((int)Math.Ceiling(p * sorted.Length) - 1, 0, sorted.Length - 1)];
    }

    private static string Ms(double ms) => ms.ToString("N0", CultureInfo.InvariantCulture) + " ms";

    private static string Bytes(long bytes) => bytes >= 1024 * 1024
        ? (bytes / 1024d / 1024d).ToString("N1", CultureInfo.InvariantCulture) + " MB"
        : (bytes / 1024d).ToString("N0", CultureInfo.InvariantCulture) + " KB";

    private static async Task ExecAsync(NpgsqlDataSource dataSource, string sql)
    {
        await using var command = dataSource.CreateCommand(sql);
        command.CommandTimeout = 0;
        await command.ExecuteNonQueryAsync();
    }
}
