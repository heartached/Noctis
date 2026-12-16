using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using ToggleButton = Avalonia.Controls.Primitives.ToggleButton;
using Track = Noctis.Models.Track;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Mobile.ViewModels;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #308: pictures of the main screens in Dutch at Interface Size 100 % and 200 % (Home,
/// Songs, an album, an artist, every Settings page, the player bar and its menu, the sidebar)
/// and of the phone's pages, plus a list of every text drawn cut off ("…"), wider than its box,
/// or wrapped inside a button, so a long Dutch word can be shortened. Real Skia only:
/// NOCTIS_TEST_SKIA=1 and NOCTIS_NL_SHOTS=&lt;folder&gt; (NOCTIS_NL_SHOTS_CULTURE draws another
/// language the same way). Never sent anywhere.
/// </summary>
[Collection("Album card song count")]
public class DutchUiShotsTests
{
    private readonly ITestOutputHelper _o;
    private readonly List<string> _report = new();
    public DutchUiShotsTests(ITestOutputHelper o) => _o = o;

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

    private static void Wait(Task task)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (!task.IsCompleted && DateTime.UtcNow < deadline) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(2); }
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>Every visible text that is cut off, wider than its box, or wrapped inside a button.</summary>
    private void Check(string name, Visual root)
    {
        foreach (var t in root.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && !string.IsNullOrWhiteSpace(t.Text) && t.Bounds.Width > 0))
        {
            var lines = t.TextLayout.TextLines;
            var trimmed = lines.Any(l => l.HasCollapsed);
            var wide = t.TextWrapping == TextWrapping.NoWrap && t.TextTrimming == TextTrimming.None
                && t.TextLayout.WidthIncludingTrailingWhitespace > t.Bounds.Width + 1.5;
            var inButton = t.FindAncestorOfType<Button>() != null || t.FindAncestorOfType<ToggleButton>() != null || t.FindAncestorOfType<MenuItem>() != null;
            var wrapped = inButton && lines.Count > 1;
            // Drawn past the right edge of the nearest clipping box (a list cell, a card): cut off
            // without an ellipsis.
            var clipped = false;
            if (t.GetVisualAncestors().OfType<Visual>().FirstOrDefault(a => a.ClipToBounds && a is not Avalonia.Controls.Presenters.ScrollContentPresenter) is { } clip
                && t.TranslatePoint(default, clip) is { } at)
                clipped = at.X + Math.Min(t.Bounds.Width, t.TextLayout.WidthIncludingTrailingWhitespace) > clip.Bounds.Width + 1.5;
            if (trimmed || wide || wrapped || clipped)
                _report.Add($"{name}\t{(trimmed ? "CUT" : wide ? "WIDE" : clipped ? "CLIP" : "WRAP")}\tw{t.Bounds.Width:0}\t{t.Text!.Replace('\n', ' ')}");
        }
    }

    private void Shot(string dir, string name, Control content, double width, double height, double scale = 1, Action? ready = null)
    {
        var surface = new Border { Child = content };
        surface.Bind(Border.BackgroundProperty, surface.GetResourceObservable("AppMainBackground"));
        Control root = scale == 1 ? surface : new LayoutTransformControl { LayoutTransform = new ScaleTransform(scale, scale), Child = surface };
        var window = new Window { Width = width, Height = height, Content = root, RequestedThemeVariant = ThemeVariant.Dark };
        window.Show();
        Pump(400);
        ready?.Invoke();
        Pump(900);
        var path = Path.Combine(dir, name + ".png");
        window.CaptureRenderedFrame()!.Save(path);
        Check(name, window);
        _o.WriteLine(path);
        window.Close();
    }

    private static Track Song(Guid albumId, string album, string artist, int i) => new()
    {
        Id = Guid.NewGuid(), Title = i % 3 == 0 ? $"Zomernacht {i + 1}" : $"Night Song {i + 1}", Artist = artist, AlbumArtist = artist,
        Album = album, AlbumId = albumId, Year = 2019, TrackNumber = i + 1, DiscNumber = 1, ReleaseDate = "2019-03-21",
        Duration = TimeSpan.FromSeconds(200 + i * 17), FilePath = $"C:/m/{album}/{i}.flac", Genre = "Nederpop",
        SampleRate = 96000, BitsPerSample = 24, Codec = "Flac Audio", PlayCount = 12 - i, DateAdded = DateTime.Now.AddDays(-i),
    };

    [AvaloniaFact]
    public void Shots_DutchSurfaces()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_NL_SHOTS");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        var culture = Environment.GetEnvironmentVariable("NOCTIS_NL_SHOTS_CULTURE") is { Length: > 0 } c ? c : "nl";
        Directory.CreateDirectory(dir);
        ArtistOverviewShotsTests.EnsureAppStyles();

        var host = Application.Current!;
        var oldVariant = host.RequestedThemeVariant;
        var app = new Noctis.App { ThemeHost = host };
        try
        {
            app.SetAccent("#C2185B");
            app.SetTheme(Noctis.App.ThemeGray);
            Loc.Instance.SetCulture(culture);
            Album.SetDurationText(Loc.T);
            Album.SetDisplayTextFormats(n => Loc.Plural("Count.Tracks", n), MainWindowViewModel.LocalizedReleaseKind);
            Album.SetSongCountFormat(n => Loc.Plural("Count.Songs", n));

            var lib = new FakeLibraryService();
            var albums = new List<Album>();
            foreach (var (name, artist) in new[] { ("Licht en donker", "Racoon"), ("Kleine dingen", "Typhoon"), ("Avond", "Boudewijn de Groot") })
            {
                var id = Guid.NewGuid();
                var tracks = Enumerable.Range(0, 9).Select(i => Song(id, name, artist, i)).ToList();
                albums.Add(new Album
                {
                    Id = id, Name = name, Artist = artist, Year = 2019, Genre = "Nederpop", TrackCount = tracks.Count,
                    TotalDuration = TimeSpan.FromTicks(tracks.Sum(t => t.Duration.Ticks)), Tracks = tracks,
                });
                lib.TrackList.AddRange(tracks);
                lib.ArtistList.Add(new Artist { Id = Guid.NewGuid(), Name = artist });
            }
            ((List<Album>)lib.Albums).AddRange(albums);
            var album = albums[0];
            var persistence = new TestPersistenceService();
            var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
            foreach (var t in lib.TrackList.Take(8)) player.History.Add(t);
            player.CurrentTrack = album.Tracks![0];
            player.Duration = album.Tracks[0].Duration;
            var sidebar = new SidebarViewModel(persistence, lib) { TopBar = new TopBarViewModel() };
            sidebar.Playlists.Add(new Playlist { Name = "Autorit", TrackIds = album.Tracks.Select(t => t.Id).ToList() });

            foreach (var (scale, w, h, tag) in new[] { (1.0, 1440.0, 900.0, "100"), (2.0, 1920.0, 1080.0, "200") })
            {
                var home = new HomeViewModel(player, lib, sidebar);
                Wait(home.RefreshAsync());
                Shot(dir, $"{culture}-home-{tag}", new HomeView { DataContext = home }, w, h, scale);

                var songs = new LibrarySongsViewModel(lib, player, sidebar, persistence) { IsActive = true };
                Shot(dir, $"{culture}-songs-{tag}", new LibrarySongsView { DataContext = songs }, w, h, scale);

                Shot(dir, $"{culture}-album-{tag}", new AlbumDetailView { DataContext = new AlbumDetailViewModel(album, player, persistence, lib, sidebar, null!) }, w, h, scale);

                var artistVm = new ArtistDetailViewModel(album.Artist, lib, player);
                Shot(dir, $"{culture}-artist-{tag}", new ArtistDetailView { DataContext = artistVm }, w, h, scale, () =>
                {
                    var about = ArtistOverviewShotsTests.FullAbout();
                    about.Name = album.Artist;
                    artistVm.About = about;
                    artistVm.IsAboutLoading = false;
                });

                sidebar.IsExpanded = true;
                Shot(dir, $"{culture}-sidebar-{tag}", new SidebarView { DataContext = sidebar }, 300 * scale, h, scale);

                // The player bar, and under it every menu its buttons open, laid out flat.
                var bar = new PlaybackBarView { DataContext = player, CompactWhenLyricsPageActive = false };
                var menus = new WrapPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Margin = new Thickness(16) };
                var page = new DockPanel();
                DockPanel.SetDock(bar, Avalonia.Controls.Dock.Top);
                page.Children.Add(bar);
                page.Children.Add(menus);
                Shot(dir, $"{culture}-playerbar-{tag}", page, w, h * 1.6, scale, () =>
                {
                    foreach (var button in bar.GetVisualDescendants().OfType<Button>().Where(b => b.Flyout is MenuFlyout).ToList())
                    {
                        var flyout = (MenuFlyout)button.Flyout!;
                        var items = flyout.Items.OfType<Control>().ToList();
                        flyout.Items.Clear();
                        var presenter = new MenuFlyoutPresenter { Margin = new Thickness(0, 0, 16, 16), VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top };
                        foreach (var item in items) presenter.Items.Add(item);
                        menus.Children.Add(presenter);
                    }
                });

                var root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
                var settings = new SettingsViewModel(new PersistenceService(root), lib, new StatisticsNumbersTests.History(Array.Empty<PlayHistoryEvent>()));
                Wait(settings.LoadAsync());
                settings.LanguageChoice = settings.LanguageOptions.First(o => o.Code == culture);
                foreach (var tab in new[]
                {
                    SettingsViewModel.TabGeneral, SettingsViewModel.TabAppearance, SettingsViewModel.TabPlayer, SettingsViewModel.TabAudio,
                    SettingsViewModel.TabLyrics, SettingsViewModel.TabLibrary, SettingsViewModel.TabAccountDevices, SettingsViewModel.TabIntegrations,
                    SettingsViewModel.TabPlugins, SettingsViewModel.TabShortcuts, SettingsViewModel.TabStatistics, SettingsViewModel.TabAdvanced,
                    SettingsViewModel.TabAbout,
                })
                {
                    var label = tab.Replace(" & ", "-").ToLowerInvariant();
                    Shot(dir, $"{culture}-settings-{label}-{tag}", new SettingsView { DataContext = settings }, w, 3600 * scale, scale, () => settings.SelectedSettingsTab = tab);
                }
            }
        }
        finally
        {
            Loc.Instance.SetCulture("en");
            Album.SetDurationText(null);
            Album.SetDisplayTextFormats(null, null);
            Album.SetSongCountFormat(null);
            foreach (var layer in host.Resources.MergedDictionaries.OfType<ResourceLayer>().ToList())
                host.Resources.MergedDictionaries.Remove(layer);
            host.RequestedThemeVariant = oldVariant;
            File.WriteAllLines(Path.Combine(dir, $"{culture}-desktop-text-report.tsv"), _report);
        }
    }

    [AvaloniaFact]
    public async Task Shots_DutchPhone()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_NL_SHOTS");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        var culture = Environment.GetEnvironmentVariable("NOCTIS_NL_SHOTS_CULTURE") is { Length: > 0 } c ? c : "nl";
        Directory.CreateDirectory(dir);
        var app = Application.Current!;
        app.Resources["InterSemiBold"] = FontFamily.Default;
        try { FontManager.Current.AddFontCollection(new Avalonia.Fonts.Inter.InterFontCollection()); }
        catch (ArgumentException) { }
        ArtistOverviewShotsTests.EnsureAppStyles();
        var theme = new Noctis.Mobile.Services.MobileTheme();
        theme.Apply(app, "Dark", Noctis.Mobile.Services.MobileTheme.DefaultAccent);

        var albumId = Guid.NewGuid();
        var tracks = Enumerable.Range(0, 12).Select(i => Song(albumId, "Licht en donker", "Racoon", i)).ToArray();
        var albums = new[] { new Album { Id = albumId, Name = "Licht en donker", Artist = "Racoon", Year = 2019, Tracks = tracks.ToList(), TrackCount = tracks.Length } };
        using var rig = MobileFixtures.MakeRig(tracks, albums);
        Loc.Instance.SetCulture(culture);
        var window = MobileFixtures.Mount(rig.Shell, out var view, 412, 1900);
        try
        {
            void Save(string name)
            {
                Pump(300);
                Noctis.Mobile.Views.Motion.FinishAll();
                window.UpdateLayout();
                Pump(200);
                window.CaptureRenderedFrame()!.Save(Path.Combine(dir, $"{culture}-phone-{name}.png"));
                Check($"phone-{name}", window);
            }
            Save("home");
            rig.Shell.OpenSongsCommand.Execute(null); Save("songs");
            rig.Shell.OpenAlbumsCommand.Execute(null); Save("albums");
            rig.Shell.OpenArtistsCommand.Execute(null); Save("artists");
            rig.Shell.OpenPlaylistsCommand.Execute(null); Save("playlists");
            rig.Shell.OpenSettingsCommand.Execute(null);
            var settings = (SettingsPageViewModel)rig.Shell.CurrentPage!;
            await settings.Loaded;
            Save("settings");
            foreach (var pane in Enum.GetValues<SettingsPane>().Where(p => p != SettingsPane.Main))
            {
                settings.Pane = pane;
                Save($"settings-{pane}");
            }
            settings.Pane = SettingsPane.Main;
            Pump(300);
            rig.Shell.OpenAccountCommand.Execute(null); Save("account");
        }
        finally
        {
            window.Close();
            Loc.Instance.SetCulture("en");
            File.WriteAllLines(Path.Combine(dir, $"{culture}-phone-text-report.tsv"), _report);
        }
    }
}
