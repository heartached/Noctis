using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #282: pictures of the album page header with its fourth pill, Add Songs (wide, at the
/// narrowest page the window allows, at Interface Size 200 %, Light), and of the Add Songs picker
/// in its album form. Real rendering only: NOCTIS_TEST_SKIA=1 and NOCTIS_ADDSONGS_SHOTS_DIR set.
/// </summary>
[Collection("ArtistCredit global configuration")]
public class AlbumAddSongsShotsTests
{
    private readonly ITestOutputHelper _o;
    public AlbumAddSongsShotsTests(ITestOutputHelper o) => _o = o;

    private static Track T(string title, string album, string artist, int n) => new()
    {
        Id = Guid.NewGuid(), Title = title, Album = album, Artist = artist, AlbumArtist = artist, TrackNumber = n,
        Year = 2012, AlbumId = Track.ComputeAlbumId(artist, album),
        FilePath = TestPaths.Primary("shots", album, $"{n:00} {title}.flac"),
    };

    private static Album IssueAlbum()
    {
        const string name = "Bachelor Party (Original Motion Picture Soundtrack)";
        var tracks = new List<Track>
        {
            T("Kaarmukilil", name, "Rahul Raj", 1), T("Vijana Surabhi", name, "Rahul Raj", 2), T("Kappa Kappa", name, "Rahul Raj", 4),
        };
        return new Album { Id = tracks[0].AlbumId, Name = name, Artist = "Rahul Raj", Year = 2012, Tracks = tracks };
    }

    [AvaloniaFact]
    public void Header_And_Picker_SavePngs()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_ADDSONGS_SHOTS_DIR");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        ArtistOverviewShotsTests.EnsureAppStyles();
        AddToPlaylistDialogTests.EnsureAppStyles();
        UiScale.Install();

        // The page alone; in the app it sits right of the sidebar rail (ArtistOverviewShotsTests.SidebarInset).
        foreach (var (name, width, scale, light) in new[]
                 {
                     ("header-wide", 1280 - ArtistOverviewShotsTests.SidebarInset, 1.0, false),
                     ("header-narrow-min-window", 780 - ArtistOverviewShotsTests.SidebarInset, 1.0, false),
                     ("header-1100", 1100 - ArtistOverviewShotsTests.SidebarInset, 1.0, false),
                     ("header-ui200-1920", 1920 - ArtistOverviewShotsTests.SidebarInset * 2, 2.0, false),
                     ("header-light", 1280 - ArtistOverviewShotsTests.SidebarInset, 1.0, true),
                 })
        {
            UiScale.SetFactor(scale);
            var lib = new FakeLibraryService();
            var persistence = new TestPersistenceService();
            var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
            var vm = new AlbumDetailViewModel(IssueAlbum(), player, persistence, lib, new SidebarViewModel(persistence, lib),
                new AlbumAddSongs282Tests.AlbumPageLastFm());
            var win = new Window
            {
                Width = width, Height = 560 * scale, Content = new AlbumDetailView { DataContext = vm },
                RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark,
                Background = new SolidColorBrush(Color.Parse(light ? "#F5F5F5" : "#141414")),
            };
            try
            {
                win.Show();
                ArtistOverviewShotsTests.Pump(600);
                var path = Path.Combine(dir, $"{name}.png");
                win.CaptureRenderedFrame()!.Save(path);
                var pill = ((AlbumDetailView)win.Content!).FindControl<Button>("AddSongsButton")!;
                var at = pill.TranslatePoint(default, win)!.Value;
                _o.WriteLine($"{path}: pill visible={pill.IsEffectivelyVisible} at {at.X:0},{at.Y:0} size {pill.Bounds.Width:0}x{pill.Bounds.Height:0} window {win.Bounds.Width:0}");
            }
            finally
            {
                win.Close();
                vm.Dispose();
                UiScale.SetFactor(1.0);
            }
        }

        foreach (var (name, scale, light) in new[] { ("picker-dark", 1.0, false), ("picker-light", 1.0, true), ("picker-dark-ui200", 2.0, false) })
        {
            UiScale.SetFactor(scale);
            var album = IssueAlbum();
            var library = new List<Track>(album.Tracks)
            {
                T("Kaarmukilil (Reprise)", "Kaarmukilil (Reprise) - Single", "Rahul Raj", 1),
                T("Theme", "Bachelor Party 2 (Original Motion Picture Soundtrack)", "Rahul Raj", 1),
                T("Vijana Surabhi (Unplugged)", "Malayalam Unplugged", "Ramya Nambessan", 3),
                T("Yellow", "Parachutes", "Coldplay", 5),
            };
            var vm = new AddSongsDialogViewModel(library, album);
            // The pass resumes on this (UI) thread: pump, never block on it.
            for (var i = 0; i < 400 && !vm.Pending.IsCompleted; i++) ArtistOverviewShotsTests.Pump(10);
            vm.ToggleSelectCommand.Execute(vm.Results[0]);
            vm.ToggleSelectCommand.Execute(vm.Results[1]);
            var win = new AddSongsDialog
            {
                DataContext = vm,
                RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark,
                Width = 760 * scale, Height = 820 * scale,
            };
            try
            {
                win.Show();
                ArtistOverviewShotsTests.Pump(800);
                var path = Path.Combine(dir, $"{name}.png");
                win.CaptureRenderedFrame()!.Save(path);
                _o.WriteLine(path);
            }
            finally
            {
                win.Close();
                vm.Dispose();
                UiScale.SetFactor(1.0);
            }
        }
    }
}
