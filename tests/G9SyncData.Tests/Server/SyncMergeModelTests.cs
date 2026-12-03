using G9SyncData.Server.Model;

namespace G9SyncData.Tests.Server;

/// <summary>ADR-0082: what a merge declaration is, and the columns and tables that may not declare one.</summary>
public sealed class SyncMergeModelTests
{
    private static G9CSyncServerModel Build(Action<G9CSyncTableBuilder> table)
    {
        var builder = new G9CSyncModelBuilder();
        builder.Table("farm", "Task", t =>
        {
            t.Key("Id").Column("Title", G9ESyncColumnType.String, nullable: false);
            table(t);
        });
        builder.Subscription("all", s => s.Include("farm.Task"));
        return builder.Build();
    }

    [Fact]
    public void The_factories_carry_the_kind_and_the_paths()
    {
        var list = G9CSyncMerge.ListByKey("Meta.Id", "Title");
        Assert.Equal(G9ESyncMergeKind.ListByKey, list.Kind);
        Assert.Equal(["Meta", "Id"], list.KeyPath);
        Assert.Equal(["Title"], list.FallbackKeyPath);

        var map = G9CSyncMerge.MapByKey("UserId", ["ViewTime"], ["LastViewTime"]);
        Assert.Equal(G9ESyncMergeKind.MapByKey, map.Kind);
        Assert.Equal(["ViewTime"], map.MinFields);
        Assert.Equal(["LastViewTime"], map.MaxFields);

        Assert.Equal(G9ESyncMergeKind.Set, G9CSyncMerge.Set().Kind);
        Assert.Equal(G9ESyncMergeKind.Object, G9CSyncMerge.Object().Kind);
        Assert.Equal(G9ESyncMergeKind.WholeValue, G9CSyncMerge.Object(wholeValue: true).Kind);

        // the fingerprint (part of the model's definition hash) tells declarations apart
        Assert.NotEqual(G9CSyncMerge.ListByKey("Id").Fingerprint, G9CSyncMerge.ListByKey("Id", "Title").Fingerprint);
        Assert.Equal(G9CSyncMerge.Set().Fingerprint, G9CSyncMerge.Set().Fingerprint);
    }

    [Fact]
    public void An_empty_key_path_is_refused()
    {
        Assert.Throws<ArgumentException>(() => G9CSyncMerge.ListByKey(""));
        Assert.Throws<ArgumentException>(() => G9CSyncMerge.ListByKey("Meta..Id"));
    }

    [Fact]
    public void A_merged_column_makes_the_table_track_column_versions_under_any_policy()
    {
        var model = Build(t => t.Column("CheckList", G9ESyncColumnType.String, configure: c => c.Merge(G9CSyncMerge.ListByKey("Id")))
            .Conflicts(G9EConflictPolicy.ServerWins));
        var table = model.Tables.Single();
        Assert.True(table.HasMerges);
        Assert.True(table.TracksColumnVersions);
        Assert.Equal(G9ESyncMergeKind.ListByKey, table.FindColumn("CheckList")!.Merge!.Kind);
        Assert.Null(table.FindColumn("Title")!.Merge);
    }

    [Fact]
    public void Only_a_writable_string_column_may_merge()
    {
        var error = Assert.Throws<G9CSyncException>(() => Build(t => t.Column("Count", G9ESyncColumnType.Int32, configure: c => c.Merge(G9CSyncMerge.Set()))));
        Assert.Contains("'Count' declares a merge", error.Message, StringComparison.Ordinal);

        error = Assert.Throws<G9CSyncException>(() => Build(t => t.Column("Views", G9ESyncColumnType.String, configure: c => c.ReadOnly().Merge(G9CSyncMerge.Set()))));
        Assert.Contains("'Views' declares a merge", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_download_only_table_may_not_merge()
    {
        var error = Assert.Throws<G9CSyncException>(() => Build(t => t.Column("Views", G9ESyncColumnType.String, configure: c => c.Merge(G9CSyncMerge.Set()))
            .Direction(G9ESyncDirection.DownloadOnly)));
        Assert.Contains("download-only", error.Message, StringComparison.Ordinal);
    }
}
