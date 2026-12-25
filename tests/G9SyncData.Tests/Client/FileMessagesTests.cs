using G9SyncData.Client.Runs;
using G9SyncData.Protocol;

namespace G9SyncData.Tests.Client;

/// <summary>
///     The size of a snapshot file's messages and the parts of a segment (ADR-0111, ADR-0112). Twin of <c>js/.../test/fileMessages.test.ts</c>:
///     the same cases with the same numbers, so the link simulation that runs on the TypeScript class speaks for this one too.
/// </summary>
public sealed class FileMessagesTests
{
    private const int Kb = 1024;

    private static void Stream(G9CFileMessageSize size, double rate, int count = 6, int bytes = 32 * Kb)
    {
        size.Begin();
        for (var i = 0; i < count; i++) size.Arrived(bytes, i == 0 ? 60_000 : bytes / (rate * Kb) * 1000);
    }

    /// <summary>Messages of the size's own at <paramref name="rate" /> KB/s in the running stream until larger ones are worth it; -1 = not within 200.</summary>
    private static int Until(G9CFileMessageSize size, double rate)
    {
        for (var i = 1; i <= 200; i++)
        {
            size.Arrived(size.Bytes, size.Bytes / (rate * Kb) * 1000);
            if (size.Better is not null) return i;
        }

        return -1;
    }

    [Fact]
    public void Whole_until_a_stream_breaks_then_a_quarter_each_time_nothing_arrives_never_under_16_KB()
    {
        var size = new G9CFileMessageSize();
        Assert.Equal(0, size.Bytes);
        var seen = new List<int>();
        for (var i = 0; i < 5; i++)
        {
            size.Begin();
            size.Arrived(300 * Kb, 9000);
            size.Failed();
            seen.Add(size.Bytes / Kb);
        }

        Assert.Equal([128, 32, 16, 16, 16], seen);
    }

    [Theory]
    [InlineData(1, 16)]
    [InlineData(10, 32)]
    [InlineData(20, 64)]
    [InlineData(70, 256)]
    [InlineData(127, 256)]
    public void A_break_takes_the_measured_rate_about_four_seconds_a_message(int rate, int expected)
    {
        var size = new G9CFileMessageSize();
        Stream(size, rate);
        size.Failed();
        Assert.Equal(expected, size.Bytes / Kb);
    }

    [Fact]
    public void A_break_on_a_fast_link_makes_nothing_smaller_and_no_break_makes_it_larger()
    {
        var size = new G9CFileMessageSize();
        Stream(size, 5000);
        size.Failed();
        Assert.Equal(0, size.Bytes);
        size.Bytes = 32 * Kb;
        Stream(size, 60);
        size.Failed();
        Assert.Equal(32 * Kb, size.Bytes);
    }

    [Fact]
    public void Grows_mid_file_only_on_a_known_rate_that_is_twice_as_good_and_remembers()
    {
        var size = new G9CFileMessageSize();
        Assert.Null(size.Better);
        size.Bytes = 32 * Kb;
        Stream(size, 5000, 4);
        Assert.Null(size.Better);
        Stream(size, 15);
        Assert.Null(size.Better);
        Stream(size, 20);
        Assert.Equal(64 * Kb, size.Better);
        Stream(size, 40);
        Assert.Equal(128 * Kb, size.Better);
        Stream(size, 5000);
        Assert.Equal(0, size.Better);
        size.Finished();
        Assert.Equal(0, size.Bytes);
        Stream(size, 12);
        size.Finished();
        Assert.Equal(32 * Kb, size.Bytes);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(20)]
    [InlineData(500)]
    public void A_link_that_improves_is_noticed_after_a_few_messages_however_long_it_was_slow(int slow)
    {
        var size = new G9CFileMessageSize { Bytes = 16 * Kb };
        Stream(size, 4, slow, 16 * Kb);
        Assert.InRange(Until(size, 1000), 1, 6);
    }

    [Fact]
    public void One_slow_message_takes_the_proof_back()
    {
        var size = new G9CFileMessageSize { Bytes = 16 * Kb };
        size.Begin();
        for (var i = 0; i < 100; i++)
        {
            size.Arrived(16 * Kb, i % 4 == 0 ? 5 : 5500);
            Assert.Null(size.Better);
        }
    }

    [Fact]
    public void A_growth_the_link_breaks_needs_eight_times_the_proof_until_a_file_ends_well()
    {
        var size = new G9CFileMessageSize();
        var needed = new List<int>();
        for (var i = 0; i < 3; i++)
        {
            size.Bytes = 16 * Kb;
            Stream(size, 4, 6, 16 * Kb);
            needed.Add(Until(size, 20));
            size.Grow(64 * Kb);
            size.Begin();
            size.Failed();
        }

        Assert.Equal(28, needed[1] - needed[0]);
        Assert.Equal(-1, needed[2]);
        size.Finished();
        size.Bytes = 16 * Kb;
        Stream(size, 4, 6, 16 * Kb);
        Assert.Equal(needed[0], Until(size, 20));

        // Hundreds of regrets: the proof stays a number.
        for (var i = 0; i < 300; i++)
        {
            size.Grow(64 * Kb);
            size.Failed();
        }

        size.Bytes = 16 * Kb;
        Stream(size, 4, 6, 16 * Kb);
        Assert.Equal(-1, Until(size, 20));
    }

    [Fact]
    public void A_break_without_a_growth_before_it_costs_no_extra_proof()
    {
        var size = new G9CFileMessageSize();
        for (var i = 0; i < 5; i++)
        {
            size.Begin();
            size.Failed();
        }

        size.Begin();
        size.Arrived(1, 1);
        Assert.Equal(4, Until(size, 1000));
    }

    [Theory]
    [InlineData(16 * Kb, 16 * Kb)]
    [InlineData(32 * Kb, 32 * Kb)]
    [InlineData(256 * Kb, 256 * Kb)]
    [InlineData(512 * Kb, 0)]
    [InlineData(8 * Kb, 0)]
    [InlineData(17 * Kb, 0)]
    [InlineData(0, 0)]
    [InlineData(-16 * Kb, 0)]
    [InlineData(null, 0)]
    public void Starts_with_what_an_earlier_life_learned_and_nothing_it_would_not_choose_itself(int? kept, int expected)
    {
        var size = new G9CFileMessageSize();
        size.Restore(kept);
        Assert.Equal(expected, size.Bytes);
    }

    [Fact]
    public void Ignores_a_wait_that_is_no_time_and_a_message_without_bytes()
    {
        var size = new G9CFileMessageSize { Bytes = 16 * Kb };
        size.Begin();
        size.Arrived(16 * Kb, 10);
        size.Arrived(16 * Kb, -1);
        size.Arrived(16 * Kb, double.NaN);
        size.Arrived(0, 10);
        Assert.Null(size.Rate);
        for (var i = 0; i < 4; i++) size.Arrived(16 * Kb, 0);
        Assert.Equal(0, size.Better);
    }

    // ================================================================ the parts of a segment

    private static G9DtSyncChunk Part(int part, int parts, int at = 0, string? sha = "aa", int index = 3) => new()
    {
        Sequence = part, Payload = [(byte)index, (byte)part], RowCount = part == parts - 1 ? 9 : 0,
        Continuation = part == parts - 1 ? new G9DtPullContinuation { AfterKey = "seg:x:4", NextSequence = 9 } : null,
        File = new G9DtFileSegment
        {
            FileId = "f", Index = index, Length = 6, Sha256 = "s", At = at, Part = parts == 1 ? 0 : part, Parts = parts == 1 ? 0 : parts,
            Manifest = part == 0 && sha is not null ? new G9DtSnapshotFileManifest { FileId = "f", Sha256 = sha } : null
        }
    };

    private static G9CFileSegmentParts Begun()
    {
        var parts = new G9CFileSegmentParts("run");
        Assert.Null(parts.Join(Part(0, 3)));
        Assert.Null(parts.Join(Part(1, 3)));
        return parts;
    }

    private static void AssertRefused(G9CFileSegmentParts parts, G9DtSyncChunk chunk)
    {
        var refused = Assert.Throws<G9CSyncException>(() => parts.Join(chunk));
        Assert.True(refused.Retryable);
        Assert.Equal(G9SyncErrorCodes.NetworkFailure, refused.Code);
        Assert.Equal(0, parts.Bytes);
    }

    [Fact]
    public void Parts_become_the_segment_with_its_manifest_rows_and_resume_point_and_anything_else_passes()
    {
        var parts = Begun();
        var whole = parts.Join(Part(2, 3))!;
        Assert.Equal([3, 0, 3, 1, 3, 2], whole.Payload!);
        Assert.Equal((9, "seg:x:4", "aa"), (whole.RowCount, whole.Continuation!.AfterKey, whole.File!.Manifest!.Sha256));
        foreach (var chunk in new[] { new G9DtSyncChunk { IsFinal = true }, Part(0, 1) }) Assert.Same(chunk, parts.Join(chunk));
    }

    [Fact]
    public void A_missing_or_foreign_part_is_a_retryable_failure_never_a_wrong_segment()
    {
        foreach (var wrong in new[] { Part(2, 4), Part(1, 3, index: 4) })
        {
            var parts = new G9CFileSegmentParts("run");
            parts.Join(Part(0, 4));
            AssertRefused(parts, wrong);
        }

        AssertRefused(new G9CFileSegmentParts("run"), Part(1, 3));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void What_arrived_before_a_break_is_named_and_the_next_stream_goes_on_behind_it(int rest)
    {
        var parts = Begun();
        Assert.Equal("aa:3:4", parts.Held(3));
        for (var i = 0; i < rest - 1; i++) Assert.Null(parts.Join(Part(i, rest, at: 4)));
        var whole = parts.Join(Part(rest - 1, rest, at: 4))!;
        Assert.Equal(4 + 2 * rest, whole.Payload!.Length);
        Assert.Equal("aa", whole.File!.Manifest!.Sha256);
        Assert.True(parts.Carried);
        parts.Join(Part(0, 1, sha: null, index: 4));
        Assert.False(parts.Carried);
    }

    [Fact]
    public void Two_breaks_in_one_segment_both_pieces_count()
    {
        var parts = Begun();
        parts.Held(3);
        parts.Join(Part(0, 5, at: 4));
        Assert.Equal("aa:3:6", parts.Held(3));
        Assert.Equal(8, parts.Join(Part(0, 1, at: 6))!.Payload!.Length);
    }

    [Fact]
    public void A_server_that_starts_the_segment_again_or_another_segment_drops_what_is_held()
    {
        var again = Begun();
        again.Held(3);
        Assert.Null(again.Join(Part(0, 2)));
        Assert.Equal(4, again.Join(Part(1, 2))!.Payload!.Length);
        Assert.False(again.Carried);
        var chunk = Part(0, 1, sha: "bb");
        Assert.Same(chunk, Begun().Join(chunk));
        var other = Begun();
        Assert.Null(other.Held(4));
        Assert.Equal(0, other.Bytes);
    }

    [Fact]
    public void Never_goes_on_with_another_build_another_place_or_another_segment()
    {
        foreach (var wrong in new[] { Part(0, 2, 4, "bb"), Part(0, 2, 2), Part(0, 2, 6), Part(0, 2, 4, index: 4) })
        {
            var parts = Begun();
            parts.Held(3);
            AssertRefused(parts, wrong);
        }

        AssertRefused(new G9CFileSegmentParts("run"), Part(0, 1, 4));
        var unnamed = new G9CFileSegmentParts("run");
        unnamed.Join(Part(0, 3, sha: null));
        Assert.Null(unnamed.Held(3));
    }
}
