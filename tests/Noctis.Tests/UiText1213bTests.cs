using System.Xml;
using System.Xml.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Presenters;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.Services.Server;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>12-13 text batch, part two: the account store's messages in the app language, the
/// Settings search behind every switched-off fold, Persian lines built from Runs.</summary>
public class UiText1213bTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
    private readonly ITestOutputHelper _out;

    public UiText1213bTests(ITestOutputHelper output) => _out = output;

    public void Dispose()
    {
        Loc.Instance.SetCulture("en");
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, true); } catch { }
    }

    private sealed class NoOpPlayHistory : IPlayHistoryService
    {
        public IReadOnlyList<PlayHistoryEvent> Events => Array.Empty<PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }

    // ── 1. The account store's own messages ──

    /// <summary>Every reason the store gives has its own text in the app language (a new reason
    /// without one would show the store's English message).</summary>
    [AvaloniaFact]
    public void EveryAccountProblem_HasATranslatedText_ForTheAccountAndTheGuestForm()
    {
        Loc.Instance.SetCulture("fa");
        foreach (var problem in Enum.GetValues<ServerUserProblem>())
            foreach (var guest in new[] { false, true })
            {
                var english = "the store's English message";
                var text = SettingsViewModel.AccountErrorText(new ServerUserException(problem, english), guest);
                Assert.NotEqual(english, text);
                Assert.DoesNotContain("{0}", text);
                Assert.Matches("[؀-ۿ]", text);
            }
        // Not the store's: shown as it came.
        Assert.Equal("disk full", SettingsViewModel.AccountErrorText(new IOException("disk full"), guest: false));
    }

    [AvaloniaFact]
    public async Task AccountAndGuestForms_ShowTheStoresReasons_InTheAppLanguage()
    {
        Assert.SkipUnless(AccountFeatures.Enabled, "account features are parked (AccountFeatures off)");
        var vm = new SettingsViewModel(new PersistenceService(_root), new FakeLibraryService(), new NoOpPlayHistory());
        await vm.LoadAsync();
        Loc.Instance.SetCulture("fa");

        string Create(string email, string password)
        {
            vm.ServerUserError = string.Empty;
            vm.NewServerUserName = email;
            vm.NewServerUserPassword = password;
            vm.CreatePrimaryAccountCommand.Execute(null);
            return vm.ServerUserError;
        }
        string AddGuest(string name, string password)
        {
            vm.GuestError = string.Empty;
            vm.NewGuestName = name;
            vm.NewGuestPassword = password;
            vm.AddGuestCommand.Execute(null);
            return vm.GuestError;
        }

        Assert.Equal(Loc.T("AccountSync.EmailNeeded"), Create("  ", "correct horse"));
        Assert.Equal(Loc.T("AccountSync.EmailTooLong", 64), Create(new string('a', 60) + "@b.com", "correct horse"));
        Assert.Equal(Loc.T("AccountSync.NameBadCharacters"), Create("me/you@example.com", "correct horse"));
        Assert.Equal(Loc.T("Guests.PasswordTooShort"), Create("me@example.com", "short"));
        Assert.False(vm.HasPrimaryAccount);

        Assert.Equal(Loc.T("Guests.NameTooLong", 64), AddGuest(new string('g', 65), "guest pass 1"));
        Assert.Equal(Loc.T("AccountSync.NameBadCharacters"), AddGuest("a:b", "guest pass 1"));
        Assert.Equal(string.Empty, AddGuest("friend@example.com", "guest pass 1"));
        Assert.Equal(Loc.T("AccountSync.EmailTaken"), Create("Friend@example.com", "correct horse"));

        Assert.Equal(string.Empty, Create("me@example.com", "correct horse"));
        Assert.True(vm.HasPrimaryAccount);
        vm.ChangePasswordValue = "short";
        vm.ChangePrimaryPasswordCommand.Execute(null);
        Assert.Equal(Loc.T("Guests.PasswordTooShort"), vm.ServerUserError);

        // Removed meanwhile (the command-line tool, another window): the card still lists it.
        new ServerUserStore(Path.Combine(_root, "server", "users.db")).Delete("me@example.com");
        vm.ServerUserError = string.Empty;
        vm.ChangePasswordValue = "another good one";
        vm.ChangePrimaryPasswordCommand.Execute(null);
        Assert.Equal(Loc.T("AccountSync.AccountGone"), vm.ServerUserError);

        foreach (var key in new[] { "AccountSync.EmailNeeded", "AccountSync.EmailTooLong", "AccountSync.NameBadCharacters",
                     "AccountSync.EmailTaken", "AccountSync.AccountGone", "Guests.NameTooLong", "Guests.PasswordTooShort" })
            Assert.NotEqual(Loc.English(key), Loc.T(key));
    }

    // ── 2. Settings search behind every fold a switch in the same card opens ──

    private static readonly string SettingsViewPath = Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "Noctis", "Views", "SettingsView.axaml");

    /// <summary>Folds opened by a switch in their own card that deliberately stay out of the search
    /// while shut (IsOpen path -> why). None today.</summary>
    private static readonly Dictionary<string, string> UnmarkedSwitchFolds = new();

    /// <summary>Marked folds whose IsOpen is not itself a switch of the card, but follows its switches.</summary>
    private static readonly Dictionary<string, string> MarkedDerivedFolds = new()
    {
        ["ShowAnimatedArtworkCacheOptions"] = "AnimatedArtworkAutoFetch || ArtistVideos, both switches of the Animated Artwork card",
        ["ShowsFanartKey"] = "the key box of a logo source, opened by the two source pickers of the Artist Logos card",
        ["ShowsTheAudioDbKey"] = "the key box of a logo source, opened by the two source pickers of the Artist Logos card",
        ["IsLyricsLocationSubfolder"] = "Subfolder name, opened by the Lyrics Location picker of the Saving Lyrics card",
        ["IsLyricsLocationCentral"] = "Lyrics folder, opened by the Lyrics Location picker of the Saving Lyrics card",
    };

    /// <summary>Marked folds opened by signing in, not by a switch: the card's Connect button shows
    /// while they are shut (IsVisible bound to the fold's path negated), so a search for one of
    /// their options finds the card with the way to open them (IsOpen path -> why).</summary>
    private static readonly Dictionary<string, string> MarkedConnectFolds = new()
    {
        ["IsLastFmConnected"] = "Last.fm options, opened by Connect in the same pop-up",
        ["IsListenBrainzConnected"] = "ListenBrainz options, opened by Connect in the same pop-up",
    };

    private static string? BoundPath(string? binding)
    {
        var m = System.Text.RegularExpressions.Regex.Match(binding ?? "", @"^\{(?:Binding|CompiledBinding)\s+!*([\w.]+)\s*\}$");
        return m.Success ? m.Groups[1].Value : null;
    }

    private static bool HasClass(XElement e, string cls) =>
        ((string?)e.Attribute("Classes") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(cls);

    [Fact]
    public void EveryFoldASwitchInItsCardOpens_StaysSearchableWhileShut()
    {
        var doc = XDocument.Load(SettingsViewPath, LoadOptions.SetLineInfo);
        var folds = doc.Descendants().Where(e => e.Name.LocalName == "CollapsibleContent").ToList();
        Assert.True(folds.Count > 50, $"only {folds.Count} folds: did the view move?");
        var switchFolds = new List<string>();
        var connectFolds = new List<string>();
        var missing = new List<string>();
        foreach (var fold in folds)
        {
            var path = BoundPath((string?)fold.Attribute("IsOpen"));
            var marked = HasClass(fold, SettingsSearchIndex.SearchWhileFoldedClass);
            var line = ((IXmlLineInfo)fold).LineNumber;
            // Integrations design C (owner 12-17): a tile's options sit in its pop-up page, which the
            // search reads as the tile's own (SettingsSearchIndex.SearchBody): the page is the card.
            var card = fold.Ancestors().FirstOrDefault(a => HasClass(a, SettingsSearchIndex.CardClass))
                       ?? fold.Ancestors().FirstOrDefault(a => HasClass(a, "int-popup-page"));
            var switchOfCard = path != null && card != null && card.Descendants()
                .Any(d => BoundPath((string?)d.Attribute("IsChecked")) == path);
            if (switchOfCard)
            {
                switchFolds.Add(path!);
                if (!marked && !UnmarkedSwitchFolds.ContainsKey(path!)) missing.Add($"line {line}: {path}");
                if (marked) Assert.False(UnmarkedSwitchFolds.ContainsKey(path!), $"{path} is marked and allow-listed");
            }
            else if (marked)
            {
                // A status, a platform or Developer Mode gate must not be marked; a sign-in fold
                // only with its Connect button in the same card.
                var connectOpened = path != null && MarkedConnectFolds.ContainsKey(path) && card != null && card.Descendants()
                    .Any(d => d.Name.LocalName == "Button" && (string?)d.Attribute("IsVisible") is { } v
                              && v.Contains('!') && BoundPath(v) == path);
                if (connectOpened) connectFolds.Add(path!);
                Assert.True(path != null && (MarkedDerivedFolds.ContainsKey(path) || connectOpened),
                    $"line {line}: {(string?)fold.Attribute("IsOpen")} is marked but no switch of its card opens it");
            }
        }
        Assert.Equal(MarkedConnectFolds.Keys.Order(), connectFolds.Order());
        Assert.True(missing.Count == 0, "switch folds without the search marker: " + string.Join(", ", missing));
        foreach (var expected in new[] { "SongTransitionsEnabled", "DiscordRichPresenceEnabled", "SkipSilenceEnabled",
                     "MusicVideosEnabled", "LyricsVisualizerEnabled", "ArtistVideos", "PlayPauseFadeEnabled" })
            Assert.Contains(expected, switchFolds);
        foreach (var key in UnmarkedSwitchFolds.Keys) Assert.Contains(key, switchFolds);
    }

    [AvaloniaFact]
    public async Task SettingsSearch_FindsSkipSilenceAndMusicVideoOptions_WhileTheirSwitchIsOff()
    {
        var vm = new SettingsViewModel(new PersistenceService(_root), new FakeLibraryService(), new NoOpPlayHistory());
        await vm.LoadAsync();
        vm.SkipSilenceEnabled = false;
        vm.MusicVideosEnabled = false;
        vm.PlayPauseFadeEnabled = false;
        var view = new SettingsView { DataContext = vm };
        var window = new Window { Width = 920, Height = 720, Content = view };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var box = view.FindControl<TextBox>("SettingsSearchBox")!;
            foreach (var (word, switchTitle) in new[]
                     {
                         (Loc.T("Settings.SilenceLevel"), Loc.T("Settings.SkipSilence")),
                         (Loc.T("LyricsStudio.MusicVideoBehindLyrics"), Loc.T("LyricsStudio.ShowMusicVideos")),
                     })
            {
                box.Text = word;
                Dispatcher.UIThread.RunJobs();
                var hit = view.SearchIndexForTests!.Query(word)
                    .FirstOrDefault(e => e.Card.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text == switchTitle));
                Assert.True(hit != null, $"'{word}' did not find the card with '{switchTitle}'");
                Assert.DoesNotContain(SettingsSearchIndex.HiddenClass, hit!.Card.Classes);
            }
        }
        finally { window.Close(); }
    }

    /// <summary>Signed out of Last.fm and ListenBrainz, a search for one of their options (shown
    /// only once signed in) finds the service's tile with its Connect button (Integrations design C,
    /// owner 12-17: the options live in the tile's pop-up).</summary>
    [AvaloniaFact]
    public async Task SettingsSearch_FindsScrobblingOptions_WhileSignedOut()
    {
        var vm = new SettingsViewModel(new PersistenceService(_root), new FakeLibraryService(), new NoOpPlayHistory());
        await vm.LoadAsync();
        Assert.False(vm.IsLastFmConnected);
        Assert.False(vm.IsListenBrainzConnected);
        var view = new SettingsView { DataContext = vm };
        var window = new Window { Width = 920, Height = 720, Content = view };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var box = view.FindControl<TextBox>("SettingsSearchBox")!;
            foreach (var word in new[] { Loc.T("Settings.LastFmTaste.Title"), Loc.T("Settings.PlayCountImport.Sync.Title") })
            {
                box.Text = word;
                Dispatcher.UIThread.RunJobs();
                var hit = view.SearchIndexForTests!.Query(word).FirstOrDefault(e => e.Card.Name == "LastFmTile");
                Assert.True(hit != null, $"'{word}' did not find the Last.fm tile");
                Assert.DoesNotContain(SettingsSearchIndex.HiddenClass, hit!.Card.Classes);
                var connect = Assert.Single(hit.Card.GetLogicalDescendants().OfType<Button>());
                Assert.Equal(Loc.T("Settings.Connect"), connect.Content);
                Assert.True(connect.IsVisible);
            }
        }
        finally { window.Close(); }
    }

    // ── 3. A line built from Runs reads right to left in Persian ──

    /// <summary>App.axaml's rule (the headless test app loads only the Fluent theme).</summary>
    private static Style AppTextDirection() => new(x => x.OfType<TextBlock>())
    {
        Setters = { new Setter(AutoTextDirection.IsEnabledProperty, true) },
    };

    [AvaloniaFact]
    public void ALineOfRuns_FollowsItsRunsText_AsTheyArriveAndChange()
    {
        var label = new Run("Delete");
        var count = new Run();
        var line = new TextBlock();
        line.Inlines!.Add(label);
        line.Inlines.Add(new Run(" "));
        line.Inlines.Add(count);
        AutoTextDirection.SetIsEnabled(line, true);
        var window = new Window { Content = line };
        window.Show();
        try
        {
            Assert.Equal(FlowDirection.LeftToRight, line.FlowDirection);
            label.Text = "حذف";              // the language changes under a loc:T Run
            Assert.Equal(FlowDirection.RightToLeft, line.FlowDirection);
            Assert.Equal(TextAlignment.End, line.TextAlignment);   // still at the layout's left edge
            count.Text = "3";                 // a bound Run's value arrives
            Assert.Equal(FlowDirection.RightToLeft, line.FlowDirection);
            label.Text = "Delete";
            Assert.Equal(FlowDirection.LeftToRight, line.FlowDirection);
            Assert.Equal(TextAlignment.Start, line.TextAlignment);

            // Runs added and removed while the line is on screen.
            var persian = new Run("پخش ");
            line.Inlines.Insert(0, persian);
            Assert.Equal(FlowDirection.RightToLeft, line.FlowDirection);
            line.Inlines.Remove(persian);
            Assert.Equal(FlowDirection.LeftToRight, line.FlowDirection);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void RealLines_OfALocalizedAndABoundRun_ReadFromTheRight_InPersian()
    {
        Loc.Instance.SetCulture("fa");
        AssertReadsFromTheRight(new DuplicateFinderDialog(), Loc.T("DuplicateFinder.Delete"));   // "Delete {n}"
        AssertReadsFromTheRight(new WrapDialog(), Loc.T("Wrap.NoctisWrap"));                     // "Noctis Wrap {period}"
        AssertReadsFromTheRight(new Window { Content = new ArtistAboutSheetView() }, Loc.T("ArtistDetail.AboutTitle"));  // "About {artist}"
    }

    private static void AssertReadsFromTheRight(Window window, string localizedRun)
    {
        window.Styles.Add(AppTextDirection());
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var line = window.GetLogicalDescendants().OfType<TextBlock>()
                .Single(t => t.Inlines is { Count: > 1 } inlines && inlines.OfType<Run>().Any(r => r.Text == localizedRun));
            Assert.True(string.IsNullOrEmpty(line.Text), "the line is Runs, not a Text");
            Assert.Equal(FlowDirection.RightToLeft, line.FlowDirection);
        }
        finally { window.Close(); }
    }

    // ── 5. The idle pill's surface while the library still loads ──

    /// <summary>The library load (MainWindowViewModel.InitializeAsync, at its playlists) held
    /// until released; the settings load before it as usual.</summary>
    private sealed class LibraryLoadHeld : TestPersistenceService
    {
        public readonly TaskCompletionSource<List<Playlist>> Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override Task<List<Playlist>> LoadPlaylistsAsync() => Gate.Task;
    }

    /// <summary>UiBatch1213Tests.IdlePill_NothingPlaying_ReadsAt45 failed once in the full run
    /// with no surface colour: the window set the pill's (and the rail's) surface up only after
    /// MainWindowViewModel.InitializeAsync, while the pill already showed. Here the load is held
    /// on purpose, as a loaded machine (or a big library) holds it.</summary>
    [AvaloniaFact]
    public void IdlePillAndRail_HaveTheirSurface_WhileTheLibraryIsStillLoading()
    {
        var persistence = new LibraryLoadHeld();
        try
        {
            using var b = LyricsPanelDockTests.Start(persistence, 1366, 768, Avalonia.Styling.ThemeVariant.Light);
            try
            {
                b.Vm.Settings.PlaybackBarShowIdlePill = true;
                ArtistAboutSheetTests.Pump();
                Assert.True(b.Vm.IsIdleIslandVisible);
                Assert.False(persistence.Gate.Task.IsCompleted);
                Assert.True(b.Window.IdleIslandSurfaceColor.HasValue, "the idle pill has no surface while the library loads");
                Assert.True(b.Window.SidebarSurfaceColor.HasValue, "the rail has no surface while the library loads");
            }
            finally
            {
                persistence.Gate.TrySetResult(new List<Playlist>());
                ArtistAboutSheetTests.Pump();
            }
        }
        finally { persistence.Dispose(); }
    }

    // ── 4. Persian menu text: which face each kind of menu draws in ──

    private const string AppTextFace = "avares://Noctis.UI/Assets/Fonts/Inter-SemiBold.ttf#Inter SemiBold";
    private const string PersianHeader = "مرتب‌سازی پس از Hello";   // a ZWNJ word, as most Persian labels have

    /// <summary>The faces a line actually shaped with (its own TextLayout).</summary>
    private static List<(string Text, string Face)> Faces(TextBlock t) => t.TextLayout.TextLines
        .SelectMany(l => l.TextRuns).OfType<ShapedTextRun>()
        .Select(r => (r.Text.ToString(), r.ShapedBuffer.GlyphTypeface.FamilyName)).ToList();

    private string PersianFace(string kind, TextBlock line)
    {
        var faces = Faces(line);
        _out.WriteLine($"{kind}: {line.GetType().Name} FontFamily '{line.FontFamily}', top level {TopLevel.GetTopLevel(line)?.GetType().Name}");
        foreach (var (text, face) in faces) _out.WriteLine($"    '{text}' -> {face}");
        return faces.Where(f => f.Text.Any(c => c is >= '\u0600' and <= '\u06FF')).Select(f => f.Face).Distinct().Single();
    }

    /// <summary>
    /// Reported: Persian menu items draw in Segoe UI instead of the bundled Vazirmatn. Every kind
    /// of menu the app opens, read through the app's real Skia font setup (Inter + ScriptFonts):
    /// a right-click menu, a MenuFlyout, a tooltip, and a bare top level holding a
    /// MenuFlyoutPresenter as the Windows tray menu does (Avalonia.Win32 TrayPopupRoot). The
    /// headless platform has no popup windows (CreatePopup gives none), so the menus open in the
    /// window's overlay layer here, as they do in the main window; a menu in its own popup window
    /// (the mini player, dialogs) takes its family from the Fluent PopupRoot theme, which sets it
    /// from the same resource as the Window and overlay themes (asserted below).
    /// </summary>
    [AvaloniaFact]
    public void PersianMenuText_InEveryKindOfMenu_DrawsInVazirmatn()
    {
        Assert.SkipUnless(HeadlessTestApp.RealRendering, "real Skia text shaping: run with NOCTIS_TEST_SKIA=1");
        var app = Avalonia.Application.Current!;
        // App.axaml / Assets/Styles.axaml: every TextBlock in Inter SemiBold.
        var textStyle = new Style(x => x.OfType<TextBlock>()) { Setters = { new Setter(TextBlock.FontFamilyProperty, new FontFamily(AppTextFace)) } };
        app.Styles.Add(textStyle);
        var fm = PersianLyricsFontTests.SkiaFontManager(ScriptFonts.Options());
        fm.AddFontCollection(new Avalonia.Fonts.Inter.InterFontCollection());
        var seen = new Dictionary<string, string>();
        try
        {
            PersianLyricsFontTests.WithFontManager(fm, () =>
            {
                // 1. A right-click menu.
                var target = new Border { Width = 200, Height = 40, Background = Brushes.Gray };
                var menu = new ContextMenu();
                menu.Items.Add(new MenuItem { Header = PersianHeader });
                target.ContextMenu = menu;
                var button = new Button { Content = "x" };
                var flyout = new MenuFlyout();
                flyout.Items.Add(new MenuItem { Header = PersianHeader });
                button.Flyout = flyout;
                var tipped = new Border { Width = 200, Height = 40, Background = Brushes.Gray };
                var tipText = new TextBlock { Text = PersianHeader };   // what a string tip shows
                ToolTip.SetTip(tipped, tipText);
                var window = new Window { Width = 600, Height = 400, Content = new StackPanel { Children = { target, button, tipped } } };
                window.Show();
                try
                {
                    ArtistAboutSheetTests.Pump();
                    menu.Open(target);
                    ArtistAboutSheetTests.Pump();
                    seen["ContextMenu"] = PersianFace("ContextMenu", menu.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.AccessText>().Single());
                    menu.Close();

                    // 2. A MenuFlyout (the player bar's menus, the sort buttons).
                    flyout.ShowAt(button);
                    ArtistAboutSheetTests.Pump();
                    var presenter = flyout.Items.OfType<MenuItem>().Single();
                    seen["MenuFlyout"] = PersianFace("MenuFlyout", presenter.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.AccessText>().Single());
                    flyout.Hide();

                    // 3. A tooltip.
                    ToolTip.SetIsOpen(tipped, true);
                    ArtistAboutSheetTests.Pump();
                    Assert.NotNull(TopLevel.GetTopLevel(tipText));
                    seen["ToolTip"] = PersianFace("ToolTip", tipText);
                    ToolTip.SetIsOpen(tipped, false);
                }
                finally { window.Close(); }

                // 4. A top level of its own holding the menu, as the Windows tray menu does.
                var trayPresenter = new MenuFlyoutPresenter();
                trayPresenter.Items.Add(new MenuItem { Header = PersianHeader });
                var tray = new Window { Width = 300, Height = 200, Content = trayPresenter };
                tray.Show();
                try
                {
                    ArtistAboutSheetTests.Pump();
                    seen["Tray-like top level"] = PersianFace("Tray", trayPresenter.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.AccessText>().Single());
                }
                finally { tray.Close(); }
            });
        }
        finally { app.Styles.Remove(textStyle); }

        foreach (var (kind, face) in seen) _out.WriteLine($"{kind}: Persian in {face}");

        // A menu's own popup window, the overlay host and a window: one family resource.
        foreach (var host in new[] { typeof(Window), typeof(Avalonia.Controls.Primitives.PopupRoot), typeof(Avalonia.Controls.Primitives.OverlayPopupHost) })
        {
            Assert.True(app.TryGetResource(host, null, out var theme) && theme is ControlTheme, host.Name);
            var family = ((ControlTheme)theme!).Setters.OfType<Setter>().Single(x => x.Property == TextElement.FontFamilyProperty).Value;
            var key = Assert.IsType<Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension>(family).ResourceKey;
            _out.WriteLine($"{host.Name} theme FontFamily = DynamicResource {key}");
            Assert.Equal("ContentControlThemeFontFamily", key);
        }
        Assert.All(seen, kv => Assert.StartsWith("Vazirmatn", kv.Value));
    }
}
