using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Mobile.ViewModels;
using Noctis.Mobile.Views;
using Noctis.Services;
using SkiaSharp;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// The 12-13 joiner fix (a Persian word with a ZWNJ inside left-to-right text kept its halves in
/// order, AutoTextDirection) lived in the desktop's attached behaviour only. The phone's text
/// (BidiText) and the share cards' drawing (raw Skia, no shaping and no bidi at all; ZWNJ folded
/// to a space) missed it. One rule now (RightToLeftScript.Stretches / IsolateJoined) for all three.
/// </summary>
[Collection("Localization")]
public class PersianJoinerEverywhereTests
{
    private const char Zwnj = (char)0x200C;
    private const char Rli = (char)0x2067;
    private const char Pdi = (char)0x2069;
    private static readonly string Word = "می" + Zwnj + "خواهم";

    private readonly ITestOutputHelper _out;
    public PersianJoinerEverywhereTests(ITestOutputHelper output) => _out = output;

    // ── The shared rule ──

    [Fact]
    public void Stretches_KeepAJoinedWordWhole_AndCoverTheText()
    {
        var text = "Love " + Word + " tonight";
        var stretches = RightToLeftScript.Stretches(text);
        Assert.Equal(new[] { (0, 5, false), (5, Word.Length, true), (5 + Word.Length, 8, false) }, stretches);
        Assert.Equal(text.Length, stretches.Sum(s => s.Length));
        Assert.Equal("Love " + Rli + Word + Pdi + " tonight", RightToLeftScript.IsolateJoined(text));
        Assert.Equal(TextDirection.IsolateJoinedRightToLeft(text), RightToLeftScript.IsolateJoined(text));
    }

    // ── The phone ──

    /// <summary>A phone song row titled "Love می‌خواهم" (an English title with a Persian word and
    /// its ZWNJ): the row's TextBlock reads left to right and its Persian stretch is isolated, as
    /// on the desktop. Before, BidiText only set the direction and the halves were swapped.</summary>
    [AvaloniaFact]
    public void APhoneRow_IsolatesAJoinedPersianWord_InALeftToRightTitle()
    {
        var title = "Love " + Word;
        var songs = new[] { MobileFixtures.Song(title, "Band") };
        var rig = MobileFixtures.MakeRig(songs, new[] { MobileFixtures.MakeAlbum("Record", "Band", songs) });
        using var _ = rig;
        var window = MobileFixtures.Mount(rig.Shell, out var view);
        try
        {
            rig.Shell.SelectTabCommand.Execute(MobileTab.Library);
            rig.Shell.OpenSongsCommand.Execute(null);
            MobileFixtures.Land(window);
            var row = view.GetVisualDescendants().OfType<TextBlock>()
                .First(t => t.IsEffectivelyVisible && (t.Text ?? "").Replace(Rli.ToString(), "").Replace(Pdi.ToString(), "") == title);
            Assert.Equal(FlowDirection.LeftToRight, row.FlowDirection);
            Assert.Equal("Love " + Rli + Word + Pdi, row.Text);
        }
        finally
        {
            Loc.Instance.SetCulture("en");
            window.Close();
        }
    }

    /// <summary>Real Skia (NOCTIS_TEST_SKIA=1): a phone TextBlock left to right holding the word
    /// places its letters where one right-to-left layout of the word does.</summary>
    [AvaloniaFact]
    public void APhoneLine_DrawsTheJoinedWord_InItsOrder()
    {
        if (!HeadlessTestApp.RealRendering) return; // needs real shaping
        var text = "Love " + Word;
        var block = new TextBlock { Text = text, FontSize = 20 };
        BidiText.SetIsAuto(block, true);
        var win = new Window { Width = 500, Height = 120, Content = block };
        win.Show();
        try
        {
            ArtistAboutSheetTests.Pump(4);
            Assert.Equal(FlowDirection.LeftToRight, block.FlowDirection);
            var shown = block.Text!;
            var at = shown.IndexOf(Word, StringComparison.Ordinal);
            Assert.True(at >= 0, shown);
            using var reference = new Avalonia.Media.TextFormatting.TextLayout(Word, new Typeface(block.FontFamily), 20, Brushes.White,
                flowDirection: FlowDirection.RightToLeft);
            double? origin = null, refOrigin = null;
            for (var k = 0; k < Word.Length; k++)
            {
                if (!char.IsLetter(Word[k])) continue;
                var x = block.TextLayout.HitTestTextPosition(at + k).X;
                var r = reference.HitTestTextPosition(k).X;
                origin ??= x;
                refOrigin ??= r;
                Assert.True(Math.Abs((x - origin.Value) - (r - refOrigin.Value)) < 0.6,
                    $"letter {k} at {x - origin:F1}, a right-to-left layout puts it at {r - refOrigin:F1}");
            }
        }
        finally
        {
            win.Close();
        }
    }

    // ── The share cards ──

    /// <summary>The card's text cleaning keeps a joiner inside a Persian word (it was folded to a
    /// space: "می خواهم", two words that could even wrap apart); elsewhere it still folds.</summary>
    [Fact]
    public void ShareCardText_KeepsAJoinerInsideARightToLeftWord()
    {
        Assert.Equal(Word, ShareCardRenderer.SanitizeForRender(Word));
        Assert.Equal("Love " + Word, ShareCardRenderer.SanitizeForRender("Love " + Word + Zwnj));
        Assert.Equal("a b", ShareCardRenderer.SanitizeForRender("a" + Zwnj + "b"));
        Assert.Single(ShareCardRenderer.WrapText(Word, 10_000, s => s.Length));
    }

    private static SKPaint Paint(float size = 60) =>
        ShareCardRenderer.TextPaint(ShareCardRenderer.ResolveTypeface(SKFontStyleWeight.Normal), size, SKColors.Black);

    /// <summary>
    /// What the card draws: the word laid out as one right-to-left run, its first letters ("می")
    /// right of the rest, the same in a left-to-right line ("Love …", the Persian after the Latin)
    /// and as its own line. Before, Skia drew the letters one by one, left to right, unjoined.
    /// </summary>
    [AvaloniaTheory]
    [InlineData("")]
    [InlineData("Love ")]
    public void ShareCard_LaysOutTheJoinedWord_RightToLeft_AsOneWord(string before)
    {
        using var paint = Paint();
        var text = before + Word;
        var runs = ShareCardRenderer.LayoutRuns(paint, text);
        foreach (var r in runs) _out.WriteLine($"'{r.Text}' at {r.X:F1} w {r.Width:F1} rtl={r.RightToLeft}");
        var word = Assert.Single(runs, r => r.RightToLeft);
        Assert.Equal(Word, word.Text);                                         // the joiner does not cut it
        if (before.Length > 0) Assert.True(runs.Single(r => !r.RightToLeft).X < word.X);   // Latin first, on the left
        var (meX, _) = ShareCardRenderer.CharSpan(paint, text, before.Length, 2);           // "می"
        var (restX, _) = ShareCardRenderer.CharSpan(paint, text, before.Length + 3, 5);     // "خواهم"
        Assert.True(meX > restX, $"'می' at {meX:F1} must be right of 'خواهم' at {restX:F1}");
        Assert.Equal(runs.Sum(r => r.Width), ShareCardRenderer.MeasureTextFallback(paint, text), 2);
    }

    /// <summary>A Persian line reads from the right: its first word on the right, an English word
    /// inside keeps its own order, digits too.</summary>
    [AvaloniaFact]
    public void ShareCard_APersianLine_ReadsFromTheRight()
    {
        using var paint = Paint();
        const string text = "سلام Hello دنیا 2024";
        var (first, _) = ShareCardRenderer.CharSpan(paint, text, 0, 4);       // سلام
        var (latin, _) = ShareCardRenderer.CharSpan(paint, text, 5, 5);       // Hello
        var (last, _) = ShareCardRenderer.CharSpan(paint, text, 11, 4);       // دنیا
        var (year, _) = ShareCardRenderer.CharSpan(paint, text, 16, 4);       // 2024
        Assert.True(first > latin && latin > last && last > year, $"{first:F1} {latin:F1} {last:F1} {year:F1}");
        var (h, _) = ShareCardRenderer.CharSpan(paint, text, 5, 1);
        var (o, _) = ShareCardRenderer.CharSpan(paint, text, 9, 1);
        Assert.True(h < o);                                                     // "Hello" itself left to right
        var (two, _) = ShareCardRenderer.CharSpan(paint, text, 16, 1);
        var (four, _) = ShareCardRenderer.CharSpan(paint, text, 19, 1);
        Assert.True(two < four);                                                // "2024" too

        // A time inside the Persian words stays one number: "3:42", not "42:3".
        const string time = "ساعت 3:42 شب";
        var (three, _) = ShareCardRenderer.CharSpan(paint, time, 5, 1);
        var (fortyTwo, _) = ShareCardRenderer.CharSpan(paint, time, 7, 2);
        var (night, _) = ShareCardRenderer.CharSpan(paint, time, 10, 2);
        var (hour, _) = ShareCardRenderer.CharSpan(paint, time, 0, 4);
        Assert.True(night < three && three < fortyTwo && fortyTwo < hour, $"{night:F1} {three:F1} {fortyTwo:F1} {hour:F1}");
    }

    /// <summary>The pixels: a joined pair of Arabic letters is drawn in its joined forms, not as two
    /// separate letters side by side (what Skia's DrawText gave: the same pixels, measured).</summary>
    [AvaloniaFact]
    public void ShareCard_DrawsArabicLettersJoined()
    {
        const string b = "ب";
        using var paint = Paint(80);
        using var joined = Draw(c => ShareCardRenderer.DrawTextFallback(c, b + b, 100, 120, paint));
        var single = ShareCardRenderer.MeasureTextFallback(paint, b);
        using var apart = Draw(c =>
        {
            ShareCardRenderer.DrawTextFallback(c, b, 100, 120, paint);
            ShareCardRenderer.DrawTextFallback(c, b, 100 + single, 120, paint);
        });
        var differing = 0;
        for (var y = 0; y < joined.Height; y++)
            for (var x = 0; x < joined.Width; x++)
                if (joined.GetPixel(x, y) != apart.GetPixel(x, y)) differing++;
        _out.WriteLine($"differing pixels: {differing}");
        Assert.True(differing > 200, $"only {differing} pixels differ: the letters are not joined");
    }

    private static SKBitmap Draw(Action<SKCanvas> draw)
    {
        var bmp = new SKBitmap(600, 200);
        using var c = new SKCanvas(bmp);
        c.Clear(SKColors.White);
        draw(c);
        return bmp;
    }

    /// <summary>A karaoke card row in Persian: its words from the right, the first word rightmost.</summary>
    [AvaloniaFact]
    public void ShareCard_KaraokeTokens_OfAPersianRow_GoFromTheRight()
    {
        using var paint = Paint();
        var row = Word + " با تو";
        var (tokens, xs, ws) = ShareCardRenderer.MeasureRowTokens(paint, row);
        Assert.Equal(new[] { Word, "با", "تو" }, tokens);
        Assert.True(xs[0] > xs[1] && xs[1] > xs[2], string.Join(", ", xs.Select(x => x.ToString("F1"))));
        Assert.True(ws.All(w => w > 0));
    }

    // ── The card orders a line as the screen does ──

    /// <summary>Where the screen draws a line's characters: Avalonia's TextLayout of the line as a
    /// TextBlock shows it (its joined stretches isolated, its direction its first letter's).</summary>
    private static double[] ScreenX(string text)
    {
        var shown = new System.Text.StringBuilder();
        var at = new int[text.Length];
        foreach (var (start, length, rtl) in RightToLeftScript.Stretches(text))
        {
            var joined = rtl && text.AsSpan(start, length).IndexOfAny(Zwnj, (char)0x200D) >= 0;
            if (joined) shown.Append(Rli);
            for (var i = start; i < start + length; i++) { at[i] = shown.Length; shown.Append(text[i]); }
            if (joined) shown.Append(Pdi);
        }
        using var layout = new Avalonia.Media.TextFormatting.TextLayout(shown.ToString(), Typeface.Default, 40, Brushes.White,
            flowDirection: RightToLeftScript.StartsRightToLeft(text) ? FlowDirection.RightToLeft : FlowDirection.LeftToRight);
        return at.Select(i =>
        {
            var r = layout.HitTestTextRange(i, 1).ToList();
            return r.Count == 0 ? double.NaN : r.Average(b => b.X + b.Width / 2);
        }).ToArray();
    }

    /// <summary>The line's words, numbers and brackets (logical order), each a run of letters and
    /// joiners, of digits and separators, or one bracket.</summary>
    private static List<(int Start, int Length)> Tokens(string text)
    {
        var tokens = new List<(int, int)>();
        for (var i = 0; i < text.Length;)
        {
            if (text[i] is '(' or ')' or '[' or ']') { tokens.Add((i, 1)); i++; continue; }
            if (!char.IsLetterOrDigit(text[i])) { i++; continue; }
            var j = i + 1;
            while (j < text.Length && (char.IsLetterOrDigit(text[j]) || text[j] == Zwnj || text[j] == ':')) j++;
            tokens.Add((i, j - i));
            i = j;
        }
        return tokens;
    }

    /// <summary>
    /// Nested brackets and several Latin words in a Persian line, Persian words in a Latin line, a
    /// time inside Persian words: the card (Avalonia's bidi, ShareCardRenderer.ScreenPieces) puts
    /// every word, number and bracket in the order the screen's TextLayout puts it.
    /// </summary>
    [AvaloniaTheory]
    [InlineData("سلام (دنیا [خوب] است) Hello")]
    [InlineData("من Hello World دارم")]
    [InlineData("من Hello World (Remix) دارم")]
    [InlineData("I want می\u200Cخواهم تو tonight")]
    [InlineData("Song (نسخه [جدید]) remix")]
    [InlineData("ساعت 3:42 شب")]
    public void ShareCard_OrdersALine_AsTheScreenDoes(string text)
    {
        if (!HeadlessTestApp.RealRendering) return; // the screen's positions need real shaping
        Assert.True(ShareCardRenderer.OrdersLikeTheScreen(text));
        using var paint = Paint();
        var screen = ScreenX(text);
        var tokens = Tokens(text);
        var card = tokens.Select(t => { var (x, w) = ShareCardRenderer.CharSpan(paint, text, t.Start, t.Length); return x + w / 2; }).ToList();
        var onScreen = tokens.Select(t => Enumerable.Range(t.Start, t.Length).Select(i => screen[i]).Where(x => !double.IsNaN(x)).Average()).ToList();
        var cardOrder = Enumerable.Range(0, tokens.Count).OrderBy(i => card[i]).Select(i => text.Substring(tokens[i].Start, tokens[i].Length)).ToList();
        var screenOrder = Enumerable.Range(0, tokens.Count).OrderBy(i => onScreen[i]).Select(i => text.Substring(tokens[i].Start, tokens[i].Length)).ToList();
        _out.WriteLine("card:   " + string.Join(" | ", cardOrder));
        _out.WriteLine("screen: " + string.Join(" | ", screenOrder));
        Assert.Equal(screenOrder, cardOrder);
    }

    /// <summary>A karaoke row of a Persian line with two English words: the words from the right,
    /// the English pair in its own order (Hello left of World), as the screen has them.</summary>
    [AvaloniaFact]
    public void ShareCard_KaraokeTokens_KeepLatinWordsInOrder_InAPersianRow()
    {
        using var paint = Paint();
        var (tokens, xs, _) = ShareCardRenderer.MeasureRowTokens(paint, "من Hello World دارم");
        Assert.Equal(new[] { "من", "Hello", "World", "دارم" }, tokens);
        Assert.True(xs[3] < xs[1] && xs[1] < xs[2] && xs[2] < xs[0], string.Join(", ", xs.Select(x => x.ToString("F1"))));
    }

    // ── Left-aligned layouts start a right-to-left line at the right edge ──

    /// <summary>The ink of one row of pixels' band: left and right edge of the light pixels in rows [top, bottom).</summary>
    private static (int Left, int Right) Ink(SKBitmap bmp, int top, int bottom)
    {
        int left = int.MaxValue, right = -1;
        for (var y = top; y < bottom; y++)
            for (var x = 0; x < bmp.Width; x++)
                if (bmp.GetPixel(x, y).Red > 200) { left = Math.Min(left, x); right = Math.Max(right, x); }
        return (left, right);
    }

    /// <summary>The bands of rows holding light pixels (text rows), top to bottom.</summary>
    private static List<(int Top, int Bottom)> Bands(SKBitmap bmp, int from)
    {
        var bands = new List<(int, int)>();
        int? start = null;
        for (var y = from; y < bmp.Height; y++)
        {
            var lit = false;
            for (var x = 0; x < bmp.Width && !lit; x++) lit = bmp.GetPixel(x, y).Red > 200;
            if (lit) start ??= y;
            else if (start is { } s0) { if (y - s0 > 6) bands.Add((s0, y)); start = null; }
        }
        return bands;
    }

    /// <summary>
    /// The Panel card's lyrics sit against the left edge; a Persian line now against the right one,
    /// mirrored like the lyrics page (LyricLineAlignmentConverter): its ink ends where an English
    /// line's starts from the other side. Rendered for real (Skia), read from the pixels.
    /// </summary>
    [AvaloniaFact]
    public void PanelCard_APersianLine_StartsAtTheRightEdge()
    {
        var spec = new LyricCardSpec
        {
            Title = "Song", Artist = "Band", Lines = new[] { "Hello there my friend", "سلام دنیا" },
            Format = ShareCardFormat.Square, Layout = ShareCardLayout.Panel,
            Background = ShareBackground.Solid, SolidColorHex = "#000000", TextColor = ShareTextColor.White, ShowWordmark = false,
        };
        using var bmp = SKBitmap.Decode(ShareCardRenderer.RenderLyricCardStyled(spec));
        var bands = Bands(bmp, bmp.Height / 3);
        Assert.True(bands.Count >= 2, $"{bands.Count} text rows found");
        var english = Ink(bmp, bands[^2].Top, bands[^2].Bottom);
        var persian = Ink(bmp, bands[^1].Top, bands[^1].Bottom);
        _out.WriteLine($"english {english}, persian {persian}, width {bmp.Width}");
        Assert.True(persian.Left > english.Left + 100, "the Persian line starts at the left edge");
        Assert.True(Math.Abs(english.Left - (bmp.Width - 1 - persian.Right)) < 30,
            $"English starts {english.Left} px from the left, Persian ends {bmp.Width - 1 - persian.Right} px from the right");
    }

    /// <summary>The Lyrics Page video: a right-to-left line mirrors its voice's side, as the lyrics page does.</summary>
    [Fact]
    public void LyricsPage_ARightToLeftLine_MirrorsItsVoicesSide()
    {
        var viewport = new SKRect(100, 0, 900, 500);
        Assert.Equal(100f, Noctis.Services.LyricsPage.LyricsPageLineLayout.AlignX(LyricVoice.Default, 300, viewport));
        Assert.Equal(600f, Noctis.Services.LyricsPage.LyricsPageLineLayout.AlignX(LyricVoice.Default, 300, viewport, rightToLeft: true));
        Assert.Equal(600f, Noctis.Services.LyricsPage.LyricsPageLineLayout.AlignX(LyricVoice.Voice2, 300, viewport));
        Assert.Equal(100f, Noctis.Services.LyricsPage.LyricsPageLineLayout.AlignX(LyricVoice.Voice2, 300, viewport, rightToLeft: true));
        Assert.Equal(350f, Noctis.Services.LyricsPage.LyricsPageLineLayout.AlignX(LyricVoice.Group, 300, viewport, rightToLeft: true));
    }
}
