using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Localization;
using Noctis.Models;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 11-30 (lead review): the album header, the playlist header and the artist page's tiles with
/// their lengths in German and Russian, long enough to stress the widths ("52 Std. 12 Min.").
/// Real Skia only: NOCTIS_TEST_SKIA=1 and NOCTIS_STATS_SHOTS_DIR. Never sent anywhere.
/// </summary>
[Collection("Album card song count")]
public class LocalizedDurationShotsTests
{
    private readonly ITestOutputHelper _o;
    public LocalizedDurationShotsTests(ITestOutputHelper o) => _o = o;

    private static void EnsureAppStyles()
    {
        var app = Application.Current!;
        if (app.Resources.TryGetResource("HeartFillIcon", null, out _)) return;
        app.Resources["InterSemiBold"] = FontFamily.Default;
        app.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
        app.Styles.Add(new StyleInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Styles.axaml") });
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

    [AvaloniaFact]
    public void HeadersAndTiles_GermanAndRussian()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_STATS_SHOTS_DIR");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        EnsureAppStyles();

        var oldCulture = CultureInfo.CurrentCulture;
        var oldUi = CultureInfo.CurrentUICulture;
        try
        {
            Album.SetDurationText(Loc.T);
            foreach (var culture in new[] { "de", "ru" })
            {
                CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
                Loc.Instance.SetCulture(culture);
                AccentTestHarness.WithAccent("#C2185B", ThemeVariant.Dark, () =>
                {
                    var albumId = Guid.NewGuid();
                    var tracks = Enumerable.Range(0, 12).Select(i => new Track
                    {
                        Title = $"Movement {i + 1}", Artist = "Orchestre de Paris", AlbumArtist = "Orchestre de Paris",
                        Album = "Long Works", AlbumId = albumId, Year = 2024, TrackNumber = i + 1,
                        Duration = TimeSpan.FromMinutes(261), FilePath = $"C:/m/{i}.flac",
                    }).ToList();
                    var album = new Album
                    {
                        Id = albumId, Name = "Long Works", Artist = "Orchestre de Paris", Year = 2024,
                        TrackCount = tracks.Count, TotalDuration = TimeSpan.FromTicks(tracks.Sum(t => t.Duration.Ticks)), Tracks = tracks,
                    };
                    var lib = new FakeLibraryService();
                    lib.TrackList.AddRange(tracks);
                    ((List<Album>)lib.Albums).Add(album);
                    lib.ArtistList.Add(new Artist { Id = Guid.NewGuid(), Name = "Orchestre de Paris" });
                    var persistence = new TestPersistenceService();
                    var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
                    var sidebar = new SidebarViewModel(persistence, lib);
                    var playlist = new Playlist { Name = "Night Drive", TrackIds = tracks.Select(t => t.Id).ToList() };
                    sidebar.Playlists.Add(playlist);

                    void Shot(string name, Control view, int height)
                    {
                        var window = new Window { Width = 1100, Height = height, Content = view, RequestedThemeVariant = ThemeVariant.Dark };
                        window.Show();
                        Pump(1500);
                        var path = Path.Combine(dir, $"after-{name}-{culture}.png");
                        window.CaptureRenderedFrame()!.Save(path);
                        _o.WriteLine(path);
                        window.Close();
                    }

                    Shot("album-header", new AlbumDetailView { DataContext = new AlbumDetailViewModel(album, player, persistence, lib, sidebar, null!) }, 700);
                    Shot("artist-tiles", new ArtistDetailView { DataContext = new ArtistDetailViewModel("Orchestre de Paris", lib, player) }, 900);
                    Shot("playlist-header", new PlaylistView { DataContext = new PlaylistViewModel(playlist, player, lib, persistence, sidebar) }, 600);
                });
            }
        }
        finally
        {
            Loc.Instance.SetCulture("en");
            CultureInfo.CurrentCulture = oldCulture;
            CultureInfo.CurrentUICulture = oldUi;
            Album.SetDurationText(null);
        }
    }
}
