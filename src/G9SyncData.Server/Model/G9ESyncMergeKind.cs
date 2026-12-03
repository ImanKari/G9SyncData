namespace G9SyncData.Server.Model;

/// <summary>What a declared merge does with a column both sides changed (ADR-0082).</summary>
public enum G9ESyncMergeKind : byte
{
    /// <summary>A set of scalars (a PostgreSQL array such as <c>uuid[]</c>, or a JSON array of scalars): additions and removals of both sides.</summary>
    Set = 1,

    /// <summary>A JSON array of objects identified by a key: per item three-way, the newer edit wins an item both sides changed, order kept.</summary>
    ListByKey = 2,

    /// <summary>A JSON array of entries identified by a key (one per user, say): like <see cref="ListByKey" />, an entry both sides changed is combined field by field.</summary>
    MapByKey = 3,

    /// <summary>One JSON object: per top-level property three-way, the newer edit wins a property both sides changed.</summary>
    Object = 4,

    /// <summary>One JSON value as a whole: the side that changed it wins, the newer edit when both did.</summary>
    WholeValue = 5
}
