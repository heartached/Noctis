using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Track = Noctis.Models.Track;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// The pop-ups' segmented switches in the artist page's look (owner 12-18): one rounded track,
/// the picked option a solid pill in the text colour that slides to the next pick. Helpers for
/// the pop-up tests (Lyrics Background, Music Video, Playlist from a Genre or Artist).
/// </summary>
internal static class SegmentedPill
{
    public static void Pump(int ms)
    {
        var sw = Stopwatch.StartNew();
        do
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Thread.Sleep(5);
        } while (sw.ElapsedMilliseconds < ms);
        Dispatcher.UIThread.RunJobs();
    }

    public static bool PumpUntil(Func<bool> condition, int budgetMs = 3000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < budgetMs)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            if (condition()) return true;
            Thread.Sleep(5);
        }
        Dispatcher.UIThread.RunJobs();
        return condition();
    }

    /// <summary>A left click in the middle of <paramref name="control"/>, as a pointer would.</summary>
    public static void Click(Window window, Control control)
    {
        var at = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        window.MouseMove(at);
        window.MouseDown(at, MouseButton.Left);
        window.MouseUp(at, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    public static SlidingPillStrip StripOf(Control segment) =>
        segment.GetVisualParent() as SlidingPillStrip ?? throw new InvalidOperationException($"{segment.Name} is not in a SlidingPillStrip");

    /// <summary>The shared look: a <c>seg</c> segment in a strip in a <c>seg-track</c>, the pill painted.</summary>
    public static void AssertSharedLook(RadioButton segment)
    {
        Assert.Contains("seg", segment.Classes);
        var strip = StripOf(segment);
        Assert.Contains("seg-track", ((Control)strip.GetVisualParent()!).Classes);
        Assert.NotNull(strip.IndicatorBrush);
    }

    /// <summary>The pill is at rest under <paramref name="segment"/>.</summary>
    public static bool RestsOn(RadioButton segment)
    {
        var strip = StripOf(segment);
        var pill = strip.IndicatorRect;
        return ReferenceEquals(strip.PickedChild, segment) && strip.TargetRect == segment.Bounds
            && Math.Abs(pill.X - segment.Bounds.X) < 0.5 && Math.Abs(pill.Width - segment.Bounds.Width) < 0.5;
    }

    /// <summary>Picks <paramref name="to"/> with <paramref name="pick"/> and watches every frame:
    /// the pill passes between the two segments (a slide, not a jump) and comes to rest on it.</summary>
    public static void AssertSlides(RadioButton from, RadioButton to, Action pick)
    {
        var strip = StripOf(from);
        var a = from.Bounds.X;
        var b = to.Bounds.X;
        var between = new List<double>();
        pick();
        Assert.True(PumpUntil(() =>
        {
            var x = strip.IndicatorRect.X;
            if (x > Math.Min(a, b) + 0.5 && x < Math.Max(a, b) - 0.5) between.Add(x);
            return RestsOn(to);
        }), $"the pill stayed at {strip.IndicatorRect} (want {to.Bounds})");
        Assert.True(between.Count > 0, $"the pill jumped from {a} to {b} instead of sliding");
    }

    /// <summary>The pill is the theme's text colour (white on dark, ink on light), the picked
    /// label the page colour: the artist page's tab pill.</summary>
    public static void AssertThemeColours(Window window, RadioButton picked)
    {
        var strip = StripOf(picked);
        Assert.True(window.TryFindResource("SystemControlForegroundBaseHighBrush", window.ActualThemeVariant, out var text));
        Assert.True(window.TryFindResource("SystemControlBackgroundAltHighBrush", window.ActualThemeVariant, out var page));
        Assert.Equal(((ISolidColorBrush)text!).Color, ((ISolidColorBrush)strip.IndicatorBrush!).Color);
        Assert.True(PumpUntil(() => picked.Foreground is ISolidColorBrush f && f.Color == ((ISolidColorBrush)page!).Color),
            $"the picked label is {picked.Foreground}");
    }
}

/// <summary>Edit Info's Plain | Synced | Timing and Artwork | Animated (owner 12-18). Each sits
/// on every page it switches, so the strip of the incoming page carries the pill on from the
/// leaving page's (SlidingPillStrip.HandoffGroup).</summary>
public class SegmentedPillPopups1218Tests
{
    private static void EnsureAppStyles()
    {
        var app = Application.Current!;
        if (app.Resources.TryGetResource("HeartFillIcon", null, out _)) return;
        app.Resources["InterSemiBold"] = FontFamily.Default;
        app.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
        app.Styles.Add(new StyleInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Styles.axaml") });
    }

    private sealed class NullTags : IMetadataService
    {
        public Track? ReadTrackMetadata(string filePath) => null;
        public Track? ReadTrackMetadata(string filePath, out byte[]? embeddedArt) { embeddedArt = null; return null; }
        public byte[]? ExtractAlbumArt(string filePath) => null;
        public bool WriteTrackMetadata(Track track) => false;
        public bool WriteTrackMetadata(Track track, string targetFilePath, string? titleOverride = null) => false;
        public bool WriteAlbumArt(string filePath, byte[]? imageData) => false;
        public bool WriteRating(string filePath, int rating, bool isDisliked) => false;
        bool IMetadataService.WriteAdvancedFields(string filePath, AdvancedTagIO.AdvancedFields fields,
            AdvancedTagIO.AdvancedFields original) => false;
        public AudioFileInfo? ReadFileInfo(string filePath) => null;
    }

    private static (MetadataViewModel vm, MetadataWindow win) Open(ThemeVariant theme)
    {
        var track = new Track
        {
            Id = Guid.NewGuid(), Title = "Boyfriend", Artist = "A", Album = "X", AlbumId = Guid.NewGuid(),
            FilePath = Path.Combine(Path.GetTempPath(), "NoctisTests", "seg-pill.flac"),
            SyncedLyrics = "[00:01.00]One\n[00:05.00]Two\n", Lyrics = "One\nTwo",
        };
        var lib = new FakeLibraryService();
        lib.TrackList.Add(track);
        var vm = new MetadataViewModel(track, new NullTags(), lib, new TestPersistenceService(),
            new FakeAnimatedCoverService(), albumScoped: false, albumTracks: null);
        var win = new MetadataWindow(vm) { RequestedThemeVariant = theme, Width = 1000, Height = 760 };
        win.Show();
        var load = vm.InitializeAsync();
        Assert.True(SegmentedPill.PumpUntil(() => load.IsCompleted));
        return (vm, win);
    }

    /// <summary>The shown segment whose screen-reader name is <paramref name="nameKey"/>.</summary>
    private static RadioButton Segment(Window win, string nameKey) =>
        win.GetVisualDescendants().OfType<RadioButton>()
            .Single(r => r.IsEffectivelyVisible && r.Bounds.Width > 0 && AutomationProperties.GetName(r) == Loc.T(nameKey));

    private static double WindowX(Window win, SlidingPillStrip strip) =>
        strip.TranslatePoint(new Point(strip.IndicatorRect.X, 0), win)!.Value.X;

    /// <summary>Picks <paramref name="toKey"/> by a click on the page that shows
    /// <paramref name="fromKey"/>: the page changes, and the next page's pill slides over from
    /// where the last one's was (in the window, every frame) to rest on the pick.</summary>
    private static void ClickAcrossPages(Window win, string fromKey, string toKey, Func<bool> picked)
    {
        var from = Segment(win, fromKey);
        Assert.True(SegmentedPill.PumpUntil(() => SegmentedPill.RestsOn(from)), "the pill is not on the page's pick");
        var a = from.TranslatePoint(default, win)!.Value.X;
        var toOld = SegmentedPill.StripOf(from).Children.OfType<RadioButton>().Single(r => AutomationProperties.GetName(r) == Loc.T(toKey));
        var b = toOld.TranslatePoint(default, win)!.Value.X;
        SegmentedPill.Click(win, toOld);
        Assert.True(picked(), "the click did not change the page");
        var between = new List<double>();
        Assert.True(SegmentedPill.PumpUntil(() =>
        {
            var to = win.GetVisualDescendants().OfType<RadioButton>()
                .FirstOrDefault(r => r.IsEffectivelyVisible && r.Bounds.Width > 0 && AutomationProperties.GetName(r) == Loc.T(toKey));
            if (to is null) return false;
            var x = WindowX(win, SegmentedPill.StripOf(to));
            if (x > Math.Min(a, b) + 0.5 && x < Math.Max(a, b) - 0.5) between.Add(x);
            return to.IsChecked == true && SegmentedPill.RestsOn(to);
        }), "the pill did not come to rest on the pick");
        Assert.True(between.Count > 0, $"the pill jumped from {a} to {b} instead of sliding");
    }

    [AvaloniaFact]
    public void EditInfo_LyricsAndArtworkSwitches_SlideThePillToTheClickedPage()
    {
        EnsureAppStyles();
        Loc.Instance.SetCulture("en");
        var (vm, win) = Open(ThemeVariant.Dark);
        try
        {
            vm.IsPlainLyricsPage = true;
            SegmentedPill.Pump(300);
            var plain = Segment(win, "Metadata.PlainLyrics");
            SegmentedPill.AssertSharedLook(plain);
            Assert.True(plain.IsChecked);
            // In place on first show, not slid in from the corner.
            Assert.True(SegmentedPill.RestsOn(plain));
            SegmentedPill.AssertThemeColours(win, plain);

            ClickAcrossPages(win, "Metadata.PlainLyrics", "Metadata.SyncedLyrics", () => vm.IsSyncedLyricsPage);
            ClickAcrossPages(win, "Metadata.SyncedLyrics", "Metadata.TimestampLyrics", () => vm.IsTimestampLyricsPage);
            // From code: the page and its pill follow.
            vm.IsPlainLyricsPage = true;
            Assert.True(SegmentedPill.PumpUntil(() => Segment(win, "Metadata.PlainLyrics") is { IsChecked: true } p && SegmentedPill.RestsOn(p)));

            vm.IsStillArtworkPage = true;
            SegmentedPill.Pump(300);
            var still = Segment(win, "Metadata.Artwork");
            SegmentedPill.AssertSharedLook(still);
            Assert.True(SegmentedPill.RestsOn(still));
            ClickAcrossPages(win, "Metadata.Artwork", "Metadata.AnimatedArtwork", () => vm.IsAnimatedArtworkPage);
        }
        finally { win.Close(); SegmentedPill.PumpUntil(() => !win.IsVisible); }
    }

    /// <summary>Light theme: the pill is the ink colour and the picked label the page colour, as
    /// on the artist page.</summary>
    [AvaloniaFact]
    public void EditInfo_LightTheme_ThePillIsTheTextColour()
    {
        EnsureAppStyles();
        Loc.Instance.SetCulture("en");
        var (vm, win) = Open(ThemeVariant.Light);
        try
        {
            vm.IsPlainLyricsPage = true;
            SegmentedPill.Pump(300);
            var plain = Segment(win, "Metadata.PlainLyrics");
            SegmentedPill.AssertThemeColours(win, plain);
            var pill = ((ISolidColorBrush)SegmentedPill.StripOf(plain).IndicatorBrush!).Color;
            Assert.True(pill.R + pill.G + pill.B < 3 * 128, $"the light theme's pill is {pill}, not ink");
        }
        finally { win.Close(); SegmentedPill.PumpUntil(() => !win.IsVisible); }
    }
    // Seen live 12-18: after a click the picked label stayed white on the white pill until the
    // pointer moved, because its colour glide started under the pointer and never ended.
    [Fact]
    public void TheSegmentsLabelColour_IsSetAtOnce_NoGlide()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Noctis.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var axaml = File.ReadAllText(Path.Combine(dir!.FullName, "src", "Noctis", "Views", "SegmentedPillStyles.axaml"));
        Assert.DoesNotContain("BrushTransition Property=\"Foreground\"", axaml);
    }
    // Owner 12-18: "when i hover over it on the selected one, you cant see the text anymore". The
    // theme's RadioButton sets a hover colour on PART_ContentPresenter, which beat the template's
    // own binding: the picked label went back to the unpicked colour, white on the white pill.
    [AvaloniaTheory]
    [InlineData("SegmentedPillStyles", "seg")]
    [InlineData("LyricsBackgroundColorDialog", "lc-seg")]
    [InlineData("LyricsStudioPanel", "studio-seg")]
    [InlineData("SongsViewOptionsDialog", "vo-seg")]
    [InlineData("StatisticsView", "stats-seg")]
    [InlineData("WrapDialog", "wr-seg")]
    [InlineData("CreateSmartPlaylistDialog", "sp-seg")]
    [InlineData("LyricsStudioPickerDialog", "lsp-seg")]
    public void EverySegmentedSwitch_KeepsItsLabelColourUnderThePointer(string view, string segClass)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Noctis.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var axaml = File.ReadAllText(Path.Combine(dir!.FullName, "src", "Noctis", "Views", view + ".axaml"));
        Assert.Contains($"RadioButton.{segClass}:pointerover /template/ ContentPresenter#PART_ContentPresenter, RadioButton.{segClass}:pressed /template/ ContentPresenter#PART_ContentPresenter", axaml);
    }

    [AvaloniaFact]
    public void ThePickedSegment_UnderThePointer_ShowsItsOwnLabelColour()
    {
        var picked = new RadioButton { Content = "Artwork", IsChecked = true };
        picked.Classes.Add("seg");
        var other = new RadioButton { Content = "Animated" };
        other.Classes.Add("seg");
        var strip = new SlidingPillStrip { Spacing = 2 };
        strip.Children.Add(picked);
        strip.Children.Add(other);
        var track = new Border { Child = strip, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top };
        track.Classes.Add("seg-track");
        var window = new Window { Width = 400, Height = 200, Content = track };
        window.Styles.Add(new StyleInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis/Views/SegmentedPillStyles.axaml") });
        window.Show();
        try
        {
            SegmentedPill.Pump(60);
            var label = picked.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ContentPresenter>().Single(c => c.Name == "PART_ContentPresenter");
            var own = Assert.IsAssignableFrom<ISolidColorBrush>(picked.Foreground).Color;
            var unpicked = Assert.IsAssignableFrom<ISolidColorBrush>(other.Foreground).Color;
            Assert.NotEqual(unpicked, own);

            var at = picked.TranslatePoint(new Point(picked.Bounds.Width / 2, picked.Bounds.Height / 2), window)!.Value;
            window.MouseMove(at);
            SegmentedPill.Pump(120);
            Assert.True(picked.IsPointerOver);
            Assert.Equal(own, Assert.IsAssignableFrom<ISolidColorBrush>(label.Foreground).Color);

            window.MouseDown(at, MouseButton.Left);
            SegmentedPill.Pump(60);
            Assert.Equal(own, Assert.IsAssignableFrom<ISolidColorBrush>(label.Foreground).Color);
            window.MouseUp(at, MouseButton.Left);
        }
        finally { window.Close(); }
    }
}
