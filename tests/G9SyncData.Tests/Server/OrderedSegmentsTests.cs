using G9SyncData.Server.Pipeline;

namespace G9SyncData.Tests.Server;

/// <summary>
///     Which rows of an ordered table may be written together (ADR-0079): rows touching distinct values of the table's unique indexes
///     commute; a row that touches a value it does not name is written alone. Shaped like the reference app's Placement (three partial unique
///     indexes on PotId, TreeId and the greenhouse cell, WHERE IsCurrent).
/// </summary>
public sealed class OrderedSegmentsTests
{
    private static readonly G9CUniqueIndex[] Placement =
    [
        new() { Name = "IX_Placement_PotId", Columns = ["PotId"], PredicateColumns = ["PotId", "IsCurrent"] },
        new() { Name = "IX_Placement_TreeId", Columns = ["TreeId"], PredicateColumns = ["IsCurrent"] },
        new() { Name = "IX_Placement_Cell", Columns = ["GreenHouseRowId", "GreenHouseIndexInRow"], PredicateColumns = ["GreenHouseRowId", "GreenHouseIndexInRow", "IsCurrent"] }
    ];

    [Fact]
    public void A_bulk_planting_of_distinct_pots_and_trees_is_one_run()
    {
        var segments = new G9COrderedSegments(Placement);
        for (var i = 0; i < 1243; i++)
        {
            Assert.Equal(G9COrderedSegments.Step.Join, segments.Add(Insert(pot: Guid.NewGuid(), tree: Guid.NewGuid())));
        }

        Assert.Equal(1243, segments.Pending);
    }

    [Fact]
    public void A_null_claims_nothing_unless_the_index_says_nulls_are_not_distinct()
    {
        // Every farm placement has no greenhouse cell: (null, null) must not chain the whole planting into runs of one.
        var segments = new G9COrderedSegments(Placement);
        Assert.Equal(G9COrderedSegments.Step.Join, segments.Add(Insert(Guid.NewGuid(), Guid.NewGuid())));
        Assert.Equal(G9COrderedSegments.Step.Join, segments.Add(Insert(Guid.NewGuid(), Guid.NewGuid())));

        var strict = new G9COrderedSegments([new G9CUniqueIndex { Name = "UX", Columns = ["Code"], NullsNotDistinct = true }]);
        Assert.Equal(G9COrderedSegments.Step.Join, strict.Add(Row(false, ("Code", null))));
        Assert.Equal(G9COrderedSegments.Step.NewRun, strict.Add(Row(false, ("Code", null))));
    }

    [Fact]
    public void A_second_claim_of_the_same_value_starts_a_new_run()
    {
        var pot = Guid.NewGuid();
        var segments = new G9COrderedSegments(Placement);
        Assert.Equal(G9COrderedSegments.Step.Join, segments.Add(Insert(pot, Guid.NewGuid())));
        Assert.Equal(G9COrderedSegments.Step.Join, segments.Add(Insert(Guid.NewGuid(), Guid.NewGuid())));
        Assert.Equal(G9COrderedSegments.Step.NewRun, segments.Add(Insert(pot, Guid.NewGuid())));
        Assert.Equal(1, segments.Pending);
    }

    [Fact]
    public void Text_is_compared_without_case_so_a_case_insensitive_index_never_shares_a_run()
    {
        var segments = new G9COrderedSegments([new G9CUniqueIndex { Name = "IX_Sample_Code", Columns = ["Code"] }]);
        Assert.Equal(G9COrderedSegments.Step.Join, segments.Add(Row(false, ("Code", "s-001"))));
        Assert.Equal(G9COrderedSegments.Step.NewRun, segments.Add(Row(false, ("Code", "S-001"))));
    }

    [Fact]
    public void A_retire_writes_the_predicate_column_and_goes_alone_in_its_place()
    {
        // Replant: the old placement is retired (IsCurrent = false) - it frees a pot the row does not name - then the new one claims it.
        var segments = new G9COrderedSegments(Placement);
        Assert.Equal(G9COrderedSegments.Step.Join, segments.Add(Insert(Guid.NewGuid(), Guid.NewGuid())));
        Assert.Equal(G9COrderedSegments.Step.Alone, segments.Add(Row(true, ("IsCurrent", false))));
    }

    [Fact]
    public void An_update_that_writes_no_indexed_or_predicate_column_joins_the_run()
    {
        var segments = new G9COrderedSegments(Placement);
        Assert.Equal(G9COrderedSegments.Step.Join, segments.Add(Row(true, ("PlacementDate", DateTime.UtcNow))));
        Assert.Equal(G9COrderedSegments.Step.Join, segments.Add(Row(true, ("PlacementDate", DateTime.UtcNow))));
    }

    [Fact]
    public void An_insert_that_does_not_say_what_it_claims_goes_alone()
    {
        var segments = new G9COrderedSegments(Placement);
        Assert.Equal(G9COrderedSegments.Step.Alone, segments.Add(Row(false, ("PotId", Guid.NewGuid()))));
    }

    [Fact]
    public void Deletes_claim_nothing_and_share_a_run()
    {
        var segments = new G9COrderedSegments(Placement);
        Assert.Equal(G9COrderedSegments.Step.Join, segments.Add(Delete()));
        Assert.Equal(G9COrderedSegments.Step.Join, segments.Add(Delete()));
        Assert.Equal(2, segments.Pending);
    }

    private static G9CRowWrite Insert(Guid pot, Guid tree) =>
        Row(false, ("PotId", pot), ("TreeId", tree), ("GreenHouseRowId", null), ("GreenHouseIndexInRow", null), ("IsCurrent", true));

    private static G9CRowWrite Delete()
    {
        var key = Guid.NewGuid();
        return new G9CRowWrite { Key = key.ToString(), KeyValue = key, Op = G9ERowWriteOp.Delete, Exists = true, Seq = 1, Values = new Dictionary<string, object?>() };
    }

    private static G9CRowWrite Row(bool exists, params (string Column, object? Value)[] values)
    {
        var key = Guid.NewGuid();
        return new G9CRowWrite
        {
            Key = key.ToString(), KeyValue = key, Op = G9ERowWriteOp.Upsert, Exists = exists, Seq = 1,
            Values = values.ToDictionary(v => v.Column, v => v.Value, StringComparer.Ordinal)
        };
    }
}
