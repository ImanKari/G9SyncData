using System.Text;
using G9SyncData.IntegrationTests.Infrastructure;
using G9SyncData.Protocol;
using G9SyncData.Protocol.RowBatch;
using G9SyncData.Server;
using G9SyncData.Server.Auth;
using G9SyncData.Server.Pipeline;
using Npgsql;
using static G9SyncData.IntegrationTests.Infrastructure.TestSchema;

namespace G9SyncData.IntegrationTests.Writes;

/// <summary>
///     ADR-0116: the push of a device that holds many subscriptions asks the likely ones first and compiles nothing. What is accepted and
///     refused, with which code and message, is what the one statement over all of them says - row by row, on random pushes.
/// </summary>
public sealed class ManySubscriptionsPushTests(ITestOutputHelper output)
{
    private const int Sites = 40;
    private const int Held = 30;
    private static readonly G9ESyncColumnType[] Types = [G9ESyncColumnType.Guid, G9ESyncColumnType.String, G9ESyncColumnType.Int32, G9ESyncColumnType.Boolean];

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Random_pushes_are_answered_exactly_as_by_one_statement_over_every_subscription(bool writeRule)
    {
        var options = new ServerModelOptions { PotWriteRule = writeRule ? "{row}.\"Status\" < 90" : null };
        await using var all = await SyncHarness.CreateAsync(output, o => o.MaxRejectionsPerPush = 100_000, model: m => ConfigureServer(m, options),
            postgres: o => o.AskAllUpTo = (int.MaxValue, int.MaxValue));
        await using var likely = await SyncHarness.CreateAsync(output, o => o.MaxRejectionsPerPush = 100_000, model: m => ConfigureServer(m, options),
            postgres: o => o.AskAllUpTo = (0, 3));
        var random = new Random(20261230);
        var refused = 0;
        var accepted = 0;
        foreach (var harness in new[] { all, likely })
        {
            for (var site = 0; site < Sites; site++) await harness.InsertSiteAsync(Site(site), "S" + site);
            await harness.ExecServerAsync("""
                INSERT INTO farm."Pot" ("Id", "SiteId", "Code", "Status")
                SELECT ('00000000-0000-4000-8000-' || lpad(to_hex(g), 12, '0'))::uuid, ('00000000-0000-4000-9000-' || lpad(to_hex(g % 40), 12, '0'))::uuid, 'P' || g, 0 FROM generate_series(0, 1999) AS g
                """);
        }

        var client = Guid.NewGuid();
        var next = 2000;
        for (var batch = 1; batch <= 12; batch++)
        {
            // Mostly one site or two, as a person works; now and then all over the place; sometimes nothing the device may write.
            var home = new[] { random.Next(Held), random.Next(Held) };
            int AnySite() => random.NextDouble() switch { < 0.7 => home[random.Next(2)], < 0.9 => random.Next(Held), _ => Held + random.Next(Sites - Held) };
            var rows = new Dictionary<int, (int Site, int Status, bool Delete)>();
            var size = batch % 4 == 0 ? 5 : 250;
            while (rows.Count < size)
            {
                var from = batch == 7 ? Held + random.Next(Sites - Held) : AnySite();
                var id = random.NextDouble() < 0.15 ? next++ : random.Next(50) * Sites + from;
                rows[id] = (random.NextDouble() < 0.1 ? AnySite() : from, random.Next(100), random.NextDouble() < 0.1);
            }

            var frame = Frame(rows, batch);
            var answers = new List<string>();
            foreach (var harness in new[] { all, likely })
            {
                var tableId = await harness.ScalarServerAsync<int>("SELECT table_id FROM g9sync.tables WHERE table_name = 'farm.Pot' OR table_name LIKE '%Pot'");
                var result = await harness.Engine.PushAsync(G9CSyncCaller.Anonymous, new G9DtPushRequest
                {
                    ClientId = client, BatchId = batch, FrameVersion = 2,
                    Subscriptions = Enumerable.Range(0, Held).Select(s => new G9DtSubscriptionRef { Name = "site-pots", Parameters = new Dictionary<string, string> { ["SiteId"] = Key(Site(s)) } }).ToList(),
                    Tables = [new G9DtTableColumns { TableId = tableId, Columns = ["SiteId", "Code", "Status", "IsDeleted"] }]
                }, Chunks(frame(tableId)));
                Assert.Null(result.Error);
                answers.Add(Describe(result));
                (accepted, refused) = (accepted + result.Accepted.Sum(a => a.Keys.Count), refused + result.Rejections.Count);
            }

            Assert.Equal(answers[0], answers[1]);
        }

        const string rowsSql = """SELECT string_agg("Id" || ' ' || "SiteId" || ' ' || "Code" || ' ' || "Status", E'\n' ORDER BY "Id") FROM farm."Pot" """;
        Assert.Equal(await all.ScalarServerAsync<string>(rowsSql), await likely.ScalarServerAsync<string>(rowsSql));
        output.WriteLine($"{accepted / 2} rows accepted, {refused / 2} refused");
        Assert.True(accepted > 1000 && refused > 300);
    }

    [PostgresFact]
    public async Task A_push_runs_without_the_JIT_compiler()
    {
        var seen = new JitHandler();
        await using var harness = await SyncHarness.CreateAsync(output, server: s => s.AddCommandHandler(seen));
        await harness.Engine.PushAsync(G9CSyncCaller.Anonymous, new G9DtPushRequest
        {
            ClientId = Guid.NewGuid(), BatchId = 1, Commands = [new G9DtCommand { CommandId = Guid.NewGuid(), Name = "jit", Version = 1, Sequence = 1, Payload = "{}" }]
        }, Chunks([]));
        Assert.Equal("off", seen.Inside);
    }

    private static string Describe(G9DtPushResult result)
    {
        var text = new StringBuilder();
        foreach (var set in result.Accepted) text.Append("accepted ").AppendJoin(' ', set.Keys.Zip(set.Deleted)).Append('\n');
        foreach (var row in result.Rejections) text.Append(row.Key).Append(' ').Append(row.Code).Append(' ').Append(row.SqlState).Append(' ').Append(row.Message).Append('\n');
        foreach (var row in result.Conflicts) text.Append("conflict ").Append(row.Key).Append(' ').Append(row.Code).Append('\n');
        return text.ToString();
    }

    private static Func<int, byte[]> Frame(Dictionary<int, (int Site, int Status, bool Delete)> rows, int batch) => tableId =>
    {
        using var writer = new G9CRowBatchWriter();
        writer.BeginSection(G9ERowBatchOp.Push, tableId, G9ESyncColumnType.Guid, Types);
        var sequence = batch * 1000L;
        foreach (var (id, (site, status, delete)) in rows)
        {
            // Over every version the row can have: conflicts are not what is tested.
            writer.BeginPushRow(Pot(id), delete ? G9EPushRowOp.Delete : G9EPushRowOp.Upsert, ++sequence, long.MaxValue / 2, 0b1111, DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeMilliseconds());
            if (delete)
            {
                writer.EndRow();
                continue;
            }

            writer.WriteGuid(Site(site));
            writer.WriteString("P" + id);
            writer.WriteInt32(status);
            writer.WriteBoolean(false);
            writer.EndRow();
        }

        writer.EndSection();
        return writer.ToFrame();
    };

    private static Guid Site(int i) => Guid.Parse($"00000000-0000-4000-9000-{i:x12}");

    private static string Pot(int i) => $"00000000-0000-4000-8000-{i:x12}";

    private static async IAsyncEnumerable<G9DtSyncChunk> Chunks(byte[] frame)
    {
        await Task.CompletedTask;
        yield return new G9DtSyncChunk { Sequence = 0, Payload = frame, IsFinal = true };
    }

    private sealed class JitHandler : IG9CommandHandler
    {
        public string? Inside { get; private set; }
        public string Name => "jit";
        public bool Supports(int version) => true;

        public async ValueTask<G9CCommandResult> ExecuteAsync(G9CCommandContext context, string payload, CancellationToken cancellationToken)
        {

            await using var command = new NpgsqlCommand("SHOW jit", (NpgsqlConnection)context.Connection, (NpgsqlTransaction)context.Transaction);
            Inside = (string?)await command.ExecuteScalarAsync(cancellationToken);
            return G9CCommandResult.Ok();
        }
    }
}
