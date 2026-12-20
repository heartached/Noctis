using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Localization;
using Noctis.Models;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 11-30: the release kind ("Single · 2026", artist page) and the track count ("12 tracks",
/// album page and carousel) read English in every language, and the carousel's facts line kept
/// its old language until the next card. Both go through the app's strings now (plural forms per
/// language) and follow a language switch.
/// </summary>
public class AlbumDisplayTextLocalizationTests : IDisposable
{
    public AlbumDisplayTextLocalizationTests()
    {
        // What MainWindowViewModel passes at start and on every language switch.
        Album.SetDisplayTextFormats(n => Loc.Plural("Count.Tracks", n), MainWindowViewModel.LocalizedReleaseKind);
    }

    public void Dispose()
    {
        Loc.Instance.SetCulture("en");
        Album.SetDisplayTextFormats(null, null);
    }

    private static Album Make(int tracks, ReleaseType type = ReleaseType.Album, int year = 2024)
    {
        var album = new Album { Id = Guid.NewGuid(), Name = "Phases", Artist = "Chase Atlantic", Year = year, Tracks = new List<Track>() };
        for (var i = 0; i < tracks; i++)
            album.Tracks.Add(new Track
            {
                Id = Guid.NewGuid(), Title = $"T{i}", Artist = "Chase Atlantic", AlbumId = album.Id, Duration = TimeSpan.FromMinutes(3),
                ReleaseDate = "2024-05-14", ReleaseType = type, ReleaseTypeFromTag = true,
            });
        album.TrackCount = tracks;
        return album;
    }

    [AvaloniaTheory]
    [InlineData("en", 1, "1 track")]
    [InlineData("en", 12, "12 tracks")]
    [InlineData("de", 12, "12 Titel")]
    [InlineData("ru", 1, "1 трек")]
    [InlineData("ru", 3, "3 трека")]
    [InlineData("ru", 5, "5 треков")]
    [InlineData("fr", 2, "2 pistes")]
    public void TrackCount_UsesThePluralFormsOfTheLanguage(string culture, int count, string expected)
    {
        Loc.Instance.SetCulture(culture);
        Assert.Equal(expected, Make(count).TrackCountText);
    }

    [AvaloniaTheory]
    [InlineData("en", ReleaseType.Single, "Single · 2024")]
    [InlineData("en", ReleaseType.Live, "Live Album · 2024")]
    [InlineData("de", ReleaseType.Live, "Live-Album · 2024")]
    [InlineData("es", ReleaseType.Single, "Sencillo · 2024")]
    [InlineData("ja", ReleaseType.Soundtrack, "サウンドトラック · 2024")]
    [InlineData("de", ReleaseType.EP, "EP · 2024")]
    public void KindLine_IsInTheLanguage(string culture, ReleaseType type, string expected)
    {
        Loc.Instance.SetCulture(culture);
        Assert.Equal(expected, Make(4, type).ReleaseKindYearLine);
    }

    [AvaloniaFact]
    public void WithoutTheApp_TheEnglishDefaultsStay()
    {
        Album.SetDisplayTextFormats(null, null);
        Assert.Equal("12 tracks", Make(12).TrackCountText);
        Assert.Equal("Live Album · 2024", Make(4, ReleaseType.Live).ReleaseKindYearLine);
    }

    [AvaloniaFact]
    public void NotifyCaptionChanged_ReRaisesTheKindAndCount()
    {
        var album = Make(3);
        var raised = new List<string?>();
        album.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        album.NotifyCaptionChanged();
        Assert.Contains(nameof(Album.ReleaseKindYearLine), raised);
        Assert.Contains(nameof(Album.TrackCountText), raised);
    }

    /// <summary>The carousel's facts line under the front cover changes language with the switch,
    /// not at the next card.</summary>
    [AvaloniaFact]
    public void Carousel_FactsLineFollowsALanguageSwitch()
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var albums = Enumerable.Range(0, 5).Select(_ => Make(12)).ToList();
        var c = new AlbumCarousel { Albums = albums };
        var w = new Window { Width = 1280, Height = 560, Content = c, Background = new SolidColorBrush(Colors.Black) };
        w.Show();
        try
        {
            c.SnapTo(2);
            for (var i = 0; i < 10; i++) Dispatcher.UIThread.RunJobs();
            var details = (TextBlock)typeof(AlbumCarousel).GetField("_details", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(c)!;
            // Owner 12-20: the line is the year alone (it was "May 14, 2024 · 12 tracks · 40m"),
            // so nothing on it is a word any more; it reads the same in every language.
            Assert.Equal("2024", details.Text);
            Loc.Instance.SetCulture("de");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("2024", details.Text);
        }
        finally { w.Close(); }
    }

    /// <summary>The artist page's Latest Release kind line and the album page's facts line.</summary>
    [AvaloniaFact]
    public void ArtistAndAlbumPages_FollowALanguageSwitch()
    {
        var dir = Path.Combine(Path.GetTempPath(), "kind-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        ArtistOverviewShotsTests.EnsureAppStyles();
        var (view, win, vm) = ArtistOverviewShotsTests.Mount(new ArtistOverviewShotsTests.Scene("k"), dir);
        try
        {
            string[] Texts(Control root) => root.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text ?? "").ToArray();
            var kind = vm.LatestRelease!.ReleaseKindYearLine;
            Assert.Contains(Texts(view), t => t.StartsWith("Single · 2026")); // its tile (the Latest Release block has no kind since 12-17)
            Loc.Instance.SetCulture("de");
            Album.SetDisplayTextFormats(n => Loc.Plural("Count.Tracks", n), MainWindowViewModel.LocalizedReleaseKind);
            vm.LatestRelease!.NotifyCaptionChanged(); // what Settings.RefreshAlbumCardCaptions does for every album
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("Single · 2026", kind);
            Assert.Contains(Texts(view), t => t.StartsWith("Single · 2026")); // "Single" in German too
            Loc.Instance.SetCulture("es");
            vm.LatestRelease!.NotifyCaptionChanged();
            Dispatcher.UIThread.RunJobs();
            Assert.Contains(Texts(view), t => t.StartsWith("Sencillo · 2026"));
        }
        finally { win.Close(); }

        Loc.Instance.SetCulture("en");
        AddToPlaylistDialogTests.EnsureAppStyles();
        var lib = new FakeLibraryService();
        var album = Make(12);
        ((List<Album>)lib.Albums).Add(album);
        lib.TrackList.AddRange(album.Tracks!);
        var persistence = new TestPersistenceService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
        var page = new AlbumDetailView { DataContext = new AlbumDetailViewModel(album, player, persistence, lib, new SidebarViewModel(persistence, lib), null!) };
        var w2 = new Window { Width = 1400, Height = 900, Content = page };
        w2.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            string[] Texts() => page.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text ?? "").ToArray();
            // Owner 12-09: the header facts are genres · year · quality; the count lives in the
            // footer ("12 songs, …"), which follows the language.
            Assert.DoesNotContain(Texts(), t => t.Contains("12 tracks"));
            Assert.Contains(Texts(), t => t.StartsWith("12 songs, ", StringComparison.Ordinal));
            Loc.Instance.SetCulture("de");
            album.NotifyCaptionChanged();
            Dispatcher.UIThread.RunJobs();
            Assert.Contains(Texts(), t => t.StartsWith("12 Songs, ", StringComparison.Ordinal));
        }
        finally { w2.Close(); }
    }
    /// <summary>German pictures of the album page header and the carousel (real rendering only:
    /// NOCTIS_TEST_SKIA=1 and NOCTIS_ARTIST_SHOTS_DIR; run alone, for the app's font).</summary>
    [AvaloniaFact]
    public void German_SavePngs()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_ARTIST_SHOTS_DIR");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        ArtistOverviewShotsTests.EnsureAppStyles();
        AddToPlaylistDialogTests.EnsureAppStyles();
        Loc.Instance.SetCulture("de");
        var art = ArtistOverviewShotsTests.Art(Path.GetTempPath(), "de-shot-cover", new SkiaSharp.SKColor(170, 40, 60), new SkiaSharp.SKColor(40, 30, 50));
        var albums = Enumerable.Range(0, 5).Select(i => { var a = Make(12, i == 2 ? ReleaseType.Live : ReleaseType.Album); a.ArtworkPath = art; a.Genre = "Pop"; return a; }).ToList();

        var lib = new FakeLibraryService();
        ((List<Album>)lib.Albums).Add(albums[2]);
        lib.TrackList.AddRange(albums[2].Tracks!);
        var persistence = new TestPersistenceService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
        var page = new AlbumDetailView { DataContext = new AlbumDetailViewModel(albums[2], player, persistence, lib, new SidebarViewModel(persistence, lib), null!) };
        var w = new Window { Width = 1400, Height = 700, Content = page, FontFamily = new FontFamily("fonts:Inter#Inter"),
            RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark, Background = new SolidColorBrush(Color.Parse("#141414")) };
        w.Show();
        try
        {
            ArtistOverviewShotsTests.Pump(500);
            var path = Path.Combine(dir, "after-de-albumpage.png");
            w.CaptureRenderedFrame()!.Save(path);
        }
        finally { w.Close(); }

        var c = new AlbumCarousel { Albums = albums };
        var w2 = new Window { Width = 1280, Height = 560, Content = c, Background = new SolidColorBrush(Colors.Black), FontFamily = new FontFamily("fonts:Inter#Inter"), RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark };
        w2.Show();
        try
        {
            c.SnapTo(2);
            ArtistOverviewShotsTests.Pump(800);
            w2.CaptureRenderedFrame()!.Save(Path.Combine(dir, "after-de-carousel.png"));
        }
        finally { w2.Close(); }
    }
}
