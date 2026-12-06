using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using AccessText = Avalonia.Controls.Primitives.AccessText;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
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
/// GitHub #271: pictures of the app in Persian, drawn as the app draws them (Inter for Latin,
/// the bundled Vazirmatn for Persian through ScriptFonts, App.axaml's AutoTextDirection): Settings
/// at 100 % and at Interface Size 200 %, the album page, the sidebar, a confirmation dialog and the
/// song and album menus. Real Skia only: NOCTIS_TEST_SKIA=1 and NOCTIS_FA_SHOTS=&lt;folder&gt;
/// (NOCTIS_FA_SHOTS_CULTURE to draw another language the same way). Never sent anywhere.
/// </summary>
[Collection("Album card song count")]
public class PersianUiShotsTests
{
    private const string InterSemiBold = "avares://Noctis.UI/Assets/Fonts/Inter-SemiBold.ttf#Inter SemiBold";
    private readonly ITestOutputHelper _o;
    public PersianUiShotsTests(ITestOutputHelper o) => _o = o;

    private static void EnsureAppStyles()
    {
        var app = Application.Current!;
        app.Resources["InterSemiBold"] = new FontFamily(InterSemiBold);
        if (!app.Resources.TryGetResource("HeartFillIcon", null, out _))
        {
            app.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
            app.Styles.Add(new StyleInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Styles.axaml") });
        }
        // App.axaml's TextBlock style (the test app does not load App.axaml).
        if (!app.Styles.OfType<Style>().Any(s => s.Setters.OfType<Setter>().Any(x => x.Property == AutoTextDirection.IsEnabledProperty)))
        {
            app.Styles.Add(new Style(x => x.OfType<TextBlock>()) { Setters = { new Setter(AutoTextDirection.IsEnabledProperty, true) } });
            app.Styles.Add(new Style(x => x.OfType<AccessText>()) { Setters = { new Setter(AutoTextDirection.IsEnabledProperty, true) } });
        }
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

    private static void Wait(System.Threading.Tasks.Task task)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (!task.IsCompleted && DateTime.UtcNow < deadline) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(2); }
        Dispatcher.UIThread.RunJobs();
    }

    private void Save(Window window, string dir, string name)
    {
        var path = Path.Combine(dir, name + ".png");
        window.CaptureRenderedFrame()!.Save(path);
        _o.WriteLine(path);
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
        Save(window, dir, name);
        // What the pictures show, in words: each Persian text's direction and where its first character is drawn.
        foreach (var t in window.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && TextDirection.FirstStrong(t.Text) == FlowDirection.RightToLeft).Take(60))
        {
            var first = t.TranslatePoint(new Point(t.TextLayout.HitTestTextPosition(0).X, 0), window)!.Value.X;
            var bounds = t.TranslatePoint(new Point(0, 0), window)!.Value.X;
            var faces = string.Join(",", t.TextLayout.TextLines.SelectMany(l => l.TextRuns).OfType<Avalonia.Media.TextFormatting.ShapedTextRun>()
                .Where(r => r.Text.ToString().Any(ch => ch is >= '؀' and <= 'ۿ'))
                .Select(r => r.GlyphRun.GlyphTypeface.FamilyName + " " + (int)r.GlyphRun.GlyphTypeface.Weight).Distinct());
            _o.WriteLine($"  {name}: {t.GetType().Name} {t.FlowDirection} first@{first:0} left@{bounds:0} w{t.Bounds.Width:0} [{faces}] \"{t.Text}\"");
        }
        window.Close();
    }

    [AvaloniaFact]
    public void Shots_PersianSurfaces()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_FA_SHOTS");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        var culture = Environment.GetEnvironmentVariable("NOCTIS_FA_SHOTS_CULTURE") is { Length: > 0 } c ? c : "fa";
        Directory.CreateDirectory(dir);
        EnsureAppStyles();

        PersianLyricsFontTests.WithFontManager(PersianLyricsFontTests.SkiaFontManager(ScriptFonts.Options()), () =>
        {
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

                var albumId = Guid.NewGuid();
                var tracks = Enumerable.Range(0, 9).Select(i => new Track
                {
                    Id = Guid.NewGuid(), Title = i % 3 == 0 ? $"چاپار {i + 1}" : $"Night Song {i + 1}", Artist = "محسن چاوشی", AlbumArtist = "محسن چاوشی",
                    Album = "امیر بی‌گزند", AlbumId = albumId, Year = 2019, TrackNumber = i + 1, ReleaseDate = "2019-03-21",
                    Duration = TimeSpan.FromSeconds(200 + i * 17), FilePath = $"C:/m/{i}.flac", Genre = "Pop",
                }).ToList();
                var album = new Album
                {
                    Id = albumId, Name = "امیر بی‌گزند", Artist = "محسن چاوشی", Year = 2019, Genre = "Pop",
                    TrackCount = tracks.Count, TotalDuration = TimeSpan.FromTicks(tracks.Sum(t => t.Duration.Ticks)), Tracks = tracks,
                };
                var lib = new FakeLibraryService();
                lib.TrackList.AddRange(tracks);
                ((List<Album>)lib.Albums).Add(album);
                lib.ArtistList.Add(new Artist { Id = Guid.NewGuid(), Name = "محسن چاوشی" });
                var testPersistence = new TestPersistenceService();
                var player = new PlayerViewModel(new FakeAudioPlayer(), lib, testPersistence, new FakeAnimatedCoverService());
                var sidebar = new SidebarViewModel(testPersistence, lib) { TopBar = new TopBarViewModel() };
                sidebar.Playlists.Add(new Playlist { Name = "Night Drive", TrackIds = tracks.Select(t => t.Id).ToList() });
                sidebar.SidebarRows.Add(new PlaylistNavItem { Label = "سفر جاده‌ای", PlaylistId = Guid.NewGuid() });

                Shot(dir, $"{culture}-album", new AlbumDetailView { DataContext = new AlbumDetailViewModel(album, player, testPersistence, lib, sidebar, null!) }, 1300, 900);
                sidebar.IsExpanded = true;
                Shot(dir, $"{culture}-sidebar", new SidebarView { DataContext = sidebar }, 300, 900);
                Shot(dir, $"{culture}-sidebar-200", new SidebarView { DataContext = sidebar }, 600, 1800, 2);

                var root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
                var settings = new SettingsViewModel(new PersistenceService(root), lib, new StatisticsNumbersTests.History(Array.Empty<PlayHistoryEvent>()));
                Wait(settings.LoadAsync());
                // The Language picker, as the user leaves it: this also switches the app's language.
                settings.LanguageChoice = settings.LanguageOptions.First(o => o.Code == culture);
                foreach (var (tab, label) in new[] { (SettingsViewModel.TabGeneral, "general"), (SettingsViewModel.TabPlayer, "player") })
                {
                    Shot(dir, $"{culture}-settings-{label}", new SettingsView { DataContext = settings }, 1200, 1400, 1, () => settings.SelectedSettingsTab = tab);
                    Shot(dir, $"{culture}-settings-{label}-200", new SettingsView { DataContext = settings }, 1600, 1400, 2, () => settings.SelectedSettingsTab = tab);
                }

                var dialog = new ConfirmationDialog(Loc.T("Main.DropCreatePlaylistConfirm", "سفر", 12, 3)) { RequestedThemeVariant = ThemeVariant.Dark };
                dialog.Show();
                Pump(900);
                Save(dialog, dir, $"{culture}-dialog");
                dialog.Close();

                var none = new RelayCommand<object?>(_ => { });
                var trackMenu = new TrackContextMenuBuilder();
                trackMenu.Build(Loc.T("LibraryAlbums.RemoveFromLibrary"), null, new Border(), v2: true);
                trackMenu.Bind(tracks[0], none, none, none, none, none, none, none, none, none, none,
                    convertCommand: none, scanReplayGainCommand: none, startRadioCommand: none, snoozeCommand: none, rateCommand: none,
                    fetchLyricsCommand: none, lyricsStudioCommand: none, removeLyricsCommand: none, sendToFolderCommand: none,
                    viewAlbumCommand: none, viewArtistCommand: none);
                var albumMenu = new AlbumContextMenuBuilder();
                albumMenu.Build(Loc.T("LibraryAlbums.RemoveFromLibrary"), new Border(), v2: true, removeIsDanger: true);
                albumMenu.Bind(album, none, none, none, none, none, none, none, none, none, convertCommand: none, scanReplayGainCommand: none);
                albumMenu.BindFindLyrics(album, none);
                var row = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 24, Margin = new Thickness(16) };
                row.Children.Add(trackMenu.Menu);
                row.Children.Add(albumMenu.Menu);
                Shot(dir, $"{culture}-menus", row, 900, 1000);
            }
            finally
            {
                Loc.Instance.SetCulture("en");
                Album.SetDurationText(null);
                Album.SetDisplayTextFormats(null, null);
                foreach (var layer in host.Resources.MergedDictionaries.OfType<ResourceLayer>().ToList())
                    host.Resources.MergedDictionaries.Remove(layer);
                host.RequestedThemeVariant = oldVariant;
            }
        });
    }
}
