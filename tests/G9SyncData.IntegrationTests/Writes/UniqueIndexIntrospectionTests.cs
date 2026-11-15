using G9SyncData.Server.PostgreSql;

namespace G9SyncData.IntegrationTests.Writes;

/// <summary>
///     The columns a partial unique index's predicate reads, from <c>pg_get_expr</c>'s text (ADR-0079): what an ordered write must not
///     touch while it shares a run with other rows. A superset is harmless; a missed column would let a release and a claim share one.
/// </summary>
public sealed class UniqueIndexIntrospectionTests
{
    private static readonly string[] PlacementColumns = ["Id", "PotId", "TreeId", "GreenHouseRowId", "GreenHouseIndexInRow", "IsCurrent", "PlacementDate"];

    [Fact]
    public void Quoted_columns_of_a_predicate_are_found()
    {
        var columns = G9CPostgresSyncStore.PredicateColumns("""(("PotId" IS NOT NULL) AND ("IsCurrent" = true))""", PlacementColumns);
        Assert.Equal(["PotId", "IsCurrent"], columns);
    }

    [Fact]
    public void Bare_lower_case_columns_are_found_and_a_longer_name_is_not_mistaken_for_a_shorter_one()
    {
        var columns = G9CPostgresSyncStore.PredicateColumns("(is_deleted = false) AND (site_id_old IS NULL)", ["is_deleted", "site_id", "site_id_old"]);
        Assert.Equal(["is_deleted", "site_id_old"], columns);
    }

    [Fact]
    public void An_index_without_a_predicate_reads_no_column() =>
        Assert.Empty(G9CPostgresSyncStore.PredicateColumns("", PlacementColumns));
}
