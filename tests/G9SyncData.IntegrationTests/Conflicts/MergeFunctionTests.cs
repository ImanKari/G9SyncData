using System.Text.Json.Nodes;
using G9SyncData.IntegrationTests.Infrastructure;

namespace G9SyncData.IntegrationTests.Conflicts;

/// <summary>
///     ADR-0082 at the level of the installed SQL functions (<c>merge_list</c>, <c>merge_object</c>): each merge kind case by case, then
///     the identities every three-way merge must keep, over random lists - merge(b, x, x) = x, merge(b, b, y) = y, merge(b, x, b) = x, and a
///     resend (the server now holds the result) gives the same result again.
/// </summary>
public sealed class MergeFunctionTests(ITestOutputHelper output)
{
    private const string List = "SELECT g9sync.merge_list($1::jsonb, $2::jsonb, $3::jsonb, $4::smallint, $5::text[], $6::text[], $7, $8::text[], $9::text[])::text";
    private const string Obj = "SELECT g9sync.merge_object($1::jsonb, $2::jsonb, $3::jsonb, $4, $5)::text";

    private static readonly string[] IdKey = ["Id"];
    private static readonly string[] TitleKey = ["Title"];
    private static readonly string[] UserKey = ["UserId"];

    private static object Db(object? value) => value ?? DBNull.Value;

    private static Task<string?> SetAsync(SyncHarness h, string? b, string? s, string? c, bool newer = false) =>
        h.ScalarServerAsync<string>(List, Db(b), Db(s), Db(c), (short)1, DBNull.Value, DBNull.Value, newer, DBNull.Value, DBNull.Value);

    private static Task<string?> ListAsync(SyncHarness h, string? b, string? s, string? c, bool newer = false) =>
        h.ScalarServerAsync<string>(List, Db(b), Db(s), Db(c), (short)2, IdKey, TitleKey, newer, DBNull.Value, DBNull.Value);

    private static Task<string?> MapAsync(SyncHarness h, string? b, string? s, string? c, bool newer = false) =>
        h.ScalarServerAsync<string>(List, Db(b), Db(s), Db(c), (short)3, UserKey, DBNull.Value, newer, new[] { "First" }, new[] { "Last" });

    private static void Same(string? expected, string? actual)
    {
        if (expected is null || actual is null) Assert.Equal(expected, actual);
        else Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), JsonNode.Parse(actual)), $"expected {expected}, got {actual}");
    }

    [PostgresFact]
    public async Task Each_kind_merges_case_by_case()
    {
        await using var h = await SyncHarness.CreateAsync(output);
        const string b = """[{"Id":"a","Done":false},{"Id":"b","Done":true},{"Id":"c","Done":false}]""";

        // ListByKey: tick, untick, add, remove, on both sides at once
        Same("""[{"Id":"a","Done":true},{"Id":"b","Done":false},{"Id":"c","Done":false},{"Id":"d"}]""",
            await ListAsync(h, b, """[{"Id":"a","Done":true},{"Id":"b","Done":true},{"Id":"c","Done":false}]""",
                """[{"Id":"a","Done":false},{"Id":"b","Done":false},{"Id":"c","Done":false},{"Id":"d"}]"""));
        Same("""[{"Id":"b","Done":true}]""", await ListAsync(h, b, """[{"Id":"b","Done":true},{"Id":"c","Done":false}]""",
            """[{"Id":"a","Done":false},{"Id":"b","Done":true}]"""));                                                       // each side removed one
        // the same item changed on both sides: the newer edit wins, a tie keeps the server's
        Same("""[{"Id":"a","Done":"s"}]""", await ListAsync(h, """[{"Id":"a"}]""", """[{"Id":"a","Done":"s"}]""", """[{"Id":"a","Done":"c"}]"""));
        Same("""[{"Id":"a","Done":"c"}]""", await ListAsync(h, """[{"Id":"a"}]""", """[{"Id":"a","Done":"s"}]""", """[{"Id":"a","Done":"c"}]""", newer: true));
        // removed on one side, edited on the other: the newer side
        Same("[]", await ListAsync(h, """[{"Id":"a"}]""", "[]", """[{"Id":"a","Done":true}]"""));
        Same("""[{"Id":"a","Done":true}]""", await ListAsync(h, """[{"Id":"a"}]""", "[]", """[{"Id":"a","Done":true}]""", newer: true));
        // reorder on the device, an edit on the server: the device's order, the server's value
        Same("""[{"Id":"c","Done":false},{"Id":"a","Done":true},{"Id":"b","Done":true}]""",
            await ListAsync(h, b, """[{"Id":"a","Done":true},{"Id":"b","Done":true},{"Id":"c","Done":false}]""",
                """[{"Id":"c","Done":false},{"Id":"a","Done":false},{"Id":"b","Done":true}]"""));
        // no Id: the fallback key with its occurrence; duplicates kept one by one
        Same("""[{"Title":"W","n":2},{"Title":"W","n":1},{"Title":"P"}]""",
            await ListAsync(h, """[{"Title":"W","n":1},{"Title":"W","n":1}]""", """[{"Title":"W","n":2},{"Title":"W","n":1}]""",
                """[{"Title":"W","n":1},{"Title":"W","n":1},{"Title":"P"}]"""));
        // scalars and mixed elements are keyed by content
        Same("[1,3,4]", await ListAsync(h, "[1,2,3]", "[1,3]", "[1,2,3,4]"));
        // null and empty: the side that changed decides
        Same("null", await ListAsync(h, b, b, null));
        Same("[]", await ListAsync(h, b, b, "[]"));
        Same("""[{"Id":"x"}]""", await ListAsync(h, null, null, """[{"Id":"x"}]"""));
        Same("""[{"Id":"s"},{"Id":"x"}]""", await ListAsync(h, null, """[{"Id":"s"}]""", """[{"Id":"x"}]"""));
        // not an array anywhere: no merge (SQL NULL - the push keeps today's conflict)
        Assert.Null(await ListAsync(h, b, """{"Id":"a"}""", b));
        Assert.Null(await ListAsync(h, b, b, "\"text\""));

        // Set: a uuid[]/scalar array, duplicates collapse
        Same("""["b","c","d"]""", await SetAsync(h, """["a","b","c"]""", """["b","c"]""", """["a","b","c","d"]"""));
        Same("""["a","b"]""", await SetAsync(h, """["a"]""", """["a","b","b"]""", """["a","b"]"""));
        Same("[]", await SetAsync(h, """["a"]""", "[]", """["a"]"""));

        // MapByKey: one entry per user; both changed -> newer fields, then the least of the mins and the greatest of the maxs
        Same("""[{"UserId":"u1","First":"1","Last":"9","Seen":"c"},{"UserId":"u2","First":"2","Last":"2"}]""",
            await MapAsync(h, """[{"UserId":"u1","First":"3","Last":"3"}]""",
                """[{"UserId":"u1","First":"3","Last":"9","Seen":"s"},{"UserId":"u2","First":"2","Last":"2"}]""",
                """[{"UserId":"u1","First":"1","Last":"4","Seen":"c"}]""", newer: true));

        // Object: per top-level property; whole value: newest wins
        Same("""{"a":2,"b":3,"c":4}""", await h.ScalarServerAsync<string>(Obj, """{"a":1,"b":1}""", """{"a":2,"b":1}""", """{"a":1,"b":3,"c":4}""", false, false));
        Same("""{"b":1}""", await h.ScalarServerAsync<string>(Obj, """{"a":1,"b":1}""", """{"a":1,"b":1}""", """{"b":1}""", false, false));
        Same("""{"a":2}""", await h.ScalarServerAsync<string>(Obj, """{"a":1}""", """{"a":2}""", """{"a":3}""", false, false));
        Same("""{"a":3}""", await h.ScalarServerAsync<string>(Obj, """{"a":1}""", """{"a":2}""", """{"a":3}""", false, true));
        Same("""{"x":2}""", await h.ScalarServerAsync<string>(Obj, """{"a":1}""", """{"x":2}""", """{"a":3}""", true, false));
        Assert.Null(await h.ScalarServerAsync<string>(Obj, """{"a":1}""", "[1]", """{"a":3}""", false, false));
    }

    /// <summary>Property-based: random keyed lists and random independent edits on both sides, every identity checked per sample.</summary>
    [PostgresFact]
    public async Task Random_edits_keep_the_three_way_identities_and_converge()
    {
        await using var h = await SyncHarness.CreateAsync(output);
        var random = new Random(20261203);
        for (var sample = 0; sample < 150; sample++)
        {
            var kind = sample % 3;   // 0 ListByKey, 1 Set, 2 MapByKey
            var b = RandomList(random, kind, 0, random.Next(0, 8));
            var x = Edit(random, kind, b);
            var y = Edit(random, kind, b);
            var newer = random.Next(2) == 0;
            Func<string?, string?, string?, bool, Task<string?>> merge = kind switch
            {
                0 => (bb, s, c, n) => ListAsync(h, bb, s, c, n),
                1 => (bb, s, c, n) => SetAsync(h, bb, s, c, n),
                _ => (bb, s, c, n) => MapAsync(h, bb, s, c, n),
            };
            var label = $"sample {sample}: b={b} x={x} y={y} newer={newer}";
            AssertSameList(x, await merge(b, x, x, newer), label + " merge(b,x,x)");
            AssertSameList(y, await merge(b, b, y, newer), label + " merge(b,b,y)");
            AssertSameList(x, await merge(b, x, b, newer), label + " merge(b,x,b)");
            var m = await merge(b, x, y, newer);
            Assert.NotNull(m);
            // the resend after a lost answer: the server now holds m, the device sends y on base b again
            AssertSameList(m, await merge(b, m, y, newer), label + " resend");
            // the merge itself is stable: another device in step with m changes nothing
            AssertSameList(m, await merge(m, m, m, newer), label + " merge(m,m,m)");
        }
    }

    private static void AssertSameList(string? expected, string? actual, string label)
    {
        // A list that ends up empty is [] or null by which side changed; the identities compare content.
        var e = expected is null ? new JsonArray() : JsonNode.Parse(expected);
        var a = actual is null || actual == "null" ? new JsonArray() : JsonNode.Parse(actual);
        Assert.True(JsonNode.DeepEquals(e, a), $"{label}: expected {expected}, got {actual}");
    }

    private static string RandomList(Random random, int kind, int from, int count)
    {
        var items = new JsonArray();
        for (var i = 0; i < count; i++) items.Add(Item(random, kind, "k" + (from + i)));
        return items.ToJsonString();
    }

    private static JsonNode Item(Random random, int kind, string key) => kind switch
    {
        1 => JsonValue.Create(key)!,
        2 => new JsonObject { ["UserId"] = key, ["First"] = random.Next(10).ToString(), ["Last"] = random.Next(10, 20).ToString() },
        _ => new JsonObject { ["Id"] = key, ["Title"] = "T" + key, ["Done"] = random.Next(2) == 0 },
    };

    /// <summary>A random independent edit of a list: change, remove, add, and sometimes reorder.</summary>
    private static string Edit(Random random, int kind, string list)
    {
        var items = JsonNode.Parse(list)!.AsArray().Select(n => n!.DeepClone()).ToList();
        for (var i = items.Count - 1; i >= 0; i--)
        {
            var roll = random.Next(6);
            if (roll == 0) items.RemoveAt(i);
            else if (roll == 1 && kind != 1) items[i] = Item(random, kind, kind == 2 ? (string)items[i]!["UserId"]! : (string)items[i]!["Id"]!);
        }
        for (var added = random.Next(3); added > 0; added--) items.Add(Item(random, kind, "n" + random.Next(1000)));
        if (kind == 1) items = items.DistinctBy(i => i!.ToJsonString()).ToList();
        if (kind == 2) items = items.DistinctBy(i => (string)i!["UserId"]!).ToList();
        if (kind == 0) items = items.DistinctBy(i => (string)i!["Id"]!).ToList();
        if (random.Next(4) == 0) items.Reverse();
        return new JsonArray(items.ToArray()).ToJsonString();
    }
}
