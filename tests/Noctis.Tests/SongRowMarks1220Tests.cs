using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Discord 12-19, "Random ass bug": Andre double-clicked "Mercy" to play it, pressed Next on the
/// mini player, and Mercy "got marked". Luwi: the filled playing row reads as a selection.
/// The evidence (Andre's steps through the real input path: the mark is the selection his click
/// made, Next neither makes nor moves one) and the two Settings › Appearance rows built for it:
/// Highlight Clicked Song (off: a row picked by a plain click shows no mark; Ctrl / Shift / the
/// arrow keys still do) and Playing Song Highlight (Title Only: no fill, the title in the accent).
/// </summary>
[Collection("ArtistCredit global configuration")]
public class SongRowMarks1220Tests
{
    private readonly ITestOutputHelper _o;

    public SongRowMarks1220Tests(ITestOutputHelper o)
    {
        _o = o;
        ArtistCredit.ResetToDefaults();
    }

    private static void EnsureAppStyles()
    {
        var app = Application.Current!;
        if (app.Resources.TryGetResource("HeartFillIcon", null, out _)) return;
        app.Resources["InterSemiBold"] = FontFamily.Default;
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

    /// <summary>Waits out the selection ring's 160 ms fade.</summary>
    private static async Task Settle()
    {
        for (var i = 0; i < 20; i++) { await Task.Delay(20); Pump(1); }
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

    /// <summary>Keeps the saved settings as their JSON text, as the settings file does.</summary>
    private sealed class RoundTripPersistence : TestPersistenceService
    {
        private string? _json;
        public override Task<AppSettings> LoadSettingsAsync() =>
            Task.FromResult(_json == null ? new AppSettings() : System.Text.Json.JsonSerializer.Deserialize<AppSettings>(_json)!);
        public override Task SaveSettingsAsync(AppSettings settings)
        {
            _json = System.Text.Json.JsonSerializer.Serialize(settings);
            return Task.CompletedTask;
        }
    }

    private sealed class NoOpPlayHistory : IPlayHistoryService
    {
        public IReadOnlyList<PlayHistoryEvent> Events => Array.Empty<PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }

    private sealed record Page(string Kind, Window Win, UserControl View, IReadOnlyList<Track> Songs, PlayerViewModel Player)
    {
        public List<ListBoxItem> Rows => View.GetVisualDescendants().OfType<ListBoxItem>()
            .Where(r => r.IsVisible && r.DataContext is Track).ToList();

        public ListBoxItem Row(int i) => Rows.First(r => ReferenceEquals(r.DataContext, Songs[i]));

        public IReadOnlyList<Track> Selected => ((ITrackSelectionSource)View).GetSelectedTracks();

        public int[] SelectedIndices() => Enumerable.Range(0, Songs.Count).Where(i => Selected.Contains(Songs[i])).ToArray();

        public int[] PaintedRows() => Enumerable.Range(0, Songs.Count)
            .Where(i => Rows.Any(r => ReferenceEquals(r.DataContext, Songs[i]) && r.Classes.Contains("ctrl-selected"))).ToArray();

        /// <summary>Rows whose selection ring shows (any opacity above zero).</summary>
        public int[] MarkedRows() => Enumerable.Range(0, Songs.Count)
            .Where(i => Rows.Any(r => ReferenceEquals(r.DataContext, Songs[i]) && Ring(r).Opacity > 0.01)).ToArray();
    }

    private static Border Ring(Control row) =>
        row.GetVisualDescendants().OfType<Border>().First(b => b.Name == "PART_SelectRing");

    private static Border Body(ListBoxItem row) =>
        row.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("row-body"));

    private static Track Song(int i, Guid albumId) => new()
    {
        Id = Guid.NewGuid(), Title = $"Song {i:00}", Artist = "Artist", AlbumArtist = "Artist", Album = "Album",
        AlbumId = albumId, TrackNumber = i + 1, DiscNumber = 1, Duration = TimeSpan.FromMinutes(3),
        FilePath = TestPaths.Primary("marks1220", $"{i:00}.mp3"), DateAdded = new DateTime(2020, 1, 1),
    };

    private static async Task<Page> Mount(string kind, int count = 6)
    {
        EnsureAppStyles();
        var lib = new FakeLibraryService();
        var albumId = Guid.NewGuid();
        var songs = Enumerable.Range(0, count).Select(i => Song(i, albumId)).ToList();
        lib.TrackList.AddRange(songs);
        var persistence = new TestPersistenceService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
        var sidebar = new SidebarViewModel(persistence, lib);
        UserControl view;
        Func<IReadOnlyList<Track>> order;
        switch (kind)
        {
            case "songs":
            {
                var vm = new LibrarySongsViewModel(lib, player, sidebar, persistence);
                view = new LibrarySongsView { DataContext = vm };
                var w = new Window { Width = 1400, Height = 900, Content = view };
                w.Show();
                vm.IsActive = true;
                await PumpUntil(() => view.GetVisualDescendants().OfType<ListBoxItem>().Count(r => r.IsVisible) >= count);
                return new Page(kind, w, view, vm.FilteredTracks.ToList(), player);
            }
            case "album":
            {
                var album = new Album { Id = albumId, Name = "Album", Artist = "Artist", Tracks = songs };
                ((List<Album>)lib.Albums).Add(album);
                var vm = new AlbumDetailViewModel(album, player, persistence, lib, sidebar, new FakeLastFm());
                view = new AlbumDetailView { DataContext = vm };
                order = () => vm.Tracks.ToList();
                break;
            }
            default:
            {
                var playlist = new Playlist { Id = Guid.NewGuid(), Name = "P", TrackIds = songs.Select(s => s.Id).ToList() };
                sidebar.Playlists.Add(playlist);
                var pvm = new PlaylistViewModel(playlist, player, lib, persistence, sidebar);
                view = new PlaylistView { DataContext = pvm };
                order = () => pvm.Tracks.ToList();
                break;
            }
        }
        var win = new Window { Width = 1400, Height = 900, Content = view };
        win.Show();
        await PumpUntil(() => view.GetVisualDescendants().OfType<ListBoxItem>().Count(r => r.IsVisible && r.DataContext is Track) >= count);
        return new Page(kind, win, view, order(), player);
    }

    private static Point Plain(Page p, int i)
    {
        var row = p.Row(i);
        var x = p.Kind == "songs" ? 200 : 17;
        return row.TranslatePoint(new Point(x, row.Bounds.Height - 18), p.Win)!.Value;
    }

    private static void ClickRow(Page p, int i, RawInputModifiers mods = RawInputModifiers.None)
    {
        var at = Plain(p, i);
        p.Win.MouseMove(at, mods);
        p.Win.MouseDown(at, MouseButton.Left, mods);
        p.Win.MouseUp(at, MouseButton.Left, mods);
        Pump();
    }

    /// <summary>A double click as the window delivers it: the first press (which selects the
    /// row), the second, then the list's DoubleTapped (which plays it).</summary>
    private static void DoubleClickRow(Page p, int i)
    {
        ClickRow(p, i);
        ClickRow(p, i);
        var row = p.Row(i);
        var pointer = new Pointer(1, PointerType.Mouse, true);
        var press = new PointerPressedEventArgs(row, pointer, p.Win, Plain(p, i), 0,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None, 2);
        row.RaiseEvent(new TappedEventArgs(InputElement.DoubleTappedEvent, press));
        Pump();
    }

    private static void MoveAwayAndBlur(Page p)
    {
        // The pointer leaves the list for the mini player.
        p.Win.MouseMove(new Point(-50, -50));
        Pump();
    }

    public static IEnumerable<object[]> Lists => new[] { new object[] { "songs" }, new object[] { "album" }, new object[] { "playlist" } };

    // ── The evidence: Andre's steps ──

    /// <summary>Double-click a row to play it, then Next from outside the list (the mini player's
    /// Next button runs Player.NextCommand): the clicked row is the only selected and painted row
    /// before and after, and the song Next starts is not selected. The mark is the click's.</summary>
    [AvaloniaTheory]
    [MemberData(nameof(Lists))]
    public async Task DoubleClickThenNextFromOutside_TheMarkIsTheClicksSelection_NextAddsNone(string kind)
    {
        var p = await Mount(kind);
        DoubleClickRow(p, 2);
        Assert.Same(p.Songs[2], p.Player.CurrentTrack);
        Assert.Equal(new[] { 2 }, p.SelectedIndices());
        Assert.Equal(new[] { 2 }, p.PaintedRows());

        MoveAwayAndBlur(p);
        p.Player.NextCommand.Execute(null);
        await PumpUntil(() => ReferenceEquals(p.Player.CurrentTrack, p.Songs[3]));
        await Settle();
        Assert.Same(p.Songs[3], p.Player.CurrentTrack);
        _o.WriteLine($"{kind}: selected [{string.Join(",", p.SelectedIndices())}] painted [{string.Join(",", p.PaintedRows())}] marked [{string.Join(",", p.MarkedRows())}]");
        Assert.Equal(new[] { 2 }, p.SelectedIndices());
        Assert.Equal(new[] { 2 }, p.PaintedRows());
        Assert.Equal(new[] { 2 }, p.MarkedRows());
        p.Win.Close();
    }

    /// <summary>Without a click on the list, songs started and skipped from outside it (Next,
    /// Previous, a song started elsewhere) never select or mark a row.</summary>
    [AvaloniaTheory]
    [MemberData(nameof(Lists))]
    public async Task TrackChangesFromOutside_NeverMarkARow(string kind)
    {
        var p = await Mount(kind);
        p.Player.ReplaceQueueAndPlay(p.Songs.ToList(), 1);
        await PumpUntil(() => ReferenceEquals(p.Player.CurrentTrack, p.Songs[1]));
        p.Player.NextCommand.Execute(null);
        await PumpUntil(() => ReferenceEquals(p.Player.CurrentTrack, p.Songs[2]));
        p.Player.NextCommand.Execute(null);
        await PumpUntil(() => ReferenceEquals(p.Player.CurrentTrack, p.Songs[3]));
        await Settle();
        Assert.Same(p.Songs[3], p.Player.CurrentTrack);
        Assert.Empty(p.SelectedIndices());
        Assert.Empty(p.PaintedRows());
        Assert.Empty(p.MarkedRows());
        p.Win.Close();
    }

    // ── A: Highlight Clicked Song ──

    [AvaloniaTheory]
    [MemberData(nameof(Lists))]
    public async Task HighlightClickedSong_On_TheClickedRowIsMarked_AsToday(string kind)
    {
        var p = await Mount(kind);
        ClickRow(p, 1);
        await Settle();
        Assert.Equal(new[] { 1 }, p.MarkedRows());
        Assert.Equal(1, Ring(p.Row(1)).Opacity, 2);
        p.Win.Close();
    }

    [AvaloniaTheory]
    [MemberData(nameof(Lists))]
    public async Task HighlightClickedSong_Off_ClickAndDoubleClickLeaveNoMark_OnPurposeSelectionsShow(string kind)
    {
        var p = await Mount(kind);
        p.Win.Classes.Add("quiet-click-select");

        // A plain click and a double-click: selected (menus, Enter and the keys still act on it), no mark.
        ClickRow(p, 1);
        await Settle();
        Assert.Equal(new[] { 1 }, p.SelectedIndices());
        Assert.Empty(p.MarkedRows());
        DoubleClickRow(p, 2);
        p.Player.NextCommand.Execute(null);
        await PumpUntil(() => ReferenceEquals(p.Player.CurrentTrack, p.Songs[3]));
        await Settle();
        Assert.Equal(new[] { 2 }, p.SelectedIndices());
        Assert.Empty(p.MarkedRows());

        // Ctrl+click builds a selection: every row of it shows.
        ClickRow(p, 4, TestKeys.Primary);
        await Settle();
        Assert.Equal(new[] { 2, 4 }, p.MarkedRows());
        // Ctrl+click one off again: the row left was chosen with Ctrl in play, it keeps its mark.
        ClickRow(p, 4, TestKeys.Primary);
        await Settle();
        Assert.Equal(new[] { 2 }, p.SelectedIndices());
        Assert.Equal(new[] { 2 }, p.MarkedRows());

        // Shift+click: the range shows.
        ClickRow(p, 0);
        ClickRow(p, 2, RawInputModifiers.Shift);
        await Settle();
        Assert.Equal(new[] { 0, 1, 2 }, p.MarkedRows());

        // The arrow keys: keyboard users see where they are.
        ClickRow(p, 1);
        await Settle();
        Assert.Empty(p.MarkedRows());
        p.Win.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.None, null);
        p.Win.KeyRelease(Key.Down, RawInputModifiers.None, PhysicalKey.None, null);
        Pump();
        await Settle();
        Assert.Equal(new[] { 2 }, p.SelectedIndices());
        Assert.Equal(new[] { 2 }, p.MarkedRows());

        // Switched back on: the clicked row is marked again at once.
        ClickRow(p, 3);
        await Settle();
        Assert.Empty(p.MarkedRows());
        p.Win.Classes.Remove("quiet-click-select");
        await Settle();
        Assert.Equal(new[] { 3 }, p.MarkedRows());
        p.Win.Close();
    }

    /// <summary>The pick is kept by the selection, not the row container: a row scrolled away and
    /// back (recycled) stays unmarked, and Ctrl+A shows every row.</summary>
    [AvaloniaFact]
    public async Task HighlightClickedSong_Off_SurvivesScroll_AndCtrlAShows()
    {
        var p = await Mount("songs", 120);
        p.Win.Classes.Add("quiet-click-select");
        ClickRow(p, 1);
        var list = ((LibrarySongsView)p.View).TrackList;
        list.ScrollIntoView(119);
        Pump(8);
        list.ScrollIntoView(0);
        Pump(8);
        await Settle();
        Assert.Equal(new[] { 1 }, p.SelectedIndices());
        Assert.Empty(p.MarkedRows());

        p.Win.KeyPressQwerty(PhysicalKey.A, TestKeys.Primary);
        Pump(2);
        await Settle();
        Assert.Contains(1, p.MarkedRows());
        Assert.Contains(5, p.MarkedRows());
        p.Win.Close();
    }

    // ── B: Playing Song Highlight ──

    private static Color BrushColor(IBrush? b) => b is ISolidColorBrush s ? s.Color : default;

    private static Color Resource(Control c, string key) =>
        c.TryFindResource(key, c.ActualThemeVariant, out var v) && v is ISolidColorBrush b ? b.Color : default;

    private static TextBlock Title(ListBoxItem row) =>
        row.GetVisualDescendants().OfType<TextBlock>().First(t => t.Classes.Contains("one-line-explicit-title"));

    [AvaloniaTheory]
    [MemberData(nameof(Lists))]
    public async Task PlayingSongHighlight_TitleOnly_NoFill_TitleInAccent_OtherTextAsAnyRow(string kind)
    {
        var p = await Mount(kind);
        p.Player.ReplaceQueueAndPlay(p.Songs.ToList(), 2);
        await PumpUntil(() => Body(p.Row(2)).Classes.Contains("now-playing"));
        await Settle();
        var playing = p.Row(2);
        var other = p.Row(4); // same stripe parity (odd child)
        var fill = Resource(playing, "NowPlayingRowBrush");
        var rowFg = Resource(playing, "NowPlayingRowForegroundBrush");
        var accentText = Resource(playing, "AccentTextExactBrush");

        // Full Row (default): today's fill and row foreground.
        Assert.Equal(fill, BrushColor(Body(playing).Background));
        Assert.Equal(rowFg, BrushColor(Title(playing).Foreground));

        p.Win.Classes.Add("playing-title-only");
        await Settle();
        Assert.Equal(BrushColor(Body(other).Background), BrushColor(Body(playing).Background));
        Assert.Equal(accentText, BrushColor(Title(playing).Foreground));
        Assert.NotEqual(BrushColor(Title(other).Foreground), BrushColor(Title(playing).Foreground));
        // Every other text of the row is drawn as on the row beside it.
        var texts = playing.GetVisualDescendants().OfType<TextBlock>().Where(t => !t.Classes.Contains("one-line-explicit-title") && t.IsEffectivelyVisible).ToList();
        var otherTexts = other.GetVisualDescendants().OfType<TextBlock>().Where(t => !t.Classes.Contains("one-line-explicit-title") && t.IsEffectivelyVisible).ToList();
        var plainColours = otherTexts.Select(t => BrushColor(t.Foreground)).ToHashSet();
        Assert.All(texts, t => Assert.Contains(BrushColor(t.Foreground), plainColours));
        // The bars stay (album page): in the accent, as the control draws them anywhere else.
        // (App.axaml includes the control's styles after Styles.axaml; the window stands in for it.)
        p.Win.Styles.Add(new StyleInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis/Controls/EqVisualizer.axaml") });
        Pump();
        playing = p.Row(2);
        if (playing.GetVisualDescendants().OfType<EqVisualizer>().FirstOrDefault(e => e.IsVisible) is { } eq)
        {
            Assert.Equal(Resource(playing, "AccentColorBrush"), BrushColor(eq.Foreground));
            p.Win.Classes.Remove("playing-title-only");
            Pump();
            Assert.Equal(rowFg, BrushColor(eq.Foreground)); // Full Row: the row foreground, as before
            p.Win.Classes.Add("playing-title-only");
            Pump();
        }

        // And back: the fill returns at once.
        p.Win.Classes.Remove("playing-title-only");
        await Settle();
        playing = p.Row(2);
        _o.WriteLine($"back: classes [{string.Join(",", Body(playing).Classes)}] win [{string.Join(",", p.Win.Classes)}] title {BrushColor(Title(playing).Foreground)} bg {BrushColor(Body(playing).Background)}");
        Assert.Equal(rowFg, BrushColor(Title(playing).Foreground));
        Assert.Equal(fill, BrushColor(Body(playing).Background));
        p.Win.Close();
    }

    /// <summary>Pixels (NOCTIS_TEST_SKIA=1): beside its text the playing row's paint is the
    /// accent fill with Full Row and exactly a plain row's with Title Only.</summary>
    [AvaloniaFact]
    public async Task PlayingSongHighlight_TitleOnly_Pixels()
    {
        if (!HeadlessTestApp.RealRendering) Assert.Skip("needs real Skia rendering (NOCTIS_TEST_SKIA=1)");
        var p = await Mount("songs");
        p.Player.ReplaceQueueAndPlay(p.Songs.ToList(), 2);
        await PumpUntil(() => Body(p.Row(2)).Classes.Contains("now-playing"));
        await Settle();
        Color Sample(int i)
        {
            var row = p.Row(i);
            var at = row.TranslatePoint(new Point(row.Bounds.Width - 260, 4), p.Win)!.Value;
            using var shot = AccentWindowTintTests.Shot(p.Win, null);
            using var l = shot.Lock();
            var px = new byte[4];
            System.Runtime.InteropServices.Marshal.Copy(l.Address + (int)at.Y * l.RowBytes + (int)at.X * 4, px, 0, 4);
            return Color.FromRgb(px[2], px[1], px[0]);
        }
        var full = Sample(2);
        var plain = Sample(4);
        _o.WriteLine($"full row {full}, plain row {plain}");
        Assert.NotEqual(plain, full);
        p.Win.Classes.Add("playing-title-only");
        await Settle();
        var titleOnly = Sample(2);
        _o.WriteLine($"title only {titleOnly}");
        Assert.Equal(plain, titleOnly);
        p.Win.Close();
    }

    // ── The settings ──

    [AvaloniaFact]
    public async Task Settings_DefaultToTodaysLook_SaveLoad_AndDriveTheWindowClasses()
    {
        var persistence = new RoundTripPersistence();
        var vm = new SettingsViewModel(persistence, new FakeLibraryService(), new NoOpPlayHistory());
        await vm.LoadAsync();
        Assert.True(vm.HighlightClickedSong);
        Assert.Equal(SettingsViewModel.PlayingHighlightFullRow, vm.PlayingSongHighlight);
        var win = new Window();
        MainWindow.ApplySongRowMarks(win, vm);
        Assert.DoesNotContain("quiet-click-select", win.Classes);
        Assert.DoesNotContain("playing-title-only", win.Classes);

        vm.HighlightClickedSong = false;
        vm.SelectedPlayingHighlightOption = vm.PlayingHighlightOptions.Single(o => o.Value == SettingsViewModel.PlayingHighlightTitleOnly);
        Assert.Equal(SettingsViewModel.PlayingHighlightTitleOnly, vm.PlayingSongHighlight);
        MainWindow.ApplySongRowMarks(win, vm);
        Assert.Contains("quiet-click-select", win.Classes);
        Assert.Contains("playing-title-only", win.Classes);
        await vm.SaveAsync();

        var reloaded = new SettingsViewModel(persistence, new FakeLibraryService(), new NoOpPlayHistory());
        await reloaded.LoadAsync();
        Assert.False(reloaded.HighlightClickedSong);
        Assert.Equal(SettingsViewModel.PlayingHighlightTitleOnly, reloaded.PlayingSongHighlight);
        Assert.Equal(SettingsViewModel.PlayingHighlightTitleOnly, reloaded.SelectedPlayingHighlightOption!.Value);

        // An unknown value from a hand-edited file falls back to the default.
        reloaded.PlayingSongHighlight = "Glow";
        Assert.Equal(SettingsViewModel.PlayingHighlightFullRow, reloaded.PlayingSongHighlight);
    }
}
