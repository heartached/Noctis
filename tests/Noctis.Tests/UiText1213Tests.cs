using System.Globalization;
using System.Resources;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;
using Noctis.Controls;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>12-13 text batch: strings that were English in every language, the Settings search
/// behind a switched-off section, and Persian text that read left to right.</summary>
public class UiText1213Tests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
    private readonly ITestOutputHelper _out;

    public UiText1213Tests(ITestOutputHelper output) => _out = output;

    public void Dispose()
    {
        // Only a test that switched the language switches it back. After a plain [Fact] this runs
        // off the UI thread, and a switch there reached views other tests had left attached
        // ("the calling thread cannot access this object", Windows CI leg).
        if (Loc.Instance.Culture.TwoLetterISOLanguageName != "en") Loc.Instance.SetCulture("en");
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, true); } catch { }
    }

    private static readonly string LocalizationDir = Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "Noctis.UI", "Localization");

    private static IEnumerable<string> ResxFiles() => Directory.GetFiles(LocalizationDir, "Strings*.resx");

    private static string? ValueIn(string file, string key) => XDocument.Load(file).Root!.Elements("data")
        .FirstOrDefault(d => (string?)d.Attribute("name") == key)?.Element("value")?.Value;

    private sealed class NoOpPlayHistory : IPlayHistoryService
    {
        public IReadOnlyList<PlayHistoryEvent> Events => Array.Empty<PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }

    // ── 1. "Use a password of at least 8 characters." ──

    [AvaloniaFact]
    public async Task ShortPassword_OnCreateAndChange_IsInTheAppLanguage()
    {
        Assert.SkipUnless(AccountFeatures.Enabled, "account features are parked (AccountFeatures off)");
        var vm = new SettingsViewModel(new PersistenceService(_root), new FakeLibraryService(), new NoOpPlayHistory());
        await vm.LoadAsync();
        Loc.Instance.SetCulture("de");
        var german = Loc.T("Guests.PasswordTooShort");
        Assert.NotEqual(Loc.English("Guests.PasswordTooShort"), german);

        vm.NewServerUserName = "me@example.com";
        vm.NewServerUserPassword = "short";
        vm.CreatePrimaryAccountCommand.Execute(null);
        Assert.False(vm.HasPrimaryAccount);
        Assert.Equal(german, vm.ServerUserError);

        vm.NewServerUserPassword = "correct horse";
        vm.CreatePrimaryAccountCommand.Execute(null);
        Assert.True(vm.HasPrimaryAccount);

        vm.ChangePasswordValue = "short";
        vm.ChangePrimaryPasswordCommand.Execute(null);
        Assert.Equal(german, vm.ServerUserError);
    }

    // ── 2. An unused key left the 13 language files ──

    [Fact]
    public void FavoriteEverySongAlbum_IsGoneFromEveryLanguageFile()
    {
        Assert.Equal(13, ResxFiles().Count());
        foreach (var file in ResxFiles())
            Assert.Null(ValueIn(file, "AlbumDetail.FavoriteEverySongAlbum"));
    }

    // ── 5. The classic song and album menus' Lyrics Background Video rows ──

    [AvaloniaFact]
    public void ClassicMenus_LyricsBackgroundVideoRows_AreInTheAppLanguage()
    {
        Loc.Instance.SetCulture("de");
        var host = new Border();
        foreach (var key in new[] { "HeartFillIcon", "StarIcon", "TrashIcon" })
            host.Resources[key] = Geometry.Parse("M0 0L1 1");
        var track = new TrackContextMenuBuilder();
        track.Build("Remove", null, host);
        Assert.Equal(Loc.T("AlbumDetail.LyricsBackgroundVideo"), track.LyricsBackground.Header);
        Assert.Equal(Loc.T("Menu.ChooseSongVideo"), track.LyricsBackgroundChoose.Header);
        Assert.Equal(Loc.T("AlbumDetail.UseDefaultVideo"), track.LyricsBackgroundClear.Header);

        var album = new AlbumContextMenuBuilder();
        album.Build("Remove", host);
        Assert.Equal(Loc.T("AlbumDetail.LyricsBackgroundVideo"), album.LyricsBackground.Header);
        Assert.Equal(Loc.T("AlbumDetail.ChooseAlbumVideo"), album.LyricsBackgroundChoose.Header);
        Assert.Equal(Loc.T("AlbumDetail.UseDefaultVideo"), album.LyricsBackgroundClear.Header);
        Assert.NotEqual("Lyrics Background Video", album.LyricsBackground.Header);
    }

    // ── 6. Full spectrum's range ──

    [Fact]
    public void FullSpectrumHint_SaysTheRangeTheVisualizerDraws_InEveryLanguage()
    {
        // The lyrics page and the Visualizer read the wide range (SpectrumVisualizer: wideRange: true).
        var khz = (int)Math.Round(SpectrumMeter.WideMaxHz / 1000.0);
        Assert.Equal(22, khz);
        foreach (var file in ResxFiles())
        {
            var hint = ValueIn(file, "Settings.FullSpectrumHint")!;
            Assert.Contains("22", hint);
            Assert.DoesNotContain("20", hint);
        }
    }

    // ── 9 / 10. Settings search behind a switched-off section ──

    [AvaloniaFact]
    public void SearchIndex_ReadsAFoldMarkedSearchWhileFolded_ButNotOtherHiddenRows()
    {
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = "Song Transitions" });
        var folded = new StackPanel { IsVisible = false };
        folded.Classes.Add(SettingsSearchIndex.SearchWhileFoldedClass);
        folded.Children.Add(new TextBlock { Text = "AutoMix" });
        stack.Children.Add(folded);
        var gated = new StackPanel { IsVisible = false };   // e.g. a Windows-only row on macOS
        gated.Children.Add(new TextBlock { Text = "Exclusive" });
        stack.Children.Add(gated);
        var card = new Border { Child = stack };
        card.Classes.Add(SettingsSearchIndex.CardClass);
        var panel = new StackPanel();
        panel.Children.Add(card);
        var index = SettingsSearchIndex.Build(new[] { ("Audio", (Control)panel) });

        Assert.Same(card, Assert.Single(index.Query("automix")).Card);
        Assert.Empty(index.Query("exclusive"));
    }

    [AvaloniaFact]
    public async Task SettingsSearch_FindsSongTransitionsAndDiscordOptions_WhileTheirSwitchIsOff()
    {
        var vm = new SettingsViewModel(new PersistenceService(_root), new FakeLibraryService(), new NoOpPlayHistory());
        await vm.LoadAsync();
        Assert.False(vm.SongTransitionsEnabled);
        Assert.False(vm.DiscordRichPresenceEnabled);
        var view = new SettingsView { DataContext = vm };
        var window = new Window { Width = 920, Height = 720, Content = view };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var box = view.FindControl<TextBox>("SettingsSearchBox")!;

            foreach (var word in new[] { Loc.T("Settings.AutoMix"), Loc.T("Settings.Crossfade") })
            {
                box.Text = word;
                Assert.True(vm.Sections.Single(s => s.Key == SettingsViewModel.TabAudio).MatchCount >= 1, word);
                var card = view.SearchIndexForTests!.Query(word).First(e => e.Tab == SettingsViewModel.TabAudio).Card;
                Assert.Contains(card.GetLogicalDescendants().OfType<TextBlock>(), t => t.Text == Loc.T("Settings.SongTransitions"));
            }

            box.Text = Loc.T("Settings.DiscordShowWhenPaused");
            Assert.True(vm.Sections.Single(s => s.Key == SettingsViewModel.TabIntegrations).MatchCount >= 1);
            Assert.Equal(SettingsViewModel.TabIntegrations, vm.SelectedSettingsTab);
            var discord = Assert.Single(view.SearchIndexForTests!.Query(Loc.T("Settings.DiscordShowWhenPaused")));
            Assert.DoesNotContain(SettingsSearchIndex.HiddenClass, discord.Card.Classes);
            // Integrations design C (owner 12-17): the hit is the Discord tile; its switch is in the
            // pop-up the tile stands for.
            Assert.Equal("DiscordTile", discord.Card.Name);
            Assert.Contains(discord.Blocks, t => t.Text == Loc.T("Settings.DiscordRichPresence"));
        }
        finally { window.Close(); }
    }

    // ── 11. Persian: the sleep timer line and menu text ──

    [Fact]
    public void SleepTimerLine_IsOneText_NotTwoRuns()
    {
        // Made one Text when AutoTextDirection read only TextBlock.Text (the Persian "مکث پس از
        // 12:34" stayed a left-to-right paragraph); it reads Runs too now, either form works.
        var path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "Noctis", "Views", "PlaybackBarView.axaml");
        var xaml = File.ReadAllText(path);
        Assert.DoesNotContain("<Run Text=\"{loc:T PlaybackBar.Pausing}\"", xaml);
        Assert.Equal(2, xaml.Split("Path=\"[PlaybackBar.Pausing]\"").Length - 1);
    }

    [AvaloniaFact]
    public void APersianSleepTimerLine_InOneText_ReadsFromTheRight()
    {
        var t = new TextBlock { Text = "مکث پس از 12:34" };
        AutoTextDirection.SetIsEnabled(t, true);
        var window = new Window { Content = t };
        window.Show();
        try { Assert.Equal(FlowDirection.RightToLeft, t.FlowDirection); }
        finally { window.Close(); }

        // The same line as two Runs reads its Runs' text (12-13 part two: it had no Text to read
        // and stayed left to right).
        var runs = new TextBlock();
        runs.Inlines!.Add(new Avalonia.Controls.Documents.Run("مکث پس از"));
        runs.Inlines.Add(new Avalonia.Controls.Documents.Run(" 12:34"));
        AutoTextDirection.SetIsEnabled(runs, true);
        var w2 = new Window { Content = runs };
        w2.Show();
        try { Assert.Equal(FlowDirection.RightToLeft, runs.FlowDirection); }
        finally { w2.Close(); }
    }

    /// <summary>Reported: Persian menu items draw in Segoe UI. A menu header is an AccessText in
    /// the Fluent theme's family ("fonts:Inter#Inter, $Default", not the TextBlocks' Inter
    /// SemiBold); through the app's font manager (Inter + ScriptFonts) its Persian letters still
    /// resolve to the bundled Vazirmatn, its Latin ones to Inter. Not reproduced here.</summary>
    [AvaloniaFact]
    public void PersianMenuHeader_InTheThemesFamily_DrawsInVazirmatn()
    {
        var item = new MenuItem { Header = "مکث پس از" };
        var menu = new Menu();
        menu.Items.Add(item);
        var window = new Window { Content = menu };
        FontFamily headerFamily;
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var header = Assert.Single(item.GetVisualDescendantsOfType<Avalonia.Controls.Primitives.AccessText>());
            headerFamily = header.FontFamily;
            _out.WriteLine($"menu header family: {headerFamily}");
        }
        finally { window.Close(); }

        var fm = PersianLyricsFontTests.SkiaFontManager(ScriptFonts.Options());
        fm.AddFontCollection(new Avalonia.Fonts.Inter.InterFontCollection());
        PersianLyricsFontTests.WithFontManager(fm, () =>
        {
            using var layout = new TextLayout("مکث پس از Hello", new Typeface(headerFamily), 14, Brushes.White);
            var runs = layout.TextLines.SelectMany(l => l.TextRuns).OfType<ShapedTextRun>().ToList();
            Assert.NotEmpty(runs);
            foreach (var run in runs)
            {
                var text = run.Text.ToString();
                var face = run.ShapedBuffer.GlyphTypeface.FamilyName;
                _out.WriteLine($"'{text}' -> {face}");
                if (text.Any(c => c is >= '\u0600' and <= '\u06FF')) Assert.StartsWith("Vazirmatn", face);
                if (text.Any(char.IsAsciiLetter)) Assert.StartsWith("Inter", face);
            }
        });
    }
}

internal static class VisualExtensions1213
{
    public static IEnumerable<T> GetVisualDescendantsOfType<T>(this Visual v) =>
        Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(v).OfType<T>();
}
