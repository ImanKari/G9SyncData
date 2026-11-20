using System.Data.Common;
using G9SyncData.Server.Auth;
using G9SyncData.Server.Model;

namespace G9SyncData.Server.Pipeline;

/// <summary>What happens to one uploaded row.</summary>
public enum G9ERowWriteOp : byte
{
    Upsert = 1,
    Delete = 2
}

/// <summary>
///     One uploaded row, after authorisation, validators, transformers and the conflict policy decided what to apply.
/// </summary>
public sealed class G9CRowWrite
{
    /// <summary>Canonical key text.</summary>
    public required string Key { get; init; }

    /// <summary>The key as the store read it (<see cref="Guid" />, <see cref="long" /> or <see cref="string" />).</summary>
    public required object KeyValue { get; init; }

    public required G9ERowWriteOp Op { get; init; }

    /// <summary>True when the row already exists on the server (an update), false for an insert.</summary>
    public required bool Exists { get; init; }

    /// <summary>Device order within the push.</summary>
    public required long Seq { get; init; }

    /// <summary>
    ///     The column values to write, by column name: for an update ONLY the columns the conflict policy decided to apply
    ///     (a column-merged edit carries just its changed columns); for an insert every uploaded column; empty for a delete.
    ///     Values are the store's staged values (Guid, string, int, long, decimal, double, bool, DateTime, byte[], …).
    /// </summary>
    public required IReadOnlyDictionary<string, object?> Values { get; init; }
}

/// <summary>Everything a row writer may use: the push transaction, the caller, and the request's scoped services.</summary>
public sealed class G9CRowWriteContext
{
    public required G9CSyncServerTable Table { get; init; }
    public required Guid ClientId { get; init; }
    public required long BatchId { get; init; }
    public required G9CSyncCaller Caller { get; init; }
    public required G9CSyncAuthContext Auth { get; init; }

    /// <summary>The push connection. Writes MUST use it and <see cref="Transaction" />, or they are outside the push.</summary>
    public required DbConnection Connection { get; init; }

    public required DbTransaction Transaction { get; init; }

    /// <summary>Scoped services of this push request.</summary>
    public required IServiceProvider Services { get; init; }

    /// <summary>
    ///     True for a table applied in DEVICE order (<c>OrderedApply</c>: one with unique indexes beyond its key). The rows arrive
    ///     in <c>g9_seq</c> order and a writer MUST write them one after another in that order — never as one unit of work an ORM
    ///     may reorder. A partial unique index is invisible to an ORM's statement sorting: EF Core put a claim before the release
    ///     it depended on, every such push failed once and was only rescued by bisection, and each failure was a 23505 in the
    ///     server's error log (the reference app's QA, 2026-10-21).
    /// </summary>
    public bool Ordered { get; init; }

    /// <summary>
    ///     The unique indexes beyond the key that make the table <see cref="Ordered" />, as the store found them (1.5.22, ADR-0079) - or
    ///     null when the order was ASKED for (<c>OrderedApply(true)</c>) or an index is on an expression. With them a writer may write
    ///     consecutive rows TOGETHER as long as no two of them claim or release the same value of one of these indexes
    ///     (<see cref="G9COrderedSegments" />): device order then cannot matter between them. Null means one row after another.
    /// </summary>
    public IReadOnlyList<G9CUniqueIndex>? UniqueIndexes { get; init; }
}

/// <summary>A unique index beyond the key: the values an ordered write claims (ADR-0079).</summary>
public sealed class G9CUniqueIndex
{
    public required string Name { get; init; }

    /// <summary>The indexed columns, in index order.</summary>
    public required IReadOnlyList<string> Columns { get; init; }

    /// <summary>Columns its partial predicate reads (<c>WHERE "IsCurrent"</c>): writing one can claim or release a value.</summary>
    public IReadOnlyList<string> PredicateColumns { get; init; } = [];

    /// <summary>NULLS NOT DISTINCT: a null is a value like any other. Otherwise a row with a null in the index claims nothing.</summary>
    public bool NullsNotDistinct { get; init; }
}

/// <summary>
///     Splits the rows of an ordered table into runs that may be written in one go (ADR-0079). Device order matters only between rows
///     that claim or release the same value of a unique index: a release by a flag and a claim by an insert, a swap. Every other pair
///     commutes, so a run of rows that touch distinct values is written as one unit of work - the bulk planting of 1,243 placements is
///     one SaveChanges instead of 1,243 round trips - and a row that may release a value it does not name (an update that writes an
///     indexed or predicate column, whose OLD value the writer does not see) is written alone, in its place.
///     <para>
///         Conservative by construction: a claim is assumed even when a partial predicate would exclude the row, and text values are
///         compared case-insensitively. Both can only end a run early, never let two dependent rows share one.
///     </para>
/// </summary>
public sealed class G9COrderedSegments
{
    private readonly IReadOnlyList<G9CUniqueIndex> _indexes;
    private readonly HashSet<string> _claims = new(StringComparer.Ordinal);

    public G9COrderedSegments(IReadOnlyList<G9CUniqueIndex> indexes)
    {
        ArgumentNullException.ThrowIfNull(indexes);
        _indexes = indexes;
    }

    /// <summary>Rows waiting in the current run.</summary>
    public int Pending { get; private set; }

    /// <summary>How the next row joins: <see cref="Step.Join" /> the run, <see cref="Step.NewRun" /> after the run is written, or <see cref="Step.Alone" />.</summary>
    public enum Step : byte
    {
        Join,
        NewRun,
        Alone
    }

    /// <summary>Decides for <paramref name="row" /> and records its claims; call <see cref="Written" /> whenever the pending rows were written.</summary>
    public Step Add(G9CRowWrite row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var claims = new List<string>();
        if (row.Op == G9ERowWriteOp.Upsert && !Claims(row, claims))
        {
            return Step.Alone;
        }

        var collides = claims.Any(_claims.Contains);
        var step = collides && Pending > 0 ? Step.NewRun : Step.Join;
        if (step == Step.NewRun) Written();
        foreach (var claim in claims) _claims.Add(claim);
        Pending++;
        return step;
    }

    /// <summary>The pending rows were written: the next run starts empty.</summary>
    public void Written()
    {
        _claims.Clear();
        Pending = 0;
    }

    /// <summary>False when the row may touch a value it does not name (it must be written alone).</summary>
    private bool Claims(G9CRowWrite row, List<string> claims)
    {
        foreach (var index in _indexes)
        {
            if (row.Exists)
            {
                // An update that writes an indexed or predicate column releases its OLD value, which the row does not carry.
                if (index.Columns.Any(row.Values.ContainsKey) || index.PredicateColumns.Any(row.Values.ContainsKey)) return false;
                continue;
            }

            var values = new string[index.Columns.Count];
            var hasNull = false;
            for (var i = 0; i < index.Columns.Count; i++)
            {
                if (!row.Values.TryGetValue(index.Columns[i], out var value)) return false;   // an insert that does not say what it claims
                if (value is null) hasNull = true;
                values[i] = Normalize(value);
            }

            if (hasNull && !index.NullsNotDistinct) continue;   // NULLS DISTINCT: a null claims nothing
            claims.Add(index.Name + "\u0001" + string.Join('\u0001', values));
        }

        return true;
    }

    private static string Normalize(object? value) => value switch
    {
        null => "\u0000",
        string text => text.ToUpperInvariant(),
        Guid guid => guid.ToString("D"),
        IFormattable formattable => formattable.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
        byte[] bytes => Convert.ToHexString(bytes),
        _ => value.ToString() ?? string.Empty
    };
}

/// <summary>
///     Applies uploaded rows of a table through the application's own persistence instead of the store's set-based SQL
///     (ADR-0025 row path): audit stamping, interceptors, domain validation and derived writes run for device writes too.
///     <para>
///         The store calls it inside the push transaction, under a savepoint, with a batch of rows. When the call throws a
///         row-level failure — a database constraint/data error, or <see cref="G9CRowRejectedException" /> — the store rolls the
///         savepoint back and bisects the batch until the failing row is isolated; that row is rejected with its real error and
///         the rest apply. Any other exception fails the push as a server error.
///     </para>
///     <para>
///         Capture, write authorisation (before and after), conflict policies, rejections and results are unchanged: the writer
///         replaces only the INSERT/UPDATE/DELETE. Rows it changes beyond the uploaded values are returned to the device as
///         canonical rows.
///     </para>
/// </summary>
public interface IG9RowWriter
{
    /// <summary>
    ///     Called at server start and before each push, before <see cref="AppliesTo" />: a writer whose table mapping needs services
    ///     (e.g. an ORM model) resolves it here. Must be cheap once prepared.
    /// </summary>
    ValueTask PrepareAsync(IServiceProvider services, CancellationToken cancellationToken) => ValueTask.CompletedTask;

    bool AppliesTo(G9CSyncServerTable table);

    /// <summary>
    ///     Checked at server start for every table the writer applies to; return every problem (e.g. a column the persistence
    ///     model cannot write). A non-empty list stops the server with <c>G9S-MODEL-INVALID</c>.
    /// </summary>
    ValueTask<IReadOnlyList<string>> ValidateAsync(G9CSyncServerTable table, IServiceProvider services, CancellationToken cancellationToken) =>
        ValueTask.FromResult<IReadOnlyList<string>>([]);

    /// <summary>Writes the rows, in <see cref="G9CRowWrite.Seq" /> order, on the push connection and transaction.</summary>
    ValueTask WriteAsync(G9CRowWriteContext context, IReadOnlyList<G9CRowWrite> rows, CancellationToken cancellationToken);
}

/// <summary>
///     Thrown by application code (a row writer, an EF interceptor, a domain service) to reject the row being written with a
///     stable code. The store isolates the row by bisection and reports the code to the device; the other rows apply.
/// </summary>
public sealed class G9CRowRejectedException : Exception
{
    public G9CRowRejectedException()
        : this(G9SyncErrorCodes.RejectValidation, "The row was rejected.")
    {
    }

    public G9CRowRejectedException(string message)
        : this(G9SyncErrorCodes.RejectValidation, message)
    {
    }

    public G9CRowRejectedException(string message, Exception innerException)
        : base(message, innerException)
    {
        Code = G9SyncErrorCodes.RejectValidation;
    }

    public G9CRowRejectedException(string code, string message, string? details = null)
        : base(message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        Code = code;
        Details = details;
    }

    /// <summary>Stable code the device receives (an application code is fine).</summary>
    public string Code { get; } = G9SyncErrorCodes.RejectValidation;

    /// <summary>Optional structured detail (JSON or text) for the device's rejection record.</summary>
    public string? Details { get; }
}
