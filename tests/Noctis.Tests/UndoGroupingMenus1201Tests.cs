using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Discord 12-01 (Halil, on v1.7.4): "i still cant find the ungroup button, i tried every 3 dot
/// menu". Undo Grouping was bound only on the Albums page's tile menu
/// (LibraryAlbumsView.axaml.cs), so the album page's ⋯ menu, the album tiles on Home, the artist
/// page, Favorites, More By and the album page's related albums never offered it. One rule
/// (<see cref="UndoGroupingFlow.CanUndo(System.Collections.Generic.IEnumerable{Album})"/>) now
/// decides for every album menu, and one flow runs it.
/// </summary>
public class UndoGroupingMenus1201Tests
{
    private static Track Grouped(string title, string fromAlbum, string toAlbum = "Album")
    {
        var t = new Track { Id = Guid.NewGuid(), Title = title, Album = toAlbum, AlbumArtist = "Artist", Artist = "Artist", AlbumArtistFromTag = true, FilePath = TestPaths.Primary("Music", title + ".mp3") };
        t.AlbumId = Track.ComputeAlbumId(t.AlbumArtist, t.Album);
        t.GroupUndo = new AlbumGroupUndo
        {
            Before = AlbumUndo.Capture(t) with { Album = fromAlbum },
            After = AlbumUndo.Capture(t),
            AlbumId = Track.ComputeAlbumId("Artist", fromAlbum),
            AlbumArtistFromTag = true,
        };
        return t;
    }

    private static Track Plain(string title)
    {
        var t = new Track { Id = Guid.NewGuid(), Title = title, Album = "Album", AlbumArtist = "Artist", Artist = "Artist", FilePath = TestPaths.Primary("Music", title + ".mp3") };
        t.AlbumId = Track.ComputeAlbumId("Artist", "Album");
        return t;
    }

    private static Album AlbumOf(params Track[] tracks) => new()
    {
        Id = tracks[0].AlbumId, Name = "Album", Artist = "Artist", TrackCount = tracks.Length, Tracks = tracks.ToList(),
    };

    private static void EnsureIcons()
    {
        var app = Avalonia.Application.Current!;
        if (!app.Resources.TryGetResource("MenuLineAlbum", null, out _))
            app.Resources.MergedDictionaries.Add(new Avalonia.Markup.Xaml.Styling.ResourceInclude(new Uri("avares://Noctis/"))
            {
                Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml"),
            });
    }

    [Fact]
    public void CanUndo_OnlyWhenASongStillHasWhatTheGroupingLeft()
    {
        Assert.True(UndoGroupingFlow.CanUndo(AlbumOf(Plain("p"), Grouped("g", "Old"))));
        Assert.False(UndoGroupingFlow.CanUndo(AlbumOf(Plain("p"))));
        Assert.False(UndoGroupingFlow.CanUndo((Album?)null));

        // Edited since (Edit Info gave it another album): the record no longer applies.
        var edited = Grouped("e", "Old");
        edited.Album = "Something Else";
        edited.AlbumId = Track.ComputeAlbumId("Artist", "Something Else");
        Assert.False(UndoGroupingFlow.CanUndo(AlbumOf(edited)));
    }

    [AvaloniaFact]
    public void SharedAlbumMenu_Bind_OffersUndoGrouping_ForAGroupedAlbumOnly()
    {
        // Every view but the Albums page builds its album menu with Bind and nothing more
        // (Home, artist page, Favorites, More By, the album page's related albums).
        EnsureIcons();
        var builder = new AlbumContextMenuBuilder();
        builder.Build("Remove from Library", new UserControl(), v2: true);
        var noop = new CommunityToolkit.Mvvm.Input.RelayCommand<object?>(_ => { });

        void Bind(Album a) => builder.Bind(a, noop, noop, noop, noop, noop, noop, noop, noop, noop);

        var grouped = AlbumOf(Plain("p"), Grouped("g", "Old"));
        Bind(grouped);
        Assert.True(builder.UndoGroupAlbums.IsVisible);
        Assert.Same(UndoGroupingFlow.Command, builder.UndoGroupAlbums.Command);
        Assert.Same(grouped, builder.UndoGroupAlbums.CommandParameter);

        Bind(AlbumOf(Plain("q")));
        Assert.False(builder.UndoGroupAlbums.IsVisible);
    }

    private static (AlbumDetailViewModel Vm, FakeLibraryService Lib) AlbumPageVm(Album album)
    {
        var lib = new FakeLibraryService();
        lib.TrackList.AddRange(album.Tracks);
        var persistence = new TestPersistenceService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
        var vm = new AlbumDetailViewModel(album, player, persistence, lib, new SidebarViewModel(persistence, lib), null!);
        return (vm, lib);
    }

    [AvaloniaFact]
    public async Task AlbumPage_UndoGrouping_SameRuleAndFlow_AsTheAlbumsPage()
    {
        var g1 = Grouped("g1", "Album (Deluxe)");
        var g2 = Grouped("g2", "Album (Deluxe)");
        var (vm, lib) = AlbumPageVm(AlbumOf(Plain("p"), g1, g2));
        Assert.True(vm.CanUndoGrouping);

        ConfirmationRequest? asked = null;
        vm.ShowGroupNotice = r => { asked = r; return Task.FromResult(new ConfirmationResult(true, false)); };
        await vm.UndoGroupingCommand.ExecuteAsync(null);

        Assert.NotNull(asked);
        Assert.Equal(Loc.Plural("GroupAlbums.UndoConfirm", 2), asked!.Message);
        Assert.Equal(new[] { "Album (Deluxe) — Artist" }, asked.Details);
        Assert.Equal(new[] { g1, g2 }, Assert.Single(lib.UndoGroupCalls));

        var (plainVm, _) = AlbumPageVm(AlbumOf(Plain("q")));
        Assert.False(plainVm.CanUndoGrouping);
    }

    [AvaloniaFact]
    public void AlbumPage_OptionsMenu_ShowsUndoGrouping_ForAGroupedAlbum()
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        foreach (var grouped in new[] { true, false })
        {
            var album = grouped ? AlbumOf(Plain("p"), Grouped("g", "Old")) : AlbumOf(Plain("p"));
            var (vm, _) = AlbumPageVm(album);
            var view = new AlbumDetailView { DataContext = vm };
            var window = new Window { Width = 1280, Height = 800, Content = view };
            window.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                var button = view.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "AlbumOptionsButton");
                var flyout = Assert.IsType<MenuFlyout>(button.Flyout);
                flyout.ShowAt(button);
                Dispatcher.UIThread.RunJobs();
                var row = flyout.Items.OfType<MenuItem>().Single(i => ReferenceEquals(i.Command, vm.UndoGroupingCommand));
                Assert.Equal(Loc.T("GroupAlbums.Undo"), row.Header);
                Assert.Equal(grouped, row.IsVisible);
                // Next to Metadata, as in the album tile menus.
                var rows = flyout.Items.OfType<MenuItem>().ToList();
                Assert.Same(vm.OpenAlbumMetadataCommand, rows[rows.IndexOf(row) - 1].Command);
                flyout.Hide();
            }
            finally { window.Close(); }
        }
    }
}
