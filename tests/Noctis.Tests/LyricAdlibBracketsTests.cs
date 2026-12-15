using Noctis.Models;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-10: the adlib row (background vocals) reads cleaner without its brackets —
/// "T.L.C." under the line instead of "(T.L.C.)". The brackets still mark an adlib while the
/// lyrics are read (that is how LRC finds them), so they go when the row is stored, and an
/// adlib-only line written back to LRC gets them back so it is still read as an adlib.
/// </summary>
public class LyricAdlibBracketsTests
{
    private static string Bg(LyricLine line) => string.Concat(line.BackgroundWords!.Select(w => w.Text));

    [Fact]
    public void InlineAdlib_LosesItsBrackets_TheMainWordsKeepTheirs()
    {
        var lines = LrcParser.Parse(
            "[00:10.00]<00:10.00>You <00:10.40>need <00:10.80>some <00:11.20>(lovin') <00:11.60>(I <00:12.00>want <00:12.40>it)<00:13.00>");
        var line = Assert.Single(lines);
        Assert.True(line.HasBackgroundWords);
        Assert.DoesNotContain(line.BackgroundWords!, w => w.Text.IndexOfAny(['(', ')']) >= 0);
        Assert.Equal("lovin' I want it", Bg(line));
        Assert.Equal("You need some ", string.Concat(line.Words!.Select(w => w.Text)));
    }

    [Fact]
    public void FullyBracketedAdlibLine_FoldsUnderTheLineBefore_WithoutBrackets()
    {
        var lines = LrcParser.Parse(
            "[00:10.00]<00:10.00>T.L.C.<00:11.00>\n" +
            "[00:11.00]<00:11.00>(I <00:11.30>want <00:11.60>to <00:11.90>give <00:12.20>you <00:12.50>that <00:12.80>T.L.C.)<00:13.50>");
        var line = Assert.Single(lines);
        Assert.Equal("I want to give you that T.L.C.", Bg(line));
    }

    [Fact]
    public void SyllableCounts_FollowTheRemovedBrackets()
    {
        var word = new WordTiming
        {
            Text = "(Oo-ooh) ",
            Start = TimeSpan.FromSeconds(1),
            End = TimeSpan.FromSeconds(2),
            // "(Oo-" + "ooh)" in two timed syllables.
            Syllables = [new(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1.5), 4), new(TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(2), 4)],
        };
        var line = new LyricLine { Timestamp = TimeSpan.FromSeconds(1), BackgroundWords = [word] };
        var stored = Assert.Single(line.BackgroundWords!);
        Assert.Equal("Oo-ooh ", stored.Text);
        Assert.Equal([3, 3], stored.Syllables!.Select(s => s.Length));
        Assert.Equal(stored.Text.TrimEnd().Length, stored.Syllables!.Sum(s => s.Length));
    }

    [Fact]
    public void BracketOnlyWords_AreDropped_AndAnAllBracketRowIsNoRow()
    {
        var line = new LyricLine
        {
            Timestamp = TimeSpan.Zero,
            BackgroundWords =
            [
                new WordTiming { Text = "( ", Start = TimeSpan.Zero },
                new WordTiming { Text = "Ooh ", Start = TimeSpan.FromSeconds(1) },
                new WordTiming { Text = ")", Start = TimeSpan.FromSeconds(2) },
            ],
        };
        Assert.Equal("Ooh ", Bg(line));
        line.BackgroundWords = [new WordTiming { Text = "()", Start = TimeSpan.Zero }];
        Assert.False(line.HasBackgroundWords);
    }

    [Fact]
    public void WrittenBack_TheAdlibKeepsItsBrackets_InlineAndBgLines()
    {
        var lines = LrcParser.Parse(
            "[00:10.00]<00:10.00>You <00:10.40>need <00:10.80>some <00:11.20>(I <00:11.60>want <00:12.00>it)<00:13.00>\n" +
            "[00:14.00]<00:14.00>Oh <00:14.50>baby<00:15.00>\n" +
            "[bg: <00:15.00>(T.L.C.)<00:15.80>]");
        Assert.Equal("I want it", Bg(lines[0]).Trim());
        Assert.Equal("T.L.C.", Bg(lines[1]).Trim());

        var lrc = TtmlParser.ToLrc(lines);
        Assert.Contains("(I ", lrc);
        Assert.Contains("it)", lrc);
        Assert.Contains("(T.L.C.)", lrc);
        // Read again, the same rows (and still bracket-free on screen).
        var again = LrcParser.Parse(lrc);
        Assert.Equal("I want it", Bg(again[0]).Trim());
        Assert.Equal("T.L.C.", Bg(again[1]).Trim());
    }

    [Fact]
    public void AdlibOnlyTtmlLine_ShowsWithoutBrackets_AndStaysAnAdlibThroughLrc()
    {
        const string ttml = """
            <tt xmlns="http://www.w3.org/ns/ttml" xmlns:ttm="http://www.w3.org/ns/ttml#metadata"><body><div>
            <p begin="1.000" end="3.000"><span begin="1.000" end="2.000">Oh</span> <span begin="2.000" end="3.000">darling</span></p>
            <p begin="3.000" end="4.000"><span ttm:role="x-bg"><span begin="3.000" end="4.000">(Ooh)</span></span></p>
            </div></body></tt>
            """;
        var (lines, _) = TtmlParser.Parse(ttml);
        Assert.NotNull(lines);
        var adlib = lines!.Single(l => l.IsBackgroundOnly);
        Assert.Equal("Ooh", Bg(adlib));

        // Written back to LRC (the cache, a saved sidecar) it keeps its brackets there, so the
        // reader folds it under "Oh darling" again instead of making it a sung line.
        var lrc = TtmlParser.ToLrc(lines!);
        Assert.Contains("(Ooh)", lrc);
        var reread = LrcParser.Parse(lrc);
        var main = Assert.Single(reread);
        Assert.Equal("Ooh", Bg(main));
    }
}
