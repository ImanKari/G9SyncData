using System.Text;

namespace G9SyncData.Server.Model;

/// <summary>
///     A declared three-way merge for a JSON or array column (ADR-0082): when the device and the server both changed the column since the
///     device's base version, the server merges the device's changes (device value against the BASE value the device uploads) into its own
///     instead of reporting <c>G9S-CON-COLUMNS</c>. Element by element: <c>result = server + (device − base) − (base − device)</c>; an
///     element both sides changed goes to the newer edit (the device's edit time, server-clock corrected, against the row's server change
///     time; a tie keeps the server's). Declared on a String column: <c>.Column("CheckList", String, configure: c => c.Merge(G9CSyncMerge.ListByKey("Id", "Title")))</c>.
/// </summary>
public sealed class G9CSyncMerge
{
    private G9CSyncMerge(G9ESyncMergeKind kind, string[]? key, string[]? fallback, string[] min, string[] max)
    {
        Kind = kind;
        KeyPath = key;
        FallbackKeyPath = fallback;
        MinFields = min;
        MaxFields = max;
    }

    public G9ESyncMergeKind Kind { get; }

    /// <summary>The item key's path inside an item (<c>Id</c>, or <c>Ref.Id</c> for a nested one); null for <see cref="G9ESyncMergeKind.Set" /> and objects.</summary>
    public IReadOnlyList<string>? KeyPath { get; }

    /// <summary>The key of items without one (older rows): this path's value plus its occurrence (the first «Water», the second «Water»).</summary>
    public IReadOnlyList<string>? FallbackKeyPath { get; }

    /// <summary><see cref="G9ESyncMergeKind.MapByKey" />: fields an entry both sides changed keeps the SMALLER value of (a first-seen time).</summary>
    public IReadOnlyList<string> MinFields { get; }

    /// <summary><see cref="G9ESyncMergeKind.MapByKey" />: fields an entry both sides changed keeps the LARGER value of (a last-seen time).</summary>
    public IReadOnlyList<string> MaxFields { get; }

    /// <summary>A set of scalars: <c>uuid[]</c> and other PostgreSQL arrays, or a JSON array of scalars. Duplicates collapse; the server's order is kept, the device's additions follow.</summary>
    public static G9CSyncMerge Set() => new(G9ESyncMergeKind.Set, null, null, [], []);

    /// <summary>
    ///     A JSON array of objects identified by <paramref name="key" /> (dotted for a nested path). Items without it are identified by
    ///     <paramref name="fallbackKey" /> plus occurrence, and items without either by their content plus occurrence. Per item three-way;
    ///     an item both sides changed goes to the newer edit. Order: the device's when the server neither added, removed nor reordered
    ///     items, the server's otherwise (the device's additions after it).
    /// </summary>
    public static G9CSyncMerge ListByKey(string key, string? fallbackKey = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return new G9CSyncMerge(G9ESyncMergeKind.ListByKey, Path(key), fallbackKey is null ? null : Path(fallbackKey), [], []);
    }

    /// <summary>
    ///     A JSON array of entries identified by <paramref name="key" /> (one per user, say). Like <see cref="ListByKey" />, but an entry both
    ///     sides changed is COMBINED: the newer entry's fields, then the smaller value of every <paramref name="min" /> field and the larger
    ///     of every <paramref name="max" /> field of both (JSON ordering: numbers by value, strings - ISO times - by text).
    /// </summary>
    public static G9CSyncMerge MapByKey(string key, IEnumerable<string>? min = null, IEnumerable<string>? max = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return new G9CSyncMerge(G9ESyncMergeKind.MapByKey, Path(key), null, min?.ToArray() ?? [], max?.ToArray() ?? []);
    }

    /// <summary>One JSON object (a GeoJSON Feature, a properties bag): per top-level property; <paramref name="wholeValue" /> merges it as one value.</summary>
    public static G9CSyncMerge Object(bool wholeValue = false) => new(wholeValue ? G9ESyncMergeKind.WholeValue : G9ESyncMergeKind.Object, null, null, [], []);

    /// <summary>A stable text of the declaration, folded into the model's fingerprints.</summary>
    public string Fingerprint
    {
        get
        {
            var text = new StringBuilder(((int)Kind).ToString(System.Globalization.CultureInfo.InvariantCulture));
            text.Append('|').AppendJoin('.', KeyPath ?? []).Append('|').AppendJoin('.', FallbackKeyPath ?? [])
                .Append('|').AppendJoin(',', MinFields).Append('|').AppendJoin(',', MaxFields);
            return text.ToString();
        }
    }

    public override string ToString() => Kind + (KeyPath is null ? string.Empty : "(" + string.Join('.', KeyPath) + ")");

    private static string[] Path(string dotted)
    {
        var parts = dotted.Split('.', StringSplitOptions.TrimEntries);
        if (parts.Any(p => p.Length == 0)) throw new ArgumentException($"'{dotted}' is not a valid JSON path.", nameof(dotted));
        return parts;
    }
}
