using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Settings layout B (owner 12-19), the Lyrics tab: six sub-tabs (Look, Behaviour, Background,
/// Online lyrics, Saving lyrics, Music videos) holding the rows in the layout's order, Now Playing
/// Artwork and Disc Scratching moved in from Player, the two music video cards made one, and the
/// lyrics page's "Lyrics background settings" landing on the Background sub-tab.
/// </summary>
public class SettingsLyricsSubTabs1219Tests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", "lyricssub-" + Guid.NewGuid().ToString("N"));
    private Window? _window;

    public void Dispose()
    {
        _window?.Close();
        try { Directory.Delete(_root, true); } catch { }
    }

    private async Task<(SettingsView View, SettingsViewModel Vm)> OpenAsync(double width = 1100, double height = 800,
        string? tab = SettingsViewModel.TabLyrics, Action<SettingsViewModel>? setup = null, double scaling = 1)
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var vm = new SettingsViewModel(new PersistenceService(_root), new FakeLibraryService(), new NoPlays());
        await vm.LoadAsync();
        setup?.Invoke(vm);
        if (tab is not null) vm.SelectedSettingsTab = tab;
        var view = new SettingsView { DataContext = vm };
        _window = new Window { Width = width, Height = height, Content = view };
        if (Math.Abs(scaling - 1) > 1e-9) _window.SetRenderScaling(scaling);
        _window.Show();
        Pump(30);
        return (view, vm);
    }

    private static void Pump(int ms)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Thread.Sleep(5);
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static SettingsSubTabPage Page(SettingsView view, string key) =>
        view.SubTabPagesForTests(SettingsViewModel.TabLyrics).Single(p => p.SubTab == key);

    /// <summary>The page's row titles (15 px semibold) and small headings, in page order.</summary>
    private static string[] Outline(SettingsSubTabPage page) => page.GetLogicalDescendants().OfType<TextBlock>()
        .Where(t => t.Classes.Contains("card-heading") || t.FontSize is 15 && t.FontWeight == Avalonia.Media.FontWeight.SemiBold)
        .Select(t => t.Classes.Contains("card-heading") ? "# " + t.Text : t.Text!).ToArray();

    private static string[] T(params string[] keys) => keys.Select(k => k.StartsWith("# ") ? "# " + Loc.T(k[2..]) : Loc.T(k)).ToArray();

    private static T1 Named<T1>(Control root, string key) where T1 : Control =>
        root.GetLogicalDescendants().OfType<T1>().Single(c => AutomationProperties.GetName(c) == Loc.T(key));

    // ── Order ──

    [AvaloniaFact]
    public async Task Lyrics_RowsSitInTheirSubTabs_InTheLayoutOrder()
    {
        var (view, vm) = await OpenAsync();
        Assert.True(vm.IsSubTabStripVisible);
        Assert.Equal(new[] { "look", "behaviour", "background", "sources", "saving", "videos" },
            view.SubTabPagesForTests(SettingsViewModel.TabLyrics).Select(p => p.SubTab));
        Assert.Equal(new[] { "Look", "Behaviour", "Background", "Sources", "Saving", "Videos" },
            view.SubTabStripForTests!.Children.OfType<RadioButton>().Select(s => ((TextBlock)s.Content!).Text));

        // Style presets (a content pack's) and Lyrics Renderer (a plugin's) stay with their neighbours.
        Assert.Equal(T("Settings.LyricsPresets.Title", "Settings.NowPlayingArtwork", "Settings.DiscScratching",
                "Settings.LyricsGlowAndLift", "Settings.LyricsRenderer", "Settings.LyricsMinLineOpacity",
                "Settings.JoinSplitWords", "Settings.ShowTranslations", "Settings.ShowRomanization",
                "Settings.ShowBackgroundVocals", "Settings.AudioVisualizer", "Settings.LyricsWaveformSeekBar"),
            Outline(Page(view, SettingsViewModel.SubLyricsLook)));
        // With room, the Minimum Line Opacity slider keeps its 200 px column (less its 16 px margin).
        Assert.Equal(184, view.FindControl<Control>("LyricsMinLineOpacitySlider")!.Bounds.Width, 1);
        Assert.Equal(T("Settings.LyricsAutoReturn", "Settings.LyricsPanelDocked", "Settings.LyricsCenterWhenNoLyrics",
                "Settings.LyricsPageHideLyrics", "# Settings.Sub.Lyrics.FullScreen", "Settings.FullscreenLyricsFocus",
                "Settings.LyricsFullScreenHideIsland", "Settings.FullScreenHidePointer"),
            Outline(Page(view, SettingsViewModel.SubLyricsBehaviour)));
        Assert.Equal(T("LyricsBg.Title", "Settings.LyricsBackgroundBehindSidebar", "Settings.LyricsPanelPlainBackground"),
            Outline(Page(view, SettingsViewModel.SubLyricsBackground)));
        Assert.Equal(T("Settings.LyricsSaveTarget", "Settings.LyricsLocation", "Settings.LyricsPreferredType",
                "# Settings.Sub.Lyrics.FindByItself", "Settings.LyricsAutoDownload", "Settings.LyricsUpgradePlain",
                "Settings.LyricsAutoFindNew", "Settings.LyricsAutoFindLibrary"),
            Outline(Page(view, SettingsViewModel.SubLyricsSaving)));
        Assert.Equal(T("LyricsStudio.ShowMusicVideos", "Settings.MusicVideoAutoFind", "Settings.MusicVideoQuality",
                "Settings.MusicVideoPauseInBackground", "Settings.MusicVideoOnlySaved", "Settings.MusicVideoBrowserSignIn",
                "Settings.MusicVideoBrowser", "Settings.MusicVideoCookiesProfile"),
            Outline(Page(view, SettingsViewModel.SubLyricsVideos)));

        // Online lyrics: the note line first, then the nine sources in their order.
        var sources = Page(view, SettingsViewModel.SubLyricsSources);
        var card = sources.Children.OfType<Border>().Single(b => b.Classes.Contains("setting-card"));
        var top = ((StackPanel)card.Child!).Children;
        Assert.Equal(T("Settings.UseOnlineLyricsWhen", "Settings.LyricsSourcesPickerHint"),
            top.Take(2).Select(c => Assert.IsType<TextBlock>(c)).Where(t => t.Classes.Contains("card-note")).Select(t => t.Text!).ToArray());
        Assert.Equal(T("Settings.LRCLIB", "Settings.NetEaseCloudMusic", "Settings.Musixmatch", "Settings.LrcRed", "Settings.Unison",
                "Settings.Kugou", "Settings.YouTubeMusicLyrics", "Settings.Genius", "Settings.LrcMux"),
            sources.GetLogicalDescendants().OfType<LottieToggle>().Select(AutomationProperties.GetName).ToArray());

        // The rows that show only in some states stay inside the row they belong to.
        var location = Page(view, SettingsViewModel.SubLyricsSaving).GetLogicalDescendants().OfType<TextBlock>()
            .Single(t => t.Text == Loc.T("Settings.LyricsLocation")).GetLogicalAncestors().OfType<Border>().First(b => b.Classes.Contains("setting-row"));
        foreach (var key in new[] { "Settings.LyricsSubfolderName", "Settings.LyricsFolder", "Settings.LyricsFolderMove" })
            Assert.Contains(location.GetLogicalDescendants().OfType<Control>(),
                c => c is TextBlock t && t.Text == Loc.T(key) || c is Button { Content: string s } && s == Loc.T(key));
        var videos = Page(view, SettingsViewModel.SubLyricsVideos);
        Assert.Contains(videos.GetLogicalDescendants().OfType<Button>(), b => AutomationProperties.GetName(b) == Loc.T("LyricsBackground.InstallYtDlp"));
        Assert.Contains(videos.GetLogicalDescendants().OfType<TextBlock>(), t => t.Name == "MusicVideoProblemNote");
        // One card: Show music videos and its three rows first, then the YouTube rows.
        Assert.Single(videos.Children.OfType<Border>(), b => b.Classes.Contains("setting-card"));
        Assert.Same(view.FindControl<Border>("MusicVideosCard"), videos.Children.OfType<Border>().Single());

        // The rows right under a small heading draw no hairline.
        foreach (var heading in view.LyricsTabPanel.GetLogicalDescendants().OfType<TextBlock>().Where(t => t.Classes.Contains("card-heading")))
        {
            var siblings = ((Panel)heading.Parent!).Children;
            var next = Assert.IsType<Border>(siblings[siblings.IndexOf(heading) + 1]);
            Assert.Contains("first", next.Classes);
        }
    }

    // ── Moved in from Player ──

    /// <summary>Now Playing Artwork and Disc Scratching had no gate in Player (not the Mini Player
    /// card's MiniPlayerEnabled, not the Albums view card's AlbumCarouselEnabled, not the artwork
    /// style): they show with both features off and with any style, and still drive their settings.</summary>
    [AvaloniaFact]
    public async Task MovedInRows_ShowWithTheFeaturesOff_AndDriveTheirSettings()
    {
        var (view, vm) = await OpenAsync(setup: v => { v.MiniPlayerEnabled = false; v.AlbumCarouselEnabled = false; });
        var look = Page(view, SettingsViewModel.SubLyricsLook);
        Assert.True(look.IsVisible);

        var scratch = Named<LottieToggle>(look, "Settings.DiscScratching");
        var vinyl = Named<RadioButton>(look, "Settings.Vinyl");
        Assert.True(scratch.IsEffectivelyVisible);
        Assert.True(vinyl.IsEffectivelyVisible);

        var before = vm.DiscScratching;
        scratch.IsChecked = !before;
        Assert.Equal(!before, vm.DiscScratching);

        vinyl.IsChecked = true;
        Assert.Equal(nameof(ArtworkMedium.Vinyl), vm.NowPlayingArtworkStyle);
        Assert.True(vm.IsArtworkStyleVinyl);
        Named<RadioButton>(look, "Settings.Cover").IsChecked = true;
        Pump(20);
        Assert.Equal(nameof(ArtworkMedium.Cover), vm.NowPlayingArtworkStyle);
        Assert.True(scratch.IsEffectivelyVisible); // the Cover style hides nothing

        vm.MiniPlayerEnabled = true;
        vm.AlbumCarouselEnabled = true;
        Pump(20);
        Assert.True(scratch.IsEffectivelyVisible);
    }

    // ── Search ──

    [AvaloniaTheory]
    [InlineData("join split words", SettingsViewModel.SubLyricsLook, "Settings.JoinSplitWords")]
    [InlineData("disc scratching", SettingsViewModel.SubLyricsLook, "Settings.DiscScratching")]
    [InlineData("hide the player island", SettingsViewModel.SubLyricsBehaviour, "Settings.LyricsFullScreenHideIsland")]
    [InlineData("plain lyrics panel", SettingsViewModel.SubLyricsBackground, "Settings.LyricsPanelPlainBackground")]
    [InlineData("musixmatch", SettingsViewModel.SubLyricsSources, "Settings.Musixmatch")]
    [InlineData("upgrade plain lyrics", SettingsViewModel.SubLyricsSaving, "Settings.LyricsUpgradePlain")]
    [InlineData("rounded corners", SettingsViewModel.SubLyricsVideos, "LyricsStudio.RoundedCorners")]
    public async Task Search_FindsTheRowInItsSubTab_AndEnterLandsOnIt(string query, string subTab, string rowKey)
    {
        var (view, vm) = await OpenAsync(setup: v => v.MusicVideosEnabled = true);
        // Start on another sub-tab than the hit's.
        vm.SelectSubTab(SettingsViewModel.TabLyrics, subTab == SettingsViewModel.SubLyricsLook ? SettingsViewModel.SubLyricsVideos : SettingsViewModel.SubLyricsLook);
        Pump(300);

        view.SettingsSearchBox.Text = query;
        Pump(30);
        Assert.Equal(SettingsViewModel.TabLyrics, vm.SelectedSettingsTab);
        Assert.True(vm.Sections.Single(s => s.Key == SettingsViewModel.TabLyrics).MatchCount >= 1);
        Assert.True(Named<Control>(Page(view, subTab), rowKey).IsEffectivelyVisible);

        view.SettingsSearchBox.Focus();
        _window!.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Pump(30);
        Assert.Equal(subTab, vm.SelectedSubTab(SettingsViewModel.TabLyrics));

        view.SettingsSearchBox.Text = "";
        Pump(300);
        Assert.Equal(subTab, vm.SelectedSubTabKey);
        Assert.True(Named<Control>(Page(view, subTab), rowKey).IsEffectivelyVisible);
    }

    // ── Folds ──

    [AvaloniaFact]
    public async Task FoldsUnderTheirSwitches_StillOpenAndClose()
    {
        var (view, vm) = await OpenAsync(setup: v =>
        {
            v.LyricsVisualizerEnabled = false;
            v.MusicVideosEnabled = false;
            v.MusicVideoUseBrowserCookies = false;
        });

        void Check(string subTab, string switchKey, string foldedRowKey, Func<bool> setting)
        {
            vm.SelectSubTab(SettingsViewModel.TabLyrics, subTab);
            Pump(300);
            var page = Page(view, subTab);
            var toggle = Named<LottieToggle>(page, switchKey);
            var fold = Named<Control>(page, foldedRowKey).GetLogicalAncestors().OfType<CollapsibleContent>().First();
            Assert.False(fold.IsOpen);
            toggle.IsChecked = true;
            Pump(20);
            Assert.True(setting());
            Assert.True(fold.IsOpen);
            toggle.IsChecked = false;
            Pump(20);
            Assert.False(setting());
            Assert.False(fold.IsOpen);
        }

        Check(SettingsViewModel.SubLyricsLook, "Settings.AudioVisualizer", "Settings.FullSpectrum", () => vm.LyricsVisualizerEnabled);
        Check(SettingsViewModel.SubLyricsVideos, "LyricsStudio.ShowMusicVideos", "LyricsStudio.RoundedCorners", () => vm.MusicVideosEnabled);
        Check(SettingsViewModel.SubLyricsVideos, "Settings.MusicVideoBrowserSignIn", "Settings.MusicVideoBrowser", () => vm.MusicVideoUseBrowserCookies);
    }

    // ── The lyrics page's link ──

    [AvaloniaFact]
    public async Task LyricsBackgroundLink_LandsOnTheBackgroundSubTab_WithTheCardAtTheTop()
    {
        var (view, vm) = await OpenAsync(height: 500);
        // Somewhere else first: another tab, and on Lyrics a long sub-tab scrolled down.
        vm.SelectSubTab(SettingsViewModel.TabLyrics, SettingsViewModel.SubLyricsLook);
        Pump(300);
        view.SettingsScrollViewer.Offset = new Vector(0, 300);
        Pump(20);
        Assert.True(view.SettingsScrollViewer.Offset.Y > 0, "the page did not scroll: the test proves nothing");
        vm.SelectedSettingsTab = SettingsViewModel.TabAppearance;
        Pump(300);

        vm.RequestLyricsBackgroundSection();
        Pump(400);

        Assert.Equal(SettingsViewModel.TabLyrics, vm.SelectedSettingsTab);
        Assert.Equal(SettingsViewModel.SubLyricsBackground, vm.SelectedSubTabKey);
        var card = view.FindControl<Border>("LyricsBackgroundCard")!;
        Assert.True(card.IsEffectivelyVisible);
        var at = card.TranslatePoint(default, view.SettingsScrollViewer)!.Value;
        Assert.InRange(at.Y, 0, 40); // at the top of the page, not scrolled past or below
        Assert.True(Named<Button>(card, "LyricsBg.Title").IsEffectivelyVisible);

        // Again while already on the Lyrics tab, from another sub-tab.
        vm.SelectSubTab(SettingsViewModel.TabLyrics, SettingsViewModel.SubLyricsSaving);
        Pump(300);
        vm.RequestLyricsBackgroundSection();
        Pump(400);
        Assert.Equal(SettingsViewModel.SubLyricsBackground, vm.SelectedSubTabKey);
        Assert.InRange(card.TranslatePoint(default, view.SettingsScrollViewer)!.Value.Y, 0, 40);
    }

    // ── Layout: the smallest window, 100% and 125% ──

    [AvaloniaTheory]
    [InlineData(732, 1.0)]
    [InlineData(732, 1.25)]
    public async Task EverySubTab_NarrowPane_NothingSticksOutOfItsCard(double width, double scaling)
    {
        // Real text measuring only (NOCTIS_TEST_SKIA=1): the headless stub font measures far wider
        // than Inter (it made the Lyrics location drop-down 424 px, past its card, where the real
        // one fits), so under the stub this would only report the stub.
        if (!HeadlessTestApp.RealRendering) return;
        var (view, vm) = await OpenAsync(width: width, height: 900, scaling: scaling, setup: v =>
        {
            v.LyricsVisualizerEnabled = true;
            v.MusicVideosEnabled = true;
            v.MusicVideoUseBrowserCookies = true;
        });
        var offenders = new List<string>();
        foreach (var page in view.SubTabPagesForTests(SettingsViewModel.TabLyrics))
        {
            vm.SelectSubTab(SettingsViewModel.TabLyrics, page.SubTab!);
            Pump(300);
            Assert.True(page.IsEffectivelyVisible);
            foreach (var card in page.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("setting-card") && b.IsEffectivelyVisible))
            {
                var cardRect = new Rect(card.Bounds.Size);
                foreach (var c in card.GetVisualDescendants().OfType<Control>().Where(c => c.IsEffectivelyVisible && c.Bounds.Width > 0 && !c.GetVisualAncestors().OfType<Viewbox>().Any()))
                {
                    if (c.TranslatePoint(default, card) is not { } origin) continue;
                    var r = new Rect(origin, c.Bounds.Size);
                    if (r.Right > cardRect.Right + 0.5 || r.X < -0.5)
                        offenders.Add($"{page.SubTab}: {c.GetType().Name} '{c.Name}' {(c as TextBlock)?.Text} x={r.X:0.#} right={r.Right:0.#} card={cardRect.Right:0.#}");
                    if (c is TextBlock { Text.Length: > 10 } t && t.Bounds.Width < 60)
                        offenders.Add($"{page.SubTab}: squeezed TextBlock '{t.Text}' w={t.Bounds.Width:0.#}");
                }
            }
        }
        Assert.True(offenders.Count == 0, string.Join("\n", offenders.Distinct().Take(40)));
    }

    [Fact]
    public void TheSmallHeadings_ExistInAllThirteenLanguages()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Noctis.sln"))) dir = dir.Parent;
        var loc = Path.Combine(dir!.FullName, "src", "Noctis.UI", "Localization");
        var files = Directory.GetFiles(loc, "Strings*.resx");
        Assert.Equal(13, files.Length);
        foreach (var file in files)
        {
            var values = System.Xml.Linq.XDocument.Load(file).Root!.Elements("data")
                .ToDictionary(d => (string)d.Attribute("name")!, d => ((string?)d.Element("value") ?? "").Trim());
            foreach (var key in new[] { "Settings.Sub.Lyrics.FullScreen", "Settings.Sub.Lyrics.FindByItself" })
                Assert.True(values.TryGetValue(key, out var v) && v.Length > 0, $"{Path.GetFileName(file)}: {key}");
        }
    }

    private sealed class NoPlays : IPlayHistoryService
    {
        public IReadOnlyList<PlayHistoryEvent> Events => Array.Empty<PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }
}
