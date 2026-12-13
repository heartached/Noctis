using Noctis.Services.LyricsStudio;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Lyrics Studio and empty timed lines ("[00:07.00]" alone: the intro mark, a break, the end
/// marker). The Studio's loader dropped them and its writers never wrote them, so opening a
/// song in the Studio and saving it removed every one (the lyrics page starts its break dots
/// from them). Made-up lyrics.
/// </summary>
public class LyricsStudioEmptyTimedLinesTests
{
    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    private const string Lrc =
        "[00:00.00]\n[00:03.00]one\n[00:05.00]two\n[00:07.00]\n[00:30.00]three\n[00:40.00]";

    private const string Elrc =
        "[00:01.00]<00:01.00>one <00:01.50>two<00:02.00>\n[00:02.50]\n[00:20.00]<00:20.00>three<00:21.00>\n[00:25.00]";

    [Fact]
    public void Loading_keeps_them_on_the_lines_and_a_line_level_line_ends_at_its_marker()
    {
        var lines = ExistingLyricsLoader.ParseTimed(Lrc);

        Assert.Equal(new[] { "one", "two", "three" }, lines.Select(l => l.Text));
        Assert.Equal(S(0), lines[0].BlankBefore);
        Assert.Equal(S(7), lines[2].BlankBefore);
        Assert.Equal(S(40), lines[2].BlankAfter);
        Assert.Equal(S(7), lines[1].End);
        Assert.Equal(S(40), lines[2].End);
    }

    [Fact]
    public void Lrc_and_elrc_export_write_them_back_as_they_were()
    {
        Assert.Equal(Lrc, TimedLyricsBuilder.BuildLrc(ExistingLyricsLoader.ParseTimed(Lrc)));
        Assert.Equal(Elrc, TimedLyricsBuilder.BuildElrc(ExistingLyricsLoader.ParseTimed(Elrc)));
    }

    [Fact]
    public void The_review_pane_carries_them_to_the_save()
    {
        var reviewed = ExistingLyricsLoader.ParseTimed(Elrc).Select(l => new ReviewLine(l).ToAlignedLine()).ToList();
        Assert.Equal(Elrc, TimedLyricsBuilder.BuildElrc(reviewed));
    }

    [Fact]
    public void A_marker_a_line_was_moved_past_is_left_out()
    {
        var lines = ExistingLyricsLoader.ParseTimed(Lrc).ToList();
        lines[2] = lines[2] with { Start = S(6) };   // now before its 0:07 break mark

        var lrc = TimedLyricsBuilder.BuildLrc(lines);

        Assert.DoesNotContain("[00:07.00]", lrc);
        Assert.Contains("[00:40.00]", lrc);
    }
}
