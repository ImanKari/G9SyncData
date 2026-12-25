using G9SyncData.Protocol;

namespace G9SyncData.Client.Runs;

/// <summary>
///     How large the messages of a snapshot file are (ADR-0111): whole segments on a link that carries them, since every message costs a slow
///     phone time of its own; smaller ones once a stream broke, by the rate it measured or, when nothing arrived, a quarter each time. Kept
///     for the engine's life, so the next download starts with what the last one learned. Twin of TypeScript <c>FileMessageSize</c>.
/// </summary>
internal sealed class G9CFileMessageSize
{
    /// <summary>The smallest message asked for, the first size after a whole segment failed without a word, and the size from which on it comes whole.</summary>
    private const int Smallest = 16 * 1024;

    private const int FirstStep = 128 * 1024;
    private const int WholeFrom = 512 * 1024;

    /// <summary>A message should take about this long: far inside the 30 s after which a connection that receives nothing complete is given up.</summary>
    private const double MessageSeconds = 4;

    /// <summary>Bytes a rate is judged on before the stream is asked for again in larger messages.</summary>
    private const int JudgedOn = 64 * 1024;

    private long _received;
    private double _waitedMs;
    private int _seen;

    /// <summary>Bytes per message to ask for; 0 = whole segments.</summary>
    public int Bytes { get; set; }

    /// <summary>Bytes a second, or null before a second message arrived.</summary>
    public double? Rate => _received == 0 ? null : _received * 1000d / Math.Max(1, _waitedMs);

    /// <summary>The size worth asking for again in the middle of a file, or null: at least four times this one, on a rate that is known.</summary>
    public int? Better
    {
        get
        {
            if (Bytes == 0 || Rate is not { } rate || _received < JudgedOn) return null;
            var fit = Fitting(rate);
            return fit == 0 || fit >= Bytes * 4L ? fit : null;
        }
    }

    /// <summary>A new stream: its rate is its own.</summary>
    public void Begin() => (_received, _waitedMs, _seen) = (0, 0, 0);

    /// <summary>A message of a file arrived. The first one waited for the server too (it may still build the file): not counted.</summary>
    public void Arrived(int bytes, double waitedMs)
    {
        if (_seen++ == 0) return;
        _received += bytes;
        _waitedMs += Math.Max(0, waitedMs);
    }

    /// <summary>The stream broke while a file was coming. Never larger; as it was when the link was fast (then the size was not the reason).</summary>
    public void Failed()
    {
        if (Rate is not { } rate)
        {
            Bytes = Bytes == 0 ? FirstStep : Math.Max(Smallest, Bytes / 4);
            return;
        }

        var fit = Fitting(rate);
        if (fit != 0) Bytes = Bytes == 0 ? fit : Math.Min(Bytes, fit);
    }

    /// <summary>The stream ended well: the next one starts with what fits this link.</summary>
    public void Finished()
    {
        if (Rate is { } rate) Bytes = Fitting(rate);
    }

    private static int Fitting(double rate)
    {
        var bytes = Math.Pow(2, Math.Floor(Math.Log2(Math.Max(1, rate * MessageSeconds))));
        return bytes >= WholeFrom ? 0 : (int)Math.Max(Smallest, bytes);
    }
}

/// <summary>Puts the parts of a segment together again, in memory: a segment is checked and written as a whole.</summary>
internal sealed class G9CFileSegmentParts
{
    private readonly List<byte[]> _payloads = [];
    private G9DtFileSegment? _first;

    /// <summary>The chunk to stage - as it came, or the whole segment with its last part - or null while parts are missing.</summary>
    public G9DtSyncChunk? Join(G9DtSyncChunk chunk)
    {
        if (chunk.File is not { Parts: > 1 } file) return chunk;
        if (file.Part == 0)
        {
            _first = file;
            _payloads.Clear();
        }

        if (_first is null || chunk.Payload is null || _first.FileId != file.FileId || _first.Index != file.Index || _payloads.Count != file.Part)
        {
            throw new G9CSyncException(G9SyncErrorCodes.NetworkFailure, $"Part {file.Part} of segment {file.Index} of snapshot file {file.FileId} arrived out of order.")
                { Retryable = true };
        }

        _payloads.Add(chunk.Payload);
        if (file.Part < file.Parts - 1) return null;
        var payload = new byte[_payloads.Sum(p => p.Length)];
        var at = 0;
        foreach (var part in _payloads)
        {
            part.CopyTo(payload, at);
            at += part.Length;
        }

        file.Manifest = _first.Manifest;
        chunk.Payload = payload;
        _payloads.Clear();
        _first = null;
        return chunk;
    }
}
