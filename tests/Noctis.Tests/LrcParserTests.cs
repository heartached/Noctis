using System.Text;
using Noctis.Helpers;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>The LRC rules now shared by desktop and phone, and the byte decoder SAF reads go through.</summary>
public class LrcParserTests
{
    [Fact]
    public void Parse_AppliesOffset_SkipsMetadata_SplitsMultiTimestamps_KeepsWords()
    {
        const string lrc = "[ar:Someone]\n[offset:+500]\n[00:01.00][00:03.00]twice\n[00:05.00]<00:05.00>word <00:05.50>tags\n[00:09.00]";
        var lines = LrcParser.Parse(lrc);

        Assert.Equal(3, lines.Count);                                    // metadata, offset and the empty end marker dropped
        Assert.Equal(TimeSpan.FromSeconds(0.5), lines[0].Timestamp);     // +500 ms offset: 0.5 s earlier
        Assert.Equal(TimeSpan.FromSeconds(2.5), lines[1].Timestamp);
        Assert.Equal("twice", lines[1].Text);
        Assert.Equal(new[] { "word", "tags" }, lines[2].Words!.Select(w => w.Text.Trim()));
        Assert.Equal(TimeSpan.FromSeconds(4.5), lines[2].Words![0].Start);
    }

    [Fact]
    public void Parse_Offset_FollowsTheCommonRule_PositiveEarlier_NegativeLater_NeverBelowZero()
    {
        // foobar2000, MiniLyrics and most players: a positive [offset:] shows the lyrics earlier.
        // Noctis added it, so a file tuned for those players ran twice the offset off here.
        Assert.Equal(new TimeSpan?[] { TimeSpan.Zero, TimeSpan.FromSeconds(2.8) },
            LrcParser.Parse("[offset:+1200]\n[00:01.00]a\n[00:04.00]b").Select(l => l.Timestamp));
        Assert.Equal(new TimeSpan?[] { TimeSpan.FromSeconds(1.25), TimeSpan.FromSeconds(4.25) },
            LrcParser.Parse("[offset:-250]\n[00:01.00]a\n[00:04.00]b").Select(l => l.Timestamp));
        // A BOM before the tag on the first line hid the offset (the tag line was still skipped).
        Assert.Equal(TimeSpan.FromSeconds(3), LrcParser.Parse("\uFEFF[offset:1000]\n[00:04.00]b")[0].Timestamp);
    }

    [Fact]
    public void Parse_Offset_ShiftsSyllablesWithTheirWord()
    {
        // A word sung in two timed syllables keeps them under an [offset:], shifted like the
        // word itself; dropping them made the sweep cross the word at one even pace.
        var lines = LrcParser.Parse("[offset:-100]\n[00:01.00]<00:01.00>tal<00:01.50>king <00:02.00>now<00:03.00>");

        var word = lines[0].Words![0];
        Assert.Equal("talking ", word.Text);
        Assert.Equal(
            new[] { (TimeSpan.FromSeconds(1.1), (TimeSpan?)TimeSpan.FromSeconds(1.6)), (TimeSpan.FromSeconds(1.6), (TimeSpan?)TimeSpan.FromSeconds(2.1)) },
            word.Syllables!.Select(s => (s.Start, s.End)));
        Assert.Equal(new[] { 3, 4 }, word.Syllables!.Select(s => s.Length));
    }

    [Fact]
    public void DesktopForwarder_ReturnsTheSameLines()
    {
        const string lrc = "[00:01.00]a\n[00:02.00]b";
        Assert.Equal(
            LrcParser.Parse(lrc).Select(l => (l.Timestamp, l.Text)),
            Noctis.ViewModels.LyricsViewModel.ParseLrcContent(lrc).Select(l => (l.Timestamp, l.Text)));
    }

    [Fact]
    public void ContainsTimestamp_DetectsLrcStamps()
    {
        Assert.True(LrcParser.ContainsTimestamp("[01:02.03]x"));
        Assert.False(LrcParser.ContainsTimestamp("plain words [chorus]"));
        Assert.False(LrcParser.ContainsTimestamp(null));
    }

    [Fact]
    public void InsertIntroPlaceholder_OnlyWhenFirstLineIsLate()
    {
        var late = LrcParser.Parse("[00:05.00]late");
        LrcParser.InsertIntroPlaceholderIfNeeded(late);
        Assert.True(late[0].IsIntroPlaceholder);

        var early = LrcParser.Parse("[00:01.00]early");
        LrcParser.InsertIntroPlaceholderIfNeeded(early);
        Assert.False(early[0].IsIntroPlaceholder);
    }

    [Fact]
    public void Decode_Utf8WithoutBom_AndUtf16WithBom()
    {
        Assert.Equal("例えば", LyricsTextDecoder.Decode(Encoding.UTF8.GetBytes("例えば")));
        var utf16 = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("[00:01.00]ok")).ToArray();
        Assert.Equal("[00:01.00]ok", LyricsTextDecoder.Decode(utf16));
    }

    [Fact]
    public void Decode_InvalidUtf8_FallsBackWithoutThrowing()
    {
        // "あい" in Shift-JIS: not valid UTF-8. On Android the ANSI code page lookup may not
        // exist; the decoder must still return something rather than throw or return "".
        var shiftJis = new byte[] { 0x82, 0xA0, 0x82, 0xA2 };
        var text = LyricsTextDecoder.Decode(shiftJis);
        Assert.False(string.IsNullOrEmpty(text));
    }
}
