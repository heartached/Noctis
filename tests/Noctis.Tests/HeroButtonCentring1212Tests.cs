using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-12: on the album and playlist pages the Play / Shuffle pills and the round chips
/// carry bold icons, and everything inside a button (icon and text) sits in its middle; the
/// Create New Playlist back arrow too. Real Skia only (NOCTIS_TEST_SKIA=1): the drawn pixels of
/// each button's content are measured against the button's middle.
/// </summary>
public class HeroButtonCentring1212Tests
{
    private readonly ITestOutputHelper _o;
    public HeroButtonCentring1212Tests(ITestOutputHelper o) => _o = o;

    private const double Tolerance = 1.0;

    private static Track T(string title, int n) => new()
    {
        Id = Guid.NewGuid(), Title = title, Album = "The Warm Up", Artist = "J. Cole", AlbumArtist = "J. Cole",
        TrackNumber = n, Year = 2009, AlbumId = Track.ComputeAlbumId("J. Cole", "The Warm Up"),
        FilePath = TestPaths.Primary("hero1212", $"{n:00} {title}.flac"), Duration = TimeSpan.FromSeconds(200),
    };

    private void Measure(Window win, Control root, IEnumerable<Button> buttons)
    {
        var frame = win.CaptureRenderedFrame()!;
        if (Environment.GetEnvironmentVariable("NOCTIS_HERO_SHOTS_DIR") is { Length: > 0 } dir)
            frame.Save(System.IO.Path.Combine(dir, root.GetType().Name + ".png"));
        foreach (var b in buttons.Where(b => b.IsEffectivelyVisible))
        {
            var at = b.TranslatePoint(default, win)!.Value;
            var (dx, dy) = RoundGlyphCentring1212Tests.ContentOffset(frame, at, b.Bounds.Size);
            var name = b.Name ?? (b.Content as Control)?.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault()?.Text ?? "?";
            _o.WriteLine($"{name}: content off the middle by ({dx:+0.##;-0.##;0},{dy:+0.##;-0.##;0}) px");
            Assert.True(Math.Abs(dx) <= Tolerance && Math.Abs(dy) <= Tolerance,
                $"{name}: content off the middle by ({dx:+0.##;-0.##},{dy:+0.##;-0.##}) px");
        }
    }

    [AvaloniaFact]
    public void AlbumPage_PlayShuffleAndChips_HaveTheirContentInTheMiddle()
    {
        if (!HeadlessTestApp.RealRendering) return;
        ArtistOverviewShotsTests.EnsureAppStyles();
        AddToPlaylistDialogTests.EnsureAppStyles();
        var tracks = new List<Track> { T("Grown Simba", 1), T("Dead Presidents II", 2) };
        var album = new Album { Id = tracks[0].AlbumId, Name = "The Warm Up", Artist = "J. Cole", Year = 2009, Tracks = tracks };
        var lib = new FakeLibraryService();
        lib.TrackList.AddRange(tracks);
        var persistence = new TestPersistenceService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
        var vm = new AlbumDetailViewModel(album, player, persistence, lib, new SidebarViewModel(persistence, lib),
            new AlbumAddSongs282Tests.AlbumPageLastFm());
        var view = new AlbumDetailView { DataContext = vm };
        var win = new Window
        {
            Width = 1200, Height = 700, Content = view, RequestedThemeVariant = ThemeVariant.Dark,
            Background = new SolidColorBrush(Color.Parse("#141414")),
        };
        try
        {
            win.Show();
            ArtistOverviewShotsTests.Pump(600);
            var buttons = view.GetVisualDescendants().OfType<Button>()
                .Where(b => b.Classes.Contains("album-header-action") || b.Classes.Contains("album-more-chip")).ToList();
            Assert.True(buttons.Count(b => b.IsEffectivelyVisible) >= 3);
            Measure(win, view, buttons);
        }
        finally { win.Close(); vm.Dispose(); }
    }

    [AvaloniaFact]
    public void PlaylistPage_PlayShuffleAndOptions_HaveTheirContentInTheMiddle()
    {
        if (!HeadlessTestApp.RealRendering) return;
        ArtistOverviewShotsTests.EnsureAppStyles();
        AddToPlaylistDialogTests.EnsureAppStyles();
        var tracks = new List<Track> { T("Grown Simba", 1), T("Dead Presidents II", 2) };
        var lib = new FakeLibraryService();
        lib.TrackList.AddRange(tracks);
        var persistence = new TestPersistenceService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
        var sidebar = new SidebarViewModel(persistence, lib);
        var playlist = new Playlist { Id = Guid.NewGuid(), Name = "Mix", TrackIds = tracks.Select(t => t.Id).ToList() };
        sidebar.Playlists.Add(playlist);
        var vm = new PlaylistViewModel(playlist, player, lib, persistence, sidebar);
        var view = new PlaylistView { DataContext = vm };
        var win = new Window
        {
            Width = 1400, Height = 800, Content = view, RequestedThemeVariant = ThemeVariant.Dark,
            Background = new SolidColorBrush(Color.Parse("#141414")),
        };
        try
        {
            win.Show();
            ArtistOverviewShotsTests.Pump(600);
            var buttons = view.GetVisualDescendants().OfType<Button>()
                .Where(b => b.Command == vm.PlayAllCommand || b.Command == vm.ShuffleAllCommand || b.Name == "PlaylistOptionsButton")
                .ToList();
            Assert.Equal(3, buttons.Count);
            Assert.Equal(34, view.FindControl<Button>("PlaylistOptionsButton")!.Bounds.Width);
            Measure(win, view, buttons);
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public void CreateNewPlaylist_TheBackArrow_IsInTheMiddleOfItsDisc()
    {
        if (!HeadlessTestApp.RealRendering) return;
        AddToPlaylistDialogTests.EnsureAppStyles();
        var d = AddToPlaylistDialogTests.OpenForTests(playlists: 1, tracks: 1);
        try
        {
            d.Vm.ShowCreateCommand.Execute(null);
            ArtistOverviewShotsTests.Pump(900);
            var back = d.Win.FindControl<Button>("BackButton")!;
            Assert.True(back.IsEffectivelyVisible);
            var at = back.TranslatePoint(default, d.Win)!.Value;
            var (dx, dy) = RoundGlyphCentring1212Tests.ContentOffset(d.Win.CaptureRenderedFrame()!, at, back.Bounds.Size, inset: 7);
            _o.WriteLine($"back arrow off the middle by ({dx:+0.##;-0.##;0},{dy:+0.##;-0.##;0}) px");
            Assert.True(Math.Abs(dx) <= 0.75 && Math.Abs(dy) <= 0.75, $"back arrow off by ({dx},{dy})");
        }
        finally { d.Win.Close(); }
    }
}
