using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using Noctis.Models;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-17 (evening), the artist page made clean and organised: the "…" menu in groups, the
/// Video | Picture switch on the tab row, no About / Facts / In your library at the end, a tab
/// pill that slides, and Sort joined to the carousel button.
/// </summary>
public class ArtistPageTidy1217eTests
{
    internal static Album MakeAlbum(string name, string artist, int year, bool favourite = false, int trackCount = 3)
    {
        var id = Guid.NewGuid();
        var album = new Album { Id = id, Name = name, Artist = artist, Year = year, Tracks = new List<Track>() };
        for (var i = 1; i <= trackCount; i++)
        {
            var t = new Track
            {
                Id = Guid.NewGuid(), Title = $"{name} {i}", Artist = artist, AlbumArtist = artist, Album = name,
                AlbumId = id, TrackNumber = i, DiscNumber = 1, Year = year, Duration = TimeSpan.FromMinutes(3),
                PlayCount = trackCount - i, Genre = "Alternative",
            };
            t.IsFavorite = favourite && i == 1;
            album.Tracks.Add(t);
        }
        album.TrackCount = trackCount;
        return album;
    }

    internal static (ArtistDetailView View, Window Win, ArtistDetailViewModel Vm) Mount(
        int width = 1280, Action<ArtistDetailViewModel>? before = null, bool rtl = false, params Album[] albums)
    {
        ArtistOverviewShotsTests.EnsureAppStyles();
        var lib = new FakeLibraryService();
        ((List<Album>)lib.Albums).AddRange(albums);
        foreach (var a in albums) lib.TrackList.AddRange(a.Tracks);
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, new TestPersistenceService(), new FakeAnimatedCoverService());
        var vm = new ArtistDetailViewModel("Chase Atlantic", lib, player) { ArtistVideoFetcherProvider = () => null };
        before?.Invoke(vm);
        var view = new ArtistDetailView { DataContext = vm };
        var win = new Window
        {
            Width = width, Height = 900, Content = view,
            RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark,
            FlowDirection = rtl ? Avalonia.Media.FlowDirection.RightToLeft : Avalonia.Media.FlowDirection.LeftToRight,
        };
        win.Show();
        Dispatcher.UIThread.RunJobs();
        win.UpdateLayout();
        return (view, win, vm);
    }

    // ── 2. The "…" menu in groups ──

    /// <summary>The menu as it shows: each visible row's header, "|" for a visible line.</summary>
    private static List<string> Shown(MenuFlyout menu)
        => menu.Items.OfType<Control>().Where(c => c.IsVisible)
            .Select(c => c is Separator ? "|" : (c as MenuItem)?.Header?.ToString() ?? "?")
            .ToList();

    private static List<string> OpenOptions(ArtistDetailView view, Window win)
    {
        var dots = view.FindControl<Button>("HeroOptionsButton")!;
        var menu = Assert.IsType<MenuFlyout>(dots.Flyout);
        menu.ShowAt(dots);
        Dispatcher.UIThread.RunJobs();
        var shown = Shown(menu);
        menu.Hide();
        Dispatcher.UIThread.RunJobs();
        return shown;
    }

    private static void AssertNoStrayLines(List<string> shown)
    {
        Assert.NotEqual("|", shown[0]);
        Assert.NotEqual("|", shown[^1]);
        for (var i = 1; i < shown.Count; i++)
            Assert.False(shown[i] == "|" && shown[i - 1] == "|", $"two lines in a row: {string.Join(", ", shown)}");
    }

    [AvaloniaFact]
    public void OptionsMenu_FiveGroups_InTheOwnersOrder()
    {
        var (view, win, vm) = Mount(albums: MakeAlbum("Phases", "Chase Atlantic", 2019, favourite: true));
        try
        {
            vm.ImagePath = Path.Combine(Path.GetTempPath(), "NoctisTests", "no-such-picture.jpg");
            vm.ArtistVideoPath = Path.Combine(Path.GetTempPath(), "NoctisTests", "no-such-artist-video.mp4");
            vm.HasArtistInfoPick = true;
            Dispatcher.UIThread.RunJobs();
            var shown = OpenOptions(view, win);
            AssertNoStrayLines(shown);
            static string T(string key) => Noctis.Localization.Loc.T(key);
            var groups = string.Join(" ", shown).Split('|').Select(g => g.Trim()).ToList();
            Assert.Equal(5, groups.Count);
            Assert.Equal(string.Join(" ", T("ArtistDetail.PlayNext"), T("ArtistDetail.AddQueue"), T("ArtistDetail.AddPlaylist")), groups[0]);
            Assert.Equal(string.Join(" ", T("ArtistDetail.ShufflePopular"), T("ArtistDetail.ShuffleFavorites")), groups[1]);
            Assert.StartsWith(vm.ShowAllReleasesHeader + " " + T("Menu.Snooze"), groups[2]);
            Assert.EndsWith(T("SendTo.Title"), groups[2]);
            Assert.Equal(string.Join(" ", T("ArtistDetail.ChoosePictureFromFile"), T("ArtistDetail.FindPictureOnline"),
                T("ArtistDetail.RemoveArtistVideo"), T("ArtistDetail.RemovePicture")), groups[3]);
            Assert.Equal(string.Join(" ", T("ArtistDetail.SearchArtistInfo"), T("ArtistDetail.UseAutomaticArtistInfo")), groups[4]);
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public void OptionsMenu_NoLeadingTrailingOrDoubleLine_WhicheverRowsHide()
    {
        // Nothing optional: no releases, favourites, picture, video, pick or similar service.
        var (view, win, vm) = Mount();
        try
        {
            var bare = OpenOptions(view, win);
            AssertNoStrayLines(bare);
            Assert.Equal(4, bare.Count(s => s == "|"));

            // Each optional row on its own, then all of them, then gone again.
            var states = new List<Action>
            {
                () => vm.ImagePath = Path.Combine(Path.GetTempPath(), "NoctisTests", "no-such-picture.jpg"),
                () => vm.ArtistVideoPath = Path.Combine(Path.GetTempPath(), "NoctisTests", "no-such-artist-video.mp4"),
                () => vm.HasArtistInfoPick = true,
                () => { vm.ImagePath = null; vm.ArtistVideoPath = null; },
                () => vm.HasArtistInfoPick = false,
            };
            foreach (var change in states)
            {
                change();
                Dispatcher.UIThread.RunJobs();
                var shown = OpenOptions(view, win);
                AssertNoStrayLines(shown);
                Assert.Equal(4, shown.Count(s => s == "|"));
            }
        }
        finally { win.Close(); }
    }

    [Fact]
    public void ArtistsPageMenu_HasTheSameGroups_RemovePictureLastInThePictureGroup()
    {
        var none = new RelayCommand<Artist>(_ => { });
        var menu = new LibraryArtistsView.ArtistTileMenu(new Border(), none, none, none, none, none, useAlbumCover: none);
        menu.Bind(new Artist { Id = Guid.NewGuid(), Name = "Nova", ImagePath = "x.jpg" });
        menu.BindSelection(new Artist { Id = Guid.NewGuid(), Name = "Nova" }, none, none, false);
        menu.BindSendToFolder(new Artist { Id = Guid.NewGuid(), Name = "Nova" }, none);
        var rows = menu.Menu.Items.OfType<Control>().Where(c => c.IsVisible).ToList();
        object?[] expected =
        {
            menu.Select, menu.AddToPlaylist, menu.Favorite, null,
            menu.SnoozeForMonth, menu.SendToFolder, null,
            menu.ChooseImage, menu.FindImage, menu.UseAlbumCover, menu.RemoveImage,
        };
        Assert.Equal(expected.Length, rows.Count);
        for (var i = 0; i < rows.Count; i++)
        {
            if (expected[i] == null) Assert.IsType<Separator>(rows[i]);
            else Assert.Same(expected[i], rows[i]);
        }
        Assert.Contains("danger", menu.RemoveImage.Classes);
    }
}
