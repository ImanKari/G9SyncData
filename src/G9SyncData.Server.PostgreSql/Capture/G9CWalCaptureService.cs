using System.Diagnostics;
using G9SyncData.Server.Capture;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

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

            await RunRepairsAsync(stoppingToken).ConfigureAwait(false);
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

        // A pending rescan runs beside the stream: both record current state with the same idempotent statement, so their
        // order does not matter, and the slot already covers every change made while the rescan runs.
        using var repairCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var repairs = RunRepairsAsync(repairCancellation.Token);

        var sincePurge = Stopwatch.StartNew();
        try
        {
            await foreach (var batch in source.ReadAsync(G9CChangePosition.Start, stoppingToken).ConfigureAwait(false))
            {
                store.ConsumerError = null;
                await store.ConsumeAsync(source, batch, stoppingToken).ConfigureAwait(false);
                if (sincePurge.Elapsed >= wal.SyncPointRetention)
                {
                    await store.PurgeSyncPointsAsync(wal.SyncPointRetention, stoppingToken).ConfigureAwait(false);
                    sincePurge.Restart();
                }
            }
        }
        finally
        {
            await repairCancellation.CancelAsync().ConfigureAwait(false);
            await repairs.ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     The pending rescan and the slots left to drop, tried again until both are done (ADR-0117). A failed rescan used to wait for the
    ///     stream's next reconnect, which a healthy stream never needs.
    /// </summary>
    private async Task RunRepairsAsync(CancellationToken cancellationToken)
    {
        var wal = store.Options.Wal;
        var delay = wal.RetryDelay;
        while (true)
        {
            try
            {
                if (store.IsWalMode) await store.RescanPendingAsync(cancellationToken).ConfigureAwait(false);
                if (await store.DropOldSlotsAsync(cancellationToken).ConfigureAwait(false) == 0) return;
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
