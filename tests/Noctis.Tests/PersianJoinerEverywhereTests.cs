using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Helpers;
using Noctis.Localization;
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
    [Theory]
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
    [Fact]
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
    [Fact]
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
    [Fact]
    public void ShareCard_KaraokeTokens_OfAPersianRow_GoFromTheRight()
    {
        using var paint = Paint();
        var row = Word + " با تو";
        var (tokens, xs, ws) = ShareCardRenderer.MeasureRowTokens(paint, row);
        Assert.Equal(new[] { Word, "با", "تو" }, tokens);
        Assert.True(xs[0] > xs[1] && xs[1] > xs[2], string.Join(", ", xs.Select(x => x.ToString("F1"))));
        Assert.True(ws.All(w => w > 0));
    }
}
