using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using G9SyncData.Client;
using G9SyncData.Client.Model;
using G9SyncData.Client.Progress;
using G9SyncData.Client.Runs;
using G9SyncData.Client.Sqlite;
using G9SyncData.Server;
using G9SyncData.Server.Model;
using G9SyncData.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace G9SyncData.Benchmarks;

/// <summary>
///     A large reconciliation (ADR-0083): a farm of nine tables and ~300,000 rows on a device that is in step, then the server's
///     versions change under it - every row ("the server moved databases": same values, new versions), or 1 % of the rows - and the
///     device syncs with a forced reconciliation. Measures the whole run and its phases. The same file runs against an older
///     library (it uses nothing newer than 1.5.24's public API), which is how the "before" column is measured.
/// </summary>
internal static class ReconcileBenchmark
{
    private static readonly (string Name, int Rows)[] Tables =
    [
        ("Ridge", 4_465), ("Pot", 70_000), ("Placement", 70_000), ("Tree", 70_000), ("Graft", 19_827), ("Block", 600), ("Bed", 15_000),
        ("Note", 30_000), ("Photo", 20_108)
    ];

    private static readonly Guid Farm = Guid.Parse("6f0e1c52-0d6b-4a43-9b8c-1f4e2b7a9c01");
    private static readonly Guid OtherFarm = Guid.Parse("0b9a3f55-7f1c-4e2a-8d3b-5c6e7f8a9b02");

    private static void ConfigureServer(G9CSyncModelBuilder model)
    {
        foreach (var (name, _) in Tables)
        {
            model.Table("farm", name, t => t
                .Key("Id")
                .Column("FarmId", G9ESyncColumnType.Guid, nullable: false)
                .Column("Code", G9ESyncColumnType.String, nullable: false)
                .Column("Status", G9ESyncColumnType.Int32, nullable: false)
                .Column("Weight", G9ESyncColumnType.Double)
                .Column("Note", G9ESyncColumnType.String));
        }

        model.Subscription("farm-site", s =>
        {
            s.Parameter("FarmId", G9ESyncColumnType.Guid);
            foreach (var (name, _) in Tables) s.Include("farm." + name, "{row}.\"FarmId\" = @FarmId");
        });
    }

    private static G9CSyncClientModel ClientModel()
    {
        var builder = new G9CSyncClientModelBuilder();
        foreach (var (name, _) in Tables)
        {
            builder.Table("farm." + name, name, t => t.Key("Id")
                .Column("FarmId", G9ESyncColumnType.Guid, nullable: false)
                .Column("Code", G9ESyncColumnType.String, nullable: false)
                .Column("Status", G9ESyncColumnType.Int32, nullable: false)
                .Column("Weight", G9ESyncColumnType.Double)
                .Column("Note", G9ESyncColumnType.String));
        }

        return builder.Build();
    }

    public static async Task RunAsync(string resultsDirectory, string label)
    {
        var adminConnection = Environment.GetEnvironmentVariable("G9SYNC_BENCH_PG") is { Length: > 0 } configured
            ? configured
            : "Host=localhost;Port=15433;Username=postgres;Database=postgres";
        var database = "g9bench_" + Guid.NewGuid().ToString("N")[..12];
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
        var work = Path.Combine(Path.GetTempPath(), "g9bench-reconcile-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        ServiceProvider? services = null;
        var report = new StringBuilder();
        try
        {
            var ddl = new StringBuilder("CREATE SCHEMA farm;");
            foreach (var (name, rows) in Tables)
            {
                ddl.Append(CultureInfo.InvariantCulture, $"""
                    CREATE TABLE farm."{name}" ("Id" uuid PRIMARY KEY, "FarmId" uuid NOT NULL, "Code" text NOT NULL, "Status" int NOT NULL, "Weight" float8 NULL, "Note" text NULL);
                    CREATE INDEX ON farm."{name}" ("FarmId");
                    """);
            }

            await ExecAsync(dataSource, ddl.ToString());
            var collection = new ServiceCollection();
            collection.AddLogging(logging => logging.AddSimpleConsole(o => o.SingleLine = true).SetMinimumLevel(LogLevel.Information)
                .AddFilter("G9SyncData.Client.Sqlite", LogLevel.Warning).AddFilter("Microsoft", LogLevel.Warning));
            collection.AddG9SyncDataServer(ConfigureServer, options =>
                {
                    options.InitializeOnStartup = false;
                    options.EnableChangeNotifications = false;
                })
                .UsePostgreSql(dataSource);
            services = collection.BuildServiceProvider();
            var engine = services.GetRequiredService<G9CSyncServerEngine>();
            await engine.EnsureInitializedAsync();
            var loggers = services.GetRequiredService<ILoggerFactory>();

            // Rows written after capture is installed, so every row has a version (a row older than capture has none).
            var seed = new StringBuilder();
            foreach (var (name, rows) in Tables)
            {
                seed.Append(CultureInfo.InvariantCulture, $"""
                    INSERT INTO farm."{name}" SELECT gen_random_uuid(), '{Farm}', '{name}-' || g, g % 7, g * 0.5, CASE WHEN g % 3 = 0 THEN 'note ' || g END FROM generate_series(1, {rows}) AS g;
                    INSERT INTO farm."{name}" SELECT gen_random_uuid(), '{OtherFarm}', '{name}-o' || g, g % 7, NULL, NULL FROM generate_series(1, {rows / 10}) AS g;
                    """);
            }

            await ExecAsync(dataSource, seed.ToString());

            // The device in step: one first download, kept as a file every scenario starts from.
            var baseline = Path.Combine(work, "baseline.db");
            var total = Tables.Sum(t => t.Rows);
            var initial = await SyncAsync(engine, loggers, baseline, forceReconcile: false, subscribe: true);
            Console.WriteLine($"[{label}] first download of {total:N0} rows: {initial.Total:N1} s");

            report.AppendLine($"# Large reconciliation ({label})").AppendLine()
                .AppendLine($"Run {DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC · nine tables, {total:N0} rows of one farm (and 10 % as many of another) · .NET client, SQLite file, in-memory transport")
                .AppendLine($"- **Machine:** {Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? RuntimeInformation.ProcessArchitecture.ToString()}, {Environment.ProcessorCount} logical cores")
                .AppendLine($"- **OS / runtime:** {RuntimeInformation.OSDescription} / {RuntimeInformation.FrameworkDescription}")
                .AppendLine($"- **PostgreSQL:** {pgVersion} (loopback, same machine)").AppendLine()
                .AppendLine($"First download: {initial.Total:N1} s.").AppendLine()
                .AppendLine("| Scenario | Run | Reconciling | Planning | Downloading | Applying | Rows applied |")
                .AppendLine("|---|---|---|---|---|---|---|");

            foreach (var (scenario, share) in new[] { ("every version changed (the server moved databases)", 1.0), ("1 % of the rows changed", 0.01) })
            {
                // Versions change, values do not: the tracking rows of the farm get new versions, nothing a delta would carry.
                var bump = new StringBuilder();
                foreach (var (name, _) in Tables)
                {
                    bump.Append(CultureInfo.InvariantCulture,
                        $"UPDATE g9sync.\"farm__{name}\" AS k SET ver = k.ver + 1000000000 FROM farm.\"{name}\" AS t WHERE t.\"Id\" = k.\"Id\" AND t.\"FarmId\" = '{Farm}' AND (('x' || substr(md5(t.\"Id\"::text), 1, 8))::bit(32)::bigint & 1023) < {(int)Math.Round(share * 1024)};");
                }

                var bumped = await ExecAsync(dataSource, bump.ToString());
                Console.WriteLine($"[{label}] {scenario}: {bumped:N0} versions changed on the server");
                // A database the server moved to is freshly written, not 300,000 dead tuples deep: vacuum what the bump left behind.
                foreach (var (name, _) in Tables) await ExecAsync(dataSource, $"VACUUM ANALYZE g9sync.\"farm__{name}\"");
                var file = Path.Combine(work, $"scenario-{share:0.00}.db");
                File.Copy(baseline, file);
                foreach (var suffix in new[] { "-wal", "-shm" })
                {
                    if (File.Exists(baseline + suffix)) File.Copy(baseline + suffix, file + suffix);
                }

                var result = await SyncAsync(engine, loggers, file, forceReconcile: true, subscribe: false);
                var line = $"| {scenario} | {result.Total:N1} s | {Phase(result, G9ESyncPhase.Reconciling)} | {Phase(result, G9ESyncPhase.Planning)} | " +
                           $"{Phase(result, G9ESyncPhase.Downloading)} | {Phase(result, G9ESyncPhase.Applying)} | {result.Applied:N0} |";
                report.AppendLine(line);
                Console.WriteLine($"[{label}] {line}");

                // Back in step for the next scenario: the server's versions return, so the baseline file matches again.
                await ExecAsync(dataSource, bump.ToString().Replace("ver + 1000000000", "ver - 1000000000", StringComparison.Ordinal));
            }

            Directory.CreateDirectory(resultsDirectory);
            var output = Path.Combine(resultsDirectory, $"reconcile-{label}.md");
            await File.WriteAllTextAsync(output, report.ToString());
            Console.WriteLine("Report written to " + output);
        }
        finally
        {
            if (services is not null) await services.DisposeAsync();
            await dataSource.DisposeAsync();
            NpgsqlConnection.ClearAllPools();
            await using (var admin = new NpgsqlConnection(adminConnection))
            {
                await admin.OpenAsync();
                await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS {database} WITH (FORCE)", admin);
                await drop.ExecuteNonQueryAsync();
            }

            try
            {
                Directory.Delete(work, recursive: true);
            }
            catch (IOException)
            {
                // A file still held open; the temp folder is the OS's to clean.
            }
        }
    }

    private sealed record Measured(double Total, Dictionary<G9ESyncPhase, double> Phases, long Applied);

    private static string Phase(Measured measured, G9ESyncPhase phase) =>
        measured.Phases.TryGetValue(phase, out var seconds) ? seconds.ToString("N1", CultureInfo.InvariantCulture) + " s" : "-";

    private static async Task<Measured> SyncAsync(G9CSyncServerEngine engine, ILoggerFactory loggers, string path, bool forceReconcile, bool subscribe)
    {
        var store = new G9CSqliteSyncStore(new G9CSqliteSyncStoreOptions { DatabasePath = path });
        await using var client = new G9CSyncEngine(store, new G9CInMemorySyncTransport(engine), ClientModel(),
            new G9CSyncEngineOptions { PullOnChangesAvailable = false }, loggers.CreateLogger<G9CSyncEngine>());
        await client.InitializeAsync();
        if (subscribe) await client.SubscribeAsync("farm-site", new G9CSyncParameters().Set("FarmId", Farm));

        var clock = Stopwatch.StartNew();
        var result = await client.SyncAsync(new G9CSyncRequest { Priority = G9ESyncPriority.UserInteractive, ForceReconcile = forceReconcile });
        var total = clock.Elapsed.TotalSeconds;
        if (!result.IsSuccess) throw new InvalidOperationException($"Sync failed: {result.Error?.Code} {result.Error?.Message}");
        var phases = result.PhaseMs.Where(p => Enum.TryParse<G9ESyncPhase>(p.Key, out _))
            .ToDictionary(p => Enum.Parse<G9ESyncPhase>(p.Key), p => p.Value / 1000.0);
        return new Measured(total, phases, result.Applied);
    }

    private static async Task<int> ExecAsync(NpgsqlDataSource dataSource, string sql)
    {
        await using var command = dataSource.CreateCommand(sql);
        command.CommandTimeout = 600;
        return await command.ExecuteNonQueryAsync();
    }
}
