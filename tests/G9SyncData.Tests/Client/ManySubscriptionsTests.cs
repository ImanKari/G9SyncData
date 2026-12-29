using System.IO.Compression;
using System.Runtime.CompilerServices;
using G9SyncData.Client.Model;
using G9SyncData.Client.Progress;
using G9SyncData.Client.Sqlite;
using G9SyncData.Client.Storage;
using G9SyncData.Protocol;
using G9SyncData.Protocol.RowBatch;
using AppConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace G9SyncData.Tests.Client;

/// <summary>
///     ADR-0113 (1.9.0): persistent subscriptions beyond the 63 bits of <c>g9_rows.subs</c> keep their rows in <c>g9_members</c>. The danger
///     is a row wrongly judged "held by nobody" and deleted, so the store is driven by random operations and compared with a simple model
///     after each. The TypeScript twin, with the power going mid-way: test/manySubscriptions.test.ts. <c>G9SYNC_MEMBERS=20</c> = 20 times
///     the operations, <c>G9SYNC_MEMBERS_SEED</c> = another seed.
/// </summary>
public sealed class ManySubscriptionsTests : IAsyncLifetime
{
    private static readonly string[] Names = ["Tree", "Note"];

    private static readonly G9CSyncClientModel Model = new G9CSyncClientModelBuilder()
        .Table("farm.Tree", "Tree", t => t.Key("Id").Column("Text", G9ESyncColumnType.String))
        .Table("farm.Note", "Note", t => t.Key("Id").Column("Text", G9ESyncColumnType.String))
        .Build();

    private static readonly List<G9DtNegotiatedTable> Tables = Names.Select((name, i) => new G9DtNegotiatedTable
    {
        TableId = i + 1, Name = "farm." + name, KeyColumn = "Id", KeyType = G9ESyncColumnType.Guid, Direction = G9ESyncDirection.Bidirectional,
        Columns = [new G9DtColumnModel { Name = "Text", Type = G9ESyncColumnType.String, Nullable = true }]
    }).ToList();

    private static readonly int Times = int.TryParse(Environment.GetEnvironmentVariable("G9SYNC_MEMBERS"), out var times) ? Math.Max(1, times) : 1;
    private static readonly int Seed = int.TryParse(Environment.GetEnvironmentVariable("G9SYNC_MEMBERS_SEED"), out var seed) ? seed : 20261230;

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "g9sync-tests", Guid.NewGuid().ToString("N"));
    private readonly List<Device> _devices = [];

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_folder);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        foreach (var device in _devices) await device.DisposeAsync();
        Directory.Delete(_folder, recursive: true);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(63)]
    [InlineData(64)]
    [InlineData(220)]
    [InlineData(500)]
    public async Task Random_operations_leave_what_a_simple_model_says(int count)
    {
        var random = new Random(Seed + count);
        var device = await DeviceAsync();
        var model = new Simple();
        for (var i = 0; i < count; i++)
        {
            var record = await device.Store.EnsureSubscriptionAsync("farm", Farm(i), false, null, false, CancellationToken.None);
            Assert.Equal(i < 63 ? i : i + 1, record.Slot);
            model.Subscriptions.Add(record.Key);
        }

        var log = new List<string>();
        var listed = 0L;
        for (var i = 1; i <= 200 * Times; i++)
        {
            log.Add(await StepAsync(device, model, random, count, 90, i + 1));
            listed = Math.Max(listed, (long)(await device.RowsAsync("SELECT count(*) FROM g9_members"))[0][0]!);
            await SameAsync(device, model, [FarmKey(random.Next(count)), FarmKey(count - 1 - random.Next(Math.Min(count, 8)))],
                $"seed {Seed} at {count}, operation {i} ({string.Join("; ", log.TakeLast(3))})");
        }

        Assert.Equal(count > 63, listed > 0);
        Assert.Equal("ok", (await device.RowsAsync("PRAGMA integrity_check"))[0][0]);
    }

    [Fact]
    public async Task The_same_operations_with_bits_and_with_lists_leave_the_same_database()
    {
        var dumps = new List<string>();
        foreach (var maskSlots in new[] { 63, 0, 3 })
        {
            var device = await DeviceAsync(o => o.MaskSlots = maskSlots);
            var random = new Random(Seed);
            var model = new Simple();
            for (var i = 1; i <= 300 * Times; i++) await StepAsync(device, model, random, 12, 90, i + 1);
            await SameAsync(device, model, [], "the end");
            var text = new System.Text.StringBuilder();
            foreach (var sql in new[]
                     {
                         "SELECT tid, pk, server_ver, local_seq, dirty, dirty_mask, subs = 0, rejected, deleted, base_ver FROM g9_rows ORDER BY tid, pk",
                         "SELECT Id, Text FROM Tree ORDER BY Id", "SELECT Id, Text FROM Note ORDER BY Id",
                         "SELECT tid, pk, reason, row_json, had_pending, dirty_mask FROM g9_quarantine ORDER BY tid, pk", "SELECT seq FROM g9_clock",
                         "SELECT key, state FROM g9_subscriptions ORDER BY key"
                     })
            {
                foreach (var row in await device.RowsAsync(sql)) text.AppendJoin('|', row).Append('\n');
            }

            dumps.Add(text.ToString());
        }

        Assert.True(dumps[0].Length > 2000);
        foreach (var dump in dumps.Skip(1)) Assert.Equal(dumps[0].Split('\n').Except(dump.Split('\n')).Take(5), dump.Split('\n').Except(dumps[0].Split('\n')).Take(5));
        Assert.Equal(dumps[0], dumps[1]);
        Assert.Equal(dumps[0], dumps[2]);
    }

    [Fact]
    public async Task A_conflict_the_device_lost_to_a_delete_comes_back_held_by_the_lists_that_held_it()
    {
        var device = await DeviceAsync(o =>
        {
            o.MaskSlots = 1;
            o.KeepLostConflicts = true;
        });
        for (var i = 0; i < 3; i++) await device.Store.EnsureSubscriptionAsync("farm", Farm(i), false, null, false, CancellationToken.None);
        foreach (var i in new[] { 1, 2 }) await device.ReconcileAsync(FarmKey(i), 1, [Upserts(1, [(Key(1), 5, "server")])], [], []);
        await device.ExecAsync("UPDATE Tree SET Text = 'mine'");
        var batch = (await device.Store.BuildPushBatchAsync(Tables, 100, 1 << 20, CancellationToken.None))!;
        await device.Store.ApplyPushResultAsync(batch, new G9DtPushResult
        {
            BatchId = batch.BatchId,
            Conflicts = [new G9DtRowConflict { TableId = 1, Key = Key(1), Code = G9SyncErrorCodes.ConflictDeleted, ServerChangedMask = -1 }],
            CanonicalFrames = [KeysOnly(G9ERowBatchOp.Tombstone, 1, [Key(1)], 9)]
        }, CancellationToken.None);

        Assert.Equal("mine", (await device.RowsAsync("SELECT Text FROM Tree"))[0][0]);
        foreach (var i in new[] { 1, 2 })
        {
            Assert.Equal([Key(1)], await device.Store.GetHeldKeysAsync(FarmKey(i), "Tree", [Key(1)]));
            Assert.Equal(new G9CSubscriptionPending(0, 0, 1), await device.Store.GetSubscriptionPendingAsync(FarmKey(i)));
        }

        Assert.Equal(new G9CSubscriptionPending(0, 0, 0), await device.Store.GetSubscriptionPendingAsync(FarmKey(0)));
        Assert.Null(await device.Store.GetSubscriptionPendingAsync("nothing"));
    }

    [Fact]
    public async Task A_real_1_8_1_database_with_63_subscriptions_and_unsent_changes_goes_on_in_place_and_takes_the_64th()
    {
        // Written by the published 1.8.1 TypeScript package (both stores write one schema): js/packages/syncdata/test/fixtures/make-1.8.1.mjs.
        var path = Path.Combine(_folder, "old.db");
        await using (var packed = File.OpenRead(Fixture("store-1.8.1.db.gz")))
        await using (var unpacked = new GZipStream(packed, CompressionMode.Decompress))
        await using (var file = File.Create(path))
        {
            await unpacked.CopyToAsync(file);
        }

        const string rows = "SELECT tid, pk, server_ver, local_seq, dirty, dirty_mask, subs, rejected, deleted FROM g9_rows ORDER BY tid, pk";
        var before = string.Join('\n', (await RowsAsync(path, rows)).Select(r => string.Join('|', r)));
        var device = await DeviceAsync(path: path);
        Assert.Equal(before, string.Join('\n', (await device.RowsAsync(rows)).Select(r => string.Join('|', r))));
        Assert.Equal(3, (await device.Store.GetPendingSummaryAsync(CancellationToken.None)).TotalRows);

        var shared = (string)(await device.RowsAsync("SELECT pk FROM g9_rows WHERE tid = 1 AND dirty = 0 AND deleted = 0 AND (subs >> 62) & 1 = 1 ORDER BY pk LIMIT 1"))[0][0]!;
        var added = await device.Store.EnsureSubscriptionAsync("farm", Farm(63), false, null, false, CancellationToken.None);
        Assert.Equal(64, added.Slot);
        await device.PullAsync(added.Key, [(1, Upserts(1, [(shared, 900, "both"), (Key(5000), 900, "only the new one")]), 2)]);
        await device.Store.RemoveSubscriptionAsync(FarmKey(62), G9EMoveOutPolicy.Delete, CancellationToken.None);
        Assert.Equal("both", (await device.RowsAsync($"SELECT Text FROM Tree WHERE Id = '{shared}'"))[0][0]);
        await device.Store.RemoveSubscriptionAsync(added.Key, G9EMoveOutPolicy.Delete, CancellationToken.None);
        Assert.Empty(await device.RowsAsync($"SELECT Text FROM Tree WHERE Id IN ('{shared}', '{Key(5000)}')"));
        Assert.Equal(3, (await device.Store.BuildPushBatchAsync(Tables, 100, 1 << 20, CancellationToken.None))!.RowCount);
    }

    [Fact]
    public void The_total_of_a_download_gives_way_to_what_the_parts_really_carried()
    {
        var total = new G9CDownloadTotal([new G9DtPlannedPart { Rows = 100 }, new G9DtPlannedPart { Rows = 50 }, new G9DtPlannedPart { Rows = 0 }, new G9DtPlannedPart { Rows = 30 }]);
        Assert.Equal(180, total.At(0, 0));
        Assert.Equal(180, total.At(0, 60));
        Assert.Equal(150, total.At(1, 70));    // the first part ended at 70
        Assert.Equal(150, total.At(1, 90));
        Assert.Equal(160, total.At(1, 130));   // more than was planned: never fewer than are here
        Assert.Equal(160, total.At(3, 130));
        Assert.Equal(135, total.At(4, 135));   // all ended
        Assert.Equal(180, total.At(0, 20));    // a broken stream asks for the first part again

        var samples = new List<G9DtSyncProgress>();
        using var tracker = new G9CSyncProgressTracker(Guid.NewGuid(), samples.Add, () => 0, 0);
        tracker.Plan(G9ESyncPhase.Downloading, 1000);
        tracker.Plan(G9ESyncPhase.Applying, 1000);
        tracker.Enter(G9ESyncPhase.Downloading, 180, 0);
        tracker.SetRowsTotal(150);
        tracker.Report(70);
        tracker.FinishRows(120, 5);
        Assert.Equal((120L, 120L), (samples[^1].RowsDone, samples[^1].RowsTotal));
        Assert.All(samples.Zip(samples.Skip(1)), pair => Assert.True(pair.Second.Overall >= pair.First.Overall && pair.Second.RowsDone <= pair.Second.RowsTotal));
        Assert.True(samples[^1].Overall < 1);
    }

    // ================================================================ the operations

    private static async Task<string> StepAsync(Device device, Simple model, Random random, int count, int keys, int version)
    {
        var store = device.Store;
        var table = 1 + random.Next(2);
        // Half the time one of the last subscriptions: those are the lists.
        var n = random.NextDouble() < 0.5 ? count - 1 - random.Next(Math.Min(count, 8)) : random.Next(count);
        var sub = FarmKey(n);
        var mine = model.Rows.Values.Where(r => r.Table == table && r.Holders.Contains(sub) && r.State != State.Gone).ToList();
        List<Row> Some(IEnumerable<Row> of, int most)
        {
            var all = of.ToList();
            return all.Count == 0 ? [] : Enumerable.Range(0, random.Next(most) + 1).Select(_ => all[random.Next(all.Count)]).Distinct().ToList();
        }

        List<(string Key, long Version, string Text)> Sent(int most) => Enumerable.Range(0, random.Next(most) + 1).Select(_ => Key(random.Next(keys))).Distinct()
            .Order(StringComparer.Ordinal).Select(k => (k, (long)version, $"v{version}-{random.Next(3)}")).ToList();

        async Task EnsureAsync()
        {
            if (!model.Subscriptions.Add(sub)) return;
            await store.EnsureSubscriptionAsync("farm", Farm(n), false, null, false, CancellationToken.None);
        }

        var here = model.Rows.Values.Where(r => r.Table == table && r.State != State.Gone).ToList();
        switch (random.NextDouble())
        {
            case < 0.26:
            {
                await EnsureAsync();
                var rows = Sent(20);
                await device.ReconcileAsync(sub, table, [Upserts(table, rows)], [], []);
                model.Deliver(sub, table, rows);
                return $"deliver {rows.Count} to {sub}";
            }
            case < 0.36:
            {
                var rows = Some(mine, 12);
                await device.ReconcileAsync(sub, table, [], [], rows.Select(r => r.Key).ToList());
                foreach (var row in rows) model.Leave(sub, row);
                return $"move {rows.Count} out of {sub}";
            }
            case < 0.42:
            {
                await EnsureAsync();
                var rows = Some(here.Where(r => r.Holders.Count > 0), 10);
                await device.ReconcileAsync(sub, table, [], rows.Select(r => r.Key).ToList(), []);
                foreach (var row in rows) row.Holders.Add(sub);
                return $"adopt {rows.Count} into {sub}";
            }
            case < 0.5:
            {
                if (!model.Subscriptions.Contains(sub)) return "nothing";
                var rows = Some(here.Where(r => r.Holders.Count > 0), 5);
                if (rows.Count == 0) return "nothing";
                await device.ReconcileAsync(sub, table, [KeysOnly(G9ERowBatchOp.Tombstone, table, rows.Select(r => r.Key), version)], [], []);
                foreach (var row in rows.Where(r => r.State == State.Clean))
                {
                    row.State = State.Gone;
                    row.Holders.Clear();
                }

                return $"tombstones {rows.Count}";
            }
            case < 0.6:
            {
                if (!model.Subscriptions.Contains(sub)) return "nothing";
                await store.MarkForSnapshotAsync(sub, Tables, CancellationToken.None);
                var frames = new List<(int, byte[], int)>();
                var brought = new HashSet<(int, string)>();
                foreach (var t in new[] { 1, 2 })
                {
                    var rows = Sent(40);
                    frames.Add((t, Upserts(t, rows), rows.Count));
                    foreach (var row in rows) brought.Add((t, row.Key));
                    model.Deliver(sub, t, rows);
                }

                await device.PullAsync(sub, frames);
                foreach (var row in model.Rows.Values.Where(r => r.Holders.Contains(sub) && r.State != State.Gone && !brought.Contains((r.Table, r.Key))).ToList()) model.Leave(sub, row);
                return "snapshot of " + sub;
            }
            case < 0.66:
            {
                if (!model.Subscriptions.Remove(sub)) return "nothing";
                await store.RemoveSubscriptionAsync(sub, G9EMoveOutPolicy.Delete, CancellationToken.None);
                foreach (var row in model.Rows.Values.Where(r => r.Holders.Contains(sub))) model.Leave(sub, row);
                return "remove " + sub;
            }
            case < 0.7:
            {
                // An opened document: the ephemeral subscriptions share bit 63 with the lists.
                var parameters = new G9CSyncParameters().Set("Doc", random.Next(4).ToString(System.Globalization.CultureInfo.InvariantCulture));
                var key = G9CSyncParameters.BuildSubscriptionKey("opened", parameters);
                if (model.Subscriptions.Contains(key) && random.NextDouble() < 0.5)
                {
                    await store.RemoveSubscriptionAsync(key, G9EMoveOutPolicy.Delete, CancellationToken.None);
                    model.Subscriptions.Remove(key);
                    foreach (var row in model.Rows.Values.Where(r => r.Holders.Contains(key))) model.Leave(key, row);
                    return "close " + key;
                }

                await store.EnsureSubscriptionAsync("opened", parameters, true, TimeSpan.FromDays(10), false, CancellationToken.None);
                model.Subscriptions.Add(key);
                var rows = Sent(6);
                await device.ReconcileAsync(key, table, [Upserts(table, rows)], [], []);
                model.Deliver(key, table, rows);
                return "open " + key;
            }
            case < 0.8:
            {
                var rows = Some(here.Where(r => r.State != State.Deleted), 3);
                foreach (var row in rows)
                {
                    row.Text = "mine" + version;
                    row.State = State.Edited;
                    await device.ExecAsync($"UPDATE {Names[table - 1]} SET Text = '{row.Text}' WHERE Id = '{row.Key}'");
                }

                return $"edit {rows.Count}";
            }
            case < 0.84:
            {
                var row = model.Row(table, Key(keys + random.Next(keys)));
                if (row.State != State.Gone) return "nothing";
                (row.State, row.Text) = (State.Edited, "new" + version);
                await device.ExecAsync($"INSERT INTO {Names[table - 1]} (Id, Text) VALUES ('{row.Key}', '{row.Text}')");
                return "insert";
            }
            case < 0.89:
            {
                if (Some(here.Where(r => r.State != State.Deleted), 1) is not [var row]) return "nothing";
                // A row the server never saw and nobody holds is simply forgotten.
                var known = await device.RowsAsync($"SELECT server_ver FROM g9_rows WHERE tid = {table} AND pk = '{row.Key}'");
                row.State = (known.Count == 0 || (long)known[0][0]! == 0) && row.Holders.Count == 0 && row.State == State.Edited ? State.Gone : State.Deleted;
                await device.ExecAsync($"DELETE FROM {Names[table - 1]} WHERE Id = '{row.Key}'");
                return "delete";
            }
            case < 0.94:
            {
                if (await store.BuildPushBatchAsync(Tables, 5000, 1 << 24, CancellationToken.None) is not { } batch) return "nothing";
                var pending = model.Rows.Values.Where(r => r.State is State.Edited or State.Deleted).ToList();
                await store.ApplyPushResultAsync(batch, new G9DtPushResult
                {
                    BatchId = batch.BatchId,
                    Accepted = pending.GroupBy(r => r.Table).Select(g => new G9DtAcceptedRows
                    {
                        TableId = g.Key, Keys = g.Select(r => r.Key).ToList(), Versions = g.Select(_ => (long)version).ToList(), Deleted = g.Select(r => r.State == State.Deleted).ToList()
                    }).ToList()
                }, CancellationToken.None);
                foreach (var row in pending) row.State = row.State == State.Deleted ? State.Gone : State.Clean;
                return $"push {pending.Count}";
            }
            case < 0.97:
            {
                var rows = Some(here, 20);
                await store.RefetchRowsAsync(Names[table - 1], rows.Select(r => r.Key).ToList(), CancellationToken.None);
                return $"refetch {rows.Count}";
            }
            case < 0.985:
            {
                await store.PurgeDeletedFeedAsync(0, CancellationToken.None);
                // The newest tombstone stays; the others' metadata is gone, and with it who held them.
                var left = (await device.RowsAsync("SELECT tid, pk FROM g9_rows")).Select(r => ((int)(long)r[0]!, (string)r[1]!)).ToHashSet();
                foreach (var row in model.Rows.Values.Where(r => r.State == State.Gone && !left.Contains((r.Table, r.Key)))) row.Holders.Clear();
                return "purge";
            }
            default:
                await device.RestartAsync();
                return "restart";
        }
    }

    /// <summary>Everything the store says, against the model; the sampled subscriptions are also asked through the public API.</summary>
    private static async Task SameAsync(Device device, Simple model, IReadOnlyList<string> sample, string context)
    {
        var slots = (await device.RowsAsync("SELECT slot, key FROM g9_subscriptions WHERE ephemeral = 0")).ToDictionary(r => (int)(long)r[0]!, r => (string)r[1]!);
        Assert.True(model.Subscriptions.SetEquals((await device.RowsAsync("SELECT key FROM g9_subscriptions")).Select(r => (string)r[0]!)), context);

        var held = new Dictionary<(int, string), HashSet<string>>();
        void Add(int tid, string pk, string holder)
        {
            if (!held.TryGetValue((tid, pk), out var holders)) held[(tid, pk)] = holders = [];
            holders.Add(holder);
        }

        foreach (var row in await device.RowsAsync("SELECT tid, pk, slot, unconfirmed FROM g9_members"))
        {
            Assert.True(slots.ContainsKey((int)(long)row[2]!), context + ": a membership of no subscription");
            Assert.True((long)row[3]! == 0, context + ": unconfirmed left behind");
            Add((int)(long)row[0]!, (string)row[1]!, slots[(int)(long)row[2]!]);
        }

        foreach (var row in await device.RowsAsync("SELECT tid, pk, sub_key FROM g9_ephemeral_rows")) Add((int)(long)row[0]!, (string)row[1]!, (string)row[2]!);
        var metadata = new Dictionary<(int, string), object?[]>();
        foreach (var row in await device.RowsAsync("SELECT tid, pk, subs, dirty, deleted, unconfirmed FROM g9_rows"))
        {
            var id = ((int)(long)row[0]!, (string)row[1]!);
            metadata[id] = row;
            var subs = (long)row[2]!;
            Assert.True(subs < 0 == held.ContainsKey(id), $"{context}: bit 63 of {id}");
            for (var bit = 0; bit < 63; bit++)
            {
                if ((subs & (1L << bit)) != 0) Add(id.Item1, id.Item2, slots[bit]);
            }

            Assert.True((long)row[5]! == 0, context + ": unconfirmed left behind");
        }

        Assert.True(held.Keys.All(metadata.ContainsKey), context + ": a list holds a row without metadata");
        var live = new Dictionary<(int, string), string>();
        for (var t = 0; t < Names.Length; t++)
        {
            foreach (var row in await device.RowsAsync($"SELECT Id, Text FROM {Names[t]}")) live[(t + 1, (string)row[0]!)] = (string)row[1]!;
        }

        foreach (var (id, row) in model.Rows)
        {
            Assert.True(row.Holders.SetEquals(held.GetValueOrDefault(id) ?? []),
                $"{context}: holders of {id}: {string.Join(',', held.GetValueOrDefault(id) ?? [])}, not {string.Join(',', row.Holders)}");
            var dirty = metadata.TryGetValue(id, out var stored) ? (long)stored[3]! : 0;
            Assert.True(dirty == (row.State == State.Edited ? 1 : row.State == State.Deleted ? 2 : 0), $"{context}: pending of {id}");
            var here = row.State is State.Clean or State.Edited;
            Assert.True(live.Remove(id, out var text) == here && (!here || text == row.Text), $"{context}: {id} on the device");
        }

        Assert.True(live.Count == 0, context + ": rows nobody knows");
        Assert.True(model.Quarantine.SetEquals((await device.RowsAsync("SELECT tid, pk FROM g9_quarantine")).Select(r => ((int)(long)r[0]!, (string)r[1]!))), context + ": quarantine");

        foreach (var sub in sample)
        {
            var mine = model.Rows.Values.Where(r => r.Holders.Contains(sub) && r.State != State.Gone).ToList();
            var pending = await device.Store.GetSubscriptionPendingAsync(sub);
            if (!model.Subscriptions.Contains(sub))
            {
                Assert.Null(pending);
                continue;
            }

            Assert.Equal(new G9CSubscriptionPending(mine.Count(r => r.State == State.Edited), mine.Count(r => r.State == State.Deleted), 0), pending);
            for (var t = 0; t < Names.Length; t++)
            {
                var asked = model.Rows.Values.Where(r => r.Table == t + 1).Select(r => r.Key).ToList();
                var keys = await device.Store.GetHeldKeysAsync(sub, Names[t], asked.Select(k => k.ToUpperInvariant()).ToList());
                Assert.Equal(asked.Where(k => mine.Exists(r => r.Table == t + 1 && r.Key == k)), keys.Select(k => k.ToLowerInvariant()));
                var digest = await device.Store.ComputeDigestAsync(sub, Tables[t], CancellationToken.None);
                Assert.True(digest.Counts.Sum(c => (long)c) == mine.Count(r => r.Table == t + 1 && r.State != State.Deleted), $"{context}: digest of {sub}");
            }
        }

        foreach (var (subscription, name, key) in await device.Store.ReadRevertedRowsAsync(CancellationToken.None))
        {
            Assert.True(model.Rows[(name == "farm.Tree" ? 1 : 2, key)].Holders.Contains(subscription), $"{context}: {subscription} does not hold {key}");
        }

        var waiting = (await device.Store.ReadRevertedRowsAsync(CancellationToken.None)).Select(r => (r.Table, r.Key, r.SubscriptionKey)).ToHashSet();
        foreach (var row in await device.RowsAsync("SELECT tid, pk FROM g9_rows WHERE server_ver = -1 AND dirty = 0 AND rejected = 0 AND deleted = 0"))
        {
            var id = ((int)(long)row[0]!, (string)row[1]!);
            foreach (var holder in model.Rows[id].Holders.Where(h => h.StartsWith("farm", StringComparison.Ordinal)))
            {
                Assert.True(waiting.Contains(("farm." + Names[id.Item1 - 1], id.Item2, holder)), $"{context}: {id} waits and is not found through {holder}");
            }
        }
    }

    private enum State { Gone, Clean, Edited, Deleted }

    private sealed class Row(int table, string key)
    {
        public int Table { get; } = table;
        public string Key { get; } = key;
        public string Text { get; set; } = string.Empty;
        public State State { get; set; }

        /// <summary>An accepted local delete keeps them, as the metadata does.</summary>
        public HashSet<string> Holders { get; } = new(StringComparer.Ordinal);
    }

    /// <summary>The model: plain sets, no bits, no lists.</summary>
    private sealed class Simple
    {
        public Dictionary<(int, string), Row> Rows { get; } = [];
        public HashSet<(int, string)> Quarantine { get; } = [];
        public HashSet<string> Subscriptions { get; } = new(StringComparer.Ordinal);

        public Row Row(int table, string key)
        {
            if (!Rows.TryGetValue((table, key), out var row)) Rows[(table, key)] = row = new Row(table, key);
            return row;
        }

        public void Deliver(string subscription, int table, IEnumerable<(string Key, long Version, string Text)> rows)
        {
            foreach (var (key, _, text) in rows)
            {
                var row = Row(table, key);
                row.Holders.Add(subscription);
                if (row.State is State.Edited or State.Deleted) continue;
                (row.State, row.Text) = (State.Clean, text);
            }
        }

        public void Leave(string subscription, Row row)
        {
            row.Holders.Remove(subscription);
            if (row.Holders.Count > 0 || row.State == State.Gone) return;
            if (row.State == State.Edited) Quarantine.Add((row.Table, row.Key));
            row.State = State.Gone;
        }
    }

    // ================================================================ the device

    private async Task<Device> DeviceAsync(Action<G9CSqliteSyncStoreOptions>? configure = null, string? path = null)
    {
        var device = new Device(path ?? Path.Combine(_folder, Guid.NewGuid().ToString("N") + ".db"), configure);
        _devices.Add(device);
        await device.OpenAsync();
        return device;
    }

    private sealed class Device(string path, Action<G9CSqliteSyncStoreOptions>? configure) : IAsyncDisposable
    {
        private int _stage;
        public G9CSqliteSyncStore Store { get; private set; } = null!;

        public async Task OpenAsync()
        {
            var options = new G9CSqliteSyncStoreOptions { DatabasePath = path };
            configure?.Invoke(options);
            Store = new G9CSqliteSyncStore(options);
            await Store.InitializeAsync(Model, CancellationToken.None);
            await Store.SaveHelloAsync(new G9DtHelloResult
            {
                Epoch = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e"), ServerTimeUtc = DateTime.UtcNow, Tables = [.. Tables],
                Definitions =
                [
                    new G9DtSubscriptionDefinition { Name = "farm", Tables = ["farm.Tree", "farm.Note"] },
                    new G9DtSubscriptionDefinition { Name = "opened", Tables = ["farm.Tree", "farm.Note"], Ephemeral = true, TtlSeconds = 1_000_000 }
                ]
            }, CancellationToken.None);
        }

        public async Task RestartAsync()
        {
            await Store.DisposeAsync();
            await OpenAsync();
        }

        public Task<G9CApplyReport> ReconcileAsync(string subscription, int table, IReadOnlyList<byte[]> frames, IReadOnlyList<string> add, IReadOnlyList<string> moveOut) =>
            Store.ApplyReconcileAsync(subscription, Tables[table - 1], frames, add, moveOut, G9EMoveOutPolicy.Delete, CancellationToken.None);

        /// <summary>A whole download: what a hand-over marked and this does not bring moves out after it.</summary>
        public async Task PullAsync(string subscription, IReadOnlyList<(int Table, byte[] Frame, int Rows)> frames)
        {
            var runId = "r" + ++_stage;
            await Store.BeginStagedPullAsync(new G9CStagedPull
            {
                RunId = runId, CreatedUtc = DateTime.UtcNow,
                Plan = new G9DtPullPlan
                {
                    TotalRows = frames.Sum(f => f.Rows),
                    Parts = frames.Select(f => new G9DtPlannedPart { SubscriptionKey = subscription, TableId = f.Table, Kind = G9EPullPartKind.Snapshot, Rows = f.Rows }).ToList(),
                    Cursors = [new G9DtSubscriptionCursor { Key = subscription, Cursor = "c" + _stage, DefinitionHash = "d", AuthHash = "a" }]
                },
                PlannedFromCursors = new Dictionary<string, string?> { [subscription] = null },
                StageSequence = (long)(await RowsAsync("SELECT seq FROM g9_clock"))[0][0]!
            }, CancellationToken.None);
            for (var i = 0; i < frames.Count; i++)
            {
                await Store.StageChunkAsync(runId, new G9DtSyncChunk
                {
                    Sequence = i + 1, Payload = frames[i].Frame, RowCount = frames[i].Rows, SubscriptionKey = subscription, IsFinal = i == frames.Count - 1
                }, CancellationToken.None);
            }

            await Store.ApplyStagedPullAsync(runId, null, null, CancellationToken.None);
        }

        public Task<List<object?[]>> RowsAsync(string sql) => ManySubscriptionsTests.RowsAsync(path, sql);

        public Task ExecAsync(string sql) => ManySubscriptionsTests.RowsAsync(path, sql);

        public async ValueTask DisposeAsync()
        {
            await Store.DisposeAsync();
            using var helper = new AppConnection("Data Source=" + path);
            AppConnection.ClearPool(helper);
        }
    }

    private static async Task<List<object?[]>> RowsAsync(string path, string sql)
    {
        await using var connection = new AppConnection("Data Source=" + path);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<object?[]>();
        while (await reader.ReadAsync())
        {
            var values = new object?[reader.FieldCount];
            for (var i = 0; i < values.Length; i++) values[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            rows.Add(values);
        }

        return rows;
    }

    private static string Key(int i) => $"00000000-0000-4000-8000-{i:x12}";

    private static G9CSyncParameters Farm(int i) => new G9CSyncParameters().Set("Farm", i.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private static string FarmKey(int i) => G9CSyncParameters.BuildSubscriptionKey("farm", Farm(i));

    private static byte[] Upserts(int table, IEnumerable<(string Key, long Version, string Text)> rows)
    {
        using var writer = new G9CRowBatchWriter();
        writer.BeginSection(G9ERowBatchOp.Upsert, table, G9ESyncColumnType.Guid, [G9ESyncColumnType.String]);
        foreach (var (key, version, text) in rows)
        {
            writer.BeginRow(Guid.Parse(key), version);
            writer.WriteString(text);
            writer.EndRow();
        }

        writer.EndSection();
        return writer.ToFrame(G9ECompression.None);
    }

    private static byte[] KeysOnly(G9ERowBatchOp op, int table, IEnumerable<string> keys, long version)
    {
        using var writer = new G9CRowBatchWriter();
        writer.BeginSection(op, table, G9ESyncColumnType.Guid, []);
        foreach (var key in keys) writer.AddKey(Guid.Parse(key), version);
        writer.EndSection();
        return writer.ToFrame(G9ECompression.None);
    }

    private static string Fixture(string name, [CallerFilePath] string source = "") =>
        Path.Combine(Path.GetDirectoryName(source)!, "..", "..", "..", "js", "packages", "syncdata", "test", "fixtures", name);
}
