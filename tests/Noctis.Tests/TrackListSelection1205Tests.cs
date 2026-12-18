using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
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
/// 12-05 batch, Discord posts by Luwi ("Some quality of life feedback") and Mapletic ("Add
/// Checkbox"), on the three song lists that have a selection (Songs, album page, playlist page),
/// driven through the real window input path:
/// a plain click selects the row (it used to clear the selection: only Ctrl / Shift selected),
/// Ctrl toggles, Shift extends, a click on a row's own button leaves the selection alone, a
/// click beside the rows and Esc clear; Delete removes the selection from a playlist and Ctrl+Z /
/// Ctrl+Y undo and redo removes and moves; "Select" in the row menu starts checkbox mode
/// (Up / Down / Space / Enter / Esc, a click checks a row, the floating bar's actions).
/// </summary>
[Collection("ArtistCredit global configuration")]
public class TrackListSelection1205Tests
{
    private readonly ITestOutputHelper? _output;

    public TrackListSelection1205Tests(ITestOutputHelper output)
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

    private sealed class NoOpPlayHistory : IPlayHistoryService
    {
        public IReadOnlyList<PlayHistoryEvent> Events => Array.Empty<PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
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

    /// <summary>Counts playlist saves; hands back <see cref="NextLoad"/> on a reload (a sync).</summary>
    internal sealed class CountingPersistence : TestPersistenceService
    {
        public int SavePlaylistsCallCount;
        public List<Playlist> NextLoad = new();
        public override Task SavePlaylistsAsync(List<Playlist> playlists) { SavePlaylistsCallCount++; return Task.CompletedTask; }
        public override Task<List<Playlist>> LoadPlaylistsAsync() => Task.FromResult(NextLoad);
    }

    /// <summary>One mounted song list: its window, page, songs in list order and selection.</summary>
    private sealed record Page(string Kind, Window Win, UserControl View, IReadOnlyList<Track> Songs,
        PlayerViewModel Player, TrackSelectionState State, Playlist? Playlist, PlaylistViewModel? PlaylistVm,
        CountingPersistence Persistence, FakeLibraryService Library, SidebarViewModel Sidebar)
    {
        public IReadOnlyList<Track> Selected => ((ITrackSelectionSource)View).GetSelectedTracks();

        public List<ListBoxItem> Rows => View.GetVisualDescendants().OfType<ListBoxItem>()
            .Where(r => r.IsVisible && r.DataContext is Track).ToList();

        public ListBoxItem Row(int i) => Rows.First(r => ReferenceEquals(r.DataContext, Songs[i]));

        public int[] PaintedRows() => Enumerable.Range(0, Songs.Count)
            .Where(i => Rows.Any(r => ReferenceEquals(r.DataContext, Songs[i]) && r.Classes.Contains("ctrl-selected"))).ToArray();

        public int[] SelectedIndices() => Enumerable.Range(0, Songs.Count).Where(i => Selected.Contains(Songs[i])).ToArray();
    }

    private static Track Song(int i, Guid albumId) => new()
    {
        Id = Guid.NewGuid(), Title = $"Song {i:00}", Artist = "Artist", AlbumArtist = "Artist", Album = "Album",
        AlbumId = albumId, TrackNumber = i + 1, DiscNumber = 1, Duration = TimeSpan.FromMinutes(3),
        FilePath = TestPaths.Primary("sel1205", $"{i:00}.mp3"), DateAdded = new DateTime(2020, 1, 1),
    };

    /// <param name="playlistOrder">The playlist's songs by index (a song may be listed twice);
    /// default: each song once, in order.</param>
    private static async Task<Page> Mount(string kind, int count = 6, bool smart = false, int[]? playlistOrder = null)
    {
        EnsureAppStyles();
        var lib = new FakeLibraryService();
        var albumId = Guid.NewGuid();
        var songs = Enumerable.Range(0, count).Select(i => Song(i, albumId)).ToList();
        lib.TrackList.AddRange(songs);
        var persistence = new CountingPersistence();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
        var sidebar = new SidebarViewModel(persistence, lib);
        UserControl view;
        TrackSelectionState state;
        Playlist? playlist = null;
        PlaylistViewModel? pvm = null;
        IReadOnlyList<Track> order;
        switch (kind)
        {
            case "songs":
            case "format": // GitHub #281: a Statistics format list is the Songs list narrowed
            {
                LibrarySongsViewModel vm = kind == "format"
                    ? new FormatSongsViewModel(FormatSongsScope.ForFormat("MP3"), lib, player, sidebar, persistence)
                    : new LibrarySongsViewModel(lib, player, sidebar, persistence);
                view = new LibrarySongsView { DataContext = vm };
                state = vm.Selection;
                var win0 = new Window { Width = 1400, Height = 900, Content = view };
                win0.Show();
                vm.IsActive = true;
                await PumpUntil(() => view.GetVisualDescendants().OfType<ListBoxItem>().Count(r => r.IsVisible) >= count);
                return new Page(kind, win0, view, vm.FilteredTracks.ToList(), player, state, null, null, persistence, lib, sidebar);
            }
            case "album":
            {
                var album = new Album { Id = albumId, Name = "Album", Artist = "Artist", Tracks = songs };
                ((List<Album>)lib.Albums).Add(album);
                var vm = new AlbumDetailViewModel(album, player, persistence, lib, sidebar, new FakeLastFm());
                view = new AlbumDetailView { DataContext = vm };
                state = vm.Selection;
                order = vm.Tracks.ToList();
                break;
            }
            default:
            {
                playlist = new Playlist { Id = Guid.NewGuid(), Name = "P", TrackIds = (playlistOrder ?? Enumerable.Range(0, count).ToArray()).Select(i => songs[i].Id).ToList() };
                if (smart)
                {
                    playlist.IsSmartPlaylist = true;
                    playlist.TrackIds = new List<Guid>();
                    playlist.Rules = [new SmartPlaylistRule { Field = RuleField.Artist, Operator = RuleOperator.Contains, Value = "Artist" }];
                }
                sidebar.Playlists.Add(playlist);
                pvm = new PlaylistViewModel(playlist, player, lib, persistence, sidebar);
                view = new PlaylistView { DataContext = pvm };
                state = pvm.Selection;
                order = songs;
                break;
            }
        }
        var win = new Window { Width = 1400, Height = 900, Content = view };
        win.Show();
        var rows = playlistOrder?.Length ?? count;
        await PumpUntil(() => view.GetVisualDescendants().OfType<ListBoxItem>().Count(r => r.IsVisible && r.DataContext is Track) >= rows);
        if (kind == "album") order = ((AlbumDetailViewModel)view.DataContext!).Tracks.ToList();
        else if (pvm != null) order = pvm.Tracks.ToList();
        return new Page(kind, win, view, order, player, state, playlist, pvm, persistence, lib, sidebar);
    }

    /// <summary>A point on the row away from its links and buttons: the row number cell.</summary>
    private static Point Plain(Page p, int i)
    {
        var row = p.Row(i);
        var x = p.Kind is "songs" or "format" ? 200 : 17;
        return row.TranslatePoint(new Point(x, row.Bounds.Height - 18), p.Win)!.Value;
    }

    private static void Click(Page p, Point at, RawInputModifiers mods = RawInputModifiers.None)
    {
        p.Win.MouseMove(at, mods);
        p.Win.MouseDown(at, MouseButton.Left, mods);
        p.Win.MouseUp(at, MouseButton.Left, mods);
        Pump();
    }

    private static void ClickRow(Page p, int i, RawInputModifiers mods = RawInputModifiers.None) => Click(p, Plain(p, i), mods);

    private static void Key(Page p, Key key, RawInputModifiers mods = RawInputModifiers.None)
    {
        p.Win.KeyPress(key, mods, PhysicalKey.None, null);
        p.Win.KeyRelease(key, mods, PhysicalKey.None, null);
        Pump();
    }

    public static IEnumerable<object[]> Lists => new[] { new object[] { "songs" }, new object[] { "album" }, new object[] { "playlist" }, new object[] { "format" } };

    // ── Luwi point 3: a single click selects a song ──

    [AvaloniaTheory]
    [MemberData(nameof(Lists))]
    public async Task PlainClick_SelectsTheRow_AndAnotherClickMovesIt(string kind)
    {
        var p = await Mount(kind);
        ClickRow(p, 1);
        Assert.Equal(new[] { 1 }, p.SelectedIndices());
        Assert.Equal(new[] { 1 }, p.PaintedRows());
        Assert.Equal(1, p.State.Count);
        Assert.False(p.State.IsBarShown); // one row: no bar over the list

        ClickRow(p, 3);
        Assert.Equal(new[] { 3 }, p.SelectedIndices());
        Assert.Equal(new[] { 3 }, p.PaintedRows());
        p.Win.Close();
    }

    [AvaloniaTheory]
    [MemberData(nameof(Lists))]
    public async Task CtrlClickToggles_ShiftClickExtends_AndAPlainClickOnASelectedRowLeavesItAlone(string kind)
    {
        var p = await Mount(kind);
        ClickRow(p, 1);
        ClickRow(p, 3, TestKeys.Primary);
        Assert.Equal(new[] { 1, 3 }, p.SelectedIndices());
        Assert.True(p.State.IsBarShown); // two rows: the bar
        ClickRow(p, 3, TestKeys.Primary);
        Assert.Equal(new[] { 1 }, p.SelectedIndices());
        ClickRow(p, 1); // the anchor of a range: the last plain or Ctrl click (GitHub #226)
        ClickRow(p, 4, RawInputModifiers.Shift);
        Assert.Equal(new[] { 1, 2, 3, 4 }, p.SelectedIndices());
        Assert.Equal(new[] { 1, 2, 3, 4 }, p.PaintedRows());

        // A plain click (no drag) on a row of the selection selects that row alone, on release.
        ClickRow(p, 2);
        Assert.Equal(new[] { 2 }, p.SelectedIndices());
        Assert.Equal(new[] { 2 }, p.PaintedRows());
        p.Win.Close();
    }

    [AvaloniaTheory]
    [MemberData(nameof(Lists))]
    public async Task ClickOnARowsOwnButton_KeepsTheSelection(string kind)
    {
        var p = await Mount(kind);
        ClickRow(p, 1);
        ClickRow(p, 2, TestKeys.Primary);
        // Row 4's "..." button (the last button of the row): a click there must not select
        // row 4 or drop the selection; the menu it opens acts on its own row.
        var dots = p.Row(4).GetVisualDescendants().OfType<Button>().Last(b => b.IsEffectivelyVisible && b.Bounds.Width > 0);
        Click(p, dots.TranslatePoint(new Point(dots.Bounds.Width / 2, dots.Bounds.Height / 2), p.Win)!.Value);
        Assert.Equal(new[] { 1, 2 }, p.SelectedIndices());
        foreach (var menu in p.Win.GetVisualDescendants().OfType<Control>().Select(c => c.ContextMenu).OfType<ContextMenu>())
            menu.Close();
        p.Win.Close();
    }

    /// <summary>12-06 audit: the row's heart still does what it did (favorites the song) and
    /// leaves the selection alone; on the playlist page the album link still opens the album.</summary>
    [AvaloniaTheory]
    [MemberData(nameof(Lists))]
    public async Task RowHeartAndAlbumLink_StillWork_AndKeepTheSelection(string kind)
    {
        var p = await Mount(kind);
        ClickRow(p, 1);
        ClickRow(p, 2, TestKeys.Primary);
        // The album page's row heart is a setting (Heart on every song), off without one.
        var heart = p.Row(4).GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(b => (b.Classes.Contains("row-heart") || b.Classes.Contains("heart-btn")) && b.IsEffectivelyVisible);
        Assert.True(heart != null || kind == "album", "no heart on the row");
        if (heart != null)
        {
            Assert.False(p.Songs[4].IsFavorite);
            Click(p, heart.TranslatePoint(new Point(heart.Bounds.Width / 2, heart.Bounds.Height / 2), p.Win)!.Value);
            await PumpUntil(() => p.Songs[4].IsFavorite);
            Assert.True(p.Songs[4].IsFavorite);
            Assert.Equal(new[] { 1, 2 }, p.SelectedIndices());
        }

        if (p.PlaylistVm is { } pvm)
        {
            Track? opened = null;
            pvm.ViewAlbumRequested += (_, t) => opened = t;
            var album = p.Row(3).GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("album-btn"));
            Click(p, album.TranslatePoint(new Point(Math.Min(10, album.Bounds.Width / 2), album.Bounds.Height / 2), p.Win)!.Value);
            Assert.Same(p.Songs[3], opened);
            Assert.Equal(new[] { 1, 2 }, p.SelectedIndices());
        }
        p.Win.Close();
    }

    [AvaloniaTheory]
    [MemberData(nameof(Lists))]
    public async Task Escape_ClearsTheSelection(string kind)
    {
        var p = await Mount(kind);
        ClickRow(p, 1);
        ClickRow(p, 2, TestKeys.Primary);
        Key(p, Avalonia.Input.Key.Escape);
        Assert.Empty(p.Selected);
        Assert.Empty(p.PaintedRows());
        Assert.Equal(0, p.State.Count);
        p.Win.Close();
    }

    [AvaloniaTheory]
    [InlineData("songs")]
    [InlineData("playlist")]
    [InlineData("format")]
    [InlineData("album")]
    public async Task ClickBesideTheRows_ClearsTheSelection(string kind)
    {
        var p = await Mount(kind);
        ClickRow(p, 1);
        ClickRow(p, 2, TestKeys.Primary);
        // Below the last row: the list's bottom padding (room for the playback island); on the
        // playlist page (12-17e) the gap before the Featured Artists strip, 40 high.
        var last = p.Row(p.Songs.Count - 1);
        Click(p, last.TranslatePoint(new Point(300, last.Bounds.Height + 20), p.Win)!.Value);
        Assert.Empty(p.Selected);
        p.Win.Close();
    }

    [AvaloniaTheory]
    [MemberData(nameof(Lists))]
    public async Task DoubleClick_StillPlaysTheRow(string kind)
    {
        var p = await Mount(kind);
        ClickRow(p, 2);
        var row = p.Row(2);
        var pointer = new Pointer(1, PointerType.Mouse, true);
        var at = row.TranslatePoint(new Point(17, row.Bounds.Height - 18), p.Win)!.Value;
        var press = new PointerPressedEventArgs(row, pointer, p.Win, at, 0,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None, 2);
        row.RaiseEvent(new TappedEventArgs(InputElement.DoubleTappedEvent, press));
        Pump();
        Assert.Same(p.Songs[2], p.Player.CurrentTrack);
        p.Win.Close();
    }

    /// <summary>The row menu acts on the selection the row is part of: Play Next on a selected
    /// row queues every selected song, in list order (it queued only the clicked one).</summary>
    [AvaloniaTheory]
    [MemberData(nameof(Lists))]
    public async Task MenuPlayNext_OnASelectedRow_QueuesTheSelectionInListOrder(string kind)
    {
        var p = await Mount(kind);
        ClickRow(p, 4);
        ClickRow(p, 1, TestKeys.Primary);
        var row = p.Row(4);
        row.RaiseEvent(new ContextRequestedEventArgs());
        Pump();
        var menu = row.ContextMenu!;
        // The menu's Play Next tile runs the page's PlayNextCommand with the clicked row.
        var command = (System.Windows.Input.ICommand)p.View.DataContext!.GetType().GetProperty("PlayNextCommand")!.GetValue(p.View.DataContext)!;
        command.Execute(p.Songs[4]);
        Pump();
        Assert.Equal(new[] { p.Songs[1], p.Songs[4] }, p.Player.UpNext.Take(2).ToArray());
        menu.Close();
        p.Win.Close();
    }

    // ── Luwi point 1: Delete removes the selected songs from the playlist ──

    [AvaloniaFact]
    public async Task Delete_RemovesTheSelectionFromThePlaylist_FilesAndLibraryStay()
    {
        var p = await Mount("playlist");
        ClickRow(p, 1);
        ClickRow(p, 3, TestKeys.Primary);
        Key(p, Avalonia.Input.Key.Delete);
        await PumpUntil(() => p.PlaylistVm!.Tracks.Count == 4);
        Assert.Equal(new[] { p.Songs[0], p.Songs[2], p.Songs[4], p.Songs[5] }.Select(t => t.Id), p.Playlist!.TrackIds);
        Assert.Empty(p.Selected);
        Assert.Equal(6, p.Library.TrackList.Count); // the library keeps them
        p.Win.Close();
    }

    [AvaloniaFact]
    public async Task Delete_InASmartPlaylist_DoesNothing()
    {
        var p = await Mount("playlist", smart: true);
        // A smart playlist with no rules lists the whole library.
        ClickRow(p, 1);
        Key(p, Avalonia.Input.Key.Delete);
        Pump();
        Assert.Equal(6, p.PlaylistVm!.Tracks.Count);
        Assert.Single(p.Selected);
        p.Win.Close();
    }

    [AvaloniaTheory]
    [InlineData("songs")]
    [InlineData("album")]
    [InlineData("format")]
    public async Task Delete_OnTheSongsAndAlbumPages_RemovesNothing(string kind)
    {
        var p = await Mount(kind);
        ClickRow(p, 1);
        Key(p, Avalonia.Input.Key.Delete);
        Pump();
        Assert.Equal(6, p.Library.TrackList.Count);
        Assert.Equal(6, p.Rows.Count);
        p.Win.Close();
    }

    [AvaloniaFact]
    public async Task Delete_WhileTheSearchBoxHasFocus_TypesInTheBox()
    {
        var p = await Mount("playlist");
        ClickRow(p, 1);
        var box = new TextBox();
        // A text box of the page (search, rename) owns its keys: the forwarder skips them.
        ((Panel)p.View.GetVisualDescendants().OfType<Grid>().First()).Children.Add(box);
        Pump();
        box.Focus();
        Pump();
        Key(p, Avalonia.Input.Key.Delete);
        Pump();
        Assert.Equal(6, p.Playlist!.TrackIds.Count);
        p.Win.Close();
    }

    /// <summary>12-17: with the caret in an empty box (the search box after a search), Escape still
    /// puts the selection down; with text in the box the key stays the box's.</summary>
    [AvaloniaTheory]
    [InlineData("", true)]
    [InlineData("abc", false)]
    public async Task Escape_WhileATextBoxHasFocus_ClearsTheSelectionOnlyWhenTheBoxIsEmpty(string text, bool clears)
    {
        var p = await Mount("songs");
        ClickRow(p, 1);
        ClickRow(p, 2, TestKeys.Primary);
        var box = new TextBox { Text = text };
        ((Panel)p.View.GetVisualDescendants().OfType<Grid>().First()).Children.Add(box);
        Pump();
        box.Focus();
        Pump();
        Key(p, Avalonia.Input.Key.Escape);
        Pump();
        Assert.Equal(clears ? 0 : 2, p.Selected.Count);
        p.Win.Close();
    }

    // ── Luwi point 2: undo / redo ──

    [AvaloniaFact]
    public async Task CtrlZ_PutsRemovedSongsBackInTheirPlaces_CtrlY_AndCtrlShiftZ_RemoveThemAgain()
    {
        var p = await Mount("playlist");
        var original = p.Playlist!.TrackIds.ToList();
        ClickRow(p, 1);
        ClickRow(p, 4, TestKeys.Primary);
        Key(p, Avalonia.Input.Key.Delete);
        await PumpUntil(() => p.PlaylistVm!.Tracks.Count == 4);
        var removed = p.Playlist.TrackIds.ToList();

        Key(p, Avalonia.Input.Key.Z, TestKeys.Primary);
        await PumpUntil(() => p.PlaylistVm!.Tracks.Count == 6);
        Assert.Equal(original, p.Playlist.TrackIds);
        Assert.Equal(original, p.PlaylistVm!.Tracks.Select(t => t.Id));

        Key(p, Avalonia.Input.Key.Y, TestKeys.Primary);
        await PumpUntil(() => p.PlaylistVm!.Tracks.Count == 4);
        Assert.Equal(removed, p.Playlist.TrackIds);

        Key(p, Avalonia.Input.Key.Z, TestKeys.Primary);
        await PumpUntil(() => p.PlaylistVm!.Tracks.Count == 6);
        Key(p, Avalonia.Input.Key.Z, TestKeys.Primary | RawInputModifiers.Shift);
        await PumpUntil(() => p.PlaylistVm!.Tracks.Count == 4);
        Assert.Equal(removed, p.Playlist.TrackIds);
        p.Win.Close();
    }

    [AvaloniaFact]
    public async Task CtrlZ_UndoesAMove_AndASecondUndoTheRemoveBeforeIt()
    {
        var p = await Mount("playlist");
        var vm = p.PlaylistVm!;
        var original = p.Playlist!.TrackIds.ToList();
        await vm.RemoveTracksAsync(new[] { p.Songs[5] });
        var afterRemove = p.Playlist.TrackIds.ToList();
        await vm.MoveTrack(0, 3);
        Assert.NotEqual(afterRemove, p.Playlist.TrackIds);

        Assert.True(await vm.UndoAsync());
        Assert.Equal(afterRemove, p.Playlist.TrackIds);
        Assert.True(await vm.UndoAsync());
        Assert.Equal(original, p.Playlist.TrackIds);
        Assert.False(await vm.UndoAsync()); // nothing left
        Assert.True(await vm.RedoAsync());
        Assert.Equal(afterRemove, p.Playlist.TrackIds);
        p.Win.Close();
    }

    [AvaloniaFact]
    public async Task Undo_RestoresTheAddedDates_AndSaves()
    {
        var p = await Mount("playlist");
        var vm = p.PlaylistVm!;
        var when = new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc);
        p.Playlist!.TrackAddedAt[p.Songs[2].Id] = when;
        await vm.RemoveTracksAsync(new[] { p.Songs[2] });
        Assert.False(p.Playlist.TrackAddedAt.ContainsKey(p.Songs[2].Id));
        var saves = p.Persistence.SavePlaylistsCallCount;
        Assert.True(await vm.UndoAsync());
        Assert.Equal(when, p.Playlist.TrackAddedAt[p.Songs[2].Id]);
        Assert.True(p.Persistence.SavePlaylistsCallCount > saves);
        p.Win.Close();
    }

    /// <summary>A sync from the phone / another computer replaced the playlist object
    /// (Sidebar.PlaylistsReloaded): the history is dropped, nothing goes into the new list.</summary>
    [AvaloniaFact]
    public async Task Undo_AfterTheSyncReplacedThePlaylist_DoesNothing()
    {
        var p = await Mount("playlist");
        var vm = p.PlaylistVm!;
        await vm.RemoveTracksAsync(new[] { p.Songs[1] });
        var fresh = new Playlist { Id = p.Playlist!.Id, Name = "P", TrackIds = new List<Guid> { p.Songs[0].Id, p.Songs[5].Id } };
        p.Persistence.NextLoad = new List<Playlist> { fresh };
        await p.Sidebar.LoadPlaylistsAsync(); // what a sync from the phone / another computer does
        await PumpUntil(() => vm.Tracks.Count == 2);

        Assert.False(await vm.UndoAsync());
        Assert.Equal(new[] { p.Songs[0].Id, p.Songs[5].Id }, fresh.TrackIds);
        // The old object is left as the sync found it, too.
        Assert.DoesNotContain(p.Songs[1].Id, p.Playlist.TrackIds);
        p.Win.Close();
    }

    /// <summary>Songs added from elsewhere (Add Songs, the sidebar) changed the list since the
    /// remove: undo drops the history instead of restoring an order that drops them.</summary>
    [AvaloniaFact]
    public async Task Undo_AfterTheListChangedElsewhere_DoesNothing_AndNeverDuplicates()
    {
        var p = await Mount("playlist");
        var vm = p.PlaylistVm!;
        await vm.RemoveTracksAsync(new[] { p.Songs[1] });
        p.Playlist!.TrackIds.Add(p.Songs[1].Id); // added back from elsewhere
        Assert.False(await vm.UndoAsync());
        Assert.Single(p.Playlist.TrackIds, id => id == p.Songs[1].Id);
        Assert.False(vm.CanUndo);
        p.Win.Close();
    }

    [Fact]
    public void EditKeys_AreDelete_CtrlZ_CtrlY_CtrlShiftZ_AndTheMacOnes()
    {
        Assert.Equal(PlaylistView.EditKey.Remove, PlaylistView.ClassifyEditKey(Avalonia.Input.Key.Delete, KeyModifiers.None, false));
        Assert.Equal(PlaylistView.EditKey.None, PlaylistView.ClassifyEditKey(Avalonia.Input.Key.Back, KeyModifiers.None, false));
        Assert.Equal(PlaylistView.EditKey.Remove, PlaylistView.ClassifyEditKey(Avalonia.Input.Key.Back, KeyModifiers.None, true));
        Assert.Equal(PlaylistView.EditKey.Remove, PlaylistView.ClassifyEditKey(Avalonia.Input.Key.Delete, KeyModifiers.None, true));
        Assert.Equal(PlaylistView.EditKey.None, PlaylistView.ClassifyEditKey(Avalonia.Input.Key.Delete, KeyModifiers.Shift, false));
        Assert.Equal(PlaylistView.EditKey.Undo, PlaylistView.ClassifyEditKey(Avalonia.Input.Key.Z, KeyModifiers.Control, false));
        Assert.Equal(PlaylistView.EditKey.Undo, PlaylistView.ClassifyEditKey(Avalonia.Input.Key.Z, KeyModifiers.Meta, true));
        Assert.Equal(PlaylistView.EditKey.None, PlaylistView.ClassifyEditKey(Avalonia.Input.Key.Z, KeyModifiers.Control, true));
        Assert.Equal(PlaylistView.EditKey.Redo, PlaylistView.ClassifyEditKey(Avalonia.Input.Key.Y, KeyModifiers.Control, false));
        Assert.Equal(PlaylistView.EditKey.Redo, PlaylistView.ClassifyEditKey(Avalonia.Input.Key.Z, KeyModifiers.Control | KeyModifiers.Shift, false));
        Assert.Equal(PlaylistView.EditKey.Redo, PlaylistView.ClassifyEditKey(Avalonia.Input.Key.Z, KeyModifiers.Meta | KeyModifiers.Shift, true));
        Assert.Equal(PlaylistView.EditKey.None, PlaylistView.ClassifyEditKey(Avalonia.Input.Key.Z, KeyModifiers.None, false));
    }

    // ── Mapletic: checkbox mode ──

    private static async Task StartCheckMode(Page p, int row)
    {
        var item = p.Row(row);
        item.RaiseEvent(new ContextRequestedEventArgs());
        Pump();
        var menu = item.ContextMenu!;
        var select = menu.Items.OfType<MenuItem>().Single(m => m.Header as string == Noctis.Localization.Loc.T("Menu.Select"));
        Assert.True(select.IsVisible);
        select.Command!.Execute(select.CommandParameter);
        menu.Close();
        // The menu is closed at once and the row takes the keyboard, so the keys of the mode
        // reach the page (the focus stayed with the closed menu, and keys went nowhere).
        var focus = TopLevel.GetTopLevel(p.View)!.FocusManager!;
        bool InPage() => focus.GetFocusedElement() is Visual v && (v == p.View || p.View.IsVisualAncestorOf(v));
        await PumpUntil(InPage);
        Assert.False(menu.IsOpen);
        Assert.True(InPage(), $"focus: {focus.GetFocusedElement()}");
    }

    private static int CheckboxesShown(Page p) => p.Rows.Count(r =>
        r.GetVisualDescendants().OfType<Border>().Any(c => c.Classes.Contains("row-check") && c.IsEffectivelyVisible));

    private static bool Ticked(ListBoxItem row) =>
        row.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().Single(c => c.Classes.Contains("row-check-tick")).IsEffectivelyVisible;

    [AvaloniaTheory]
    [MemberData(nameof(Lists))]
    public async Task Select_StartsCheckboxMode_KeysAndClicksCheckRows_EnterEndsIt(string kind)
    {
        var p = await Mount(kind);
        Assert.Equal(0, CheckboxesShown(p)); // outside the mode the list looks as before

        await StartCheckMode(p, 1);
        Assert.True(p.State.IsCheckMode);
        Assert.True(p.State.IsBarShown);
        Assert.Equal(p.Songs.Count, CheckboxesShown(p));
        Assert.Equal(new[] { 1 }, p.SelectedIndices());
        Assert.True(Ticked(p.Row(1)));
        Assert.False(Ticked(p.Row(0)));

        // A plain click checks another row; a second click unchecks it.
        ClickRow(p, 3);
        Assert.Equal(new[] { 1, 3 }, p.SelectedIndices());
        ClickRow(p, 3);
        Assert.Equal(new[] { 1 }, p.SelectedIndices());

        // Down twice from row 3 (the cursor follows the last click), Space checks row 5.
        Key(p, Avalonia.Input.Key.Down);
        Key(p, Avalonia.Input.Key.Down);
        Key(p, Avalonia.Input.Key.Space);
        Assert.Equal(new[] { 1, 5 }, p.SelectedIndices());
        Assert.Contains("check-cursor", p.Row(5).Classes);
        Key(p, Avalonia.Input.Key.Up);
        Key(p, Avalonia.Input.Key.Space);
        Assert.Equal(new[] { 1, 4, 5 }, p.SelectedIndices());
        Assert.Equal(3, p.State.Count);
        // Space checked a row: it did not reach play / pause.
        Assert.Null(p.Player.CurrentTrack);

        Key(p, Avalonia.Input.Key.Enter);
        Assert.False(p.State.IsCheckMode);
        Assert.Empty(p.Selected);
        Assert.Equal(0, CheckboxesShown(p));
        Assert.DoesNotContain(p.Rows, r => r.Classes.Contains("check-cursor"));
        p.Win.Close();
    }

    [AvaloniaTheory]
    [MemberData(nameof(Lists))]
    public async Task CheckboxMode_Escape_Cancels(string kind)
    {
        var p = await Mount(kind);
        await StartCheckMode(p, 2);
        ClickRow(p, 0);
        Assert.Equal(new[] { 0, 2 }, p.SelectedIndices());
        Assert.True(p.State.IsCheckMode);
        Key(p, Avalonia.Input.Key.Escape);
        Assert.False(p.State.IsCheckMode);
        Assert.Empty(p.Selected);
        p.Win.Close();
    }

    /// <summary>Owner 12-17: the bar lost its X. Every song list still puts it down without it:
    /// Esc and a click beside the rows (LibrarySongsView / AlbumDetailView / PlaylistView
    /// OnViewKeyDown through WindowKeyForwarder, and their plain-background press), and in
    /// checkbox mode Esc, Enter and the bar's Done.</summary>
    [AvaloniaTheory]
    [MemberData(nameof(Lists))]
    public async Task Bar_HasNoX_EscAClickBesideTheRowsDoneAndEnter_EachPutItDown(string kind)
    {
        var p = await Mount(kind);
        var bar = p.View.GetVisualDescendants().OfType<TrackSelectionBar>().Single();
        Assert.DoesNotContain(bar.GetVisualDescendants().OfType<Button>(), b => b.Name == "ClearButton");
        void SelectTwo()
        {
            ClickRow(p, 1);
            ClickRow(p, 2, TestKeys.Primary);
            Assert.True(p.State.IsBarShown);
        }

        SelectTwo();
        Key(p, Avalonia.Input.Key.Escape);
        Assert.False(p.State.IsBarShown);
        Assert.Empty(p.Selected);

        SelectTwo();
        var last = p.Row(p.Songs.Count - 1);
        Click(p, last.TranslatePoint(new Point(300, last.Bounds.Height + 20), p.Win)!.Value);
        Assert.False(p.State.IsBarShown);
        Assert.Empty(p.Selected);

        await StartCheckMode(p, 1);
        Assert.True(p.State.IsBarShown);
        Key(p, Avalonia.Input.Key.Escape);
        Assert.False(p.State.IsBarShown);

        await StartCheckMode(p, 1);
        Key(p, Avalonia.Input.Key.Enter);
        Assert.False(p.State.IsBarShown);

        await StartCheckMode(p, 1);
        var done = bar.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "DoneButton");
        Assert.True(done.IsEffectivelyVisible);
        done.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
        Assert.False(p.State.IsBarShown);
        Assert.Empty(p.Selected);
        p.Win.Close();
    }

    [AvaloniaTheory]
    [MemberData(nameof(Lists))]
    public async Task CheckboxMode_BarPlayNext_QueuesTheCheckedSongsInListOrder_AndEndsTheMode(string kind)
    {
        var p = await Mount(kind);
        await StartCheckMode(p, 4);
        ClickRow(p, 0);
        ClickRow(p, 2);
        var bar = p.View.GetVisualDescendants().OfType<TrackSelectionBar>().Single();
        var button = bar.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "PlayNextButton");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
        Assert.Equal(new[] { p.Songs[0], p.Songs[2], p.Songs[4] }, p.Player.UpNext.Take(3).ToArray());
        Assert.False(p.State.IsCheckMode);
        Assert.Empty(p.Selected);
        p.Win.Close();
    }

    [AvaloniaTheory]
    [MemberData(nameof(Lists))]
    public async Task CheckboxMode_BarAddToFavorites_FavoritesTheCheckedSongs(string kind)
    {
        var p = await Mount(kind);
        p.Songs[3].IsFavorite = true; // already a favorite: stays one (no toggle)
        await StartCheckMode(p, 1);
        ClickRow(p, 3);
        var bar = p.View.GetVisualDescendants().OfType<TrackSelectionBar>().Single();
        bar.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "FavoriteButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await PumpUntil(() => p.Songs[1].IsFavorite);
        Assert.True(p.Songs[1].IsFavorite);
        Assert.True(p.Songs[3].IsFavorite);
        Assert.False(p.Songs[0].IsFavorite);
        p.Win.Close();
    }

    [AvaloniaFact]
    public async Task CheckboxMode_BarRemove_OnAPlaylist_AndOnlyThere()
    {
        var p = await Mount("playlist");
        await StartCheckMode(p, 0);
        ClickRow(p, 5);
        var bar = p.View.GetVisualDescendants().OfType<TrackSelectionBar>().Single();
        var remove = bar.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "RemoveButton");
        Assert.True(remove.IsVisible);
        remove.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await PumpUntil(() => p.PlaylistVm!.Tracks.Count == 4);
        Assert.Equal(p.Songs.Skip(1).Take(4).Select(t => t.Id), p.Playlist!.TrackIds);
        p.Win.Close();

        foreach (var kind in new[] { "songs", "album", "format" })
        {
            var other = await Mount(kind);
            var otherBar = other.View.GetVisualDescendants().OfType<TrackSelectionBar>().Single();
            Assert.False(otherBar.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "RemoveButton").IsVisible);
            other.Win.Close();
        }
    }

    [AvaloniaFact]
    public async Task CheckboxMode_NoDragReorder_AndADoubleClickDoesNotPlay()
    {
        var p = await Mount("playlist");
        await StartCheckMode(p, 0);
        var start = Plain(p, 1);
        var end = Plain(p, 4) + new Point(0, 20);
        p.Win.MouseMove(start);
        p.Win.MouseDown(start, MouseButton.Left);
        for (var i = 1; i <= 10; i++) { p.Win.MouseMove(start + (end - start) * (i / 10.0), RawInputModifiers.LeftMouseButton); Pump(1); }
        p.Win.MouseUp(end, MouseButton.Left);
        Pump();
        Assert.Equal(p.Songs.Select(t => t.Id), p.Playlist!.TrackIds);
        Assert.Equal(new[] { 0, 1 }, p.SelectedIndices());

        var row = p.Row(2);
        var pointer = new Pointer(1, PointerType.Mouse, true);
        var press = new PointerPressedEventArgs(row, pointer, p.Win, default, 0,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None, 2);
        row.RaiseEvent(new TappedEventArgs(InputElement.DoubleTappedEvent, press));
        Pump();
        Assert.Null(p.Player.CurrentTrack);
        p.Win.Close();
    }

    [Fact]
    public void Bar_ShowsInCheckModeOrFromTwoRows()
    {
        var s = new TrackSelectionState();
        Assert.False(s.IsBarShown);
        s.Count = 1;
        Assert.False(s.IsBarShown);
        s.Count = 2;
        Assert.True(s.IsBarShown);
        s.Count = 0;
        s.IsCheckMode = true;
        Assert.True(s.IsBarShown);
        Assert.False(s.HasAny);
    }

    // ── 12-06 audit (Luwi's post again): the cases the first tests left out ──

    /// <summary>The playlist row at display position <paramref name="index"/> (a song listed
    /// twice has two rows with the same Track).</summary>
    private static ListBoxItem RowAt(Page p, int index) =>
        (ListBoxItem)p.View.FindControl<ListBox>("TrackList")!.ContainerFromIndex(index)!;

    private static void ClickRowAt(Page p, int index, RawInputModifiers mods = RawInputModifiers.None)
    {
        var row = RowAt(p, index);
        Click(p, row.TranslatePoint(new Point(17, row.Bounds.Height - 18), p.Win)!.Value, mods);
    }

    private static List<Guid> Ids(Page p, params int[] songs) => songs.Select(i => p.Songs[i].Id).ToList();

    /// <summary>Several steps in a row, rows that are not next to each other: each Ctrl+Z puts
    /// back one step at the old places, each Ctrl+Y takes it out again.</summary>
    [AvaloniaFact]
    public async Task UndoRedo_SeveralSteps_NonAdjacentRows_ComeBackInTheirPlaces()
    {
        var p = await Mount("playlist");
        var vm = p.PlaylistVm!;
        var original = p.Playlist!.TrackIds.ToList();
        ClickRow(p, 0);
        ClickRow(p, 2, TestKeys.Primary);
        ClickRow(p, 5, TestKeys.Primary);
        Key(p, Avalonia.Input.Key.Delete);
        await PumpUntil(() => vm.Tracks.Count == 3);
        var step1 = p.Playlist.TrackIds.ToList();
        Assert.Equal(Ids(p, 1, 3, 4), step1);
        ClickRow(p, 3);
        Key(p, Avalonia.Input.Key.Delete);
        await PumpUntil(() => vm.Tracks.Count == 2);
        Assert.Equal(Ids(p, 1, 4), p.Playlist.TrackIds);

        Key(p, Avalonia.Input.Key.Z, TestKeys.Primary);
        await PumpUntil(() => vm.Tracks.Count == 3);
        Assert.Equal(step1, p.Playlist.TrackIds);
        Key(p, Avalonia.Input.Key.Z, TestKeys.Primary);
        await PumpUntil(() => vm.Tracks.Count == 6);
        Assert.Equal(original, p.Playlist.TrackIds);
        Assert.Equal(original, vm.Tracks.Select(t => t.Id));
        Key(p, Avalonia.Input.Key.Z, TestKeys.Primary); // nothing left: nothing happens
        Pump();
        Assert.Equal(original, p.Playlist.TrackIds);

        Key(p, Avalonia.Input.Key.Y, TestKeys.Primary);
        await PumpUntil(() => vm.Tracks.Count == 3);
        Assert.Equal(step1, p.Playlist.TrackIds);
        Key(p, Avalonia.Input.Key.Y, TestKeys.Primary);
        await PumpUntil(() => vm.Tracks.Count == 2);
        Assert.Equal(Ids(p, 1, 4), p.Playlist.TrackIds);
        p.Win.Close();
    }

    // ── A song listed twice (12-06 lead follow-up): a playlist row is a place, not a song ──
    //
    // Song 1 sits at rows 1 and 4 of [0, 1, 2, 3, 1, 4]. p.Songs is that display order, so
    // p.Songs[1] and p.Songs[4] are the same Track.

    private static readonly int[] Twice = { 0, 1, 2, 3, 1, 4 };

    private static int[] PaintedAt(Page p) => Enumerable.Range(0, p.PlaylistVm!.Tracks.Count)
        .Where(i => RowAt(p, i).Classes.Contains("ctrl-selected")).ToArray();

    private static List<Guid> IdsAt(Page p, params int[] rows) => rows.Select(i => p.Songs[i].Id).ToList();

    [AvaloniaFact]
    public async Task ASongListedTwice_AClickSelectsThatCopyOnly_CtrlAndShiftWorkPerRow()
    {
        var p = await Mount("playlist", playlistOrder: Twice);
        ClickRowAt(p, 4);
        Assert.Equal(new[] { 4 }, PaintedAt(p));
        Assert.Equal(1, p.State.Count);

        ClickRowAt(p, 1, TestKeys.Primary); // the other copy joins
        Assert.Equal(new[] { 1, 4 }, PaintedAt(p));
        Assert.Equal(2, p.State.Count); // the bar counts rows
        Assert.True(p.State.IsBarShown);
        ClickRowAt(p, 4, TestKeys.Primary); // and leaves alone
        Assert.Equal(new[] { 1 }, PaintedAt(p));
        Assert.Equal(1, p.State.Count);

        ClickRowAt(p, 0);
        ClickRowAt(p, 4, RawInputModifiers.Shift); // a range across both copies
        Assert.Equal(new[] { 0, 1, 2, 3, 4 }, PaintedAt(p));
        Assert.Equal(5, p.State.Count);
        ClickRowAt(p, 5);
        ClickRowAt(p, 3, RawInputModifiers.Shift); // from below, ending past the second copy
        Assert.Equal(new[] { 3, 4, 5 }, PaintedAt(p));
        Assert.Equal(3, p.State.Count);
        p.Win.Close();
    }

    /// <summary>The selection's places are found in one pass over the list, in list order, and
    /// agree with asking for each place alone; a place that is not listed is left out.</summary>
    [AvaloniaFact]
    public async Task ASongListedTwice_PlacesOfTheSelection_AreFoundInListOrder()
    {
        var p = await Mount("playlist", playlistOrder: Twice);
        var vm = p.PlaylistVm!;
        var all = vm.Rows();
        var places = vm.PlacesOf(new[] { all[4], all[0], all[1] }); // not in list order
        Assert.Equal(new[] { 0, 1, 4 }, places.Select(x => x.Index));
        Assert.Equal(new[] { all[0], all[1], all[4] }, places.Select(x => x.Row));
        Assert.All(places, x => Assert.Equal(vm.IndexOf(x.Row), x.Index));
        Assert.Empty(vm.PlacesOf(new[] { new PlaylistRow(p.Songs[1], 2) })); // no third copy
        Assert.Empty(vm.PlacesOf(Array.Empty<PlaylistRow>()));
        p.Win.Close();
    }

    /// <summary>Delete on the second copy removes the second copy; Ctrl+Z puts it back at its
    /// place, Ctrl+Y removes that same copy again. The same for the first copy.</summary>
    [AvaloniaTheory]
    [InlineData(4)]
    [InlineData(1)]
    public async Task ASongListedTwice_DeleteRemovesTheSelectedCopy_UndoAndRedoThatCopy(int row)
    {
        var p = await Mount("playlist", playlistOrder: Twice);
        var vm = p.PlaylistVm!;
        var original = p.Playlist!.TrackIds.ToList();
        var expected = IdsAt(p, Enumerable.Range(0, 6).Where(i => i != row).ToArray());

        ClickRowAt(p, row);
        Key(p, Avalonia.Input.Key.Delete);
        await PumpUntil(() => vm.Tracks.Count == 5);
        Assert.Equal(expected, p.Playlist.TrackIds);
        Assert.Equal(expected, vm.Tracks.Select(t => t.Id));

        Key(p, Avalonia.Input.Key.Z, TestKeys.Primary);
        await PumpUntil(() => vm.Tracks.Count == 6);
        Assert.Equal(original, p.Playlist.TrackIds);
        Assert.Equal(original, vm.Tracks.Select(t => t.Id));

        Key(p, Avalonia.Input.Key.Y, TestKeys.Primary);
        await PumpUntil(() => vm.Tracks.Count == 5);
        Assert.Equal(expected, p.Playlist.TrackIds);
        p.Win.Close();
    }

    /// <summary>Both copies selected: Delete removes both (the song leaves the playlist);
    /// Ctrl+Z puts both back.</summary>
    [AvaloniaFact]
    public async Task ASongListedTwice_BothCopiesSelected_DeleteRemovesBoth()
    {
        var p = await Mount("playlist", playlistOrder: Twice);
        var vm = p.PlaylistVm!;
        var original = p.Playlist!.TrackIds.ToList();
        ClickRowAt(p, 1);
        ClickRowAt(p, 4, TestKeys.Primary);
        Key(p, Avalonia.Input.Key.Delete);
        await PumpUntil(() => vm.Tracks.Count == 4);
        Assert.Equal(IdsAt(p, 0, 2, 3, 5), p.Playlist.TrackIds);
        Key(p, Avalonia.Input.Key.Z, TestKeys.Primary);
        await PumpUntil(() => vm.Tracks.Count == 6);
        Assert.Equal(original, p.Playlist.TrackIds);
        p.Win.Close();
    }

    /// <summary>The row menu's Remove on the second copy removes the second copy.</summary>
    [AvaloniaFact]
    public async Task ASongListedTwice_MenuRemoveOnTheSecondCopy_RemovesThatCopy()
    {
        var p = await Mount("playlist", playlistOrder: Twice);
        var vm = p.PlaylistVm!;
        var item = RowAt(p, 4);
        item.RaiseEvent(new ContextRequestedEventArgs());
        Pump();
        var menu = item.ContextMenu!;
        vm.RemoveTrackCommand.Execute(p.Songs[4]); // what the menu's Remove runs
        menu.Close();
        await PumpUntil(() => vm.Tracks.Count == 5);
        Assert.Equal(IdsAt(p, 0, 1, 2, 3, 5), p.Playlist!.TrackIds);
        p.Win.Close();
    }

    /// <summary>Play from the second copy's menu and from its row's play button starts there (both
    /// played from the first copy: the queue held the song twice more); the first copy's from there.</summary>
    [AvaloniaTheory]
    [InlineData(4, true)]
    [InlineData(4, false)]
    [InlineData(1, true)]
    [InlineData(1, false)]
    public async Task ASongListedTwice_PlayFromTheMenuOrThePlayButton_StartsAtThatCopy(int row, bool menu)
    {
        var p = await Mount("playlist", playlistOrder: Twice);
        var vm = p.PlaylistVm!;
        var item = RowAt(p, row);
        if (menu)
        {
            item.RaiseEvent(new ContextRequestedEventArgs());
            Pump();
            vm.PlayFromCommand.Execute(p.Songs[row]); // what the menu's Play runs
            item.ContextMenu!.Close();
        }
        else
        {
            var button = item.GetVisualDescendants().OfType<Button>()
                .Single(b => Equals(ToolTip.GetTip(b), Noctis.Localization.Loc.T("Playlist.PlayFromHereTip")));
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        Pump();
        Assert.Same(p.Songs[row], p.Player.CurrentTrack);
        Assert.Equal(p.Songs.Skip(row + 1).ToArray(), p.Player.UpNext.ToArray());
        p.Win.Close();
    }

    /// <summary>The rows painted as playing (the row body's now-playing fill).</summary>
    private static int[] PlayingRows(Page p) => Enumerable.Range(0, p.Songs.Count)
        .Where(i => RowAt(p, i).GetVisualDescendants().OfType<Border>()
            .First(b => b.Classes.Contains("row-body")).Classes.Contains("now-playing"))
        .ToArray();

    /// <summary>12-13: with a song listed twice only the copy that plays shows as playing (both
    /// did: the two rows are one Track). Started at either copy, reached by Next from the first,
    /// started with Shuffle on; started elsewhere (its place unknown), the first copy only.</summary>
    [AvaloniaFact]
    public async Task ASongListedTwice_OnlyTheCopyPlaying_ShowsAsPlaying()
    {
        var p = await Mount("playlist", playlistOrder: Twice); // rows 1 and 4: the same song
        var vm = p.PlaylistVm!;
        Assert.Same(p.Songs[1], p.Songs[4]);

        vm.PlayFromRow(vm.RowAt(4)!);
        Pump();
        Assert.Same(p.Songs[4], p.Player.CurrentTrack);
        Assert.Equal(new[] { 4 }, PlayingRows(p));

        vm.PlayFromRow(vm.RowAt(1)!);
        Pump();
        Assert.Equal(new[] { 1 }, PlayingRows(p));

        // Next, Next, Next: rows 2, 3, then the second copy.
        foreach (var expected in new[] { 2, 3, 4 })
        {
            p.Player.NextCommand.Execute(null);
            Pump();
            Assert.Equal(new[] { expected }, PlayingRows(p));
        }
        p.Player.PreviousCommand.Execute(null);
        Pump();
        Assert.Equal(new[] { 3 }, PlayingRows(p));

        // Shuffle on: the clicked copy plays first.
        p.Player.IsShuffleEnabled = true;
        vm.PlayFromRow(vm.RowAt(4)!);
        Pump();
        Assert.Same(p.Songs[4], p.Player.CurrentTrack);
        Assert.Equal(new[] { 4 }, PlayingRows(p));
        p.Player.IsShuffleEnabled = false;

        // Started somewhere else: the first copy.
        p.Player.ReplaceQueueAndPlay(new[] { p.Songs[5], p.Songs[4] }, 1);
        Pump();
        Assert.Equal(new[] { 1 }, PlayingRows(p));
        p.Win.Close();
    }

    /// <summary>A drag of the second copy moves the second copy (it moved the first one);
    /// Ctrl+Z puts it back, Ctrl+Y moves it again.</summary>
    [AvaloniaFact]
    public async Task ASongListedTwice_DragOfTheSecondCopy_MovesThatCopy_UndoRedo()
    {
        var p = await Mount("playlist", playlistOrder: Twice);
        var vm = p.PlaylistVm!;
        var original = p.Playlist!.TrackIds.ToList();
        var row = RowAt(p, 4);
        var start = row.TranslatePoint(new Point(17, row.Bounds.Height - 18), p.Win)!.Value;
        var top = RowAt(p, 0);
        var end = top.TranslatePoint(new Point(17, 4), p.Win)!.Value;
        p.Win.MouseMove(start);
        p.Win.MouseDown(start, MouseButton.Left);
        Pump();
        for (var i = 1; i <= 12; i++) { p.Win.MouseMove(start + (end - start) * (i / 12.0), RawInputModifiers.LeftMouseButton); Pump(1); }
        p.Win.MouseUp(end, MouseButton.Left);
        await PumpUntil(() => !p.Playlist.TrackIds.SequenceEqual(original));
        await PumpUntil(() => vm.CanUndo, 1500);
        var moved = IdsAt(p, 4, 0, 1, 2, 3, 5); // the second copy on top, the first still at its place
        Assert.Equal(moved, p.Playlist.TrackIds);

        Key(p, Avalonia.Input.Key.Z, TestKeys.Primary);
        await PumpUntil(() => p.Playlist.TrackIds.SequenceEqual(original));
        Assert.Equal(original, p.Playlist.TrackIds);
        Key(p, Avalonia.Input.Key.Y, TestKeys.Primary);
        await PumpUntil(() => p.Playlist.TrackIds.SequenceEqual(moved));
        Assert.Equal(moved, p.Playlist.TrackIds);
        p.Win.Close();
    }

    /// <summary>A selected block that holds one copy: the drag moves that copy with the block,
    /// the other copy stays; the selection stays on the moved rows.</summary>
    [AvaloniaFact]
    public async Task ASongListedTwice_DragOfABlockWithOneCopy_MovesThatCopy()
    {
        var p = await Mount("playlist", playlistOrder: Twice);
        var vm = p.PlaylistVm!;
        ClickRowAt(p, 4);
        ClickRowAt(p, 5, TestKeys.Primary);
        var row = RowAt(p, 5);
        var start = row.TranslatePoint(new Point(17, row.Bounds.Height - 18), p.Win)!.Value;
        var top = RowAt(p, 0);
        var end = top.TranslatePoint(new Point(17, 4), p.Win)!.Value;
        p.Win.MouseMove(start);
        p.Win.MouseDown(start, MouseButton.Left);
        Pump();
        for (var i = 1; i <= 12; i++) { p.Win.MouseMove(start + (end - start) * (i / 12.0), RawInputModifiers.LeftMouseButton); Pump(1); }
        p.Win.MouseUp(end, MouseButton.Left);
        await PumpUntil(() => vm.CanUndo, 3000);
        Assert.Equal(IdsAt(p, 4, 5, 0, 1, 2, 3), p.Playlist!.TrackIds);
        await PumpUntil(() => PaintedAt(p).Length == 2);
        Assert.Equal(new[] { 0, 1 }, PaintedAt(p));
        Assert.Equal(2, p.State.Count);
        p.Win.Close();
    }

    /// <summary>Sorted by Title (not the playlist's own order): Delete removes the selected
    /// songs; Ctrl+Z puts them back at their places in the saved order.</summary>
    [AvaloniaFact]
    public async Task DeleteAndUndo_WhileSortedByTitle_KeepTheSavedOrder()
    {
        var p = await Mount("playlist");
        var vm = p.PlaylistVm!;
        // The songs' titles run in the saved order: reverse the saved order so the two differ.
        p.Playlist!.TrackIds.Reverse();
        var original = p.Playlist.TrackIds.ToList();
        vm.SetSortCommand.Execute("Title");
        await PumpUntil(() => vm.Tracks.First() == p.Songs.OrderBy(s => s.Title).First());
        Assert.Equal(PlaylistSortMode.Title, vm.SortMode);
        Assert.NotEqual(original, vm.Tracks.Select(t => t.Id));

        var shown = vm.Tracks.ToList();
        await PumpUntil(() => RowAt(p, 1) != null);
        ClickRowAt(p, 1);
        ClickRowAt(p, 3, TestKeys.Primary);
        Key(p, Avalonia.Input.Key.Delete);
        await PumpUntil(() => vm.Tracks.Count == 4);
        Assert.DoesNotContain(shown[1].Id, p.Playlist.TrackIds);
        Assert.DoesNotContain(shown[3].Id, p.Playlist.TrackIds);

        Key(p, Avalonia.Input.Key.Z, TestKeys.Primary);
        await PumpUntil(() => vm.Tracks.Count == 6);
        Assert.Equal(original, p.Playlist.TrackIds);
        Assert.Equal(shown, vm.Tracks.ToList()); // still shown by title
        p.Win.Close();
    }

    /// <summary>The page's rename box has the keyboard: Delete and Ctrl+Z / Ctrl+Y are the
    /// box's (it edits the name), the playlist is not touched.</summary>
    [AvaloniaFact]
    public async Task RenameBoxFocused_DeleteAndCtrlZ_BelongToTheBox()
    {
        var p = await Mount("playlist");
        var vm = p.PlaylistVm!;
        await vm.RemoveTracksAsync(new[] { p.Songs[5] }); // something Ctrl+Z could undo
        Assert.True(vm.CanUndo);
        var before = p.Playlist!.TrackIds.ToList();
        ClickRow(p, 1);
        vm.StartRenameCommand.Execute(null);
        var box = p.View.FindControl<TextBox>("RenameBox")!;
        await PumpUntil(() => box.IsFocused);
        Assert.True(box.IsFocused);

        Key(p, Avalonia.Input.Key.Delete);
        Key(p, Avalonia.Input.Key.Z, TestKeys.Primary);
        Key(p, Avalonia.Input.Key.Y, TestKeys.Primary);
        Pump();
        Assert.Equal(before, p.Playlist.TrackIds);
        Assert.True(vm.CanUndo); // the step is still there for when the box is left
        p.Win.Close();
    }

    /// <summary>A text box anywhere in the window (the top bar's search box is one): Ctrl+Z is
    /// the box's own undo, never the playlist's.</summary>
    [AvaloniaFact]
    public async Task CtrlZ_WhileATextBoxHasFocus_DoesNotUndoThePlaylist()
    {
        var p = await Mount("playlist");
        var vm = p.PlaylistVm!;
        await vm.RemoveTracksAsync(new[] { p.Songs[2] });
        var before = p.Playlist!.TrackIds.ToList();
        var box = new TextBox();
        ((Panel)p.View.GetVisualDescendants().OfType<Grid>().First()).Children.Add(box);
        Pump();
        box.Focus();
        Pump();
        Key(p, Avalonia.Input.Key.Z, TestKeys.Primary);
        Pump();
        Assert.Equal(before, p.Playlist.TrackIds);
        Assert.True(vm.CanUndo);
        p.Win.Close();
    }

    /// <summary>A dialog (Add to Playlist, Edit Info ... are windows of their own) has the
    /// keyboard: its Delete / Ctrl+Z never reach the playlist page under it.</summary>
    [AvaloniaFact]
    public async Task KeysInADialog_DoNotReachThePlaylist()
    {
        var p = await Mount("playlist");
        var vm = p.PlaylistVm!;
        await vm.RemoveTracksAsync(new[] { p.Songs[2] });
        ClickRow(p, 1);
        var before = p.Playlist!.TrackIds.ToList();
        var dialog = new Window { Width = 300, Height = 200, Content = new Button { Content = "OK" } };
        _ = dialog.ShowDialog(p.Win);
        Pump();
        dialog.KeyPress(Avalonia.Input.Key.Delete, RawInputModifiers.None, PhysicalKey.None, null);
        dialog.KeyPress(Avalonia.Input.Key.Z, TestKeys.Primary, PhysicalKey.None, null);
        Pump();
        Assert.Equal(before, p.Playlist.TrackIds);
        Assert.True(vm.CanUndo);
        dialog.Close();
        p.Win.Close();
    }

    /// <summary>Another page in front (the playlist page left for the Songs page, its view
    /// model kept in Back history): Ctrl+Z there does nothing to the playlist. Back on the
    /// playlist, the step is still there and Ctrl+Z undoes it.</summary>
    [AvaloniaFact]
    public async Task CtrlZ_OnAnotherPage_LeavesThePlaylist_BackOnItUndoes()
    {
        var p = await Mount("playlist");
        var vm = p.PlaylistVm!;
        var original = p.Playlist!.TrackIds.ToList();
        await vm.RemoveTracksAsync(new[] { p.Songs[2] });
        var removed = p.Playlist.TrackIds.ToList();

        var songsVm = new LibrarySongsViewModel(p.Library, p.Player, p.Sidebar, p.Persistence);
        p.Win.Content = new LibrarySongsView { DataContext = songsVm };
        songsVm.IsActive = true;
        Pump();
        Key(p, Avalonia.Input.Key.Z, TestKeys.Primary);
        Key(p, Avalonia.Input.Key.Y, TestKeys.Primary);
        Pump();
        Assert.Equal(removed, p.Playlist.TrackIds);

        p.Win.Content = p.View; // Back: the same page view model
        Pump();
        Key(p, Avalonia.Input.Key.Z, TestKeys.Primary);
        await PumpUntil(() => vm.Tracks.Count == 6);
        Assert.Equal(original, p.Playlist.TrackIds);
        songsVm.Dispose();
        p.Win.Close();
    }

    /// <summary>Opening the playlist again (sidebar row, Playlists grid) makes a new page: it
    /// starts with no steps, so Ctrl+Z there does not undo what was done on the earlier visit.</summary>
    [AvaloniaFact]
    public async Task ReopenedPlaylist_StartsWithNoUndoSteps()
    {
        var p = await Mount("playlist");
        await p.PlaylistVm!.RemoveTracksAsync(new[] { p.Songs[2] });
        Assert.True(p.PlaylistVm.CanUndo);
        var reopened = new PlaylistViewModel(p.Playlist!, p.Player, p.Library, p.Persistence, p.Sidebar);
        Assert.False(reopened.CanUndo);
        Assert.False(await reopened.UndoAsync());
        reopened.Dispose();
        p.Win.Close();
    }

    /// <summary>Add to Playlist from another page while the playlist page is open: the playlist
    /// changed under the steps, so Ctrl+Z drops them and touches nothing (the new song stays,
    /// no song comes back twice).</summary>
    [AvaloniaFact]
    public async Task AddToPlaylistFromElsewhere_DropsTheSteps_TheNewSongStays()
    {
        var p = await Mount("playlist", count: 7, playlistOrder: new[] { 0, 1, 2, 3, 4, 5 });
        var vm = p.PlaylistVm!;
        await vm.RemoveTracksAsync(new[] { p.Songs[1] });
        await p.Sidebar.AddTracksToPlaylist(p.Playlist!.Id, new[] { p.Library.TrackList[6] });
        await PumpUntil(() => vm.Tracks.Count == 6);
        var now = p.Playlist.TrackIds.ToList();
        Key(p, Avalonia.Input.Key.Z, TestKeys.Primary);
        Pump();
        Assert.Equal(now, p.Playlist.TrackIds);
        Assert.False(vm.CanUndo);
        p.Win.Close();
    }

    /// <summary>Luwi: "moving a Song's position within a Playlist". A drag of one row, and a
    /// drag of a selection of rows, are undone by Ctrl+Z and done again by Ctrl+Y.</summary>
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DragReorder_IsUndoneByCtrlZ_AndRedoneByCtrlY(bool block)
    {
        var p = await Mount("playlist");
        var vm = p.PlaylistVm!;
        var original = p.Playlist!.TrackIds.ToList();
        if (block)
        {
            ClickRow(p, 0);
            ClickRow(p, 1, TestKeys.Primary);
        }
        var start = Plain(p, 1);
        var end = Plain(p, 4) + new Point(0, 30);
        p.Win.MouseMove(start);
        p.Win.MouseDown(start, MouseButton.Left);
        Pump();
        for (var i = 1; i <= 12; i++) { p.Win.MouseMove(start + (end - start) * (i / 12.0), RawInputModifiers.LeftMouseButton); Pump(1); }
        p.Win.MouseUp(end, MouseButton.Left);
        await PumpUntil(() => !p.Playlist.TrackIds.SequenceEqual(original));
        await PumpUntil(() => vm.CanUndo, 1500);
        var moved = p.Playlist.TrackIds.ToList();
        Assert.NotEqual(original, moved);
        _output?.WriteLine($"block={block}: {string.Join(",", moved.Select(id => p.Songs.ToList().FindIndex(s => s.Id == id)))}");

        Key(p, Avalonia.Input.Key.Z, TestKeys.Primary);
        await PumpUntil(() => p.Playlist.TrackIds.SequenceEqual(original));
        Assert.Equal(original, p.Playlist.TrackIds);
        Assert.Equal(original, vm.Tracks.Select(t => t.Id));
        Key(p, Avalonia.Input.Key.Y, TestKeys.Primary);
        await PumpUntil(() => p.Playlist.TrackIds.SequenceEqual(moved));
        Assert.Equal(moved, p.Playlist.TrackIds);
        p.Win.Close();
    }

    [Fact]
    public void SettingsShortcuts_ListTheSongListKeys()
    {
        var win = FixedShortcutRow.SongListKeys(isMac: false);
        Assert.Contains(win, r => r.GestureParts.SequenceEqual(new[] { "Del" }));
        Assert.Contains(win, r => r.GestureParts.SequenceEqual(new[] { "Ctrl", "Z" }));
        Assert.Contains(win, r => r.GestureParts.SequenceEqual(new[] { "Ctrl", "Y" }));
        var mac = FixedShortcutRow.SongListKeys(isMac: true);
        Assert.Contains(mac, r => r.GestureParts.SequenceEqual(new[] { "⌫" }));
        Assert.Contains(mac, r => r.GestureParts.SequenceEqual(new[] { "⌘", "Z" }));
        Assert.All(win.Concat(mac), r => Assert.False(string.IsNullOrEmpty(r.Label)));
    }
}
