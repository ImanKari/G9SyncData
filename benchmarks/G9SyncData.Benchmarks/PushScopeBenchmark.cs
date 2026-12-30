using System.Diagnostics;
using System.Text;
using G9SyncData.Protocol;
using G9SyncData.Protocol.RowBatch;
using G9SyncData.Server;
using G9SyncData.Server.Auth;
using G9SyncData.Server.Model;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace G9SyncData.Benchmarks;

/// <summary>
///     ADR-0116: what a push costs a device that holds many sites. Write authorisation checks the pushed rows against every held
///     subscription; a tree's site is five joins away (Placement, Pot, Ridge, Block, Field). Server time of <c>PushAsync</c>, median of
///     several pushes, at 1 to 220 held subscriptions; the edited rows are of ONE site, the last one named.
///     <c>dotnet run -c Release --project benchmarks/G9SyncData.Benchmarks -- --push-scopes</c> (G9SYNC_BENCH_PG: a disposable PostgreSQL).
/// </summary>
internal static class PushScopeBenchmark
{
    private const int Sites = 220;

    private const string Sql = """
        CREATE SCHEMA farm;
        CREATE TABLE farm."Field" ("Id" uuid PRIMARY KEY, "N" int NOT NULL);
        CREATE TABLE farm."Block" ("Id" uuid PRIMARY KEY, "FieldId" uuid NOT NULL REFERENCES farm."Field" ("Id"));
        CREATE TABLE farm."Ridge" ("Id" uuid PRIMARY KEY, "BlockId" uuid NOT NULL REFERENCES farm."Block" ("Id"));
        CREATE TABLE farm."Pot" ("Id" uuid PRIMARY KEY, "RidgeId" uuid NOT NULL REFERENCES farm."Ridge" ("Id"), "Status" int NOT NULL DEFAULT 0);
        CREATE TABLE farm."Tree" ("Id" uuid PRIMARY KEY, "Status" int NOT NULL DEFAULT 0);
        CREATE TABLE farm."Placement" ("Id" uuid PRIMARY KEY, "TreeId" uuid NOT NULL REFERENCES farm."Tree" ("Id"), "PotId" uuid NOT NULL REFERENCES farm."Pot" ("Id"));
        INSERT INTO farm."Field" SELECT gen_random_uuid(), g FROM generate_series(1, 220) AS g;
        INSERT INTO farm."Block" SELECT gen_random_uuid(), "Id" FROM farm."Field", generate_series(1, 5);
        INSERT INTO farm."Ridge" SELECT gen_random_uuid(), "Id" FROM farm."Block", generate_series(1, 10);
        INSERT INTO farm."Pot" SELECT gen_random_uuid(), "Id" FROM farm."Ridge", generate_series(1, 60);
        CREATE TEMP TABLE planted AS SELECT gen_random_uuid() AS tree, "Id" AS pot FROM farm."Pot";
        INSERT INTO farm."Tree" SELECT tree FROM planted;
        INSERT INTO farm."Placement" SELECT gen_random_uuid(), tree, pot FROM planted;
        CREATE INDEX ON farm."Block" ("FieldId"); CREATE INDEX ON farm."Ridge" ("BlockId"); CREATE INDEX ON farm."Pot" ("RidgeId");
        CREATE INDEX ON farm."Placement" ("TreeId"); CREATE INDEX ON farm."Placement" ("PotId");
        ANALYZE;
        """;

    private const string FromPot = """
        FROM farm."Pot" AS p JOIN farm."Ridge" AS r ON r."Id" = p."RidgeId" JOIN farm."Block" AS b ON b."Id" = r."BlockId"
        """;

    private static void Model(G9CSyncModelBuilder model) => model
        .Table("farm", "Pot", t => t.Key("Id").Column("RidgeId", G9ESyncColumnType.Guid, nullable: false).Column("Status", G9ESyncColumnType.Int32, nullable: false))
        .Table("farm", "Tree", t => t.Key("Id").Column("Status", G9ESyncColumnType.Int32, nullable: false))
        .Table("farm", "Placement", t => t.Key("Id").Column("TreeId", G9ESyncColumnType.Guid, nullable: false).Column("PotId", G9ESyncColumnType.Guid, nullable: false))
        .Subscription("site", s => s
            .Parameter("FieldId", G9ESyncColumnType.Guid)
            .Include("farm.Pot", $"EXISTS (SELECT 1 {FromPot} WHERE p.\"Id\" = {{row}}.\"Id\" AND b.\"FieldId\" = @FieldId)")
            .Include("farm.Tree", $"EXISTS (SELECT 1 {FromPot} JOIN farm.\"Placement\" AS l ON l.\"PotId\" = p.\"Id\" WHERE l.\"TreeId\" = {{row}}.\"Id\" AND b.\"FieldId\" = @FieldId)")
            .Include("farm.Placement", $"EXISTS (SELECT 1 {FromPot} WHERE p.\"Id\" = {{row}}.\"PotId\" AND b.\"FieldId\" = @FieldId)"));

    public static async Task RunAsync(string resultsDirectory, string label)
    {
        var adminConnection = Environment.GetEnvironmentVariable("G9SYNC_BENCH_PG") is { Length: > 0 } configured
            ? configured
            : "Host=localhost;Port=15433;Username=postgres;Database=postgres";
        var database = "g9bench_" + Guid.NewGuid().ToString("N")[..12];
        await ExecAsync(adminConnection, $"CREATE DATABASE {database} TEMPLATE template0");
        var connection = new NpgsqlConnectionStringBuilder(adminConnection) { Database = database, CommandTimeout = 300 }.ConnectionString;
        var dataSource = NpgsqlDataSource.Create(connection);
        try
        {
            await ExecAsync(connection, Sql);
            var collection = new ServiceCollection();
            collection.AddLogging(logging => logging.AddSimpleConsole(o => o.SingleLine = true).SetMinimumLevel(LogLevel.Warning));
            collection.AddG9SyncDataServer(Model, options =>
            {
                options.InitializeOnStartup = false;
                options.EnableChangeNotifications = false;
            }).UsePostgreSql(dataSource);
            await using var services = collection.BuildServiceProvider();
            var engine = services.GetRequiredService<G9CSyncServerEngine>();
            await engine.EnsureInitializedAsync();
            var fields = await KeysAsync(dataSource, """SELECT "Id" FROM farm."Field" ORDER BY "N" """);
            var site = fields[^1];
            var pots = await KeysAsync(dataSource, $"SELECT p.\"Id\" {FromPot} WHERE b.\"FieldId\" = '{site}' ORDER BY 1 LIMIT 2000");
            var trees = await KeysAsync(dataSource, $"SELECT l.\"TreeId\" {FromPot} JOIN farm.\"Placement\" AS l ON l.\"PotId\" = p.\"Id\" WHERE b.\"FieldId\" = '{site}' ORDER BY 1 LIMIT 2000");
            var elsewhere = await KeysAsync(dataSource, $"SELECT p.\"Id\" {FromPot} WHERE b.\"FieldId\" = '{fields[0]}' ORDER BY 1 LIMIT 20");
            var ids = new Dictionary<string, int>(StringComparer.Ordinal);
            await using (var command = dataSource.CreateCommand("SELECT table_name, table_id FROM g9sync.tables"))
            await using (var reader = await command.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync()) ids[reader.GetString(0)] = reader.GetInt32(1);
            }

            int Id(string name) => ids.First(t => t.Key.EndsWith(name, StringComparison.Ordinal)).Value;
            var clientId = Guid.NewGuid();
            long batch = 0, sequence = 0;
            var versions = new Dictionary<Guid, long>();   // as a device: what the last answer said
            async Task<double> PushAsync(int held, int accepted, params (string Table, string[] Columns, List<(Guid Key, object[] Values, long Mask)> Rows)[] sets)
            {
                using var writer = new G9CRowBatchWriter();
                foreach (var (table, columns, rows) in sets)
                {
                    writer.BeginSection(G9ERowBatchOp.Push, Id(table), G9ESyncColumnType.Guid, columns.Select(c => c == "Status" ? G9ESyncColumnType.Int32 : G9ESyncColumnType.Guid).ToArray());
                    foreach (var (key, values, mask) in rows)
                    {
                        writer.BeginPushRow(G9CSyncKey.FromGuid(key), G9EPushRowOp.Upsert, ++sequence, versions.GetValueOrDefault(key), mask, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                        foreach (var value in values) writer.WriteValue(value);
                        writer.EndRow();
                    }

                    writer.EndSection();
                }

                var request = new G9DtPushRequest
                {
                    ClientId = clientId, BatchId = ++batch, FrameVersion = 2,
                    Subscriptions = fields.TakeLast(held).Select(f => new G9DtSubscriptionRef { Name = "site", Parameters = new Dictionary<string, string> { ["FieldId"] = f.ToString("D") } }).ToList(),
                    Tables = sets.Select(s => new G9DtTableColumns { TableId = Id(s.Table), Columns = [.. s.Columns] }).ToList()
                };
                var stopwatch = Stopwatch.StartNew();
                var result = await engine.PushAsync(G9CSyncCaller.Anonymous, request, Chunks(writer.ToFrame()));
                var ms = stopwatch.Elapsed.TotalMilliseconds;
                var landed = result.Accepted.Sum(a => a.Keys.Count);
                if (result.Error is not null || landed != accepted) throw new InvalidOperationException($"{landed} rows accepted, not {accepted} (batch {request.BatchId}, already {result.AlreadyApplied}, {result.Conflicts.Count} conflicts {result.Conflicts.FirstOrDefault()?.Code}): {result.Error?.Message} {result.Rejections.FirstOrDefault()?.Message}");
                foreach (var set in result.Accepted)
                {
                    for (var i = 0; i < set.Keys.Count; i++) versions[Guid.Parse(set.Keys[i])] = set.Versions[i];
                }

                return ms;
            }

            var version = 0;
            List<(Guid, object[], long)> Edits(IEnumerable<Guid> keys)
            {
                version++;
                return keys.Select(k => (k, new object[] { version }, 1L)).ToList();
            }

            var shapes = new (string Name, Func<int, Task<double>> Run)[]
            {
                ("200 edits of Tree", held => PushAsync(held, 200, ("Tree", ["Status"], Edits(trees.Take(200))))),
                ("2,000 edits of Tree", held => PushAsync(held, 2000, ("Tree", ["Status"], Edits(trees)))),
                ("200 edits of Pot", held => PushAsync(held, 200, ("Pot", ["Status"], Edits(pots.Take(200))))),
                ("2,000 edits of Pot", held => PushAsync(held, 2000, ("Pot", ["Status"], Edits(pots)))),
                ("200 new trees with their placements", held =>
                {
                    var planted = pots.Take(200).Select(p => (Tree: Guid.NewGuid(), Placement: Guid.NewGuid(), Pot: p)).ToList();
                    return PushAsync(held, 400, ("Tree", ["Status"], planted.Select(p => (p.Tree, new object[] { 1 }, 1L)).ToList()),
                        ("Placement", ["TreeId", "PotId"], planted.Select(p => (p.Placement, new object[] { p.Tree, p.Pot }, 3L)).ToList()));
                }),
                ("180 edits of Pot, 20 of a site not held", held => held == Sites ? Task.FromResult(double.NaN) : PushAsync(held, 180, ("Pot", ["Status"], Edits(pots.Take(180).Concat(elsewhere)))))
            };

            var counts = new[] { 1, 30, 100, 220 };
            var text = new StringBuilder($"# Push by held subscriptions (ADR-0116): {label}\n\n{DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC, {Sites} sites, 660,000 pots and trees; ms, median of 3 (1 above 5 s).\n\n| Push | {string.Join(" | ", counts)} |\n|---|{string.Concat(counts.Select(_ => "---|"))}\n");
            foreach (var (name, run) in shapes)
            {
                text.Append("| ").Append(name);
                foreach (var held in counts)
                {
                    var times = new List<double>();
                    for (var i = 0; i < 4; i++)
                    {
                        times.Add(await run(held));
                        if (times[^1] > 5000) break;
                    }

                    // The first is the warm-up, unless it already took so long that nothing else matters.
                    if (times.Count > 1) times.RemoveAt(0);
                    times.Sort();
                    var ms = times[times.Count / 2];
                    text.Append(" | ").Append(double.IsNaN(ms) ? "-" : ms.ToString("N0", System.Globalization.CultureInfo.InvariantCulture));
                }

                text.Append(" |\n");
            }

            Console.WriteLine(text);
            Directory.CreateDirectory(resultsDirectory);
            await File.WriteAllTextAsync(Path.Combine(resultsDirectory, $"push-scopes-{label}.md"), text.ToString());
        }
        finally
        {
            await dataSource.DisposeAsync();
            NpgsqlConnection.ClearAllPools();
            await ExecAsync(adminConnection, $"DROP DATABASE IF EXISTS {database} WITH (FORCE)");
        }
    }

    private static async IAsyncEnumerable<G9DtSyncChunk> Chunks(byte[] frame)
    {
        await Task.CompletedTask;
        yield return new G9DtSyncChunk { Sequence = 0, Payload = frame, IsFinal = true };
    }

    private static async Task<List<Guid>> KeysAsync(NpgsqlDataSource dataSource, string sql)
    {
        await using var command = dataSource.CreateCommand(sql);
        await using var reader = await command.ExecuteReaderAsync();
        var keys = new List<Guid>();
        while (await reader.ReadAsync()) keys.Add(reader.GetGuid(0));
        return keys;
    }

    private static async Task ExecAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 300 };
        await command.ExecuteNonQueryAsync();
    }
}
