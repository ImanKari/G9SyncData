using System.Globalization;
using G9SyncData.Protocol;

namespace G9SyncData.Client.Runs;

/// <summary>
///     How large the messages of a snapshot file are (ADR-0111, ADR-0112): whole segments on a link that carries them, since every message
///     costs a slow phone time of its own; smaller ones once a stream broke, by the rate of the last messages or, when nothing arrived, a
///     quarter each time; larger ones when twice as much fits. A growth the link then breaks makes the next one need eight times the proof,
///     so a link that swings does not swing the size. Twin of TypeScript <c>FileMessageSize</c>, whose link simulation covers both.
/// </summary>
internal sealed class G9CFileMessageSize
{
    /// <summary>The smallest message asked for, the first size after a whole segment failed without a word, and the size from which on it comes whole.</summary>
    private const int Smallest = 16 * 1024;

    private const int FirstStep = 128 * 1024;
    private const int WholeFrom = 512 * 1024;

    /// <summary>A message should take about this long: far inside the 30 s after which a connection that receives nothing complete is given up.</summary>
    private const double MessageSeconds = 4;

    /// <summary>The rate is that of the last messages, so a link that changes is noticed after as many.</summary>
    private const int Window = 4;

    /// <summary>Bytes that must come at a better rate, one after the other, before larger messages are asked for; and what each regret multiplies it by.</summary>
    private const long ProofBytes = 64 * 1024;

    private const int Regret = 8;

    private readonly Queue<(int Bytes, double Ms)> _recent = new();
    private int _seen;
    private long _good;
    private long _proof = ProofBytes;
    private bool _grew;

    /// <summary>Bytes per message to ask for; 0 = whole segments.</summary>
    public int Bytes { get; set; }

    /// <summary>Bytes a second over the last messages, or null before a second message arrived.</summary>
    public double? Rate => _recent.Count == 0 ? null : _recent.Sum(m => (long)m.Bytes) * 1000d / Math.Max(1, _recent.Sum(m => m.Ms));

    /// <summary>The size worth asking for again in the middle of a file, or null: at least twice this one, proven by the last messages.</summary>
    public int? Better => Rate is { } rate && _recent.Count == Window && _good >= _proof && FitsTwice() ? Fitting(rate) : null;

    /// <summary>What an earlier life of the app learned: a size this class would choose itself, or nothing.</summary>
    public void Restore(int? bytes)
    {
        if (bytes is >= Smallest and < WholeFrom && int.IsPow2(bytes.Value)) Bytes = bytes.Value;
    }

    /// <summary>A new stream: its rate is its own.</summary>
    public void Begin()
    {
        _recent.Clear();
        (_seen, _good) = (0, 0);
    }

    /// <summary>A message of a file arrived. The first one waited for the server too (it may still build the file): not counted.</summary>
    public void Arrived(int bytes, double waitedMs)
    {
        if (_seen++ == 0 || !(waitedMs >= 0) || bytes <= 0) return;
        _recent.Enqueue((bytes, waitedMs));
        if (_recent.Count > Window) _recent.Dequeue();
        _good = FitsTwice() ? _good + bytes : 0;
    }

    /// <summary>The stream broke while a file was coming. Never larger; as it was when the link was fast (then the size was not the reason).</summary>
    public void Failed()
    {
        if (Rate is not { } rate) Bytes = Bytes == 0 ? FirstStep : Math.Max(Smallest, Bytes / 4);
        else if (Fitting(rate) is var fit and not 0) Bytes = Bytes == 0 ? fit : Math.Min(Bytes, fit);
        if (_grew && _proof < int.MaxValue) _proof *= Regret;
        _grew = false;
    }

    public void Grow(int bytes) => (Bytes, _grew) = (bytes, true);

    /// <summary>The stream ended well: the next one starts with what fits this link.</summary>
    public void Finished()
    {
        if (Rate is { } rate) Bytes = Fitting(rate);
        (_proof, _grew) = (ProofBytes, false);
    }

    private bool FitsTwice() => Bytes != 0 && Rate is { } rate && Fitting(rate) is var fit && (fit == 0 || fit >= Bytes * 2);

    private static int Fitting(double rate)
    {
        var bytes = Math.Pow(2, Math.Floor(Math.Log2(Math.Max(1, rate * MessageSeconds))));
        return bytes >= WholeFrom ? 0 : (int)Math.Max(Smallest, bytes);
    }
}

/// <summary>
///     Puts the parts of a segment together again, in memory: a segment is checked and written as a whole. What arrived of a segment when the
///     stream broke is kept for the next one (<see cref="Held" />): on a link that never lives as long as a segment takes, that is the only way on.
/// </summary>
internal sealed class G9CFileSegmentParts(string runId)
{
    private readonly List<byte[]> _payloads = [];
    private Segment? _segment;
    private string? _manifest;
    private int _next;

    private sealed class Segment(string fileId, int index, string? sha256)
    {
        public string FileId => fileId;
        public int Index => index;
        public string? Sha256 => sha256;
        public G9DtSnapshotFileManifest? Manifest { get; set; }
    }

    /// <summary>The staged pull these parts belong to.</summary>
    public string RunId => runId;

    /// <summary>The last segment was joined from two streams: when it fails its check, the server's bytes had changed in between - ask for it again.</summary>
    public bool Carried { get; private set; }

    /// <summary>Compressed bytes held of a segment that is not complete.</summary>
    public int Bytes => _segment is null ? 0 : _payloads.Sum(p => p.Length);

    /// <summary><c>{file sha256}:{segment}:{bytes}</c> for a stream that starts at segment <paramref name="index" />; what is held of another one is dropped.</summary>
    public string? Held(int index)
    {
        if (_segment is { Sha256: not null } segment && segment.Index == index && Bytes > 0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{segment.Sha256}:{index}:{Bytes}");
        }

        Clear();
        return null;
    }

    public void Clear()
    {
        _segment = null;
        _payloads.Clear();
        _next = 0;
        Carried = false;
    }

    /// <summary>The chunk to stage - as it came, or the whole segment with its last part - or null while parts are missing.</summary>
    public G9DtSyncChunk? Join(G9DtSyncChunk chunk)
    {
        if (chunk.File is not { } file) return chunk;
        if (file.Manifest is not null) _manifest = file.Manifest.Sha256;
        var parts = Math.Max(1, file.Parts);
        if (parts == 1 && file.At == 0)
        {
            Clear();
            return chunk;
        }

        if (file.Part == 0 && file.At == 0)
        {
            Clear();
            _segment = new Segment(file.FileId, file.Index, _manifest);
        }

        var follows = file.Part == 0 ? file.At == Bytes && (file.At == 0 || _segment?.Sha256 == _manifest) : file.Part == _next;
        if (_segment is null || chunk.Payload is null || _segment.FileId != file.FileId || _segment.Index != file.Index || !follows)
        {
            Clear();
            throw new G9CSyncException(G9SyncErrorCodes.NetworkFailure, $"Part {file.Part} of segment {file.Index} of snapshot file {file.FileId} arrived out of order.")
                { Retryable = true };
        }

        if (file.Part == 0 && file.At > 0) Carried = true;
        _segment.Manifest = file.Manifest ?? _segment.Manifest;
        _payloads.Add(chunk.Payload);
        _next = file.Part + 1;
        if (file.Part < parts - 1) return null;
        var payload = new byte[Bytes];
        var at = 0;
        foreach (var part in _payloads)
        {
            part.CopyTo(payload, at);
            at += part.Length;
        }

        file.Manifest = _segment.Manifest;
        chunk.Payload = payload;
        var carried = Carried;
        Clear();
        Carried = carried;
        return chunk;
    }
}
