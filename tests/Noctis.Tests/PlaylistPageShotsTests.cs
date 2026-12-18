using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Models;
using Noctis.ViewModels;
using Noctis.Views;
using SkiaSharp;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-01 (owner: "could you improve the ui inside of playlists?"): pictures of the playlist page
/// (a short mixed playlist, a long one in album runs, an empty one) wide and narrow, at Interface
/// Size 100 % and 200 %, for the before/after review. Real rendering only: NOCTIS_TEST_SKIA=1 and
/// NOCTIS_PLAYLIST_SHOTS_DIR set; NOCTIS_PLAYLIST_SHOTS_TAG prefixes the files ("before", "after"),
/// NOCTIS_PLAYLIST_SHOTS_ONLY narrows to the scenes whose name contains it. Each scene also
/// prints where the header parts and the first row's cells sit, for the report.
/// </summary>
public class PlaylistPageShotsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "playlist-shots-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly ITestOutputHelper _o;

    public PlaylistPageShotsTests(ITestOutputHelper o)
    {
        _o = o;
        Directory.CreateDirectory(_root);
        UiScale.Install();
    }

    public void Dispose()
    {
        UiScale.SetFactor(1.0);
        try { Directory.Delete(_root, true); } catch { }
    }

    internal sealed record Scene(string Name, string Kind, int WindowWidth = 1890, double Scale = 1.0, int Height = 1000, string? Search = null);

    internal static IEnumerable<Scene> Scenes()
    {
        yield return new Scene("short-w1890", "short");
        yield return new Scene("short-w1100", "short", WindowWidth: 1100);
        yield return new Scene("runs-w1890", "runs");
        yield return new Scene("runs-w1100", "runs", WindowWidth: 1100);
        yield return new Scene("empty-w1890", "empty");
        yield return new Scene("short-w1890-ui200", "short", Scale: 2.0, Height: 1300);
        yield return new Scene("runs-w1890-ui200", "runs", Scale: 2.0, Height: 1300);
        yield return new Scene("empty-w1890-ui200", "empty", Scale: 2.0, Height: 1300);
        yield return new Scene("search-w1890", "short", Search: "love");
    }

    private static readonly string[] Titles =
    {
        "Risk", "You Wouldn't Understand", "Jersey", "Welcome To New York", "Upper Echelon",
        "Be Yours", "Por un Segundo (Live)", "Too Fly", "Love Story (Taylor's Version)", "HUMBLE.",
        "The Night We Met", "Lose Yourself - From \"8 Mile\" Soundtrack", "Blinding Lights", "Lovers Rock",
        "Smells Like Teen Spirit (Remastered 2021) [Deluxe Edition Bonus Track]", "Ivy", "Nights", "Pink + White",
    };

    private static readonly string[] Artists =
    {
        "Gracie Abrams", "Juice WRLD", "Future", "Taylor Swift", "Travis Scott, Future & Young Thug", "Yung Pinch",
        "Romeo Santos", "Kendrick Lamar", "Phoebe Bridgers", "The Weeknd", "Frank Ocean",
    };

    private List<Track> Songs(string kind)
    {
        var colors = new[]
        {
            (new SKColor(180, 60, 70), new SKColor(40, 20, 40)), (new SKColor(50, 110, 170), new SKColor(20, 30, 60)),
            (new SKColor(200, 160, 60), new SKColor(80, 40, 20)), (new SKColor(70, 150, 110), new SKColor(20, 50, 40)),
            (new SKColor(140, 90, 180), new SKColor(40, 20, 60)), (new SKColor(220, 120, 80), new SKColor(60, 30, 20)),
        };
        var count = kind switch { "short" => 18, "runs" => 400, _ => 0 };
        var runLengths = new[] { 1, 3, 12, 2, 7, 1, 1, 5, 9, 4 };
        var songs = new List<Track>();
        var album = 0;
        var rnd = new Random(1201);
        while (songs.Count < count)
        {
            var run = kind == "runs" ? runLengths[album % runLengths.Length] : 1;
            var (a, b) = colors[album % colors.Length];
            var art = ArtistOverviewShotsTests.Art(_root, "c" + (album % colors.Length), a, b);
            var albumId = Guid.NewGuid();
            var artist = Artists[album % Artists.Length];
            for (var i = 0; i < run && songs.Count < count; i++)
            {
                var n = songs.Count;
                songs.Add(new Track
                {
                    Id = Guid.NewGuid(), Title = Titles[n % Titles.Length], Artist = artist, AlbumArtist = artist,
                    Album = kind == "runs" ? $"The Album Number {album}" : Titles[(n + 5) % Titles.Length] + " - Single",
                    AlbumId = albumId, AlbumArtworkPath = n % 7 == 6 ? null : art, TrackNumber = i + 1,
                    Duration = TimeSpan.FromSeconds(150 + rnd.Next(150)), FilePath = $"C:/m/{n}.flac",
                    DateAdded = n % 5 == 0 ? DateTime.UtcNow.AddDays(-1) : new DateTime(2025, 3, 1 + n % 27),
                    IsExplicit = n % 3 == 1, IsFavorite = n % 4 == 2, FileSize = 30_000_000,
                    Badge = n == 3 ? "Gym" : null,
                });
            }
            album++;
        }
        return songs;
    }

    internal (PlaylistView View, Window Win, PlaylistViewModel Vm) Mount(Scene s)
    {
        var lib = new FakeLibraryService();
        var songs = Songs(s.Kind);
        lib.TrackList.AddRange(songs);
        var persistence = new TestPersistenceService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
        var sidebar = new SidebarViewModel(persistence, lib);
        var pl = new Playlist
        {
            Id = Guid.NewGuid(), Name = s.Kind == "runs" ? "Whole Albums" : s.Kind == "empty" ? "New Playlist" : "Late Night Drive",
            Description = s.Kind == "short" ? "Songs for the drive home after midnight, mostly slow ones." : "",
            Color = "#BB8FCE", TrackIds = songs.Select(t => t.Id).ToList(),
            CreatedAt = new DateTime(2026, 6, 2, 12, 0, 0, DateTimeKind.Utc), ModifiedAt = new DateTime(2026, 11, 18, 12, 0, 0, DateTimeKind.Utc),
        };
        sidebar.Playlists.Add(pl);
        sidebar.PlaylistItems.Add(new PlaylistNavItem
        {
            Key = $"playlist:{pl.Id}", Label = pl.Name, PlaylistId = pl.Id, Color = pl.Color,
            Art1 = songs.ElementAtOrDefault(0)?.AlbumArtworkPath, Art2 = songs.ElementAtOrDefault(1)?.AlbumArtworkPath,
            Art3 = songs.ElementAtOrDefault(2)?.AlbumArtworkPath, Art4 = songs.ElementAtOrDefault(3)?.AlbumArtworkPath,
        });
        var vm = new PlaylistViewModel(pl, player, lib, persistence, sidebar);
        var view = new PlaylistView { DataContext = vm };
        var win = new Window
        {
            Width = s.WindowWidth - ArtistOverviewShotsTests.SidebarInset, Height = s.Height, Content = view,
            RequestedThemeVariant = ThemeVariant.Dark,
            Background = new SolidColorBrush(Color.Parse("#141414")),
            FontFamily = new FontFamily("fonts:Inter#Inter"),
        };
        win.Show();
        ArtistOverviewShotsTests.Pump(400);
        if (s.Search != null) { vm.ApplyFilter(s.Search); ArtistOverviewShotsTests.Pump(400); }
        return (view, win, vm);
    }

    [AvaloniaFact]
    public void Playlist_SavePngs()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_PLAYLIST_SHOTS_DIR");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        var tag = Environment.GetEnvironmentVariable("NOCTIS_PLAYLIST_SHOTS_TAG") ?? "shot";
        var only = Environment.GetEnvironmentVariable("NOCTIS_PLAYLIST_SHOTS_ONLY");
        Directory.CreateDirectory(dir);
        ArtistOverviewShotsTests.EnsureAppStyles();

        foreach (var scene in Scenes())
        {
            if (!string.IsNullOrEmpty(only) && !scene.Name.Contains(only, StringComparison.Ordinal)) continue;
            UiScale.SetFactor(scene.Scale);
            var (view, win, _) = Mount(scene);
            try
            {
                var path = Path.Combine(dir, $"{tag}-{scene.Name}.png");
                win.CaptureRenderedFrame()!.Save(path);
                _o.WriteLine(path);
                foreach (var line in Describe(view, win)) _o.WriteLine("  " + line);
            }
            finally
            {
                win.Close();
                UiScale.SetFactor(1.0);
            }
        }
    }

    /// <summary>Edges of the header parts and of the column headers against the first row's cells.</summary>
    internal static IEnumerable<string> Describe(PlaylistView view, Window win)
    {
        string R(Visual? v)
        {
            if (v is null || !v.IsEffectivelyVisible) return "hidden";
            var a = v.TranslatePoint(new Point(0, 0), win)!.Value;
            return $"x {a.X:0.#}..{a.X + v.Bounds.Width:0.#} y {a.Y:0.#}..{a.Y + v.Bounds.Height:0.#}";
        }
        yield return "header row " + R(view.FindControl<Border>("HeaderBar")); // 12-17e: no cover tile in the header
        var list = view.FindControl<ListBox>("TrackList")!;
        var row = list.GetRealizedContainers().OfType<ListBoxItem>().FirstOrDefault(c => c.IsVisible);
        if (row is null) { yield return "no rows"; yield break; }
        foreach (var t in row.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text)).Take(8))
            yield return $"row text '{t.Text}': {R(t)}";
        var body = row.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Classes.Contains("row-body"));
        yield return "row body " + R(body);
    }
}
