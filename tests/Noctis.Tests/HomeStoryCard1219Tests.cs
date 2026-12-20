using System.Text.RegularExpressions;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using SkiaSharp;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Home's yearly story card (owner 12-19, hint V1): when it shows, Play / Later / x / the off
/// switch and their persistence across a restart, too little listening, its fit at Interface
/// Size 60 % to 200 % and in a narrow window, right-to-left text, every theme, and its words in
/// all 13 languages.
/// </summary>
[Collection("Localization")]
public class HomeStoryCard1219Tests : IDisposable
{
    private static readonly DateTime Clock = new(2026, 12, 19, 20, 0, 0, DateTimeKind.Local);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"home_story_{Guid.NewGuid():N}");

    public HomeStoryCard1219Tests()
    {
        Directory.CreateDirectory(_dir);
        Loc.Instance.SetCulture("en");
    }

    public void Dispose()
    {
        Loc.Instance.SetCulture("en");
        HomeView.ReducesMotion = v => Noctis.Controls.TransportGlyph.GetReduceMotion(v) || RecapDialog.SystemReducesMotion();
        try { Directory.Delete(_dir, true); } catch { }
    }

    private string Cover(string name, SKColor a, SKColor b)
    {
        var path = Path.Combine(_dir, name + ".png");
        if (File.Exists(path)) return path;
        using var bmp = new SKBitmap(200, 200);
        using (var c = new SKCanvas(bmp))
        {
            c.Clear(a);
            using var p = new SKPaint { Color = b };
            c.DrawCircle(120, 90, 60, p);
        }
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 90);
        File.WriteAllBytes(path, data.ToArray());
        return path;
    }

    private sealed record Rig(HomeViewModel Home, SettingsViewModel Settings, PersistenceService Persistence, FakeHistoryLog Log, FakeLibraryService Lib);

    /// <summary>Four songs on two albums, <paramref name="plays"/> counted plays in 2026 (the
    /// first song most), Settings loaded from the data folder (the card's state lives there).</summary>
    private async Task<Rig> Build(int plays, DateTime? clock = null, bool refresh = true, DateTime? playsFrom = null)
    {
        var lib = new FakeLibraryService();
        var red = Cover("red", new SKColor(200, 40, 60), new SKColor(250, 200, 80));
        var blue = Cover("blue", new SKColor(30, 60, 160), new SKColor(220, 220, 240));
        var albums = new List<Album>();
        Track Add(string title, string album, string cover)
        {
            var al = albums.FirstOrDefault(a => a.Name == album);
            if (al == null) albums.Add(al = new Album { Id = Guid.NewGuid(), Name = album, Artist = "Juice WRLD", ArtworkPath = cover });
            var t = new Track
            {
                Id = Guid.NewGuid(), Title = title, Artist = "Juice WRLD", AlbumArtist = "Juice WRLD", Album = album, AlbumId = al.Id,
                Duration = TimeSpan.FromMinutes(3), FilePath = Path.Combine(_dir, title + ".flac"), Codec = "Flac Audio",
                AlbumArtworkPath = cover,
            };
            al.Tracks.Add(t);
            lib.TrackList.Add(t);
            return t;
        }
        var songs = new[] { Add("Lucid Dreams", "Legends", red), Add("Bandit", "Legends", red), Add("Robbery", "Death Race", blue), Add("Hear Me Calling", "Death Race", blue) };
        lib.Albums = albums;
        var log = new FakeHistoryLog();
        var start = playsFrom ?? new DateTime(2026, 2, 1, 12, 0, 0);
        for (var i = 0; i < plays; i++)
            log.Seed(songs[i % 5 == 4 ? 0 : i % 4], start.AddMinutes(4 * i).ToUniversalTime());

        var persistence = new PersistenceService(_dir);
        var settings = new SettingsViewModel(persistence, lib, new FakeHistoryLog());
        await settings.LoadAsync();
        var test = new TestPersistenceService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, test, new FakeAnimatedCoverService());
        var home = new HomeViewModel(player, lib, new SidebarViewModel(test, lib), playHistory: log, settings: settings, persistence: persistence)
        {
            StorySeason = new RecapSeason(() => clock ?? Clock),
            StoryArchive = new WrapArchiveService(Path.Combine(_dir, "wrap_archive.json")),
        };
        if (refresh)
        {
            await home.RefreshAsync();
            await home.StoryCheck;
        }
        return new Rig(home, settings, persistence, log, lib);
    }

    private static AppSettings OnDisk(string dir) =>
        System.Text.Json.JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(Path.Combine(dir, "settings.json")),
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

    // ── When it shows ──

    [AvaloniaFact]
    public async Task InSeason_WithEnoughListening_TheCardShows_WithTheTopSongsCoverAndColours()
    {
        var rig = await Build(plays: 20);
        var card = rig.Home.StoryCard;
        Assert.NotNull(card);
        Assert.True(rig.Home.IsStoryCardShown);
        Assert.Equal(2026, card!.Year);
        Assert.True(card.IsSoFar);
        Assert.Equal("Your 2026 in Noctis is ready", card.Title);
        Assert.Equal(Loc.T("Home.Story.LineSoFar"), card.Line);
        Assert.Equal("2026 Wrapped", card.Label);
        Assert.EndsWith("red.png", card.FrontCover);
        Assert.EndsWith("blue.png", card.BackCover);
        Assert.NotNull(card.Backdrop);
        // The story's own colours for that cover (one sampler: RecapAssets.LookOf).
        using var small = RecapAssets.LoadForLook(card.FrontCover!);
        Assert.Equal(RecapAssets.LookOf(small, card.FrontCover, RecapViewModel.AppAccent()), card.Look);
    }

    [AvaloniaFact]
    public async Task January_ShowsLastYearsWholeStory()
    {
        var rig = await Build(plays: 20, clock: new DateTime(2027, 1, 10, 9, 0, 0));
        Assert.True(rig.Home.IsStoryCardShown);
        Assert.Equal(2026, rig.Home.StoryCard!.Year);
        Assert.False(rig.Home.StoryCard.IsSoFar);
        Assert.Equal(Loc.T("Home.Story.Line"), rig.Home.StoryCard.Line);
    }

    /// <summary>12-20 year rule: in January, last year with too little listening for a story
    /// gives this year's; Play still ends the season the card belongs to (last year's), so next
    /// December's card comes.</summary>
    [AvaloniaFact]
    public async Task January_LastYearTooLittle_ShowsThisYear_AndPlayEndsOnlyThisSeason()
    {
        var rig = await Build(plays: 20, clock: new DateTime(2027, 1, 20, 9, 0, 0), playsFrom: new DateTime(2027, 1, 2, 12, 0, 0));
        Assert.True(rig.Home.IsStoryCardShown);
        Assert.Equal(2027, rig.Home.StoryCard!.Year);
        Assert.Equal(2026, rig.Home.StoryCard.SeasonYear);
        Assert.True(rig.Home.StoryCard.IsSoFar);
        Assert.Equal("2027 Wrapped", rig.Home.StoryCard.Label);
        RecapViewModel? opened = null;
        rig.Home.ShowStory = vm => { opened = vm; return Task.CompletedTask; };
        await rig.Home.PlayStoryCommand.ExecuteAsync(null);
        Assert.Equal(new WrapPeriod(WrapPeriodKind.Year, new DateTime(2027, 1, 1)), opened!.Period);
        opened.Dispose();
        await rig.Home.StorySave;
        Assert.Equal(2026, OnDisk(_dir).HomeStoryCardDoneYear);
    }

    [AvaloniaFact]
    public async Task TooLittleListening_NoCard()
    {
        var rig = await Build(plays: RecapStoryBuilder.MinimumPlays - 1);
        Assert.Null(rig.Home.StoryCard);
        Assert.False(rig.Home.IsStoryCardShown);
    }

    [AvaloniaFact]
    public async Task OutOfSeason_NothingIsComputed()
    {
        var rig = await Build(plays: 20, clock: new DateTime(2026, 11, 30, 23, 0, 0));
        Assert.Null(rig.Home.StoryCard);
        Assert.Same(Task.CompletedTask, rig.Home.StoryCheck); // no story was built
    }

    [AvaloniaFact]
    public async Task TheCheck_RunsOncePerDay_NotOnEveryHomeVisit()
    {
        var rig = await Build(plays: 20);
        var first = rig.Home.StoryCheck;
        var card = rig.Home.StoryCard;
        await rig.Home.RefreshAsync();
        await rig.Home.RefreshAsync();
        Assert.Same(first, rig.Home.StoryCheck);
        Assert.Same(card, rig.Home.StoryCard);
    }

    [AvaloniaFact]
    public async Task NotBeforeSettingsAreLoaded()
    {
        var lib = new FakeLibraryService();
        var test = new TestPersistenceService();
        var settings = new SettingsViewModel(test, lib, new FakeHistoryLog()); // not loaded
        var log = new FakeHistoryLog();
        var t = new Track { Id = Guid.NewGuid(), Title = "S", Artist = "A", Duration = TimeSpan.FromMinutes(3), FilePath = "C:/m/s.flac" };
        lib.TrackList.Add(t);
        for (var i = 0; i < 20; i++) log.Seed(t, new DateTime(2026, 3, 1, 12, 0, 0).AddMinutes(4 * i).ToUniversalTime());
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, test, new FakeAnimatedCoverService());
        var home = new HomeViewModel(player, lib, new SidebarViewModel(test, lib), playHistory: log, settings: settings)
        {
            StorySeason = new RecapSeason(() => Clock),
        };
        await home.RefreshAsync();
        Assert.Same(Task.CompletedTask, home.StoryCheck);
        Assert.False(home.IsStoryCardShown);
    }

    // ── Play, Later, x, the switch, and a restart ──

    [AvaloniaFact]
    public async Task Play_OpensThatYearsStory_AndTheCardIsDoneForTheSeason_AfterARestartToo()
    {
        var rig = await Build(plays: 20);
        RecapViewModel? opened = null;
        rig.Home.ShowStory = vm => { opened = vm; return Task.CompletedTask; };
        await rig.Home.PlayStoryCommand.ExecuteAsync(null);
        Assert.NotNull(opened);
        Assert.Equal(new WrapPeriod(WrapPeriodKind.Year, new DateTime(2026, 1, 1)), opened!.Period);
        opened.Dispose();
        Assert.False(rig.Home.IsStoryCardShown);
        await rig.Home.StorySave;
        Assert.Equal(2026, OnDisk(_dir).HomeStoryCardDoneYear);

        var again = await Build(plays: 20);
        Assert.False(again.Home.IsStoryCardShown);
        // Next December it is back (a new season).
        var next = await Build(plays: 20, clock: new DateTime(2027, 12, 1, 9, 0, 0));
        Assert.Equal(2026, OnDisk(_dir).HomeStoryCardDoneYear);
        Assert.Null(next.Home.StoryCard); // 2027 has no listening in this log: no story, no card
    }

    [AvaloniaFact]
    public async Task Later_HidesForAWeek_AcrossARestart_AndSaysSo()
    {
        var rig = await Build(plays: 20);
        string? notice = null;
        rig.Home.ShowNotice = t => notice = t;
        rig.Home.StoryLaterCommand.Execute(null);
        Assert.False(rig.Home.IsStoryCardShown);
        Assert.Equal(Loc.T("Home.Story.LaterNotice"), notice);
        await rig.Home.StorySave;
        Assert.Equal(Clock.AddDays(7), OnDisk(_dir).HomeStoryCardLaterUntil);

        Assert.False((await Build(plays: 20, clock: Clock.AddDays(6))).Home.IsStoryCardShown);
        Assert.True((await Build(plays: 20, clock: Clock.AddDays(7))).Home.IsStoryCardShown);
    }

    [AvaloniaFact]
    public async Task X_HidesUntilNextDecember_AcrossARestart()
    {
        var rig = await Build(plays: 20);
        string? notice = null;
        rig.Home.ShowNotice = t => notice = t;
        rig.Home.HideStoryCardCommand.Execute(null);
        Assert.False(rig.Home.IsStoryCardShown);
        Assert.Equal(Loc.T("Home.Story.HideNotice"), notice);
        await rig.Home.StorySave;
        Assert.Equal(2026, OnDisk(_dir).HomeStoryCardDoneYear);
        Assert.False((await Build(plays: 20, clock: new DateTime(2027, 1, 15, 10, 0, 0))).Home.IsStoryCardShown);
    }

    [AvaloniaFact]
    public async Task OffSwitch_TurnsItOffForGood_AndSurvivesARestart_AndASettingsSave()
    {
        var rig = await Build(plays: 20);
        Assert.True(rig.Home.ShowStoryCard);
        rig.Home.ShowStoryCard = false;
        Assert.False(rig.Home.IsStoryCardShown);
        await rig.Home.StorySave;
        // A save from Settings afterwards keeps it (Settings merges the file first).
        rig.Settings.HomeMostPlayedCount = 24;
        await rig.Settings.SaveAsync();
        Assert.False(OnDisk(_dir).HomeShowStoryCard);

        var again = await Build(plays: 20);
        Assert.False(again.Home.ShowStoryCard);
        Assert.False(again.Home.IsStoryCardShown);
        again.Home.ShowStoryCard = true;
        await again.Home.StoryCheck;
        Assert.True(again.Home.IsStoryCardShown);
    }

    // ── Look and fit ──

    private static (Window Window, HomeView View) Mount(HomeViewModel home, double pageWidth, double scale = 1, double height = 900)
    {
        TestStyles.Ensure();
        var view = new HomeView { DataContext = home };
        var host = new LayoutTransformControl { LayoutTransform = new ScaleTransform(scale, scale), Child = view };
        var win = new Window { Width = pageWidth * scale, Height = height, Content = host };
        win.Show();
        for (var i = 0; i < 4; i++)
        {
            Dispatcher.UIThread.RunJobs();
            win.UpdateLayout();
        }
        return (win, view);
    }

    /// <summary>Where <paramref name="c"/> lies inside <paramref name="root"/> on screen (a
    /// right-to-left part is mirrored: its own origin is its right edge).</summary>
    private static Rect In(Control c, Control root) =>
        c.TransformToVisual(root) is { } m ? new Rect(c.Bounds.Size).TransformToAABB(m) : default;

    /// <summary>Every part of the card that shows lies inside it (nothing clipped), the buttons
    /// whole at their own width.</summary>
    private static void AssertNothingClipped(HomeView view, string what)
    {
        var card = view.FindControl<Border>("StoryCard")!;
        var box = new Rect(card.Bounds.Size).Inflate(0.5);
        foreach (var name in new[] { "StoryPlay", "StoryLater", "StoryHide", "StoryLabel", "StoryTitle" })
        {
            var c = view.FindControl<Control>(name)!;
            Assert.True(c.IsEffectivelyVisible, $"{what}: {name} hidden");
            Assert.True(box.Contains(In(c, card)), $"{what}: {name} at {In(c, card)} outside the card {card.Bounds.Size}");
        }
        foreach (var name in new[] { "StoryPlay", "StoryLater" })
        {
            var b = view.FindControl<Button>(name)!;
            b.Measure(Size.Infinity);
            Assert.True(b.Bounds.Width + 0.5 >= b.DesiredSize.Width, $"{what}: {name} squeezed to {b.Bounds.Width} of {b.DesiredSize.Width}");
        }
        // The title never runs under the x.
        var title = In(view.FindControl<Control>("StoryTitle")!, card);
        var x = In(view.FindControl<Control>("StoryHide")!, card);
        Assert.False(title.Intersects(x), $"{what}: the title runs under the x");
    }

    [AvaloniaTheory]
    [InlineData(60)]
    [InlineData(100)]
    [InlineData(125)]
    [InlineData(200)]
    public async Task Fits_AtEveryInterfaceSize(int percent)
    {
        HomeView.ReducesMotion = _ => true;
        var rig = await Build(plays: 20);
        // A 1920 px window's Home page (the sidebar excluded) at this Interface Size.
        var page = 1600 / (percent / 100.0);
        var (win, view) = Mount(rig.Home, page, percent / 100.0);
        try
        {
            Assert.True(view.FindControl<Panel>("StoryCardHost")!.IsVisible);
            AssertNothingClipped(view, $"{percent}%");
            var card = view.FindControl<Border>("StoryCard")!;
            Assert.True(card.Bounds.Height >= HomeViewModel.StoryCardHeight - 0.5);
            var wide = card.Bounds.Width >= HomeView.StoryYearMinWidth;
            Assert.Equal(wide, view.FindControl<TextBlock>("StoryYear")!.IsVisible);
            if (percent <= 125)
            {
                Assert.True(view.FindControl<TextBlock>("StoryYear")!.IsVisible);
                Assert.True(view.FindControl<TextBlock>("StoryLine")!.IsVisible);
                Assert.True(view.FindControl<Panel>("StoryArt")!.IsVisible);
                Assert.Equal(HomeViewModel.StoryCardHeight, card.Bounds.Height, 1);
            }
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public async Task NarrowWindow_TheYearGoesFirst_ThenTheLine_ThenTheCovers_ButtonsNeverClip()
    {
        HomeView.ReducesMotion = _ => true;
        var rig = await Build(plays: 20);
        var seen = new List<(double Width, bool Year, bool Line, bool Art)>();
        // Down to the app's narrowest Home page (MainWindow MinWidth 780 less the widest sidebar: 404).
        foreach (var page in new[] { 1100.0, 900, 700, 560, 460, 404 })
        {
            var (win, view) = Mount(rig.Home, page);
            try
            {
                AssertNothingClipped(view, $"page {page}");
                seen.Add((page, view.FindControl<TextBlock>("StoryYear")!.IsVisible, view.FindControl<TextBlock>("StoryLine")!.IsVisible,
                    view.FindControl<Panel>("StoryArt")!.IsVisible));
            }
            finally { win.Close(); }
        }
        Assert.True(seen[0].Year && seen[0].Line && seen[0].Art, "a wide page shows everything");
        // Each part, once gone, stays gone at a narrower page; the year goes before the line, the line before the covers.
        int FirstGone(Func<(double, bool Year, bool Line, bool Art), bool> shown) => seen.FindIndex(s => !shown(s));
        var year = FirstGone(s => s.Year);
        var art = FirstGone(s => s.Art);
        Assert.True(year >= 0, "the year never stepped out");
        Assert.True(art < 0 || art > year, string.Join("; ", seen));
        Assert.True(seen.Skip(year).All(s => !s.Year));
        var line = seen.FindIndex(s => !s.Line);
        Assert.True(line < 0 || line >= year, string.Join("; ", seen));
    }

    [AvaloniaFact]
    public async Task RightToLeft_TheTextIsRightAligned_TheAppIsNotMirrored()
    {
        HomeView.ReducesMotion = _ => true;
        var rig = await Build(plays: 20);
        Loc.Instance.SetCulture("fa");
        try
        {
            Assert.Equal(FlowDirection.RightToLeft, rig.Home.StoryCard!.TextFlow);
            Assert.Equal(Loc.T("Home.Story.Ready", "2026"), rig.Home.StoryCard.Title);
            var (win, view) = Mount(rig.Home, 1400);
            try
            {
                var card = view.FindControl<Border>("StoryCard")!;
                var text = view.FindControl<StackPanel>("StoryText")!;
                Assert.Equal(FlowDirection.RightToLeft, text.FlowDirection);
                Assert.Equal(FlowDirection.LeftToRight, view.FlowDirection);
                // The covers stay at the left, the words beside them end at the text column's right edge.
                Assert.True(In(view.FindControl<Panel>("StoryArt")!, card).Left < In(text, card).Left);
                var title = view.FindControl<TextBlock>("StoryTitle")!;
                title.Measure(Size.Infinity);
                var textRight = In(text, card).Right;
                var play = In(view.FindControl<Button>("StoryPlay")!, card);
                var later = In(view.FindControl<Button>("StoryLater")!, card);
                var label = In(view.FindControl<TextBlock>("StoryLabel")!, card);
                // Right-aligned: Play first from the right, Later to its left, the label ending at the
                // column's right edge less its 24 px clear of the x.
                Assert.True(Math.Abs(play.Right - textRight) < 1, $"Play at {play}, text column ends at {textRight}");
                Assert.True(later.Right <= play.Left, $"Later at {later}, Play at {play}");
                Assert.True(Math.Abs(label.Right - (textRight - 24)) < 1, $"label at {label}, text column ends at {textRight}");
                AssertNothingClipped(view, "fa");
            }
            finally { win.Close(); }
        }
        finally { Loc.Instance.SetCulture("en"); }
    }

    [AvaloniaFact]
    public async Task LightTheme_TheCardKeepsItsOwnDarkLook_AndWhiteWords()
    {
        HomeView.ReducesMotion = _ => true;
        var rig = await Build(plays: 20);
        var app = Application.Current!;
        var before = app.RequestedThemeVariant;
        app.RequestedThemeVariant = ThemeVariant.Light;
        try
        {
            var (win, view) = Mount(rig.Home, 1400);
            try
            {
                Assert.Equal(Colors.White, ((ISolidColorBrush)view.FindControl<TextBlock>("StoryTitle")!.Foreground!).Color);
                Assert.Equal(Colors.White, ((ISolidColorBrush)view.FindControl<Button>("StoryLater")!.Foreground!).Color);
                var deep = rig.Home.StoryCard!.Look.Deep;
                // The card's own fill is the cover's deep tone (dark), whatever the theme.
                Assert.True(deep.Red + deep.Green + deep.Blue < 3 * 80, deep.ToString());
            }
            finally { win.Close(); }
        }
        finally { app.RequestedThemeVariant = before; }
    }

    [AvaloniaFact]
    public async Task Keyboard_TheButtonsAndTheX_AreTabStops_WithNames()
    {
        HomeView.ReducesMotion = _ => true;
        var rig = await Build(plays: 20);
        var (win, view) = Mount(rig.Home, 1400);
        try
        {
            foreach (var (name, key) in new[] { ("StoryPlay", "Home.Story.Play"), ("StoryLater", "Home.Story.Later"), ("StoryHide", "Home.Story.Hide") })
            {
                var b = view.FindControl<Button>(name)!;
                Assert.True(b.Focusable && b.IsTabStop && b.IsEffectivelyEnabled, name);
                Assert.Equal(Loc.T(key), Avalonia.Automation.AutomationProperties.GetName(b));
            }
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public async Task Entrance_HomesContentStartsWhereItWas_AndGlidesDown_ReducedMotionJustAppears()
    {
        var rig = await Build(plays: 20, refresh: false);
        HomeView.ReducesMotion = _ => false;
        var (win, view) = Mount(rig.Home, 1400);
        try
        {
            await rig.Home.RefreshAsync();
            await rig.Home.StoryCheck;
            Dispatcher.UIThread.RunJobs();
            var sections = view.FindControl<StackPanel>("SectionsPanel")!;
            var card = view.FindControl<Border>("StoryCard")!;
            Assert.True(view.FindControl<Panel>("StoryCardHost")!.IsVisible);
            // At the start the content sits where it was (moved up by the card) and the card is see-through.
            Assert.NotNull(sections.Transitions);
            Assert.NotNull(card.Transitions);
            Assert.True(card.Transitions!.OfType<Avalonia.Animation.DoubleTransition>().Any());
            Assert.True(sections.Transitions!.OfType<Avalonia.Animation.TransformOperationsTransition>().Single().Easing is Noctis.Helpers.CubicBezierEase);

            // Later folds it; with reduced motion it simply goes and nothing is left moved.
            HomeView.ReducesMotion = _ => true;
            rig.Home.StoryLaterCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.False(view.FindControl<Panel>("StoryCardHost")!.IsVisible);
            Assert.Null(sections.RenderTransform);
            Assert.Null(sections.Transitions);
        }
        finally { win.Close(); }
    }

    // ── Words ──

    private static readonly string[] NewKeys =
    {
        "Home.Story.Ready", "Home.Story.Line", "Home.Story.LineSoFar", "Home.Story.Play", "Home.Story.Later", "Home.Story.Hide",
        "Home.Story.LaterNotice", "Home.Story.HideNotice", "Settings.HomeStoryCard", "Settings.HomeStoryCardDesc",
        "Recap.ComparedWith",
    };

    [Fact]
    public void EveryNewString_IsInAll13Languages_WithTheSamePlaceholders()
    {
        var dir = Path.Combine(AppContext.BaseDirectory);
        while (!Directory.Exists(Path.Combine(dir, "src", "Noctis.UI", "Localization"))) dir = Path.GetDirectoryName(dir)!;
        var files = Directory.GetFiles(Path.Combine(dir, "src", "Noctis.UI", "Localization"), "Strings*.resx");
        Assert.Equal(13, files.Length);
        static Dictionary<string, string> Read(string f) => XDocument.Load(f).Root!.Elements("data")
            .ToDictionary(d => (string)d.Attribute("name")!, d => ((string?)d.Element("value") ?? "").Trim());
        var en = Read(files.Single(f => Path.GetFileName(f) == "Strings.resx"));
        static string Holes(string v) => string.Join(" ", Regex.Matches(v, @"\{[^{}]*\}").Select(m => m.Value).OrderBy(x => x));
        foreach (var f in files)
        {
            var values = Read(f);
            foreach (var key in NewKeys)
            {
                Assert.True(values.TryGetValue(key, out var v) && v.Length > 0, $"{Path.GetFileName(f)} lacks {key}");
                Assert.Equal(Holes(en[key]), Holes(v));
                if (f != files.Single(x => Path.GetFileName(x) == "Strings.resx") && key != "Home.Story.Later")
                    Assert.NotEqual(en[key], v);
            }
            foreach (var gone in new[] { "Recap.MoreThan", "Recap.LessThan", "Recap.SameAs",
                "Recap.MoreThanLastTime", "Recap.LessThanLastTime", "Recap.AboutTheSame" })
                Assert.False(values.ContainsKey(gone), $"{Path.GetFileName(f)} still has {gone}");
        }
        // The Settings row's description is one short sentence (SettingsDescriptionLengthTests' rule).
        Assert.True(en["Settings.HomeStoryCardDesc"].Length <= 75);
        Assert.Equal("Yearly story card", en["Settings.HomeStoryCard"]);
        Assert.Equal("Shows a card on Home in December when your year's story is ready.", en["Settings.HomeStoryCardDesc"]);
    }

    [AvaloniaFact]
    public async Task ALanguageSwitch_RewordsTheCard()
    {
        var rig = await Build(plays: 20);
        var english = rig.Home.StoryCard!.Title;
        var changed = new List<string?>();
        rig.Home.StoryCard.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        Loc.Instance.SetCulture("de");
        try
        {
            Assert.NotEqual(english, rig.Home.StoryCard.Title);
            Assert.Equal(Loc.T("Home.Story.Ready", "2026"), rig.Home.StoryCard.Title);
            Assert.Contains(nameof(HomeStoryCard.Title), changed);
            Assert.Contains(nameof(HomeStoryCard.PlayText), changed);
        }
        finally { Loc.Instance.SetCulture("en"); }
    }
}
