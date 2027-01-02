using System.Diagnostics;
using G9SyncData.Server.Capture;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace G9SyncData.Server.PostgreSql.Capture;

/// <summary>
///     The WAL consumer (ADR-0028): records changes made outside G9SyncData in the tracking tables, answers capture sync
///     points, and repairs a capture gap (a lost or missing slot) with a rescan. In trigger mode it only drops what WAL mode left.
///     <para>
///         Ordering contract, and the reason it cannot be loosened: a batch's WAL position is confirmed only after its
///         tracking rows are committed (LES-0015), and sync points are answered in stream order, so answering one proves
///         every earlier transaction is already recorded. Pushes do NOT depend on this service: they record the state of the
///         rows they touch themselves, so a stopped consumer delays deliveries to devices but never blocks or corrupts a write.
///     </para>
///     <para>
///         Exactly one consumer per slot runs at a time: PostgreSQL refuses a second connection to an active slot, so extra
///         server instances simply retry in the background and take over if the active one stops.
///     </para>
/// </summary>
internal sealed partial class G9CWalCaptureService(
    G9CSyncServerEngine engine,
    G9CPostgresSyncStore store,
    ILoggerFactory loggerFactory) : BackgroundService
{
    private readonly ILogger<G9CWalCaptureService> _logger = loggerFactory.CreateLogger<G9CWalCaptureService>();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var wal = store.Options.Wal;
        var delay = wal.RetryDelay;
        if (!store.IsWalMode)
        {
            // Trigger mode has nothing to consume. What may be left of WAL mode is a slot another process was still reading at the start.
            try
            {
                await store.WaitUntilReadyAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            await RunRepairsAsync(null, stoppingToken).ConfigureAwait(false);
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            var attached = Stopwatch.StartNew();
            try
            {
                await engine.EnsureInitializedAsync(stoppingToken).ConfigureAwait(false);
                await ConsumeAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                G9CPostgresWalTelemetry.ConsumerRestarts.Add(1);
                store.ConsumerError = exception.Message;
                if (attached.Elapsed > wal.MaxRetryDelay) delay = wal.RetryDelay;   // it had worked: this is a new failure
                LogConsumerFailed(_logger, exception, delay.TotalSeconds);
            }

            try
            {
                await Task.Delay(delay, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            delay = Next(delay, wal);
        }
    }

    private async Task ConsumeAsync(CancellationToken stoppingToken)
    {
        var wal = store.Options.Wal;

        // Before attaching: a missing or invalidated slot is re-created, and the gap it implies is scheduled for a rescan.
        await store.EnsureSlotForConsumerAsync(stoppingToken).ConfigureAwait(false);

        await using var source = store.OpenSource(wal.SlotName, loggerFactory.CreateLogger<G9CLogicalReplicationChangeSource>());

        LogConsumerStarted(_logger, wal.SlotName, wal.PublicationName);

        // Repairs run beside the stream: a rescan and the consumer record current state with the same idempotent statement, so their
        // order does not matter, and the slot already covers every change made while the rescan runs.
        using var repairCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var repairs = RunRepairsAsync(source, repairCancellation.Token);

        var sincePurge = Stopwatch.StartNew();
        try
        {
            await foreach (var batch in source.ReadAsync(G9CChangePosition.Start, stoppingToken).ConfigureAwait(false))
            {
                await store.ConsumeAsync(source, batch, stoppingToken).ConfigureAwait(false);
                if (sincePurge.Elapsed >= wal.SyncPointRetention)
                {
                    await store.PurgeSyncPointsAsync(wal.SyncPointRetention, stoppingToken).ConfigureAwait(false);
                    sincePurge.Restart();
                }
            }
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UndefinedObject)
        {
            // The slot is older than the publication: PostgreSQL before 18 can never decode what lies between them.
            await store.GiveUpUndecodableSlotAsync(stoppingToken).ConfigureAwait(false);
            throw;
        }
        finally
        {
            await repairCancellation.CancelAsync().ConfigureAwait(false);
            await repairs.ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     What a start or a gap left to do, tried again until nothing is left (ADR-0117): the pending rescan, the tables still recorded by
    ///     transitional triggers, the slots to drop. The first two belong to the process that reads the slot (ADR-0118): a node standing by
    ///     must not declare a gap repaired, or leave a table to the slot, while another build - which may not know the table - reads it.
    /// </summary>
    private async Task RunRepairsAsync(G9CLogicalReplicationChangeSource? source, CancellationToken cancellationToken)
    {
        var wal = store.Options.Wal;
        var delay = wal.RetryDelay;
        while (true)
        {
            try
            {
                while (source is not null && !await store.IsReadByAsync(source, cancellationToken).ConfigureAwait(false))
                {
                    await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                }

                var done = true;
                if (source is not null)
                {
                    await store.TakeOverAsync(cancellationToken).ConfigureAwait(false);
                    await store.RescanPendingAsync(cancellationToken).ConfigureAwait(false);
                    store.ConsumerError = null;
                    done = await store.GuardTransitionalAsync(cancellationToken).ConfigureAwait(false);
                }

                if (await store.DropOldSlotsAsync(cancellationToken).ConfigureAwait(false) == 0 && done) return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;   // the consumer is stopping; the flag stays set and the next attach resumes the rescan
            }
            catch (Exception exception)
            {
                store.ConsumerError = "rescan: " + exception.Message;
                LogRescanFailed(_logger, exception, delay.TotalSeconds);
            }

            try
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            delay = Next(delay, wal);
        }
    }

    private static TimeSpan Next(TimeSpan delay, G9CPostgresWalOptions wal) => TimeSpan.FromTicks(Math.Min(wal.MaxRetryDelay.Ticks, delay.Ticks * 2));

    [LoggerMessage(EventId = 7320, Level = LogLevel.Information, Message = "G9SyncData WAL consumer streaming from slot '{SlotName}', publication '{Publication}'")]
    private static partial void LogConsumerStarted(ILogger logger, string slotName, string publication);

    [LoggerMessage(EventId = 7321, Level = LogLevel.Warning, Message = "G9SyncData WAL consumer failed; reconnecting in {DelaySeconds} s")]
    private static partial void LogConsumerFailed(ILogger logger, Exception exception, double delaySeconds);

    [LoggerMessage(EventId = 7322, Level = LogLevel.Error, Message = "G9SyncData rescan failed; it stays pending and is tried again in {DelaySeconds} s")]
    private static partial void LogRescanFailed(ILogger logger, Exception exception, double delaySeconds);
}
