using System.Reflection;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-14 (GitHub #270 / #283): the word cells of the lyrics page, the side panel and the mini
/// player. Each cell bound ~25 values of its word and the page's brush, and every one of those
/// bindings failed when the cell was built (no DataContext, no parent yet) and again when it was
/// dropped: ~50 exception objects with their messages per cell, never logged. Long word-timed
/// lyrics build and drop a line's cells at every line change, so this ran all through a song.
/// The cells now follow their word (KaraokeWordText.Word) and take the line's ink from their word
/// layer, and the layers hand dropped cells to the next line (RecycledCellTemplate).
/// Numbers in LyricsWordLayerGarbageTests (the opt-in probes).
/// </summary>
public class LyricsWordCellRecycleTests
{
    private static void Frame()
    {
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static IDataTemplate CellTemplate(string view) => view switch
    {
        "page" => (IDataTemplate)new LyricsView().Resources["WordCellTemplate"]!,
        "panel" => (IDataTemplate)new LyricsPanelView().Resources["WordCellTemplate"]!,
        _ => (IDataTemplate)new MiniPlayerWindow().Resources["MiniWordCellTemplate"]!,
    };

    [AvaloniaTheory]
    [InlineData("page", true)]
    [InlineData("page", false)]
    [InlineData("panel", true)]
    [InlineData("panel", false)]
    [InlineData("mini", true)]
    [InlineData("mini", false)]
    public void WordCells_HaveNoFailedBinding_WhenBuiltShownOrDropped(string view, bool heldNote)
    {
        var word = heldNote ? LyricsWordLayerGarbageTests.HeldWord() : LyricsWordLayerGarbageTests.PlainWord();
        var (built, shown, dropped) = LyricsWordLayerGarbageTests.CellLifecycle(word, CellTemplate(view));
        Assert.True(built.Count == 0, "built: " + string.Join("; ", built));
        Assert.True(shown.Count == 0, "shown: " + string.Join("; ", shown));
        Assert.True(dropped.Count == 0, "dropped: " + string.Join("; ", dropped));
    }

    /// <summary>On the page, each word follows its own WordTiming and draws in the page's ink,
    /// inherited from its word layer (the glow under a held note included).</summary>
    [AvaloniaFact]
    public void PageWords_FollowTheirWord_AndDrawInThePagesInk()
    {
        var (lines, _) = TtmlParser.Parse(LyricsWordLayerGarbageTests.LookTtml());
        var vm = LongLyricsKit.MakeViewModel();
        var view = new LyricsView { DataContext = vm };
        var window = new Window { Width = 1200, Height = 860, Content = view };
        window.Show();
        try
        {
            vm.LyricLines.ReplaceAll(lines!);
            for (var i = 0; i < 6; i++) Frame();
            // (A resting line measures with a KaraokeWordText of its own, never drawn: not a cell.)
            var sweeps = window.GetVisualDescendants().OfType<KaraokeWordText>()
                .Where(k => k.Classes.Contains("word-sweep") && k.FindAncestorOfType<KaraokeRestingWords>() is null).ToList();
            var glows = window.GetVisualDescendants().OfType<KaraokeWordText>().Where(k => k.Classes.Contains("word-glow")).ToList();
            Assert.NotEmpty(sweeps);
            Assert.Equal(sweeps.Count, glows.Count);
            foreach (var k in sweeps.Concat(glows))
            {
                var word = Assert.IsType<WordTiming>(k.DataContext);
                Assert.Same(word, k.Word);
                Assert.Equal(word.Text, k.Text);
                Assert.Equal(word.IsRightToLeft, k.RightToLeft);
                Assert.Same(vm.LyricsPrimaryFg, k.Foreground);
            }
            // The glow shows under held notes only.
            Assert.All(glows, g => Assert.Equal(((WordTiming)g.DataContext!).IsEmphasis, g.IsVisible));
            Assert.Contains(glows, g => g.IsVisible);
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>A line's direction set after its cells were built reaches them (it was bound).</summary>
    [AvaloniaFact]
    public void AFollowedWord_TakesALaterDirectionChange()
    {
        var word = LyricsWordLayerGarbageTests.PlainWord();
        var cell = new KaraokeWordText { Word = word };
        var window = new Window { Content = cell };
        window.Show();
        try
        {
            Frame();
            Assert.False(cell.RightToLeft);
            word.IsRightToLeft = true;
            Assert.True(cell.RightToLeft);
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>The held-note glow follows the hold's bell (EmphasisGlow), as the template's
    /// binding computed it.</summary>
    [AvaloniaFact]
    public void AHeldNoteGlow_TakesTheHoldsBell()
    {
        var word = LyricsWordLayerGarbageTests.HeldWord();
        var glow = new KaraokeWordText { IsHeldNoteGlow = true, BaseOpacity = 0, Word = word };
        var plain = new KaraokeWordText { IsHeldNoteGlow = true, BaseOpacity = 0, Word = LyricsWordLayerGarbageTests.PlainWord() };
        var window = new Window { Content = new StackPanel { Children = { glow, plain } } };
        window.Show();
        try
        {
            Frame();
            Assert.True(glow.IsVisible);
            Assert.False(plain.IsVisible);
            Assert.Equal(0.0, glow.Opacity);
            foreach (var ms in new[] { 0.0, 150, 600, 1100, 1500 })
            {
                word.EmphasisMs = ms;
                Assert.Equal(EmphasisGlow.Opacity(ms, word.HeldDurationMs, word.IsLastInLine, word.EmphasisCharCount), glow.Opacity, 12);
            }
            word.EmphasisMs = double.NaN;
            Assert.Equal(0.0, glow.Opacity);
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>A cell is kept only once its presenter lets go of it: one standing in a view that is
    /// merely taken off the screen is never handed out twice.</summary>
    [AvaloniaFact]
    public void TheCellPool_KeepsOnlyCellsTheirLayerLetGo()
    {
        var template = (RecycledCellTemplate)CellTemplate("page");
        var word = LyricsWordLayerGarbageTests.PlainWord();
        var presenter = new ContentPresenter { ContentTemplate = template, Content = word };
        var window = new Window { Content = presenter };
        window.Show();
        try
        {
            Frame();
            var cell = presenter.Child!;
            Assert.Equal(1, template.Built);
            window.Content = null;   // the view goes away, the cell still in it
            Frame();
            Assert.Equal(0, template.Pooled);
            presenter.Content = null;   // the layer lets go of it
            Assert.Equal(1, template.Pooled);
            Assert.Same(cell, template.Build(LyricsWordLayerGarbageTests.HeldWord()));
            Assert.Equal(1, template.Reused);
            Assert.Equal(1, template.Built);
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>Real Skia only (NOCTIS_TEST_SKIA=1): a page whose cells have been through the pool
    /// many times draws the sung line and its neighbours pixel for pixel as a page that builds
    /// every cell new.</summary>
    [AvaloniaFact]
    public async Task RecycledCells_DrawExactlyAsNewOnes()
    {
        if (!HeadlessTestApp.RealRendering) return;
        var fresh = Page(pool: false);
        var recycled = Page(pool: true);
        try
        {
            // The recycled page sings through 30 lines first: its cells move from line to line.
            var lines = recycled.Vm.LyricLines;
            for (var i = 3; i < 33; i++)
            {
                LongLyricsWindowTests.PlayAt(recycled.Vm, lines[i].Timestamp!.Value + TimeSpan.FromMilliseconds(300));
                for (var f = 0; f < 4; f++) Frame();
            }
            Assert.True(recycled.Template.Reused > 50, $"reused {recycled.Template.Reused}");
            Assert.Equal(0, fresh.Template.Reused);
            foreach (var line in new[] { 36, 41 })
            {
                var at = lines[line].Words![2].Start + TimeSpan.FromMilliseconds(150);
                var end = Environment.TickCount64 + 1600;
                while (Environment.TickCount64 < end)
                {
                    LongLyricsWindowTests.PlayAt(fresh.Vm, at);
                    LongLyricsWindowTests.PlayAt(recycled.Vm, at);
                    Frame();
                    await Task.Delay(16);
                }
                Frame();
                Frame();
                Assert.Equal(0, Diff(fresh.Window, recycled.Window));
            }
        }
        finally
        {
            fresh.Window.Close();
            recycled.Window.Close();
        }
    }

    private sealed record PageUnderTest(LyricsViewModel Vm, Window Window, RecycledCellTemplate Template);

    private static PageUnderTest Page(bool pool)
    {
        var (lines, _) = TtmlParser.Parse(LyricsWordLayerGarbageTests.SongTtml(80));
        var vm = LongLyricsKit.MakeViewModel();
        var view = new LyricsView { DataContext = vm };
        var template = (RecycledCellTemplate)view.Resources["WordCellTemplate"]!;
        if (!pool) template.Capacity = 0;
        var window = new Window { Width = 1100, Height = 800, Content = view };
        window.Show();
        vm.LyricLines.ReplaceAll(lines!);
        typeof(LyricsViewModel).GetField("_hasSyncedLyrics", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, true);
        for (var i = 0; i < 6; i++) Frame();
        ((DispatcherTimer)typeof(LyricsViewModel).GetField("_lyricsSyncTimer", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(vm)!).Stop();
        return new PageUnderTest(vm, window, template);
    }

    /// <summary>The largest channel difference between the two windows' frames.</summary>
    private static int Diff(Window a, Window b)
    {
        using var x = Decode(a);
        using var y = Decode(b);
        var worst = 0;
        for (var j = 0; j < x.Height; j++)
            for (var i = 0; i < x.Width; i++)
            {
                SkiaSharp.SKColor p = x.GetPixel(i, j), q = y.GetPixel(i, j);
                worst = Math.Max(worst, Math.Max(Math.Abs(p.Red - q.Red), Math.Max(Math.Abs(p.Green - q.Green), Math.Abs(p.Blue - q.Blue))));
            }
        return worst;
    }

    private static SkiaSharp.SKBitmap Decode(Window window)
    {
        using var bmp = window.CaptureRenderedFrame()!;
        using var ms = new MemoryStream();
        bmp.Save(ms);
        ms.Position = 0;
        return SkiaSharp.SKBitmap.Decode(ms);
    }

    /// <summary>Long word-timed lyrics (word layers only near the sung line): at each line change
    /// the line entering the window takes the cells the line leaving it let go; once the window has
    /// moved a few lines cells are built new only when a longer line enters than the one that
    /// left. Measured 12-14 (LyricsWordLayerGarbageTests probe):
    /// a built layer held ~96 KB a word before, all of it garbage once its line rested (past gen0
    /// and gen1 by then in the app); ~42 KB after, of which ~39 KB is garbage (composition visuals,
    /// styles and text layouts made again at each attach), the cells themselves kept.</summary>
    [AvaloniaFact]
    public void LineChanges_ReuseTheWordCells()
    {
        var page = Page(pool: true);
        try
        {
            var lines = page.Vm.LyricLines;
            void Sing(int line)
            {
                LongLyricsWindowTests.PlayAt(page.Vm, lines[line].Timestamp!.Value + TimeSpan.FromMilliseconds(300));
                for (var f = 0; f < 3; f++) Frame();
            }
            for (var i = 2; i < 6; i++) Sing(i);
            var built = page.Template.Built;
            var reused = page.Template.Reused;
            for (var i = 6; i < 30; i++) Sing(i);
            // 24 lines of 4-10 words entered the window: their cells came from the pool, but for a
            // few when a longer line entered than the one that left (one line's worth at most).
            var newCells = page.Template.Built - built;
            var reusedCells = page.Template.Reused - reused;
            Assert.True(reusedCells > 96, $"reused {reusedCells}, built {newCells}");
            Assert.True(newCells <= 12, $"reused {reusedCells}, built {newCells}");
            Assert.InRange(page.Template.Pooled, 0, page.Template.Capacity);
        }
        finally
        {
            page.Window.Close();
        }
    }

    /// <summary>The word clock's per-frame call (UpdateActiveLine with everything bound to the
    /// rows): the cells no longer take Progress, Lift and the held-note clock through bindings.
    /// Measured 12-14: 6.6 KB a frame before, 3.0 after (60 fps, a word-timed song); no binding
    /// warning either way.</summary>
    [AvaloniaFact]
    public async Task TheWordClock_AllocatesLessPerFrame()
    {
        var run = await LyricsWordLayerGarbageTests.PlayWordTimed(16);
        Assert.True(run.LineChanges >= 4, run.ToString());
        Assert.Equal(0, run.BindingWarnings);
        Assert.True(run.VmBytesPerFrame < 4.8 * 1024, run.ToString());
    }
}
