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
    public TrackListSelection1205Tests() => ArtistCredit.ResetToDefaults();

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

    private static async Task<Page> Mount(string kind, int count = 6, bool smart = false)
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
            {
                var vm = new LibrarySongsViewModel(lib, player, sidebar, persistence);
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
                playlist = new Playlist { Id = Guid.NewGuid(), Name = "P", TrackIds = songs.Select(t => t.Id).ToList() };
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
        await PumpUntil(() => view.GetVisualDescendants().OfType<ListBoxItem>().Count(r => r.IsVisible && r.DataContext is Track) >= count);
        if (kind == "album") order = ((AlbumDetailViewModel)view.DataContext!).Tracks.ToList();
        else if (pvm != null) order = pvm.Tracks.ToList();
        return new Page(kind, win, view, order, player, state, playlist, pvm, persistence, lib, sidebar);
    }

    /// <summary>A point on the row away from its links and buttons: the row number cell.</summary>
    private static Point Plain(Page p, int i)
    {
        var row = p.Row(i);
        var x = p.Kind == "songs" ? 200 : 17;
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

    public static IEnumerable<object[]> Lists => new[] { new object[] { "songs" }, new object[] { "album" }, new object[] { "playlist" } };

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
    public async Task ClickBesideTheRows_ClearsTheSelection(string kind)
    {
        var p = await Mount(kind);
        ClickRow(p, 1);
        ClickRow(p, 2, TestKeys.Primary);
        // Below the last row: the list's bottom padding (room for the playback island).
        var last = p.Row(p.Songs.Count - 1);
        Click(p, last.TranslatePoint(new Point(300, last.Bounds.Height + 40), p.Win)!.Value);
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

        foreach (var kind in new[] { "songs", "album" })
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
