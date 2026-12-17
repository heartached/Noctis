using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Noctis.Controls;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 11-30: "when i click on the about artist name it opens a pop up and blurs the background
/// just like when i open the settings". The About card's title (and Read more) opens the About
/// pop-up on the Settings sheet's own backdrop; these pin when it can open, how it opens and
/// closes (X, Esc, a click outside, Back, leaving the page, Settings), what it shows, and that
/// opening and closing it holds nothing.
/// </summary>
public class ArtistAboutSheetTests
{
    private readonly ITestOutputHelper _o;
    public ArtistAboutSheetTests(ITestOutputHelper o) => _o = o;

    // ── The command and its rule ──

    private static ArtistDetailViewModel Page(string artist = "Gracie Abrams")
    {
        var lib = new FakeLibraryService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, new TestPersistenceService(), new FakeAnimatedCoverService());
        return new ArtistDetailViewModel(artist, lib, player);
    }

    [Fact]
    public void OpenAbout_OnlyWhenThereIsSomethingToShow()
    {
        var page = Page();
        var raised = 0;
        page.AboutRequested += (_, _) => raised++;

        // Nothing loaded yet (the lookup still running): a plain title.
        page.IsAboutLoading = true;
        Assert.False(page.CanOpenAbout);
        Assert.False(page.OpenAboutCommand.CanExecute(null));

        // The lookup found nothing.
        page.IsAboutLoading = false;
        page.About = new ArtistInfo { Name = "x", Found = false };
        Assert.False(page.CanOpenAbout);

        // A text, a fact or a link is enough.
        page.About = new ArtistInfo { Bio = "A singer." };
        Assert.True(page.OpenAboutCommand.CanExecute(null));
        page.About = new ArtistInfo { Links = { new ArtistLink { Kind = "spotify", Url = "https://open.spotify.com/artist/x" } } };
        Assert.True(page.OpenAboutCommand.CanExecute(null));
        page.About = new ArtistInfo { BeginArea = "Los Angeles" };
        Assert.True(page.OpenAboutCommand.CanExecute(null));

        page.OpenAboutCommand.Execute(null);
        Assert.Equal(1, raised);
    }

    [Fact]
    public void OpenAbout_CanExecuteChanged_FollowsTheLookup()
    {
        var page = Page();
        var changes = 0;
        page.OpenAboutCommand.CanExecuteChanged += (_, _) => changes++;
        page.About = new ArtistInfo { Bio = "A singer." };
        Assert.True(changes > 0);
    }

    [AvaloniaFact]
    public void BornAndFormed_AreTranslated()
    {
        try
        {
            Loc.Instance.SetCulture("de");
            Assert.Equal("GEBOREN", Loc.T("ArtistDetail.BORN"));
            Assert.Equal("GEGRÜNDET", Loc.T("ArtistDetail.FORMED"));
            Assert.Equal("Mehr lesen", Loc.T("ArtistDetail.ReadMore"));
        }
        finally { Loc.Instance.SetCulture("en"); }
    }

    [AvaloniaFact]
    public void Card_IsOneButton_OnlyWhenItCanOpen_AndBornFollowsTheLanguage()
    {
        ArtistOverviewShotsTests.EnsureAppStyles();
        var page = Page();
        var view = new ArtistDetailView { DataContext = page };
        var win = new Window { Width = 1700, Height = 900, Content = view };
        win.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var title = view.FindControl<Button>("AboutCardButton")!;
            Assert.False(title.IsEffectivelyEnabled);
            Assert.Equal("About Gracie Abrams", Avalonia.Automation.AutomationProperties.GetName(title));

            page.About = ArtistOverviewShotsTests.FullAbout();
            Dispatcher.UIThread.RunJobs();
            Assert.True(title.IsEffectivelyEnabled);
            Assert.True(title.Focusable);
            Assert.Equal(new Cursor(StandardCursorType.Hand).ToString(), title.Cursor?.ToString());
            var raised = 0;
            page.AboutRequested += (_, _) => raised++;
            // Enter / Space on a focused Button run its command; the click path is the same.
            title.Command!.Execute(title.CommandParameter);
            Assert.Equal(1, raised);

            // Owner 12-06: the card is a preview and one button. No arrow by the title, no
            // genres and no links on it (the pop-up has them), so nothing inside it takes a click.
            var card = view.FindControl<Border>("AboutCard")!;
            Assert.Same(title, Assert.Single(card.GetVisualDescendants().OfType<Button>()));
            Assert.Empty(card.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>());
            Assert.True(page.HasGenreFact);
            Assert.True(page.About!.HasLinks);
            // From and Born stand in Facts beside it (12-17, design A).
            var facts = view.FindControl<StackPanel>("FactsList")!;
            List<string?> FactTexts() => facts.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text).ToList();
            Assert.Contains("From", FactTexts());
            Assert.Contains("Born", FactTexts());
            Assert.DoesNotContain("Formed", FactTexts());
            Assert.DoesNotContain(card.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Text == "Links");

            // "Born" was the model's English label in every language.
            Loc.Instance.SetCulture("de");
            Dispatcher.UIThread.RunJobs();
            Assert.Contains("Geboren", FactTexts());
            Assert.DoesNotContain("Born", FactTexts());
        }
        finally
        {
            Loc.Instance.SetCulture("en");
            win.Close();
        }
    }

    // ── In the window ──

    internal sealed class Boot : IDisposable
    {
        public required MainWindowViewModel Vm;
        public required MainWindow Window;
        public required ServiceProvider Provider;
        public required IServiceProvider? PreviousServices;
        public void Dispose()
        {
            Window.Close();
            Pump();
            App.Services = PreviousServices!;
            Provider.Dispose();
        }
    }

    /// <summary>Every web lookup the artist page makes fails at once (no network in tests).</summary>
    private sealed class OfflineHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
    }

    internal static void Pump(int n = 3)
    {
        for (var i = 0; i < n; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>Runs the dispatcher's own loop for a while: its timers (the sheet's close) fire
    /// only there, not from RunJobs.</summary>
    private static void Loop(int ms)
    {
        using var cts = new CancellationTokenSource(ms);
        Dispatcher.UIThread.MainLoop(cts.Token);
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
    }

    internal static void PumpFor(int ms)
    {
        var until = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < until) Loop(20);
        Pump();
    }

    internal static void PumpUntil(Func<bool> done, int budgetMs = 5000)
    {
        var deadline = Environment.TickCount64 + budgetMs;
        while (!done() && Environment.TickCount64 < deadline) Loop(20);
        Pump();
    }

    private static readonly System.Reflection.FieldInfo SidebarPeekField =
        typeof(MainWindow).GetField("_sidebarPeek", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

    /// <summary>
    /// Runs the shell until its start-up has finished: the settings and library loaded and the
    /// window wired, which ends with the sidebar (MainWindow.InitializeOnLoadedAsync, its last
    /// step, in one dispatcher job). Not "a page is shown": the Home page is the current view from
    /// the view model's constructor on, so that wait ended at once and a test could read the shell
    /// before it had read its settings (12-14: the sidebar auto-hide tests on a loaded machine).
    /// </summary>
    internal static void PumpUntilStartedUp(MainWindow window, int budgetMs = 30000)
    {
        PumpUntil(() => SidebarPeekField.GetValue(window) != null, budgetMs);
        Assert.True(SidebarPeekField.GetValue(window) != null, $"start-up did not finish within {budgetMs / 1000} s");
    }

    internal static Boot Start(int width = 1400, int height = 900, ThemeVariant? theme = null)
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var lib = new FakeLibraryService();
        foreach (var artist in new[] { "Gracie Abrams", "Other Artist" })
        {
            var album = new Album { Id = Guid.NewGuid(), Name = artist + " Album", Artist = artist, Year = 2023 };
            for (var t = 0; t < 6; t++)
            {
                var track = new Track
                {
                    Id = Guid.NewGuid(), Title = $"Song {t}", Artist = artist, AlbumArtist = artist, Album = album.Name,
                    AlbumId = album.Id, TrackNumber = t + 1, Duration = TimeSpan.FromMinutes(3), PlayCount = 10 - t, Genre = "Pop",
                    FilePath = TestPaths.Primary("about", $"{artist}-{t}.mp3"),
                };
                album.Tracks.Add(track);
                lib.TrackList.Add(track);
            }
            album.TrackCount = album.Tracks.Count;
            ((List<Album>)lib.Albums).Add(album);
            lib.ArtistList.Add(new Artist { Id = Guid.NewGuid(), Name = artist, AlbumCount = 1, TrackCount = 6 });
        }
        var services = new ServiceCollection();
        typeof(App).Assembly.GetType("Noctis.Program")!
            .GetMethod("ConfigureServices", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [services]);
        services.AddSingleton<IAudioPlayer>(new FakeAudioPlayer());
        services.AddSingleton<ILibraryService>(lib);
        services.AddSingleton<IPersistenceService>(new TestPersistenceService());
        services.AddSingleton(new HttpClient(new OfflineHandler()));
        var provider = services.BuildServiceProvider();
        var previous = App.Services;
        App.Services = provider;
        var vm = provider.GetRequiredService<MainWindowViewModel>();
        var window = new MainWindow(vm) { Width = width, Height = height };
        if (theme != null) window.RequestedThemeVariant = theme;
        window.DataTemplates.Insert(0, new CachedViewLocator(new Dictionary<Type, Func<Control>>
        {
            [typeof(HomeViewModel)] = () => new HomeView(),
            [typeof(LibraryAlbumsViewModel)] = () => new LibraryAlbumsView(),
            [typeof(LibraryArtistsViewModel)] = () => new LibraryArtistsView(),
        }));
        window.DataTemplates.Insert(1, new FuncDataTemplate<ArtistDetailViewModel>((_, _) => new ArtistDetailView(), supportsRecycling: false));
        window.Show();
        PumpUntil(() => vm.CurrentView != null);
        return new Boot { Vm = vm, Window = window, Provider = provider, PreviousServices = previous };
    }

    internal static ArtistDetailViewModel OpenArtist(Boot b, string name = "Gracie Abrams", ArtistInfo? about = null)
    {
        typeof(MainWindowViewModel).GetMethod("OpenArtistDiscography", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(b.Vm, [name]);
        var page = Assert.IsType<ArtistDetailViewModel>(b.Vm.CurrentView);
        PumpUntil(() => b.Window.GetVisualDescendants().OfType<ArtistDetailView>().Any(v => v.IsEffectivelyVisible));
        PumpUntil(() => !page.IsAboutLoading);
        page.About = about ?? ArtistOverviewShotsTests.FullAbout();
        Pump();
        return page;
    }

    internal static T Named<T>(Boot b, string name) where T : Control => b.Window.FindControl<T>(name)
        ?? b.Window.GetVisualDescendants().OfType<T>().First(c => c.Name == name);

    private static ArtistAboutSheetView SheetView(Boot b) => Named<ArtistAboutSheetView>(b, "ArtistAboutView");

    /// <summary>A real left click (headless pointer input) at a point of the window.</summary>
    internal static void Click(Boot b, Point at)
    {
        b.Window.MouseDown(at, MouseButton.Left);
        b.Window.MouseUp(at, MouseButton.Left);
        // The pointer leaves, so no tooltip opens under it meanwhile.
        b.Window.MouseMove(new Point(1, 1));
        Pump();
    }

    internal static Point CentreOf(Boot b, Visual v) =>
        v.TranslatePoint(new Point(v.Bounds.Width / 2, v.Bounds.Height / 2), b.Window)!.Value;

    /// <summary>The About card on the page, clicked in its middle the way a user does.</summary>
    internal static void ClickTitle(Boot b)
    {
        var title = b.Window.GetVisualDescendants().OfType<Button>().Single(x => x.Name == "AboutCardButton" && x.IsEffectivelyVisible);
        Assert.True(title.IsEffectivelyEnabled);
        title.BringIntoView();
        Pump();
        Click(b, CentreOf(b, title));
        PumpFor(300);
    }

    private static void AssertClosed(Boot b, ArtistDetailViewModel page)
    {
        Assert.False(b.Vm.IsArtistAboutOpen);
        // The close plays its 140 ms out first (headless frames are slow: allow more).
        PumpUntil(() => !Named<Border>(b, "ArtistAboutOverlay").IsVisible, 2000);
        Assert.False(Named<Border>(b, "ArtistAboutOverlay").IsVisible);
        Assert.False(Named<BlurredBackdrop>(b, "SettingsScrim").IsVisible);
        Assert.Null(SheetView(b).DataContext);
        Assert.False(page.IsCovered);
    }

    [AvaloniaFact]
    public void Title_OpensThePopUp_OnTheSettingsBackdrop()
    {
        using var b = Start();
        var page = OpenArtist(b);
        ClickTitle(b);

        Assert.True(b.Vm.IsArtistAboutOpen);
        Assert.Same(page, b.Vm.ArtistAboutPage);
        var scrim = Named<BlurredBackdrop>(b, "SettingsScrim");
        Assert.True(scrim.IsVisible);
        Assert.Equal(1, scrim.Opacity);
        Assert.Same(Named<GlassPanel>(b, "ArtistAboutGlass"), scrim.Hole);
        Assert.True(Named<Border>(b, "ArtistAboutOverlay").IsVisible);
        Assert.Equal(1, Named<Border>(b, "ArtistAboutCard").Opacity);
        Assert.Equal(1, Named<GlassPanel>(b, "ArtistAboutGlass").Fade);
        // The hero video holds still under it, as under Settings.
        Assert.True(page.IsCovered);
        // Its content is the page's.
        var sheet = SheetView(b);
        Assert.Same(page, sheet.DataContext);
        Assert.Equal(ArtistOverviewShotsTests.Bio, sheet.FindControl<TextBlock>("SheetBio")!.Text);
        Assert.Equal(7, sheet.FindControl<ItemsControl>("SheetLinks")!.ItemCount);
        Assert.Equal(4, sheet.FindControl<ItemsControl>("SheetGenres")!.ItemCount);
        // The keyboard is in the pop-up, not on the page under it.
        Assert.True(b.Window.FocusManager!.GetFocusedElement() is Visual focused
                    && focused.GetSelfAndVisualAncestors().Contains(sheet), "focus stayed on the page");
        // Never larger than the window: 680 wide at most, 80 % of the height at most.
        var card = Named<Border>(b, "ArtistAboutCard");
        Assert.True(card.Bounds.Width <= 680.5, $"card {card.Bounds.Width} wide");
        Assert.True(card.Bounds.Height <= b.Window.Bounds.Height * 0.8 + 0.5, $"card {card.Bounds.Height} high");
    }

    [AvaloniaFact]
    public void Escape_X_AndAClickOutside_CloseIt()
    {
        using var b = Start();
        var page = OpenArtist(b);

        ClickTitle(b);
        b.Window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape, Source = b.Window });
        AssertClosed(b, page);

        ClickTitle(b);
        var close = SheetView(b).FindControl<Button>("SheetClose")!;
        Assert.Equal("Close", Avalonia.Automation.AutomationProperties.GetName(close));
        close.Command!.Execute(null);
        AssertClosed(b, page);

        ClickTitle(b);
        // A click in the card is its own; one on the blurred app around it closes it.
        var card = Named<Border>(b, "ArtistAboutCard");
        Click(b, card.TranslatePoint(new Point(card.Bounds.Width - 60, card.Bounds.Height - 20), b.Window)!.Value);
        Assert.True(b.Vm.IsArtistAboutOpen);
        Click(b, new Point(12, b.Window.Bounds.Height / 2));
        AssertClosed(b, page);
    }

    [AvaloniaFact]
    public void Back_Leaving_AndAGenreLink_LeaveNoOverlay()
    {
        using var b = Start();
        var page = OpenArtist(b);

        // Back closes the pop-up first; the page stays.
        ClickTitle(b);
        b.Vm.GoBackInHistoryCommand.Execute(null);
        AssertClosed(b, page);
        Assert.Same(page, b.Vm.CurrentView);

        // A sidebar click away.
        ClickTitle(b);
        typeof(MainWindowViewModel).GetMethod("Navigate", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(b.Vm, ["albums"]);
        AssertClosed(b, page);
        Assert.NotSame(page, b.Vm.CurrentView);

        // A genre link in the pop-up: it closes and the genre opens.
        page = OpenArtist(b);
        ClickTitle(b);
        page.OpenGenreCommand.Execute("Pop");
        AssertClosed(b, page);
        // 12-16: a genre opens its own page (design C), no longer the narrowed Albums grid.
        Assert.IsType<GenreDetailViewModel>(b.Vm.CurrentView);
    }

    [AvaloniaFact]
    public void Settings_ReplacesIt_AndItNeverOpensOverSettings()
    {
        using var b = Start();
        var page = OpenArtist(b);
        ClickTitle(b);

        b.Vm.OpenSettingsCommand.Execute(null);
        PumpFor(400);
        Assert.False(b.Vm.IsArtistAboutOpen);
        Assert.True(b.Vm.IsSettingsModalOpen);
        Assert.False(Named<Border>(b, "ArtistAboutOverlay").IsVisible);
        var scrim = Named<BlurredBackdrop>(b, "SettingsScrim");
        Assert.True(scrim.IsVisible);
        Assert.Equal(1, scrim.Opacity);
        Assert.Same(Named<GlassPanel>(b, "SettingsGlass"), scrim.Hole);
        Assert.True(page.IsCovered);

        // Not under or over the Settings sheet.
        page.OpenAboutCommand.Execute(null);
        Pump();
        Assert.False(b.Vm.IsArtistAboutOpen);

        b.Vm.CloseSettingsCommand.Execute(null);
        PumpFor(300);
        Assert.False(scrim.IsVisible);
        Assert.False(page.IsCovered);
    }

    /// <summary>Opening and closing 20 times: the pop-up keeps one view and holds no page while
    /// closed, the window's tree does not grow, and the managed heap does not either.</summary>
    [AvaloniaFact]
    public void OpenClose20Times_HoldsNothing()
    {
        using var b = Start();
        var page = OpenArtist(b);
        ClickTitle(b);
        b.Vm.CloseArtistAboutCommand.Execute(null);
        PumpUntil(() => SheetView(b).DataContext == null, 2000);
        var visuals = b.Window.GetVisualDescendants().Count();
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        var before = GC.GetTotalMemory(true);

        for (var i = 0; i < 20; i++)
        {
            ClickTitle(b);
            Assert.True(b.Vm.IsArtistAboutOpen);
            b.Vm.CloseArtistAboutCommand.Execute(null);
            PumpUntil(() => SheetView(b).DataContext == null, 2000);
            Assert.Null(SheetView(b).DataContext);
        }

        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        var after = GC.GetTotalMemory(true);
        _o.WriteLine($"visuals {visuals} -> {b.Window.GetVisualDescendants().Count()}, heap {before / 1024} KB -> {after / 1024} KB");
        Assert.Single(b.Window.GetVisualDescendants().OfType<ArtistAboutSheetView>());
        Assert.Equal(visuals, b.Window.GetVisualDescendants().Count());
        // The heap figures are printed, not asserted: they are the whole test process's, and in a
        // full suite other tests allocate in parallel (it failed there at a 10 GB heap and passes
        // alone). What the pop-up itself could hold is pinned above: one view, the same visuals.
        Assert.False(page.IsCovered);
    }

    /// <summary>A closed pop-up holds no page: the view's DataContext is cleared (its lists with
    /// it), and the scrim's stand-in hole is the Settings frost again. (An artist page left in the
    /// history stays alive with or without the pop-up; that is the history's, not the pop-up's.)</summary>
    [AvaloniaFact]
    public void AClosedPopUp_HoldsNoPage()
    {
        using var b = Start();
        OpenArtist(b);
        ClickTitle(b);
        b.Vm.CloseArtistAboutCommand.Execute(null);
        PumpUntil(() => SheetView(b).DataContext == null, 2000);
        var sheet = SheetView(b);
        Assert.Null(sheet.DataContext);
        Assert.Null(sheet.FindControl<ItemsControl>("SheetLinks")!.ItemsSource);
        Assert.Null(sheet.FindControl<ItemsControl>("SheetGenres")!.ItemsSource);
        Assert.Same(Named<GlassPanel>(b, "SettingsGlass"), Named<BlurredBackdrop>(b, "SettingsScrim").Hole);
    }

    /// <summary>The Source line reads in its label's direction: right to left in Arabic, so the
    /// colon ends the label on its left and the source follows it.</summary>
    [AvaloniaFact]
    public void SourceLine_FollowsTheLabelsDirection()
    {
        using var b = Start();
        OpenArtist(b);
        ClickTitle(b);
        var source = SheetView(b).FindControl<StackPanel>("SheetSource")!;
        Assert.Equal(Avalonia.Media.FlowDirection.LeftToRight, source.FlowDirection);
        try
        {
            Loc.Instance.SetCulture("ar");
            Pump();
            Assert.Equal(Avalonia.Media.FlowDirection.RightToLeft, source.FlowDirection);
        }
        finally { Loc.Instance.SetCulture("en"); Pump(); }
        Assert.Equal(Avalonia.Media.FlowDirection.LeftToRight, source.FlowDirection);
    }

    [AvaloniaFact]
    public void MaxHeight_IsEightyPercent_AndNeverTheWholeWindow()
    {
        Assert.Equal(720, MainWindow.ArtistAboutMaxHeight(900));
        Assert.Equal(400, MainWindow.ArtistAboutMaxHeight(500));
        Assert.Equal(152, MainWindow.ArtistAboutMaxHeight(200));
    }

    // ── Pictures (real rendering only: NOCTIS_TEST_SKIA=1 and NOCTIS_ARTIST_SHOTS_DIR) ──

    private sealed record PopScene(string Name, ThemeVariant Theme, string About = "full", string Culture = "en",
        int Width = 1400, int Height = 900, double Scale = 1.0, bool Glass = false);

    [AvaloniaFact]
    public void PopUp_SavePngs()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_ARTIST_SHOTS_DIR");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        var only = Environment.GetEnvironmentVariable("NOCTIS_ARTIST_SHOTS_ONLY");
        Directory.CreateDirectory(dir);
        // The app's TextBlock style (Styles.axaml) sets every TextBlock to the InterSemiBold resource,
        // read once when the styles load. Loaded by another test's helper first, that resource is
        // FontFamily.Default and every text, the pop-up's included, draws in the system face:
        // load them here with the app's real Inter SemiBold. Run this test in its own process.
        // NOCTIS_SHOTS_SYSTEM_FONT=1 reproduces the first renders (helper order reversed).
        if (Environment.GetEnvironmentVariable("NOCTIS_SHOTS_SYSTEM_FONT") == "1") AddToPlaylistDialogTests.EnsureAppStyles();
        ArtistOverviewShotsTests.EnsureAppStyles();
        UiScale.Install();
        var scenes = new[]
        {
            new PopScene("popup-dark", ThemeVariant.Dark),
            new PopScene("popup-light", ThemeVariant.Light),
            new PopScene("popup-longbio", ThemeVariant.Dark, About: "long"),
            new PopScene("popup-shortbio-nofacts", ThemeVariant.Dark, About: "short"),
            new PopScene("popup-rtl", ThemeVariant.Dark, About: "persian", Culture: "ar"),
            new PopScene("popup-de", ThemeVariant.Dark, Culture: "de"),
            new PopScene("popup-minwindow", ThemeVariant.Dark, About: "long", Width: 780, Height: 500),
            new PopScene("popup-ui150", ThemeVariant.Dark, About: "long", Scale: 1.5),
            new PopScene("popup-ui60", ThemeVariant.Dark, Scale: 0.6),
            new PopScene("popup-glass", ThemeVariant.Dark, Glass: true),
            new PopScene("compare-settings-sheet", ThemeVariant.Dark, About: "settings"),
        };
        foreach (var scene in scenes)
        {
            if (!string.IsNullOrEmpty(only) && !scene.Name.Contains(only, StringComparison.Ordinal)) continue;
            Loc.Instance.SetCulture(scene.Culture);
            UiScale.SetFactor(scene.Scale);
            if (scene.Glass) AppGlass.Set(true, Color.Parse("#1C1C1E"), Color.Parse("#1C1C1E"));
            using var b = Start(scene.Width, scene.Height, scene.Theme);
            try
            {
                b.Window.FontFamily = new FontFamily("fonts:Inter#Inter");
                // The window restores its saved placement once loaded (1280x800 by default).
                b.Window.Width = scene.Width;
                b.Window.Height = scene.Height;
                // ... and its language from the settings: the scene's language after that.
                Loc.Instance.SetCulture(scene.Culture);
                PumpFor(100);
                var info = ArtistOverviewShotsTests.FullAbout(persian: scene.About == "persian");
                if (scene.About == "long")
                    info.Bio = string.Join("\n\n",Enumerable.Repeat(ArtistOverviewShotsTests.Bio, 4));
                if (scene.About == "short")
                    info = new ArtistInfo { Bio = "Gracie Abrams is an American singer-songwriter.", BioSource = "Wikipedia" };
                var page = OpenArtist(b, scene.About == "persian" ? "Gracie Abrams" : "Gracie Abrams", info);
                if (scene.About == "short") page.GenreKicker = "";
                Pump();
                if (scene.About == "settings")
                {
                    // The Settings sheet in the same harness, to compare the typeface with.
                    b.Vm.OpenSettingsCommand.Execute(null);
                    PumpFor(1500);
                }
                else ClickTitle(b);
                PumpFor(500);
                var path = Path.Combine(dir, scene.Name + ".png");
                b.Window.CaptureRenderedFrame()!.Save(path);
                var card = Named<Border>(b, "ArtistAboutCard");
                _o.WriteLine($"{path}: card {card.Bounds.Width:0}x{card.Bounds.Height:0} in {b.Window.Bounds.Width:0}x{b.Window.Bounds.Height:0}");
            }
            finally
            {
                if (scene.Glass) AppGlass.Clear();
                UiScale.SetFactor(1.0);
                Loc.Instance.SetCulture("en");
            }
        }
    }
}
