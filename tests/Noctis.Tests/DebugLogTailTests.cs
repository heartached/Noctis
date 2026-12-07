using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// The Settings log pane shows the newest part of the session log (owner 12-07: the pane
/// laid the whole 500-line ring out again on every log line and Settings lagged), and the
/// ring keeps its system-info header when it drops old lines.
/// </summary>
public class DebugLogTailTests
{
    private static readonly string NL = Environment.NewLine;

    private static string[] Numbered(int count) =>
        Enumerable.Range(0, count).Select(i => $"line {i:000}").ToArray();

    [Fact]
    public void ComposeTail_KeepsTheHeaderAndTheNewestLines_AndSaysHowManyAreHidden()
    {
        var lines = new[] { "head A", "head B" }.Concat(Numbered(10)).ToArray();

        var text = DebugLog.ComposeTail(lines, headLines: 2, tailLines: 3);

        Assert.Equal(
            "head A" + NL + "head B" + NL
            + "… 7 earlier lines not shown here (Copy Logs includes them)" + NL
            + "line 007" + NL + "line 008" + NL + "line 009",
            text);
    }

    [Fact]
    public void ComposeTail_OneHiddenLine_IsSingular()
    {
        var text = DebugLog.ComposeTail(new[] { "head", "a", "b", "c" }, headLines: 1, tailLines: 2);

        Assert.Equal("head" + NL + "… 1 earlier line not shown here (Copy Logs includes them)" + NL + "b" + NL + "c", text);
    }

    [Theory]
    [InlineData(5, 1, 4)]  // exactly fits
    [InlineData(5, 2, 10)] // tail longer than the log
    [InlineData(0, 3, 3)]  // nothing logged
    public void ComposeTail_AShortLog_IsReturnedWhole(int count, int head, int tail)
    {
        var lines = Numbered(count);

        Assert.Equal(string.Join(NL, lines), DebugLog.ComposeTail(lines, head, tail));
    }

    [Fact]
    public void Tail_CutsTheMiddleOfABlock_WhateverItsLineEndings()
    {
        var block = "banner\r\nstamp\r\n" + string.Join("\r\n", Numbered(8)) + "\r\nfooter";

        var text = DebugLog.Tail(block, headLines: 2, tailLines: 3);

        Assert.Equal(
            "banner" + NL + "stamp" + NL
            + "… 6 earlier lines not shown here (Copy Logs includes them)" + NL
            + "line 006" + NL + "line 007" + NL + "footer",
            text);
    }

    [Fact]
    public void Tail_AShortBlock_IsReturnedUnchanged()
    {
        const string block = "banner\nstamp\nonly line\nfooter";

        Assert.Same(block, DebugLog.Tail(block, headLines: 2, tailLines: 60));
    }

    [Fact]
    public void Ring_DropsOldLinesButNeverTheHeader_AndTheTailSnapshotIsShort()
    {
        var tag = Guid.NewGuid().ToString("N");
        for (var i = 0; i < 600; i++)
            DebugLog.Write("TailTest", $"{tag} {i:000}");

        var full = DebugLog.Snapshot();
        // The header was the first thing the ring dropped: past 500 lines Copy Logs had no
        // version, OS or install location.
        Assert.Contains("Install location: ", full);
        Assert.Contains("Session started: ", full);
        Assert.DoesNotContain($"{tag} 000", full);
        Assert.Contains($"{tag} 599", full);

        var tail = DebugLog.Snapshot(100);
        Assert.Contains("Install location: ", tail);
        Assert.Contains("not shown here (Copy Logs includes them)", tail);
        Assert.Contains($"{tag} 599", tail);
        Assert.DoesNotContain($"{tag} 300", tail);
        Assert.True(tail.Length < full.Length);
    }
}
