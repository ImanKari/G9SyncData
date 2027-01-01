using G9SyncData.IntegrationTests.Infrastructure;
using G9SyncData.Protocol;
using G9SyncData.Server.PostgreSql;
using Npgsql;
using Npgsql.Replication;
using static G9SyncData.IntegrationTests.Infrastructure.TestSchema;

namespace G9SyncData.IntegrationTests.Capture;

/// <summary>
///     Entering and leaving WAL capture, and everything that can go wrong on the way (ADR-0117). One rule is tested from many sides: a
///     committed server change reaches every device, whatever mode it was made in, whenever the process died, whoever held the slot.
/// </summary>
public sealed class WalTransitionTests(ITestOutputHelper output)
{
    private static readonly string Tracking = "g9sync.\"farm__Pot\"";

    // ================================================================ the slot belongs to somebody else

    [PostgresLogicalFact]
    public async Task A_slot_of_another_database_is_refused_at_the_start_with_the_database_named()
    {
        await using var first = await SyncHarness.CreateAsync(output, walCapture: true);
        await using var second = await SyncHarness.CreateAsync(output, walCapture: false);
        var failure = await Assert.ThrowsAsync<G9CSyncException>(() => second.StartServerAsync(walCapture: true, consume: false, postgres: o => o.Wal.SlotName = first.SlotName));
        Assert.Contains(first.SlotName, failure.Message, StringComparison.Ordinal);
        Assert.Contains("database", failure.Message, StringComparison.OrdinalIgnoreCase);

        // Refused before anything changed: the triggers of the second database still record its writers.
        await AssertStillCapturesAsync(second);
    }

    [PostgresLogicalFact]
    public async Task A_slot_of_another_plugin_is_refused_at_the_start()
    {
        await using var harness = await SyncHarness.CreateAsync(output, walCapture: false);
        await RawAsync(harness, "SELECT pg_create_logical_replication_slot($1, 'test_decoding')", harness.SlotName);
        var failure = await Assert.ThrowsAsync<G9CSyncException>(() => harness.StartServerAsync(walCapture: true, consume: false));
        Assert.Contains("test_decoding", failure.Message, StringComparison.Ordinal);
        await AssertStillCapturesAsync(harness);
    }

    // ================================================================ a start that fails or dies

    [PostgresLogicalFact]
    public async Task A_start_that_cannot_open_the_replication_connection_leaves_the_writers_captured()
    {
        await using var harness = await SyncHarness.CreateAsync(output, walCapture: false);
        await Assert.ThrowsAnyAsync<Exception>(() => harness.StartServerAsync(walCapture: true, consume: false,
            postgres: o => o.Wal.ReplicationConnectionString = "Host=127.0.0.1;Port=1;Username=nobody;Database=none;Timeout=2"));
        await AssertStillCapturesAsync(harness);
    }

    [PostgresFact]
    public async Task A_start_on_a_server_without_logical_wal_leaves_the_writers_captured()
    {
        await using var harness = await SyncHarness.CreateAsync(output, walCapture: false);
        if (await harness.ScalarServerAsync<string>("SELECT current_setting('wal_level')") == "logical") return;   // run once against wal_level=replica
        var failure = await Assert.ThrowsAsync<G9CSyncException>(() => harness.StartServerAsync(walCapture: true, consume: false));
        Assert.Contains("wal_level", failure.Message, StringComparison.Ordinal);
        await AssertStillCapturesAsync(harness);
    }

    [PostgresLogicalFact]
    public async Task Writes_made_while_the_tables_are_seeded_reach_the_devices()
    {
        await using var harness = await SyncHarness.CreateAsync(output, walCapture: false);
        var (site, client, pots) = await DeviceAsync(harness, 6);
        await using var _ = client;

        // Seeding stops at the first row of Site until the lock goes: the slot is there, Pot is not seeded yet.
        await using var gate = await GateAsync(harness, "Site");
        var starting = harness.StartServerAsync(walCapture: true);
        await UntilAsync(() => SlotExistsAsync(harness, harness.SlotName));
        await UntilAsync(() => gate.IsWaitedForAsync());
        await RawAsync(harness, """UPDATE farm."Pot" SET "Status" = 5 WHERE "Id" = $1""", pots[0]);
        await RawAsync(harness, """DELETE FROM farm."Pot" WHERE "Id" = $1""", pots[1]);
        var added = Guid.NewGuid();
        await RawAsync(harness, """INSERT INTO farm."Pot" ("Id", "SiteId", "Code", "Status") VALUES ($1, $2, 'SEEDING', 0)""", added, site);
        await gate.OpenAsync();
        var server = await starting;
        client.InMemory.Engine = server.Engine;

        await client.SyncOkAsync();
        Assert.Equal(5L, await client.ScalarAsync("SELECT Status FROM Pot WHERE Id = $p0", Key(pots[0])));
        Assert.False(await client.ExistsAsync("Pot", pots[1]));
        Assert.True(await client.ExistsAsync("Pot", added));
    }

    [PostgresLogicalFact]
    public async Task A_process_killed_while_it_seeds_loses_nothing_and_the_next_start_finishes()
    {
        await using var harness = await SyncHarness.CreateAsync(output, walCapture: false);
        var (_, client, pots) = await DeviceAsync(harness, 4);
        await using var __ = client;
        await KillWhileSeedingAsync(harness);
        await RawAsync(harness, """UPDATE farm."Pot" SET "Status" = 7 WHERE "Id" = $1""", pots[2]);   // nothing runs
        var server = await harness.StartServerAsync(walCapture: true);
        await server.ExecAsync("""UPDATE farm."Pot" SET "Status" = 8 WHERE "Id" = $1""", pots[3]);
        client.InMemory.Engine = server.Engine;
        await client.SyncOkAsync();
        Assert.Equal(7L, await client.ScalarAsync("SELECT Status FROM Pot WHERE Id = $p0", Key(pots[2])));
        Assert.Equal(8L, await client.ScalarAsync("SELECT Status FROM Pot WHERE Id = $p0", Key(pots[3])));
    }

    [PostgresLogicalFact]
    public async Task A_gap_is_remembered_when_the_process_dies_right_after_the_new_slot()
    {
        await using var harness = await SyncHarness.CreateAsync(output, walCapture: true);
        var (_, client, pots) = await DeviceAsync(harness, 4);
        await using var __ = client;
        await harness.StopCaptureAsync();
        await RawAsync(harness, "SELECT pg_drop_replication_slot($1)", harness.SlotName);
        await RawAsync(harness, """UPDATE farm."Pot" SET "Status" = 6 WHERE "Id" = $1""", pots[0]);

        // The first start dies between creating the slot and anything it would do after it.
        await Assert.ThrowsAnyAsync<Exception>(() => harness.StartServerAsync(consume: false,
            postgres: o => o.Wal.ReplicationConnectionString = "Host=127.0.0.1;Port=1;Username=nobody;Database=none;Timeout=2"));
        await RawAsync(harness, "SELECT pg_create_logical_replication_slot($1, 'pgoutput')", harness.SlotName);

        var server = await harness.StartServerAsync();
        client.InMemory.Engine = server.Engine;
        await UntilAsync(() => harness.ScalarServerAsync<bool>("SELECT NOT wal_rescan_pending FROM g9sync.install"));
        await client.SyncOkAsync();
        Assert.Equal(6L, await client.ScalarAsync("SELECT Status FROM Pot WHERE Id = $p0", Key(pots[0])));
    }

    [PostgresLogicalFact]
    public async Task A_new_slot_name_loses_nothing_and_leaves_no_old_slot_behind()
    {
        await using var harness = await SyncHarness.CreateAsync(output, walCapture: true);
        var (_, client, pots) = await DeviceAsync(harness, 3);
        await using var __ = client;
        await harness.StopCaptureAsync();
        await RawAsync(harness, """UPDATE farm."Pot" SET "Status" = 6 WHERE "Id" = $1""", pots[0]);
        await RawAsync(harness, """DELETE FROM farm."Pot" WHERE "Id" = $1""", pots[1]);

        var renamed = harness.SlotName + "_n";
        var server = await harness.StartServerAsync(postgres: o => o.Wal.SlotName = renamed);
        client.InMemory.Engine = server.Engine;
        await UntilAsync(() => harness.ScalarServerAsync<bool>("SELECT NOT wal_rescan_pending FROM g9sync.install"));
        await client.SyncOkAsync();
        Assert.Equal(6L, await client.ScalarAsync("SELECT Status FROM Pot WHERE Id = $p0", Key(pots[0])));
        Assert.False(await client.ExistsAsync("Pot", pots[1]));
        await UntilAsync(async () => !await SlotExistsAsync(harness, harness.SlotName));
        Assert.True(await SlotExistsAsync(harness, renamed));
    }

    // ================================================================ back to triggers

    [PostgresLogicalTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Going_back_to_triggers_delivers_what_the_consumer_had_not_recorded(bool slotStillThere)
    {
        await using var harness = await SyncHarness.CreateAsync(output, walCapture: true);
        var (site, client, pots) = await DeviceAsync(harness, 5);
        await using var __ = client;
        await harness.StopCaptureAsync();
        if (!slotStillThere) await RawAsync(harness, "SELECT pg_drop_replication_slot($1)", harness.SlotName);
        await RawAsync(harness, """UPDATE farm."Pot" SET "Status" = 6 WHERE "Id" = $1""", pots[0]);
        await RawAsync(harness, """DELETE FROM farm."Pot" WHERE "Id" = $1""", pots[1]);
        var added = Guid.NewGuid();
        await RawAsync(harness, """INSERT INTO farm."Pot" ("Id", "SiteId", "Code", "Status") VALUES ($1, $2, 'LATE', 0)""", added, site);

        var server = await harness.StartServerAsync(walCapture: false);
        client.InMemory.Engine = server.Engine;
        var result = await client.SyncOkAsync();
        Assert.Equal(6L, await client.ScalarAsync("SELECT Status FROM Pot WHERE Id = $p0", Key(pots[0])));
        Assert.False(await client.ExistsAsync("Pot", pots[1]));
        Assert.True(await client.ExistsAsync("Pot", added));
        Assert.True(result.Downloaded <= 3, SyncClient.Describe(result));   // only what changed, not every row
        await UntilAsync(async () => !await SlotExistsAsync(harness, harness.SlotName));   // at once, or by the background when its reader is slow to go
        Assert.Null(await harness.ScalarServerAsync<string?>("SELECT wal_slot FROM g9sync.install"));

        // Trigger mode really runs: a writer is recorded in its own transaction.
        await RawAsync(harness, """UPDATE farm."Pot" SET "Status" = 9 WHERE "Id" = $1""", pots[2]);
        await client.SyncOkAsync();
        Assert.Equal(9L, await client.ScalarAsync("SELECT Status FROM Pot WHERE Id = $p0", Key(pots[2])));
    }

    [PostgresLogicalFact]
    public async Task A_slot_somebody_still_reads_is_remembered_until_it_is_gone()
    {
        await using var harness = await SyncHarness.CreateAsync(output, walCapture: true);
        var (_, client, pots) = await DeviceAsync(harness, 2);
        await using var __ = client;

        // Another process (an old worker shutting down) holds the slot and records nothing.
        await harness.StopCaptureAsync();
        await RawAsync(harness, """UPDATE farm."Pot" SET "Status" = 6 WHERE "Id" = $1""", pots[0]);
        var holder = await HoldSlotAsync(harness);
        var server = await harness.StartServerAsync(walCapture: false, postgres: o => o.Wal.SyncPointTimeout = TimeSpan.FromSeconds(2));
        client.InMemory.Engine = server.Engine;
        await client.SyncOkAsync();
        Assert.Equal(6L, await client.ScalarAsync("SELECT Status FROM Pot WHERE Id = $p0", Key(pots[0])));
        Assert.Equal([harness.SlotName], (await server.Store.GetCaptureStatusAsync()).SlotsToDrop);

        await holder.DisposeAsync();
        await UntilAsync(async () => !await SlotExistsAsync(harness, harness.SlotName));
        await UntilAsync(async () => (await server.Store.GetCaptureStatusAsync()).SlotsToDrop.Count == 0);
    }

    // ================================================================ the consumer beside a push

    [PostgresLogicalTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_older_image_the_consumer_read_never_overwrites_a_newer_push(bool pushDeletes)
    {
        await using var harness = await SyncHarness.CreateAsync(output, walCapture: true);
        var (_, client, pots) = await DeviceAsync(harness, 2);
        await using var __ = client;

        // The push's transaction, in its order: the tracking row is locked, the consumer arrives and waits, then the push writes and commits.
        await using var push = await harness.DataSource.OpenConnectionAsync();
        await using var transaction = await push.BeginTransactionAsync();
        await OnAsync(push, transaction, $"SELECT 1 FROM {Tracking} WHERE \"Id\" = $1 FOR UPDATE", pots[0]);
        await RawAsync(harness, """UPDATE farm."Pot" SET "Status" = 1 WHERE "Id" = $1""", pots[0]);
        await UntilAsync(() => harness.ScalarServerAsync<bool>("SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock')"));
        await OnAsync(push, transaction, "SELECT set_config('g9sync.origin', $1, true)", Guid.NewGuid().ToString());
        await OnAsync(push, transaction, "SELECT pg_logical_emit_message(true, 'g9sync.push', $1)", Guid.NewGuid().ToString());
        await OnAsync(push, transaction, pushDeletes ? """DELETE FROM farm."Pot" WHERE "Id" = $1""" : """UPDATE farm."Pot" SET "Status" = 2 WHERE "Id" = $1""", pots[0]);
        var pushed = await OnAsync(push, transaction, $"SELECT col_hashes::text FROM {Tracking} WHERE \"Id\" = $1", pots[0]);
        await transaction.CommitAsync();
        await harness.WaitForCaptureAsync();

        Assert.Equal(pushDeletes, await harness.ScalarServerAsync<bool>($"SELECT deleted FROM {Tracking} WHERE \"Id\" = $1", pots[0]));
        Assert.Equal(pushed as string, await harness.ScalarServerAsync<string?>($"SELECT col_hashes::text FROM {Tracking} WHERE \"Id\" = $1", pots[0]));
        await client.SyncOkAsync();
        if (pushDeletes) Assert.False(await client.ExistsAsync("Pot", pots[0]));
        else Assert.Equal(2L, await client.ScalarAsync("SELECT Status FROM Pot WHERE Id = $p0", Key(pots[0])));
    }

    // ================================================================ a deployment that changes a table's columns

    [PostgresLogicalFact]
    public async Task A_new_column_makes_no_row_look_changed_and_hides_no_change_made_while_the_server_was_down()
    {
        await using var harness = await SyncHarness.CreateAsync(output, walCapture: true, model: m => ConfigureServer(m, new ServerModelOptions(IncludePotNote: false)));
        var (_, client, pots) = await DeviceAsync(harness, 4);
        await using var __ = client;
        await harness.StopCaptureAsync();
        await RawAsync(harness, """UPDATE farm."Pot" SET "Weight" = 12 WHERE "Id" = $1""", pots[0]);
        var before = await harness.ScalarServerAsync<long>($"SELECT ver FROM {Tracking} WHERE \"Id\" = $1", pots[1]);

        var server = await harness.StartServerAsync(model: ConfigureServer);   // now with Note
        client.InMemory.Engine = server.Engine;
        Assert.Equal(before, await harness.ScalarServerAsync<long>($"SELECT ver FROM {Tracking} WHERE \"Id\" = $1", pots[1]));

        // A device's first edit after the deployment is no conflict: it lands.
        await client.ExecAsync("UPDATE Pot SET Status = 9 WHERE Id = $p0", Key(pots[1]));
        var result = await client.SyncOkAsync();
        Assert.Equal(0, result.Conflicts);
        Assert.Equal(9, await harness.ScalarServerAsync<int>("""SELECT "Status" FROM farm."Pot" WHERE "Id" = $1""", pots[1]));
        Assert.Equal(12d, Convert.ToDouble(await client.ScalarAsync("SELECT Weight FROM Pot WHERE Id = $p0", Key(pots[0])), System.Globalization.CultureInfo.InvariantCulture));
    }

    [PostgresLogicalFact]
    public async Task A_new_column_after_the_slot_was_lost_still_delivers_what_changed_and_only_that()
    {
        await using var harness = await SyncHarness.CreateAsync(output, walCapture: true, model: m => ConfigureServer(m, new ServerModelOptions(IncludePotNote: false)));
        var (_, client, pots) = await DeviceAsync(harness, 4);
        await using var __ = client;
        await harness.StopCaptureAsync();
        await RawAsync(harness, "SELECT pg_drop_replication_slot($1)", harness.SlotName);
        await RawAsync(harness, """UPDATE farm."Pot" SET "Status" = 6 WHERE "Id" = $1""", pots[0]);

        var last = await harness.ScalarServerAsync<long>($"SELECT max(ver) FROM {Tracking}");
        var server = await harness.StartServerAsync(model: ConfigureServer);
        client.InMemory.Engine = server.Engine;
        Assert.Equal(1L, await harness.ScalarServerAsync<long>($"SELECT count(*) FROM {Tracking} WHERE ver > $1", last));
        await client.SyncOkAsync();
        Assert.Equal(6L, await client.ScalarAsync("SELECT Status FROM Pot WHERE Id = $p0", Key(pots[0])));
    }

    /// <summary>
    ///     Everything at once: other writers and a device never stop while capture goes to WAL, dies, changes its slot, goes back to
    ///     triggers and to WAL again. In the end the device holds exactly the server's rows.
    /// </summary>
    [PostgresLogicalFact]
    public async Task Writers_that_never_stop_lose_nothing_through_every_change_of_mode()
    {
        await using var harness = await SyncHarness.CreateAsync(output, walCapture: false);
        var (site, client, _) = await DeviceAsync(harness, 400);
        await using var __ = client;
        using var stop = new CancellationTokenSource();
        var writes = 0;
        var writers = Enumerable.Range(0, 4).Select(n => Task.Run(async () =>
        {
            var random = new Random(n);
            while (!stop.IsCancellationRequested)
            {
                await using var connection = await harness.DataSource.OpenConnectionAsync();
                await using var transaction = await connection.BeginTransactionAsync();
                try
                {
                    for (var i = random.Next(1, 4); i > 0; i--)
                    {
                        await OnAsync(connection, transaction, random.Next(10) switch
                        {
                            0 => """DELETE FROM farm."Pot" WHERE "Id" = (SELECT "Id" FROM farm."Pot" ORDER BY random() LIMIT 1)""",
                            1 or 2 => $"""INSERT INTO farm."Pot" ("Id", "SiteId", "Code", "Status") VALUES (gen_random_uuid(), '{site}', gen_random_uuid()::text, {random.Next(1000)})""",
                            _ => $"""UPDATE farm."Pot" SET "Status" = {random.Next(1000)} WHERE "Id" = (SELECT "Id" FROM farm."Pot" ORDER BY random() LIMIT 1)"""
                        });
                        if (random.Next(8) == 0) await Task.Delay(random.Next(40));
                    }

                    await transaction.CommitAsync();
                    Interlocked.Increment(ref writes);
                    await Task.Delay(random.Next(12));
                }
                catch (PostgresException exception) when (exception.SqlState is PostgresErrorCodes.DeadlockDetected)
                {
                }
            }
        })).ToList();

        HarnessServer? server = null;
        for (var round = 0; round < 8; round++)
        {
            if (server is not null) await server.StopCaptureAsync();
            await Task.Delay(150);
            var wal = round % 4 != 3;
            var slot = harness.SlotName + (round % 4 == 2 ? "_n" : string.Empty);
            using (var kill = new CancellationTokenSource())
            {
                var dying = harness.StartServerAsync(walCapture: wal, consume: false, postgres: o => o.Wal.SlotName = slot, cancellationToken: kill.Token);
                kill.CancelAfter(20 + round * 30);
                try
                {
                    await dying;
                }
                catch (Exception exception) when (exception is OperationCanceledException or NpgsqlException or G9CSyncException)
                {
                }
            }

            server = await harness.StartServerAsync(walCapture: wal, postgres: o => o.Wal.SlotName = slot);
            client.InMemory.Engine = server.Engine;
            var pot = await client.ScalarAsync("SELECT Id FROM Pot LIMIT 1");
            await client.ExecAsync("UPDATE Pot SET Weight = $p0 WHERE Id = $p1", round + 0.5, pot!);
            await client.SyncAsync();   // the row may be deleted by now: a rejection is an answer too
        }

        await stop.CancelAsync();
        await Task.WhenAll(writers);
        await UntilAsync(async () => (await server!.Store.GetCaptureStatusAsync()).IsReady);
        await server!.WaitForCaptureAsync();
        await client.SyncOkAsync();
        output.WriteLine($"{writes} transactions");

        var expected = await harness.ScalarServerAsync<string>("""SELECT string_agg("Id"::text || '=' || "Status", ',' ORDER BY "Id"::text COLLATE "C") FROM farm."Pot" """);
        var actual = (string)(await client.ScalarAsync("SELECT group_concat(lower(Id) || '=' || Status) FROM Pot"))!;
        Assert.Equal(expected!.Split(','), actual.Split(',').Order(StringComparer.Ordinal));
    }

    // ================================================================ readiness

    [PostgresLogicalFact]
    public async Task A_failed_rescan_is_tried_again_and_the_status_says_not_ready_until_it_is_done()
    {
        await using var harness = await SyncHarness.CreateAsync(output, walCapture: true);
        var (_, client, pots) = await DeviceAsync(harness, 2);
        await using var __ = client;
        await harness.StopCaptureAsync();
        await RawAsync(harness, "SELECT pg_drop_replication_slot($1)", harness.SlotName);
        await RawAsync(harness, """UPDATE farm."Pot" SET "Status" = 6 WHERE "Id" = $1""", pots[0]);
        await RawAsync(harness, "CREATE FUNCTION public.g9_fail() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'disk full'; END $$");
        await RawAsync(harness, """CREATE TRIGGER g9_fail BEFORE UPDATE ON g9sync."farm__Pot" FOR EACH ROW EXECUTE FUNCTION public.g9_fail()""");
        await harness.StartCaptureAsync();

        var store = (G9CPostgresSyncStore)harness.Store;
        await UntilAsync(async () => await store.GetCaptureStatusAsync() is { IsSlotActive: true, IsRescanPending: true, IsReady: false, LastConsumerError: not null });
        await Assert.ThrowsAsync<TimeoutException>(() => store.WaitForCaptureAsync(TimeSpan.FromSeconds(1)));

        await RawAsync(harness, "DROP TRIGGER g9_fail ON g9sync.\"farm__Pot\"");
        await UntilAsync(async () => (await store.GetCaptureStatusAsync()).IsReady);   // the stream never broke
        await client.SyncOkAsync();
        Assert.Equal(6L, await client.ScalarAsync("SELECT Status FROM Pot WHERE Id = $p0", Key(pots[0])));

        await harness.StopCaptureAsync();
        await UntilAsync(async () => await store.GetCaptureStatusAsync() is { IsReady: false, IsSlotActive: false, SlotExists: true, WalStatus: "reserved" });
    }

    [PostgresFact]
    public async Task Trigger_mode_is_ready_as_soon_as_the_store_started()
    {
        await using var harness = await SyncHarness.CreateAsync(output, walCapture: false);
        Assert.True(await ((G9CPostgresSyncStore)harness.Store).GetCaptureStatusAsync() is { IsReady: true, IsInitialized: true, SlotName: null, Mode: G9EPostgresCaptureMode.Triggers });
    }

    // ================================================================ roles and scripts

    [PostgresLogicalFact]
    public async Task Only_the_replication_role_needs_the_replication_attribute()
    {
        await using var harness = await SyncHarness.CreateAsync(output, walCapture: false);
        var (_, client, pots) = await DeviceAsync(harness, 2);
        await using var __ = client;
        var app = harness.SlotName + "_app";
        var replication = harness.SlotName + "_repl";
        await RawAsync(harness, $"""
            CREATE ROLE {app} LOGIN; CREATE ROLE {replication} LOGIN REPLICATION;
            GRANT CREATE, CONNECT ON DATABASE {harness.SlotName} TO {app};
            ALTER SCHEMA farm OWNER TO {app}; ALTER SCHEMA g9sync OWNER TO {app};
            DO $$ DECLARE r record; BEGIN
              FOR r IN SELECT format('%I.%I', n.nspname, c.relname) AS name, c.relkind FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                       WHERE n.nspname IN ('farm', 'g9sync') AND (c.relkind = 'r' OR c.relkind = 'S' AND NOT EXISTS (SELECT 1 FROM pg_depend d WHERE d.objid = c.oid AND d.deptype IN ('a', 'i'))) LOOP
                EXECUTE format('ALTER %s %s OWNER TO {app}', CASE r.relkind WHEN 'S' THEN 'SEQUENCE' ELSE 'TABLE' END, r.name);
              END LOOP;
              FOR r IN SELECT p.oid::regprocedure::text AS name FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = 'g9sync' LOOP
                EXECUTE format('ALTER FUNCTION %s OWNER TO {app}', r.name);
              END LOOP;
            END $$;
            """);
        try
        {
            void Replicate(G9CPostgresSyncOptions o) => o.Wal.ReplicationConnectionString =
                new NpgsqlConnectionStringBuilder(PgTestServer.AdminConnectionString) { Database = harness.SlotName, Username = replication, Pooling = false }.ConnectionString;

            var wal = await harness.StartServerAsync(walCapture: true, postgres: Replicate, user: app);
            client.InMemory.Engine = wal.Engine;
            await wal.ExecAsync("""UPDATE farm."Pot" SET "Status" = 6 WHERE "Id" = $1""", pots[0]);
            await client.SyncOkAsync();
            Assert.Equal(6L, await client.ScalarAsync("SELECT Status FROM Pot WHERE Id = $p0", Key(pots[0])));
            await wal.StopCaptureAsync();
            await RawAsync(harness, """UPDATE farm."Pot" SET "Status" = 7 WHERE "Id" = $1""", pots[1]);

            var triggers = await harness.StartServerAsync(walCapture: false, postgres: Replicate, user: app);
            client.InMemory.Engine = triggers.Engine;
            await client.SyncOkAsync();
            Assert.Equal(7L, await client.ScalarAsync("SELECT Status FROM Pot WHERE Id = $p0", Key(pots[1])));
            Assert.False(await SlotExistsAsync(harness, harness.SlotName));
        }
        finally
        {
            await RawAsync(harness, $"REASSIGN OWNED BY {app} TO CURRENT_USER; DROP OWNED BY {app}; DROP ROLE {app}; DROP ROLE {replication}");
        }
    }

    [PostgresLogicalFact]
    public async Task With_reviewed_scripts_capture_is_complete_from_the_first_script_to_the_second()
    {
        await using var harness = await SyncHarness.CreateAsync(output, walCapture: false);
        var (_, client, pots) = await DeviceAsync(harness, 3);
        await using var __ = client;
        var scripts = await harness.StartServerAsync(walCapture: true, consume: false);   // a throw-away installation only to generate scripts from
        await RawAsync(harness, "DROP SCHEMA g9sync CASCADE");
        await RawAsync(harness, "SELECT pg_drop_replication_slot($1)", harness.SlotName);
        await RawAsync(harness, await scripts.Store.GenerateInstallScriptAsync());
        Assert.False(await GuardedAsync());
        await RawAsync(harness, """UPDATE farm."Pot" SET "Status" = 5 WHERE "Id" = $1""", pots[0]);

        var first = await harness.StartServerAsync(walCapture: true, postgres: o => o.AutoInstall = false);
        Assert.False(await GuardedAsync());
        client.InMemory.Engine = first.Engine;
        await first.ExecAsync("""UPDATE farm."Pot" SET "Status" = 6 WHERE "Id" = $1""", pots[1]);
        await client.SyncOkAsync();
        Assert.Equal(5L, await client.ScalarAsync("SELECT Status FROM Pot WHERE Id = $p0", Key(pots[0])));
        Assert.Equal(6L, await client.ScalarAsync("SELECT Status FROM Pot WHERE Id = $p0", Key(pots[1])));

        await RawAsync(harness, await scripts.Store.GenerateInstallScriptAsync());
        Assert.True(await GuardedAsync());
        await first.ExecAsync("""UPDATE farm."Pot" SET "Status" = 7 WHERE "Id" = $1""", pots[2]);
        await client.SyncOkAsync();
        Assert.Equal(7L, await client.ScalarAsync("SELECT Status FROM Pot WHERE Id = $p0", Key(pots[2])));
        await first.DisposeAsync();
        Assert.True((await (await harness.StartServerAsync(walCapture: true, postgres: o => o.AutoInstall = false)).Store.GetCaptureStatusAsync()).IsReady);

        Task<bool> GuardedAsync() => harness.ScalarServerAsync<bool>("SELECT bool_and(tgqual IS NOT NULL) FROM pg_trigger WHERE tgname = 'g9sync_upd'");
    }

    [PostgresLogicalFact]
    public async Task Two_nodes_that_start_together_enter_wal_capture_once()
    {
        await using var harness = await SyncHarness.CreateAsync(output, walCapture: false);
        var (_, client, pots) = await DeviceAsync(harness, 3);
        await using var __ = client;
        var nodes = await Task.WhenAll(harness.StartServerAsync(walCapture: true), harness.StartServerAsync(walCapture: true));
        await nodes[0].ExecAsync("""UPDATE farm."Pot" SET "Status" = 6 WHERE "Id" = $1""", pots[0]);
        client.InMemory.Engine = nodes[1].Engine;
        await client.SyncOkAsync();
        Assert.Equal(6L, await client.ScalarAsync("SELECT Status FROM Pot WHERE Id = $p0", Key(pots[0])));
        Assert.True((await nodes[0].Store.GetCaptureStatusAsync()).IsReady);
        Assert.True((await nodes[1].Store.GetCaptureStatusAsync()).IsReady);
    }

    [PostgresLogicalFact]
    public async Task A_wal_database_restored_beside_its_original_needs_its_own_slot_and_never_touches_the_original_one()
    {
        await using var harness = await SyncHarness.CreateAsync(output, walCapture: true);
        var (_, client, pots) = await DeviceAsync(harness, 3);
        await using var __ = client;
        var copy = await harness.BackupAsync();
        await Assert.ThrowsAsync<G9CSyncException>(() => harness.StartServerAsync(copy, consume: false, postgres: o => o.Wal.SlotName = harness.SlotName));

        var restored = await harness.StartServerAsync(copy);
        await UntilAsync(async () => (await restored.Store.GetCaptureStatusAsync()) is { IsReady: true, SlotsToDrop.Count: 0 });
        Assert.True(await SlotExistsAsync(harness, harness.SlotName));
        await harness.ExecServerAsync("""UPDATE farm."Pot" SET "Status" = 6 WHERE "Id" = $1""", pots[0]);
        await client.SyncOkAsync();
        Assert.Equal(6L, await client.ScalarAsync("SELECT Status FROM Pot WHERE Id = $p0", Key(pots[0])));

        // And the copy taken into trigger mode leaves the original's slot alone too.
        var second = await harness.BackupAsync();
        await harness.StartServerAsync(second, walCapture: false);
        Assert.True(await SlotExistsAsync(harness, harness.SlotName));
    }

    // ================================================================ helpers

    internal static async Task<(Guid Site, SyncClient Client, IReadOnlyList<Guid> Pots)> DeviceAsync(SyncHarness harness, int pots)
    {
        var site = Guid.NewGuid();
        await harness.InsertSiteAsync(site, "North");
        await harness.InsertPotsAsync(site, pots);
        var client = await harness.CreateSubscribedClientAsync(site);
        return (site, client, await harness.PotIdsAsync(site));
    }

    /// <summary>The trigger-mode server still records a writer in the writer's own transaction, and a device gets the change.</summary>
    private static async Task AssertStillCapturesAsync(SyncHarness harness)
    {
        var (_, client, pots) = await DeviceAsync(harness, 2);
        await using var __ = client;
        await RawAsync(harness, """UPDATE farm."Pot" SET "Status" = 3 WHERE "Id" = $1""", pots[0]);
        await client.SyncOkAsync();
        Assert.Equal(3L, await client.ScalarAsync("SELECT Status FROM Pot WHERE Id = $p0", Key(pots[0])));
    }

    private static async Task KillWhileSeedingAsync(SyncHarness harness)
    {
        await using var gate = await GateAsync(harness, "Site");
        using var kill = new CancellationTokenSource();
        var starting = harness.StartServerAsync(walCapture: true, consume: false, cancellationToken: kill.Token);
        await UntilAsync(() => SlotExistsAsync(harness, harness.SlotName));
        await UntilAsync(() => gate.IsWaitedForAsync());
        await kill.CancelAsync();
        await Assert.ThrowsAnyAsync<Exception>(() => starting);
        await gate.OpenAsync();
    }

    /// <summary>Every write to a tracking table waits at an advisory lock this holds.</summary>
    private static async Task<Gate> GateAsync(SyncHarness harness, string table)
    {
        await RawAsync(harness, """UPDATE g9sync."farm__Site" SET col_hashes = NULL""");
        await RawAsync(harness, "CREATE OR REPLACE FUNCTION public.g9_gate() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN PERFORM pg_advisory_xact_lock_shared(4711); RETURN NEW; END $$");
        await RawAsync(harness, $"CREATE TRIGGER g9_gate BEFORE INSERT OR UPDATE ON g9sync.\"farm__{table}\" FOR EACH ROW EXECUTE FUNCTION public.g9_gate()");
        var connection = await harness.DataSource.OpenConnectionAsync();
        await OnAsync(connection, null, "SELECT pg_advisory_lock(4711)");
        return new Gate(harness, connection, table);
    }

    private sealed class Gate(SyncHarness harness, NpgsqlConnection connection, string table) : IAsyncDisposable
    {
        private bool _open;

        public Task<bool> IsWaitedForAsync() => harness.ScalarServerAsync<bool>(
            "SELECT EXISTS (SELECT 1 FROM pg_locks WHERE locktype = 'advisory' AND objid = 4711 AND NOT granted AND database = (SELECT oid FROM pg_database WHERE datname = current_database()))");

        public async Task OpenAsync()
        {
            if (_open) return;
            _open = true;
            await OnAsync(connection, null, "SELECT pg_advisory_unlock(4711)");
            await RawAsync(harness, $"DROP TRIGGER g9_gate ON g9sync.\"farm__{table}\"");
        }

        public async ValueTask DisposeAsync()
        {
            await OpenAsync();
            await connection.DisposeAsync();
        }
    }

    internal static async Task<IAsyncDisposable> HoldSlotAsync(SyncHarness harness)
    {
        var settings = new NpgsqlConnectionStringBuilder(PgTestServer.AdminConnectionString) { Database = harness.SlotName, Pooling = false };
        var connection = new Npgsql.Replication.LogicalReplicationConnection(settings.ConnectionString);
        await connection.Open();
        var stop = new CancellationTokenSource();
        var reading = Task.Run(async () =>
        {
            try
            {
                await foreach (var message in connection.StartReplication(new Npgsql.Replication.PgOutput.PgOutputReplicationSlot(harness.SlotName),
                                   new Npgsql.Replication.PgOutput.PgOutputReplicationOptions(harness.SlotName, Npgsql.Replication.PgOutput.PgOutputProtocolVersion.V1), stop.Token))
                {
                    _ = message;   // never confirmed
                }
            }
            catch (OperationCanceledException)
            {
            }
        });
        await UntilAsync(() => harness.ScalarServerAsync<bool>("SELECT active FROM pg_replication_slots WHERE slot_name = $1", harness.SlotName));
        return new Holder(connection, stop, reading);
    }

    private sealed class Holder(Npgsql.Replication.LogicalReplicationConnection connection, CancellationTokenSource stop, Task reading) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            await reading;
            await connection.DisposeAsync();
            stop.Dispose();
        }
    }

    internal static Task<bool> SlotExistsAsync(SyncHarness harness, string slot) =>
        harness.ScalarServerAsync<bool>("SELECT EXISTS (SELECT 1 FROM pg_replication_slots WHERE slot_name = $1)", slot);

    /// <summary>A server write that does not wait for capture.</summary>
    internal static async Task RawAsync(SyncHarness harness, string sql, params object[] args)
    {
        await using var connection = await harness.DataSource.OpenConnectionAsync();
        await OnAsync(connection, null, sql, args);
    }

    internal static async Task<object?> OnAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql, params object[] args)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var arg in args) command.Parameters.Add(new NpgsqlParameter { Value = arg });
        return await command.ExecuteScalarAsync();
    }

    internal static async Task UntilAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            if (await condition()) return;
            await Task.Delay(25);
        }

        throw new TimeoutException("Condition not met within 30 s.");
    }
}
