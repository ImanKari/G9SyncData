using G9SyncData.Protocol;

namespace G9SyncData.Client.Progress;

/// <summary>
///     How many rows a download will have brought (1.9.0). A plan's counts are upper bounds - they include rows a subscription's When
///     filter leaves out - so a finished download said "229,237 of 308,124". Each part that ends puts what it carried in the place of its
///     estimate. The TypeScript twin: <c>client/downloadTotal.ts</c>.
/// </summary>
internal sealed class G9CDownloadTotal(IReadOnlyList<G9DtPlannedPart> parts)
{
    /// <summary>For each part met in this download: the rows that were here when it began.</summary>
    private readonly Dictionary<int, long> _begins = new() { [0] = 0 };

    /// <summary>The total while part <paramref name="part" /> is coming (every part before it has ended) and <paramref name="rows" /> rows are here.</summary>
    public long At(int part, long rows)
    {
        // Met at its start, by a part that just ended - or in the middle, by a download resumed in a new life of the app: then the part's
        // share of the rows is not known, and counting it as still to come only keeps the total high until the part ends.
        if (!_begins.TryGetValue(part, out var begin)) _begins[part] = begin = rows;
        var total = rows;
        for (var i = Math.Max(0, part); i < parts.Count; i++)
        {
            var planned = Math.Max(0, parts[i].Rows);
            total += i == part ? Math.Max(0, planned - Math.Max(0, rows - begin)) : planned;
        }

        return total;
    }
}
