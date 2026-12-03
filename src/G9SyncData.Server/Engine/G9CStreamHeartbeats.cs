using System.Runtime.CompilerServices;
using G9SyncData.Protocol;

namespace G9SyncData.Server.Engine;

/// <summary>
///     Heartbeats for a server stream (ADR-0083): while the next chunk is not ready, a chunk with no payload (sequence -1, not final)
///     leaves every interval. Every client version skips a chunk without a payload on the Reconcile and FetchRows streams, and its idle
///     watchdog counts any chunk - so the watchdog fires only when the server is really gone, never while a long query runs.
/// </summary>
internal static class G9CStreamHeartbeats
{
    public static async IAsyncEnumerable<G9DtSyncChunk> With(Func<CancellationToken, IAsyncEnumerable<G9DtSyncChunk>> open, TimeSpan interval,
        CancellationToken outer, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(outer, cancellationToken);
        var ct = linked.Token;
        if (interval <= TimeSpan.Zero)
        {
            await foreach (var chunk in open(ct).WithCancellation(ct).ConfigureAwait(false)) yield return chunk;
            yield break;
        }

        var enumerator = open(ct).GetAsyncEnumerator(ct);
        Task<bool>? next = null;
        try
        {
            while (true)
            {
                next ??= enumerator.MoveNextAsync().AsTask();
                using (var wait = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    var delay = Task.Delay(interval, wait.Token);
                    var first = await Task.WhenAny(next, delay).ConfigureAwait(false);
                    await wait.CancelAsync().ConfigureAwait(false);
                    if (first != next)
                    {
                        ct.ThrowIfCancellationRequested();
                        yield return new G9DtSyncChunk { Sequence = -1 };
                        continue;
                    }
                }

                var more = await next.ConfigureAwait(false);
                next = null;
                if (!more) yield break;
                yield return enumerator.Current;
            }
        }
        finally
        {
            // An abandoned stream (the client went away, or the consumer stopped) cancels the source first: a source enumerator may not be
            // disposed while its MoveNextAsync is still running.
            if (next is not null)
            {
                await linked.CancelAsync().ConfigureAwait(false);
                try
                {
                    await next.ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    // The source's own cancellation or failure: the stream is over either way.
                }
            }

            await enumerator.DisposeAsync().ConfigureAwait(false);
        }
    }
}
