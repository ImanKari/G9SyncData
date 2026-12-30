using System.Globalization;
using G9SyncData.Server.PostgreSql.Internal;
using G9SyncData.Server.Storage;
using Npgsql;
using NpgsqlTypes;

namespace G9SyncData.Server.PostgreSql;

/// <summary>
///     Write authorisation for a device that holds many subscriptions (ADR-0116). A pushed row must lie in ANY of them, and one statement
///     asks that of all: every row against 220 scopes. The rows of a push mostly lie in one or two, so those are asked first.
///     <para>
///         <b>Only an acceptance is taken from here.</b> A row found inside a scope is inside; what is left goes to the one statement over every
///         subscription, as before, and only that one refuses. Several statements must never add up to a refusal: each sees its own moment
///         (READ COMMITTED), and a row the office moves between two of them would be outside both.
///     </para>
/// </summary>
public sealed partial class G9CPostgresSyncStore
{
    /// <summary>Rows looked up in every scope to learn which scopes a push is about.</summary>
    private const int SampleRows = 16;

    /// <summary>One subscription that may authorise a table's uploads: its scope as a condition on the base row.</summary>
    private sealed record AuthScope(G9CResolvedSubscription Subscription, string Prefix, PgScope Scope, string Condition)
    {
        public void Bind(NpgsqlParameterCollection parameters)
        {
            BindSubscription(parameters, Subscription, Prefix);
            BindScopeParameters(parameters, Scope, Prefix);
        }
    }

    /// <summary>
    ///     The staged rows that <paramref name="rows" /> selects (a condition on <c>s</c>) and that no likely subscription was found to hold: the
    ///     ones the statement over all subscriptions still has to judge. Null = judge them all, nothing was asked. <paramref name="likely" />
    ///     is what this push has learned so far, the last one that held rows first; it carries over from check to check and table to table.
    /// </summary>
    private async Task<long[]?> FindUnansweredAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, PgTable table, string stage, string rows,
        long[]? candidates, IReadOnlyList<AuthScope> scopes, List<string> likely, CancellationToken ct)
    {
        var (askAllSubscriptions, askAllRows) = _options.AskAllUpTo;
        if (scopes.Count <= askAllSubscriptions) return null;
        var pending = candidates is not null
            ? [.. candidates]
            : await ReadSequencesAsync(connection, transaction, $"SELECT s.g9_seq FROM {stage} AS s WHERE {rows}", null, null, ct).ConfigureAwait(false);
        var asked = new HashSet<string>(StringComparer.Ordinal);
        var rule = table.Model.WriteRuleSql is null ? string.Empty : $" AND ({BindPlain(table.Model.WriteRuleSql, "t")})";
        var source = $"FROM {stage} AS s JOIN {table.BaseName} AS t ON t.{table.Key.Quoted} = s.g9_key WHERE {rows} AND s.g9_seq = ANY(@g9_pending)";
        for (var round = 0; round < 3 && pending.Count > askAllRows; round++)
        {
            var next = likely.Where(k => !asked.Contains(k)).Select(k => scopes.FirstOrDefault(s => s.Subscription.Key == k)).OfType<AuthScope>().Take(SampleRows).ToList();
            if (next.Count == 0)
            {
                next = (await FindScopesOfSampleAsync(connection, transaction, source, pending, scopes, ct).ConfigureAwait(false))
                    .Where(s => !asked.Contains(s.Subscription.Key)).ToList();
                if (next.Count == 0) break;
            }

            foreach (var scope in next)
            {
                asked.Add(scope.Subscription.Key);
                var inside = await ReadSequencesAsync(connection, transaction, $"SELECT s.g9_seq {source} AND ({scope.Condition}){rule}", pending, scope, ct).ConfigureAwait(false);
                if (inside.Count == 0) continue;
                likely.Remove(scope.Subscription.Key);
                likely.Insert(0, scope.Subscription.Key);
                var answered = inside.ToHashSet();
                pending.RemoveAll(answered.Contains);
                if (pending.Count <= askAllRows) break;
            }
        }

        return [.. pending];
    }

    /// <summary>Which subscriptions hold any of a few of the rows, taken evenly from the whole push. A hint: it decides an order, never a row.</summary>
    private async Task<List<AuthScope>> FindScopesOfSampleAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string source, List<long> pending,
        IReadOnlyList<AuthScope> scopes, CancellationToken ct)
    {
        var sample = Enumerable.Range(0, SampleRows).Select(i => pending[(int)((long)i * pending.Count / SampleRows)]).Distinct().ToList();
        await using var command = Command(connection, transaction, string.Join(" UNION ALL ",
            scopes.Select((s, i) => $"SELECT {i.ToString(CultureInfo.InvariantCulture)} WHERE EXISTS (SELECT 1 {source} AND ({s.Condition}))")));
        command.Parameters.Add(P("g9_pending", NpgsqlDbType.Array | NpgsqlDbType.Bigint, sample.ToArray()));
        foreach (var scope in scopes) scope.Bind(command.Parameters);
        var found = new List<AuthScope>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false)) found.Add(scopes[reader.GetInt32(0)]);
        return found;
    }

    private async Task<List<long>> ReadSequencesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, List<long>? pending, AuthScope? scope,
        CancellationToken ct)
    {
        await using var command = Command(connection, transaction, sql);
        if (pending is not null) command.Parameters.Add(P("g9_pending", NpgsqlDbType.Array | NpgsqlDbType.Bigint, pending.ToArray()));
        scope?.Bind(command.Parameters);
        var sequences = new List<long>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false)) sequences.Add(reader.GetInt64(0));
        return sequences;
    }
}
