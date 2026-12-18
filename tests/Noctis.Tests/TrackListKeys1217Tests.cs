using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-17 Discord: Luwi, "Navigating Songs using the arrow keys ... could be applied to Playlists
/// and Albums"; Halil, "the selection border effect should only show up when a second song is
/// selected". The three song lists with a selection (Songs, album page, playlist page), driven
/// through the window's real key and pointer input (TrackListKeys, Styles.axaml select-ring).
/// </summary>
[Collection("ArtistCredit global configuration")]
public class TrackListKeys1217Tests
{
    private readonly ITestOutputHelper _output;

    public TrackListKeys1217Tests(ITestOutputHelper output)
    {
        _output = output;
        ArtistCredit.ResetToDefaults();
    }

    private static void EnsureAppStyles()
    {
        var app = Application.Current!;
        if (app.Resources.TryGetResource("HeartFillIcon", null, out _)) return;
        app.Resources["InterSemiBold"] = Avalonia.Media.FontFamily.Default;
        app.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
        app.Styles.Add(new StyleInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Styles.axaml") });
    }

    private static void Pump(int n = 4)
    {
        for (var i = 0; i < n; i++) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
    }

    private static async Task PumpUntil(Func<bool> condition, int budgetMs = 5000)
    {
        var deadline = Environment.TickCount64 + budgetMs;
        while (Environment.TickCount64 < deadline && !condition())
        {
            Pump(1);
            await Task.Delay(5);
        }
        Pump();
    }

    private sealed class FakeLastFm : ILastFmService
    {
        public bool IsAuthenticated => false;
        public string? Username => null;
        public void Configure(string? sessionKey) { }
        public Task<string> GetAuthUrlAsync() => Task.FromResult(string.Empty);
        public Task<bool> CompleteAuthAsync() => Task.FromResult(false);
        public string? GetSessionKey() => null;
        public void Logout() { }
        public Task ScrobbleAsync(Track track, DateTime startedAt) => Task.CompletedTask;
        public Task UpdateNowPlayingAsync(Track track) => Task.CompletedTask;
        public Task<string?> GetAlbumDescriptionAsync(string a, string b, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<string?> GetAlbumDescriptionFullAsync(string a, string b, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task SetAlbumDescriptionOverrideAsync(string a, string b, string? d, CancellationToken ct = default) => Task.CompletedTask;
        public Task ClearAlbumDescriptionOverrideAsync(string a, string b, CancellationToken ct = default) => Task.CompletedTask;
    }

    /// <summary>One mounted page beside a search box, a pill and a sidebar-like list (the window's
    /// other keyboard owners).</summary>
    private sealed record Page(string Kind, Window Win, UserControl View, IReadOnlyList<Track> Songs, PlayerViewModel Player,
        PlaylistViewModel? PlaylistVm, TextBox Search, Button Pill, ListBox Side)
    {
        public int Count => Songs.Count;

        /// <summary>The row container at a place (songs and playlist: the list's own index; the
        /// album: rows across the discs in page order).</summary>
        public ListBoxItem? RowAt(int i) => Kind == "album"
            ? View.GetVisualDescendants().OfType<ListBoxItem>().Where(r => r.IsVisible && r.DataContext is Track).ElementAtOrDefault(i)
            : View.FindControl<ListBox>("TrackList")!.ContainerFromIndex(i) as ListBoxItem;

        /// <summary>The selected places, by index.</summary>
        public int[] Selected()
        {
            if (PlaylistVm is { } vm) return vm.CtrlSelectedRows.Select(vm.IndexOf).OrderBy(i => i).ToArray();
            var sel = ((ITrackSelectionSource)View).GetSelectedTracks();
            return Enumerable.Range(0, Songs.Count).Where(i => sel.Contains(Songs[i])).ToArray();
        }

        /// <summary>The realized places painted as selected.</summary>
        public int[] Painted() => Enumerable.Range(0, Songs.Count)
            .Where(i => RowAt(i) is { IsVisible: true } r && r.Classes.Contains("ctrl-selected")).ToArray();

        public IEnumerable<ListBox> Lists => View.GetVisualDescendants().OfType<ListBox>().Where(l => l.Classes.Contains("track-list"));
    }

    private static Track Song(int i, Guid albumId, int disc = 1, int number = -1) => new()
    {
        Id = Guid.NewGuid(), Title = $"Song {i:0000}", Artist = "Artist", AlbumArtist = "Artist", Album = "Album",
        AlbumId = albumId, TrackNumber = number < 0 ? i + 1 : number, DiscNumber = disc, Duration = TimeSpan.FromMinutes(3),
        FilePath = TestPaths.Primary("keys1217", $"{i:0000}.mp3"), DateAdded = new DateTime(2020, 1, 1),
    };

    /// <param name="discs">Album: songs per disc (default one disc of <paramref name="count"/>).</param>
    /// <param name="playlistOrder">Playlist: its songs by index (a song may be listed twice).</param>
    private static async Task<Page> Mount(string kind, int count = 6, int[]? discs = null, int[]? playlistOrder = null)
    {
        EnsureAppStyles();
        var lib = new FakeLibraryService();
        var albumId = Guid.NewGuid();
        var songs = new List<Track>();
        if (discs != null)
        {
            var n = 0;
            for (var d = 0; d < discs.Length; d++)
                for (var t = 0; t < discs[d]; t++)
                    songs.Add(Song(n++, albumId, d + 1, t + 1));
        }
        else songs.AddRange(Enumerable.Range(0, count).Select(i => Song(i, albumId)));
        lib.TrackList.AddRange(songs);
        var persistence = new TestPersistenceService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
        var sidebar = new SidebarViewModel(persistence, lib);
        UserControl view;
        PlaylistViewModel? pvm = null;
        LibrarySongsViewModel? songsVm = null;
        switch (kind)
        {
            case "songs":
                songsVm = new LibrarySongsViewModel(lib, player, sidebar, persistence);
                view = new LibrarySongsView { DataContext = songsVm };
                break;
            case "album":
            {
                var album = new Album { Id = albumId, Name = "Album", Artist = "Artist", Tracks = songs };
                ((List<Album>)lib.Albums).Add(album);
                view = new AlbumDetailView { DataContext = new AlbumDetailViewModel(album, player, persistence, lib, sidebar, new FakeLastFm()) };
                break;
            }
            default:
            {
                var playlist = new Playlist { Id = Guid.NewGuid(), Name = "P", TrackIds = (playlistOrder ?? Enumerable.Range(0, count).ToArray()).Select(i => songs[i].Id).ToList() };
                sidebar.Playlists.Add(playlist);
                pvm = new PlaylistViewModel(playlist, player, lib, persistence, sidebar);
                view = new PlaylistView { DataContext = pvm };
                break;
            }
        }
        var search = new TextBox { Width = 160 };
        var pill = new Button { Content = "Pill" };
        var side = new ListBox { ItemsSource = new[] { "Home", "Songs", "Albums" } };
        var left = new StackPanel { Width = 180, Children = { search, pill, side } };
        DockPanel.SetDock(left, Dock.Left);
        var win = new Window { Width = 1500, Height = 900, Content = new DockPanel { Children = { left, view } } };
        win.Show();
        if (songsVm != null) songsVm.IsActive = true;
        var rows = playlistOrder?.Length ?? songs.Count;
        await PumpUntil(() => view.GetVisualDescendants().OfType<ListBoxItem>().Count(r => r.IsVisible && r.DataContext is Track) >= Math.Min(rows, 8));
        IReadOnlyList<Track> order = kind switch
        {
            "songs" => songsVm!.FilteredTracks.ToList(),
            "album" => ((AlbumDetailViewModel)view.DataContext!).DiscGroups.SelectMany(g => g.Tracks).ToList(),
            _ => pvm!.Tracks.ToList(),
        };
        return new Page(kind, win, view, order, player, pvm, search, pill, side);
    }

    private static void Click(Page p, Point at, RawInputModifiers mods = RawInputModifiers.None)
    {
        p.Win.MouseMove(at, mods);
        p.Win.MouseDown(at, MouseButton.Left, mods);
        p.Win.MouseUp(at, MouseButton.Left, mods);
        Pump();
    }

    /// <summary>A plain spot on the row (away from its links and buttons).</summary>
    private static void ClickRow(Page p, int i, RawInputModifiers mods = RawInputModifiers.None)
    {
        var row = p.RowAt(i)!;
        var x = p.Kind == "songs" ? 200 : 17;
        Click(p, row.TranslatePoint(new Point(x, row.Bounds.Height - 18), p.Win)!.Value, mods);
    }

    private static void Key(Page p, Key key, RawInputModifiers mods = RawInputModifiers.None)
    {
        p.Win.KeyPress(key, mods, PhysicalKey.None, null);
        p.Win.KeyRelease(key, mods, PhysicalKey.None, null);
        Pump();
    }

    private static Border Ring(ListBoxItem row) =>
        row.GetVisualDescendants().OfType<Border>().First(b => b.Name == "PART_SelectRing");

    /// <summary>The ring's outline width on a realized place.</summary>
    private static double Outline(Page p, int i) => Ring(p.RowAt(i)!).BorderThickness.Top;

    public static IEnumerable<object[]> Lists => new[] { new object[] { "songs" }, new object[] { "album" }, new object[] { "playlist" } };

    // ── Keys ──

    [AvaloniaTheory]
    [MemberData(nameof(Lists))]
    public async Task UpDown_MoveTheOneSelectedRow_HomeEnd_Jump_EnterPlaysIt(string kind)
    {
        var p = await Mount(kind);
        // Right after the page opens, with no click: Down lands on the first row.
        Key(p, Avalonia.Input.Key.Down);
        Assert.Equal(new[] { 0 }, p.Selected());
        Key(p, Avalonia.Input.Key.Down);
        Key(p, Avalonia.Input.Key.Down);
        Assert.Equal(new[] { 2 }, p.Selected());
        Assert.Equal(new[] { 2 }, p.Painted());
        Key(p, Avalonia.Input.Key.Up);
        Assert.Equal(new[] { 1 }, p.Selected());
        Assert.Equal(new[] { 1 }, p.Painted());

        Key(p, Avalonia.Input.Key.End);
        Assert.Equal(new[] { p.Count - 1 }, p.Selected());
        Key(p, Avalonia.Input.Key.Down); // stays on the last row
        Assert.Equal(new[] { p.Count - 1 }, p.Selected());
        Key(p, Avalonia.Input.Key.Home);
        Assert.Equal(new[] { 0 }, p.Selected());
        Key(p, Avalonia.Input.Key.Up); // stays on the first row
        Assert.Equal(new[] { 0 }, p.Selected());
        Assert.Equal(new[] { 0 }, p.Painted());

        // A click moves the keyboard position: Down goes on from the clicked row.
        ClickRow(p, 3);
        Key(p, Avalonia.Input.Key.Down);
        Assert.Equal(new[] { 4 }, p.Selected());

        Assert.Null(p.Player.CurrentTrack);
        Key(p, Avalonia.Input.Key.Enter);
        Assert.Same(p.Songs[4], p.Player.CurrentTrack);
        Assert.Equal(p.Songs.Skip(5).ToArray(), p.Player.UpNext.ToArray()); // as a double click: from there
        p.Win.Close();
    }

    [AvaloniaTheory]
    [MemberData(nameof(Lists))]
    public async Task NothingSelected_TheFirstPressStartsAtThePlayingSong_ElseUpStartsAtTheLastRow(string kind)
    {
        var p = await Mount(kind);
        Key(p, Avalonia.Input.Key.Up);
        Assert.Equal(new[] { p.Count - 1 }, p.Selected());
        Key(p, Avalonia.Input.Key.Escape);
        Assert.Empty(p.Selected());

        p.Player.ReplaceQueueAndPlay(p.Songs.ToList(), 3);
        Pump();
        Key(p, Avalonia.Input.Key.Down);
        Assert.Equal(new[] { 3 }, p.Selected());
        Key(p, Avalonia.Input.Key.Escape);
        Key(p, Avalonia.Input.Key.Up);
        Assert.Equal(new[] { 3 }, p.Selected());
        p.Win.Close();
    }

    [AvaloniaTheory]
    [MemberData(nameof(Lists))]
    public async Task ShiftUpDown_ExtendFromTheShiftClickAnchor(string kind)
    {
        var p = await Mount(kind, count: 8);
        ClickRow(p, 2);
        Key(p, Avalonia.Input.Key.Down, RawInputModifiers.Shift);
        Key(p, Avalonia.Input.Key.Down, RawInputModifiers.Shift);
        Assert.Equal(new[] { 2, 3, 4 }, p.Selected());
        Assert.Equal(new[] { 2, 3, 4 }, p.Painted());
        Key(p, Avalonia.Input.Key.Up, RawInputModifiers.Shift);
        Assert.Equal(new[] { 2, 3 }, p.Selected());
        Key(p, Avalonia.Input.Key.Up, RawInputModifiers.Shift);
        Key(p, Avalonia.Input.Key.Up, RawInputModifiers.Shift);
        Assert.Equal(new[] { 1, 2 }, p.Selected()); // across the anchor

        // The same anchor as Shift+click: a Shift+click spans from row 2, Shift+Down goes on from the click.
        ClickRow(p, 5, RawInputModifiers.Shift);
        Assert.Equal(new[] { 2, 3, 4, 5 }, p.Selected());
        Key(p, Avalonia.Input.Key.Down, RawInputModifiers.Shift);
        Assert.Equal(new[] { 2, 3, 4, 5, 6 }, p.Selected());
        Key(p, Avalonia.Input.Key.End, RawInputModifiers.Shift);
        Assert.Equal(new[] { 2, 3, 4, 5, 6, 7 }, p.Selected());
        Key(p, Avalonia.Input.Key.Home, RawInputModifiers.Shift);
        Assert.Equal(new[] { 0, 1, 2 }, p.Selected());

        // A plain key ends the range: one row again, and Enter plays the keyboard's row.
        Key(p, Avalonia.Input.Key.Down);
        Assert.Equal(new[] { 1 }, p.Selected());
        Assert.Equal(new[] { 1 }, p.Painted());
        p.Win.Close();
    }

    [AvaloniaFact]
    public async Task Album_UpDown_CrossFromOneDiscIntoTheNext()
    {
        var p = await Mount("album", discs: new[] { 3, 3 });
        Assert.Equal(2, p.Lists.Count());
        ClickRow(p, 2); // the last song of disc 1
        Key(p, Avalonia.Input.Key.Down);
        Assert.Equal(new[] { 3 }, p.Selected()); // the first of disc 2
        Assert.Equal(2, p.Songs[3].DiscNumber);
        Assert.Equal(new[] { 3 }, p.Painted());
        Key(p, Avalonia.Input.Key.Up);
        Assert.Equal(new[] { 2 }, p.Selected());
        Key(p, Avalonia.Input.Key.Down, RawInputModifiers.Shift);
        Key(p, Avalonia.Input.Key.Down, RawInputModifiers.Shift);
        Assert.Equal(new[] { 2, 3, 4 }, p.Selected());
        // The outline on both discs' rows: every disc list carries the class.
        Assert.All(p.Lists, l => Assert.Contains(TrackListKeys<Track>.MultiClass, l.Classes));
        Assert.Equal(1.5, Outline(p, 2));
        Assert.Equal(1.5, Outline(p, 4));
        Key(p, Avalonia.Input.Key.End);
        Key(p, Avalonia.Input.Key.Enter);
        Assert.Same(p.Songs[5], p.Player.CurrentTrack);
        p.Win.Close();
    }

    [AvaloniaFact]
    public async Task Playlist_ASongListedTwice_TheKeysMoveByPlace_AndEnterPlaysThatCopy()
    {
        var p = await Mount("playlist", playlistOrder: new[] { 0, 1, 2, 3, 1, 4 });
        Assert.Same(p.Songs[1], p.Songs[4]);
        ClickRow(p, 3);
        Key(p, Avalonia.Input.Key.Down);
        Assert.Equal(new[] { 4 }, p.Selected()); // the second copy, not the first
        Assert.Equal(new[] { 4 }, p.Painted());
        Key(p, Avalonia.Input.Key.Down);
        Assert.Equal(new[] { 5 }, p.Selected());
        Key(p, Avalonia.Input.Key.Up);
        Assert.Equal(new[] { 4 }, p.Selected());
        Key(p, Avalonia.Input.Key.Enter);
        Assert.Same(p.Songs[4], p.Player.CurrentTrack);
        Assert.Equal(new[] { p.Songs[5] }, p.Player.UpNext.ToArray()); // from the second copy on
        Assert.Equal(1, p.PlaylistVm!.PlayingCopy);

        // Shift across both copies selects both places.
        Key(p, Avalonia.Input.Key.Home);
        Key(p, Avalonia.Input.Key.End, RawInputModifiers.Shift);
        Assert.Equal(new[] { 0, 1, 2, 3, 4, 5 }, p.Selected());
        p.Win.Close();
    }

    [AvaloniaTheory]
    [MemberData(nameof(Lists))]
    public async Task TheKeys_AreLeftToATextBox_ModifiersAndAKeyboardFocusedButton(string kind)
    {
        var p = await Mount(kind);
        ClickRow(p, 2);

        // Typing in a search box: Up / Down / Home / End / Enter are the box's.
        p.Search.Focus();
        Pump();
        foreach (var k in new[] { Avalonia.Input.Key.Down, Avalonia.Input.Key.End, Avalonia.Input.Key.Enter })
            Key(p, k);
        Assert.Equal(new[] { 2 }, p.Selected());
        Assert.Null(p.Player.CurrentTrack);

        // Ctrl+Up / Down is the volume, Alt the window's: the list stays put.
        ClickRow(p, 4); // (row 2 again would be a double click: it plays)
        Key(p, Avalonia.Input.Key.Down, TestKeys.Primary);
        Key(p, Avalonia.Input.Key.Down, RawInputModifiers.Alt);
        Key(p, Avalonia.Input.Key.Enter, RawInputModifiers.Shift);
        Assert.Equal(new[] { 4 }, p.Selected());
        Assert.Null(p.Player.CurrentTrack);

        // A button reached with Tab (its focus ring shows): the arrows and Enter are its own.
        p.Pill.Focus(NavigationMethod.Tab);
        Pump();
        Assert.Contains(":focus-visible", p.Pill.Classes);
        Key(p, Avalonia.Input.Key.Down);
        Assert.Equal(new[] { 4 }, p.Selected());
        // A clicked button: Enter still presses it, the arrows go to the list.
        var pressed = 0;
        p.Pill.Click += (_, _) => pressed++;
        p.Search.Focus();
        p.Pill.Focus(NavigationMethod.Pointer);
        Pump();
        Assert.DoesNotContain(":focus-visible", p.Pill.Classes);
        Key(p, Avalonia.Input.Key.Enter);
        Assert.Null(p.Player.CurrentTrack);
        Assert.Equal(1, pressed);
        Key(p, Avalonia.Input.Key.Down);
        Assert.Equal(new[] { 5 }, p.Selected());
        p.Win.Close();
    }

    /// <summary>Right after a page opens from the sidebar (its entry was clicked and holds the
    /// focus) the arrows move the songs, not the sidebar; reached with Tab, the sidebar keeps them.</summary>
    [AvaloniaTheory]
    [MemberData(nameof(Lists))]
    public async Task AfterTheSidebarOpenedThePage_TheArrowsMoveTheSongs_UnlessTheSidebarHasKeyboardFocus(string kind)
    {
        var p = await Mount(kind);
        p.Side.SelectedIndex = 1;
        Pump();
        var entry = (ListBoxItem)p.Side.ContainerFromIndex(1)!;
        entry.Focus(NavigationMethod.Pointer);
        Pump();
        Key(p, Avalonia.Input.Key.Down);
        Assert.Equal(new[] { 0 }, p.Selected());
        Assert.Equal(1, p.Side.SelectedIndex);

        p.Search.Focus(); // (a second Focus on the focused entry would not change how it was reached)
        entry.Focus(NavigationMethod.Tab);
        Pump();
        Assert.Contains(":focus-visible", entry.Classes);
        Key(p, Avalonia.Input.Key.Down);
        Assert.Equal(new[] { 0 }, p.Selected());
        p.Win.Close();
    }

    /// <summary>The ListBox's own key handling stays out: a row of the list holding the keyboard
    /// focus (the album rows take it on a click) moves once, and the list's native selection (an
    /// invisible :selected) does not follow the keys.</summary>
    [AvaloniaTheory]
    [MemberData(nameof(Lists))]
    public async Task TheListsOwnKeys_DoNotAlsoMove(string kind)
    {
        var p = await Mount(kind);
        ClickRow(p, 1);
        var list = p.Lists.First();
        var nativeBefore = p.Lists.Select(l => l.SelectedItems?.Count ?? 0).Sum();
        // Hand the keyboard to the row itself (or the list when its rows are not focusable).
        var row = p.RowAt(1)!;
        if (row.Focusable) row.Focus(NavigationMethod.Tab);
        else list.Focus(NavigationMethod.Tab);
        Pump();
        Key(p, Avalonia.Input.Key.Down);
        Assert.Equal(new[] { 2 }, p.Selected());
        Key(p, Avalonia.Input.Key.PageDown);
        Key(p, Avalonia.Input.Key.Home);
        Assert.Equal(new[] { 0 }, p.Selected());
        Assert.Equal(nativeBefore, p.Lists.Select(l => l.SelectedItems?.Count ?? 0).Sum());
        Assert.DoesNotContain(p.Lists.SelectMany(l => l.GetRealizedContainers()), c => c.Classes.Contains(":selected") && !ReferenceEquals(c, p.RowAt(1)));
        p.Win.Close();
    }

    [AvaloniaFact]
    public void KeyBelongsElsewhere_MenusComboBoxesSlidersStarsAndTextBoxes()
    {
        var view = new StackPanel();
        var combo = new ComboBox();
        var slider = new Slider();
        var stars = new Noctis.Controls.RatingStars();
        var text = new TextBox();
        var menuItem = new MenuItem { Header = "x" };
        var menu = new Menu { Items = { menuItem } };
        var rowButton = new Button();
        view.Children.AddRange(new Control[] { combo, slider, stars, text, menu, rowButton });
        var win = new Window { Content = view };
        win.Show();
        foreach (var c in new Control[] { combo, slider, stars, text, menuItem })
        {
            Assert.True(TrackListKeys<Track>.KeyBelongsElsewhere(c, Avalonia.Input.Key.Down, view), c.GetType().Name);
            Assert.True(TrackListKeys<Track>.KeyBelongsElsewhere(c, Avalonia.Input.Key.Enter, view), c.GetType().Name);
        }
        // A button on the page (a row's heart after a click): Enter is its own, Down the list's.
        Assert.True(TrackListKeys<Track>.KeyBelongsElsewhere(rowButton, Avalonia.Input.Key.Enter, view));
        Assert.False(TrackListKeys<Track>.KeyBelongsElsewhere(rowButton, Avalonia.Input.Key.Down, view));
        Assert.False(TrackListKeys<Track>.KeyBelongsElsewhere(view, Avalonia.Input.Key.Down, view));
        Assert.False(TrackListKeys<Track>.KeyBelongsElsewhere(win, Avalonia.Input.Key.Down, view));
        win.Close();
    }

    [AvaloniaTheory]
    [InlineData("songs")]
    [InlineData("playlist")]
    public async Task PageDown_MovesAboutAScreen_AndTheRowStaysClearOfThePlaybackIsland(string kind)
    {
        // The playlist page (12-17e): one page of 50 (the keys stay on the page on show), scrolled by
        // the page itself, with its folded header's row and column names pinned over the top.
        var playlist = kind == "playlist";
        var count = playlist ? 50 : 200;
        var p = await Mount(kind, count: count);
        var list = p.Lists.Single();
        var view = p.View as PlaylistView;
        var viewer = view?.FindControl<ScrollViewer>("PageScrollViewer") ?? (ScrollViewer)list.Scroll!;
        double TopInset() => view?.PinnedHeight ?? 0;
        Key(p, Avalonia.Input.Key.Down);
        Key(p, Avalonia.Input.Key.PageDown);
        var at = p.Selected().Single();
        var rowHeight = p.RowAt(0)!.Bounds.Height;
        var expected = (int)((viewer.Viewport.Height - TopInset() - TrackListKeys<Track>.BottomInset) / rowHeight) - 1;
        Assert.Equal(expected, at);
        foreach (var _ in Enumerable.Range(0, 5)) Key(p, Avalonia.Input.Key.PageDown);
        AssertClear(p, viewer, p.Selected().Single(), TopInset());
        Key(p, Avalonia.Input.Key.End);
        Assert.Equal(new[] { count - 1 }, p.Selected());
        AssertClear(p, viewer, count - 1, TopInset());
        Key(p, Avalonia.Input.Key.PageUp);
        Key(p, Avalonia.Input.Key.PageUp);
        AssertClear(p, viewer, p.Selected().Single(), TopInset());
        Key(p, Avalonia.Input.Key.Home);
        if (!playlist) Assert.Equal(0, viewer.Offset.Y, 0.5);
        else AssertClear(p, viewer, 0, TopInset()); // the first row under the pinned names
        p.Win.Close();

        static void AssertClear(Page p, ScrollViewer viewer, int index, double topInset)
        {
            var row = p.RowAt(index)!;
            var top = row.TranslatePoint(default, (Visual)viewer.Content!)!.Value.Y - viewer.Offset.Y;
            Assert.InRange(top, topInset - 0.5, viewer.Viewport.Height - TrackListKeys<Track>.BottomInset - row.Bounds.Height + 0.5);
        }
    }

    /// <summary>A key held down on a long list: each repeat reads a row or two, not the list.</summary>
    [AvaloniaFact]
    public async Task HoldingDown_OnAThousandsLongList_StaysQuick()
    {
        var p = await Mount("songs", count: 4000);
        ClickRow(p, 0);
        var sw = Stopwatch.StartNew();
        const int repeats = 300;
        for (var i = 0; i < repeats; i++)
        {
            p.Win.KeyPress(Avalonia.Input.Key.Down, RawInputModifiers.None, PhysicalKey.None, null);
            Dispatcher.UIThread.RunJobs();
        }
        p.Win.KeyRelease(Avalonia.Input.Key.Down, RawInputModifiers.None, PhysicalKey.None, null);
        sw.Stop();
        Pump();
        Assert.Equal(new[] { repeats }, p.Selected());
        Assert.Equal(new[] { repeats }, p.Painted());
        var perKey = sw.Elapsed.TotalMilliseconds / repeats;
        _output.WriteLine($"{perKey:F2} ms a repeat over 4000 songs");
        Assert.True(perKey < 25, $"{perKey:F2} ms a repeat");
        p.Win.Close();
    }

    // ── The ring ──

    /// <summary>The one-row fill is the keyboard's position, so it must read on the page of every
    /// built-in theme and on the now-playing row (a solid accent box; the first key lands there
    /// when the playing song is listed) for every accent preset. The accent plate at 20 % (the
    /// two-row fill) is invisible on the accent box: the outline was all that showed there.</summary>
    [AvaloniaFact]
    public void QuietFill_ReadsOnEveryThemesPage_AndOnTheNowPlayingRow_ForEveryAccent()
    {
        var darkPages = new[] { "#252525", "#000000", "#0E1322", "#0F0F0F", "#2A2D38" };
        var lightPages = new[] { "#FFFFFF" };
        var weakest = (Delta: 999, What: "");
        foreach (var preset in App.AccentPresets)
        {
            var accent = Avalonia.Media.Color.Parse(preset.Hex);
            foreach (var light in new[] { false, true })
            {
                var palette = AccentPalette.Build(accent, light);
                var quiet = Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(palette["SelectionQuietFillBrush"]);
                var row = Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(palette["NowPlayingRowBrush"]).Color;
                foreach (var page in (light ? lightPages : darkPages).Select(Avalonia.Media.Color.Parse).Append(row))
                {
                    var d = Delta(page, quiet);
                    if (d < weakest.Delta) weakest = (d, $"{preset.Name} {(light ? "light" : "dark")} on {page}");
                }
                // The two-row plate alone on the accent box: nothing to see.
                var plate = Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(palette["SelectionFillBrush"]);
                Assert.True(Delta(row, plate) <= 1);
            }
        }
        _output.WriteLine($"weakest: {weakest.Delta} levels ({weakest.What})");
        Assert.True(weakest.Delta >= 15, $"{weakest.What}: {weakest.Delta} levels");

        // The largest channel change the brush makes over a solid colour.
        static int Delta(Avalonia.Media.Color under, Avalonia.Media.ISolidColorBrush brush)
        {
            var a = brush.Color.A / 255.0 * brush.Opacity;
            int Ch(byte u, byte o) => (int)Math.Round(Math.Abs((o - u) * a));
            return Math.Max(Ch(under.R, brush.Color.R), Math.Max(Ch(under.G, brush.Color.G), Ch(under.B, brush.Color.B)));
        }
    }

    [AvaloniaTheory]
    [MemberData(nameof(Lists))]
    public async Task Ring_OneRowIsFillOnly_TwoRowsAddTheOutline_AndBackToOne(string kind)
    {
        var p = await Mount(kind);
        ClickRow(p, 1);
        Assert.Equal(new[] { 1 }, p.Painted());
        Assert.Equal(0, Outline(p, 1));
        p.View.TryFindResource("SelectionQuietFillBrush", p.View.ActualThemeVariant, out var quiet);
        p.View.TryFindResource("SelectionFillBrush", p.View.ActualThemeVariant, out var plate);
        Assert.NotNull(quiet);
        Assert.Same(quiet, Ring(p.RowAt(1)!).Background); // the quiet fill

        ClickRow(p, 3, TestKeys.Primary);
        Assert.Equal(1.5, Outline(p, 1)); // the first row too, not only the one just added
        Assert.Equal(1.5, Outline(p, 3));
        Assert.Same(plate, Ring(p.RowAt(1)!).Background);

        ClickRow(p, 3, TestKeys.Primary);
        Assert.Equal(new[] { 1 }, p.Painted());
        Assert.Equal(0, Outline(p, 1));
        Assert.Same(quiet, Ring(p.RowAt(1)!).Background);

        // The same through the keys: Shift+Down adds the outline, Down takes it away.
        ClickRow(p, 0);
        Key(p, Avalonia.Input.Key.Down);
        Assert.Equal(0, Outline(p, 1));
        Key(p, Avalonia.Input.Key.Down, RawInputModifiers.Shift);
        Assert.Equal(1.5, Outline(p, 1));
        Assert.Equal(1.5, Outline(p, 2));
        Key(p, Avalonia.Input.Key.Down);
        Assert.Equal(new[] { 3 }, p.Painted());
        Assert.Equal(0, Outline(p, 3));

        // Ctrl+A: every row outlined; Esc: none selected, no class left on the list.
        Key(p, Avalonia.Input.Key.A, TestKeys.Primary);
        Assert.All(Enumerable.Range(0, p.Count), i => Assert.Equal(1.5, Outline(p, i)));
        Key(p, Avalonia.Input.Key.Escape);
        Assert.Empty(p.Painted());
        Assert.All(p.Lists, l => Assert.DoesNotContain(TrackListKeys<Track>.MultiClass, l.Classes));
        p.Win.Close();
    }

    [AvaloniaTheory]
    [MemberData(nameof(Lists))]
    public async Task Ring_CheckboxMode_KeepsItsOutline_OnOneCheckedRow(string kind)
    {
        var p = await Mount(kind);
        var item = p.RowAt(1)!;
        item.RaiseEvent(new ContextRequestedEventArgs());
        Pump();
        var menu = item.ContextMenu!;
        var select = menu.Items.OfType<MenuItem>().Single(m => m.Header as string == Noctis.Localization.Loc.T("Menu.Select"));
        select.Command!.Execute(select.CommandParameter);
        menu.Close();
        await PumpUntil(() => p.Lists.All(l => l.Classes.Contains(TrackCheckMode<Track>.HostClass)));
        Assert.Equal(new[] { 1 }, p.Selected());
        Assert.True(Outline(p, 1) >= 1.5); // checked (and the cursor's heavier outline)
        // Down in checkbox mode moves its cursor, not the selection.
        Key(p, Avalonia.Input.Key.Down);
        Assert.Equal(new[] { 1 }, p.Selected());
        Assert.Equal(1.5, Outline(p, 1));
        Key(p, Avalonia.Input.Key.Escape);
        p.Win.Close();
    }

    /// <summary>Rows are virtualized and recycled: a row scrolled back in shows its own state, the
    /// container that showed a selected row and now shows another is clear, at one row and at two.</summary>
    [AvaloniaTheory]
    [InlineData("songs")]
    [InlineData("playlist")]
    public async Task Ring_ARecycledRow_ShowsItsOwnState(string kind)
    {
        // The playlist page shows 50 songs a page and scrolls as one (12-17e).
        var count = kind == "playlist" ? 50 : 400;
        var p = await Mount(kind, count: count);
        var list = p.Lists.Single();
        var viewer = (p.View as PlaylistView)?.FindControl<ScrollViewer>("PageScrollViewer") ?? (ScrollViewer)list.Scroll!;
        ClickRow(p, 2);
        ClickRow(p, 3, TestKeys.Primary);

        async Task ScrollTo(double y)
        {
            viewer.Offset = new Vector(0, y);
            await PumpUntil(() => Math.Abs(viewer.Offset.Y - y) < 1 || y > viewer.Extent.Height);
            Pump();
        }
        void AssertRealizedRowsMatch(int[] selected, double outline)
        {
            foreach (var c in list.GetRealizedContainers().OfType<ListBoxItem>().Where(r => r.IsVisible))
            {
                var i = list.IndexFromContainer(c);
                Assert.Equal(selected.Contains(i), c.Classes.Contains("ctrl-selected"));
                if (selected.Contains(i)) Assert.Equal(outline, Ring(c).BorderThickness.Top);
            }
        }

        await ScrollTo(100_000);
        AssertRealizedRowsMatch(new[] { 2, 3 }, 1.5); // the containers of rows 2 and 3 now show others: clear
        await ScrollTo(0);
        Assert.Equal(new[] { 2, 3 }, p.Painted());
        AssertRealizedRowsMatch(new[] { 2, 3 }, 1.5);

        ClickRow(p, 3, TestKeys.Primary); // back to one
        await ScrollTo(100_000);
        await ScrollTo(0);
        AssertRealizedRowsMatch(new[] { 2 }, 0);

        // The keys: End selects the last row, its (recycled) container shows it alone.
        Key(p, Avalonia.Input.Key.End);
        AssertRealizedRowsMatch(new[] { count - 1 }, 0);
        Assert.Equal(new[] { count - 1 }, p.Selected());
        Key(p, Avalonia.Input.Key.Up, RawInputModifiers.Shift);
        AssertRealizedRowsMatch(new[] { count - 2, count - 1 }, 1.5);
        Key(p, Avalonia.Input.Key.Home);
        AssertRealizedRowsMatch(new[] { 0 }, 0);
        p.Win.Close();
    }
}
