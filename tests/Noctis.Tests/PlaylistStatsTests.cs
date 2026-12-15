using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;
using Track = Noctis.Models.Track;

namespace Noctis.Tests;

/// <summary>
/// Playlist statistics (Discord 12-05, Mistery: "which playlist you've listened to most or what
/// time do you play a specific playlist"): a play remembers the playlist it was started from,
/// and Statistics › Top Playlists ranks them in the page's period, with the chosen one's hours.
/// </summary>
[Collection("Localization")]
public class PlaylistStatsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "noctis-playlist-stats-" + Guid.NewGuid().ToString("N"));

    private readonly ITestOutputHelper _output;

    public PlaylistStatsTests(ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_dir);
        Loc.Instance.SetCulture("en");
    }

    public void Dispose()
    {
        Loc.Instance.SetCulture("en");
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private static List<Track> Songs(string name, int count) => Enumerable.Range(1, count).Select(n => new Track
    {
        Id = Guid.NewGuid(), Title = $"{name} {n}", Artist = "A", Album = name, TrackNumber = n,
        FilePath = TestPaths.Primary("Music", name, $"{n:00}.mp3"), Duration = TimeSpan.FromMinutes(3),
    }).ToList();

    // ── The play remembers its playlist ──

    [AvaloniaFact]
    public void APlayStartedFromAPlaylist_LogsThePlaylist_OthersDoNot()
    {
        var history = new PlayHistoryService(Path.Combine(_dir, "play_history.json"));
        var player = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(), new TestPersistenceService(),
            new FakeAnimatedCoverService());
        player.SetPlayHistory(history);
        var playlist = new Playlist { Name = "Night Drive" };
        var songs = Songs("Night", 3);

        player.WithSource(PlaySource.ForPlaylist(playlist)).ReplaceQueueAndPlay(songs, 0);
        var first = history.Events[^1];
        Assert.Equal(songs[0].Id, first.TrackId);
        Assert.Equal(playlist.Id, first.PlaylistId);
        Assert.Equal("Night Drive", first.PlaylistName);

        // A song added with Play Next is not "from" the playlist.
        var other = Songs("Other", 1)[0];
        player.AddNext(other);
        player.NextCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        var added = history.Events[^1];
        Assert.Equal(other.Id, added.TrackId);
        Assert.Null(added.PlaylistId);
        Assert.Null(added.PlaylistName);

        // An album start has no playlist.
        player.WithSource(new PlaySource(PlaySourceKind.Album, "Album", Guid.NewGuid().ToString())).ReplaceQueueAndPlay(Songs("Album", 2), 0);
        Assert.Null(history.Events[^1].PlaylistId);
    }

    [Fact]
    public void ThePlaylist_SurvivesTheLogFile_AndOldPlaysLoadWithout()
    {
        var path = Path.Combine(_dir, "play_history.json");
        var id = Guid.NewGuid();
        File.WriteAllText(path, $$"""
            [{"TrackId":"{{Guid.NewGuid()}}","Title":"Old","Artist":"A","PlayedAtUtc":"2026-09-01T10:00:00Z","Skipped":false}]
            """);
        var log = new PlayHistoryService(path);
        var song = Songs("S", 1)[0];
        log.RecordPlay(song, id, "Mix");
        log.RecordPlay(song);
        log.FlushAsync().Wait();

        var json = File.ReadAllText(path);
        Assert.Equal(1, json.Split("\"PlaylistId\"").Length - 1); // written only where there is one
        var reloaded = new PlayHistoryService(path).Events;
        Assert.Null(reloaded[0].PlaylistId);
        Assert.Equal(id, reloaded[1].PlaylistId);
        Assert.Equal("Mix", reloaded[1].PlaylistName);
        Assert.Null(reloaded[2].PlaylistId);
    }

    // ── Top Playlists ──

    private static readonly DateTime Now = new(2026, 12, 5, 22, 0, 0, DateTimeKind.Local);

    private static PlayHistoryEvent Play(Track t, DateTime local, Playlist? from = null, string? loggedName = null, bool skipped = false) => new()
    {
        TrackId = t.Id, Title = t.Title, Artist = t.Artist, PlayedAtUtc = local.ToUniversalTime(), Skipped = skipped,
        PlaylistId = from?.Id, PlaylistName = from == null ? null : loggedName ?? from.Name,
    };

    private static StatisticsViewModel.StatisticsResult Compute(IReadOnlyList<PlayHistoryEvent> events, IReadOnlyList<Track> tracks,
        ListeningPeriod period, IReadOnlyList<Playlist> playlists) =>
        StatisticsViewModel.Compute(tracks, Array.Empty<Album>(), Array.Empty<Artist>(), events, period, Now, null, playlists);

    [Fact]
    public void TopPlaylists_RankByPlays_WithListeningTimeAndCurrentNames()
    {
        var songs = Songs("S", 2); // 3 minutes each
        var gym = new Playlist { Name = "Gym" };
        var chill = new Playlist { Name = "Chill (renamed)" };
        var gone = new Playlist { Name = "Deleted mix" };
        var events = new List<PlayHistoryEvent>
        {
            Play(songs[0], Now.AddDays(-3).Date.AddHours(7), gym),
            Play(songs[1], Now.AddDays(-3).Date.AddHours(7.5), gym),
            Play(songs[0], Now.AddDays(-2).Date.AddHours(7), gym, skipped: true), // a play, no time
            Play(songs[0], Now.AddDays(-2).Date.AddHours(21), chill, loggedName: "Chill"),
            Play(songs[1], Now.AddDays(-2).Date.AddHours(21.5), chill, loggedName: "Chill"),
            Play(songs[0], Now.AddDays(-1).Date.AddHours(15), gone),
            Play(songs[1], Now.AddDays(-1).Date.AddHours(16)), // not from a playlist
            Play(songs[0], Now.AddHours(-1)),
        };
        var r = Compute(events, songs, ListeningPeriod.Last7Days, new[] { gym, chill }).Playlists;

        Assert.Equal(new[] { "Gym", "Chill (renamed)", "Deleted mix" }, r.Items.Select(p => p.Row.Title));
        Assert.Equal(new[] { 3, 2, 1 }, r.Items.Select(p => p.Row.Plays));
        Assert.Equal(TimeSpan.FromMinutes(6).Ticks, r.Items[0].ListenedTicks); // the skip adds none
        Assert.Equal(StatisticsViewModel.FormatDuration(TimeSpan.FromMinutes(6)), r.Items[0].Row.Subtitle);
        Assert.Equal(3, r.Items[0].HourBars[7].Count);
        Assert.True(r.Items[0].HourBars[7].IsPeak);
        Assert.Equal(2, r.Items[1].HourBars[21].Count);
        Assert.All(r.Items, p => Assert.True(p.Row.IsLinked));
        // The 7 days began before the first play that knew its playlist: said under the list.
        Assert.Contains(Now.AddDays(-3).ToString("MMM d, yyyy", System.Globalization.CultureInfo.CurrentCulture), r.Note);
    }

    [Fact]
    public void Note_SaysFromWhenPlaysKnowTheirPlaylist()
    {
        var songs = Songs("S", 1);
        var mix = new Playlist { Name = "Mix" };
        var older = new[] { Play(songs[0], Now.AddDays(-40)), Play(songs[0], Now.AddDays(-20)) };

        // Nothing recorded yet: from now on.
        var none = Compute(older, songs, ListeningPeriod.AllTime, new[] { mix }).Playlists;
        Assert.Empty(none.Items);
        Assert.Equal(Loc.T("Stats.PlaylistsFromNowOn"), none.Note);

        // Recorded since 3 days ago: every period here reaches back past it.
        var events = older.Append(Play(songs[0], Now.AddDays(-3), mix)).ToArray();
        var since = Now.AddDays(-3).ToString("MMM d, yyyy", System.Globalization.CultureInfo.CurrentCulture);
        Assert.Contains(since, Compute(events, songs, ListeningPeriod.AllTime, new[] { mix }).Playlists.Note);
        Assert.Contains(since, Compute(events, songs, ListeningPeriod.Last30Days, new[] { mix }).Playlists.Note);
        Assert.Contains(since, Compute(events, songs, ListeningPeriod.Last7Days, new[] { mix }).Playlists.Note);

        // A log that knew playlists before the 7 days began: nothing to say.
        var early = new[] { Play(songs[0], Now.AddDays(-20), mix), Play(songs[0], Now.AddDays(-2), mix) };
        Assert.Equal("", Compute(early, songs, ListeningPeriod.Last7Days, new[] { mix }).Playlists.Note);
    }

    /// <summary>
    /// The section's cost on the page's refresh: 50,000 plays, half started from one of eight
    /// playlists. Off the UI thread (Compute) and on it (the rows and the chart). Prints the
    /// numbers; the ceilings only catch a regression by an order of magnitude.
    /// </summary>
    [Fact]
    public void FiftyThousandPlays_TheSectionCostsLittle()
    {
        var songs = Songs("S", 2_000);
        var playlists = Enumerable.Range(0, 8).Select(i => new Playlist { Name = $"Mix {i}" }).ToArray();
        var rng = new Random(5);
        var start = Now.AddDays(-400);
        var events = Enumerable.Range(0, 50_000).Select(i => Play(songs[rng.Next(songs.Count)], start.AddMinutes(i * 11.5),
            i % 2 == 0 ? playlists[rng.Next(playlists.Length)] : null)).ToArray();
        var report = ListeningReportBuilder.Build(events, new PlayEventResolver(songs), ListeningPeriod.AllTime, Now);
        StatisticsViewModel.ComputePlaylists(events, report, playlists); // JIT
        var sw = Stopwatch.StartNew();
        var r = StatisticsViewModel.ComputePlaylists(events, report, playlists);
        sw.Stop();
        // No play knows its playlist: the scan for "since when" reads the whole log.
        var none = events.Select(e => new PlayHistoryEvent { TrackId = e.TrackId, Title = e.Title, Artist = e.Artist, PlayedAtUtc = e.PlayedAtUtc }).ToArray();
        var noneReport = ListeningReportBuilder.Build(none, new PlayEventResolver(songs), ListeningPeriod.AllTime, Now);
        var sw2 = Stopwatch.StartNew();
        StatisticsViewModel.ComputePlaylists(none, noneReport, playlists);
        sw2.Stop();
        _output.WriteLine($"[perf] top playlists, all time, 50,000 plays: {sw.Elapsed.TotalMilliseconds:0.0} ms ({r.Items.Count} rows); none recorded: {sw2.Elapsed.TotalMilliseconds:0.0} ms");
        Assert.Equal(8, r.Items.Count);
        Assert.True(sw.ElapsedMilliseconds < 500 && sw2.ElapsedMilliseconds < 500);
    }

    private static bool PumpUntil(Func<bool> condition, int budgetMs = 5000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < budgetMs)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition()) return true;
            Thread.Sleep(5);
        }
        Dispatcher.UIThread.RunJobs();
        return condition();
    }

    private sealed class History : IPlayHistoryService
    {
        public History(IReadOnlyList<PlayHistoryEvent> events) => Events = events;
        public IReadOnlyList<PlayHistoryEvent> Events { get; }
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }

    /// <summary>The page lists them and a row picks the hours shown; the pick survives a refresh.</summary>
    [AvaloniaFact]
    public void Page_ListsPlaylists_AndARowPicksTheHours()
    {
        var lib = new FakeLibraryService();
        var songs = Songs("S", 2);
        lib.TrackList.AddRange(songs);
        var gym = new Playlist { Name = "Gym" };
        var chill = new Playlist { Name = "Chill" };
        var today = DateTime.Today;
        var events = new[]
        {
            Play(songs[0], today.AddDays(-2).AddHours(7), gym), Play(songs[1], today.AddDays(-2).AddHours(7.5), gym),
            Play(songs[0], today.AddDays(-1).AddHours(21), chill), Play(songs[1], today.AddDays(-1).AddHours(23)),
        };
        var vm = new StatisticsViewModel(lib, new History(events)) { PlaylistSource = () => new[] { gym, chill } };
        var refresh = vm.RefreshAsync();
        Assert.True(PumpUntil(() => refresh.IsCompleted));

        Assert.True(vm.HasPlaylistPlays);
        Assert.Equal(new[] { "Gym", "Chill" }, vm.TopPlaylists.Select(r => r.Title));
        Assert.Equal(gym.Id, vm.SelectedPlaylistId);
        Assert.Equal("When you play Gym", vm.PlaylistHoursTitle);
        Assert.Equal(2, vm.PlaylistHourBars[7].Count);

        vm.SelectPlaylistCommand.Execute(vm.TopPlaylists[1]);
        Assert.Equal(chill.Id, vm.SelectedPlaylistId);
        Assert.Equal("When you play Chill", vm.PlaylistHoursTitle);
        Assert.Equal(1, vm.PlaylistHourBars[21].Count);
        Assert.Equal(0, vm.PlaylistHourBars[7].Count);

        refresh = vm.RefreshAsync();
        Assert.True(PumpUntil(() => refresh.IsCompleted));
        Assert.Equal(chill.Id, vm.SelectedPlaylistId);
    }

    // ── The page ──

    private static void EnsureAppStyles()
    {
        var app = Application.Current!;
        if (app.Resources.TryGetResource("HeartFillIcon", null, out _)) return;
        app.Resources["InterSemiBold"] = FontFamily.Default;
        app.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
        app.Styles.Add(new StyleInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Styles.axaml") });
    }

    private static void Pump(int ms)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(3); }
        Dispatcher.UIThread.RunJobs();
    }

    private static (StatisticsViewModel Vm, StatisticsView View, Window Window) ShowPage(double width, double scale)
    {
        EnsureAppStyles();
        var (seed, playlists, events) = WrapPeriodShotsTests.Seeded();
        var vm = new StatisticsViewModel(seed.Library, new History(events)) { PlaylistSource = () => playlists };
        var view = new StatisticsView { DataContext = vm };
        Control root = scale == 1 ? view : new LayoutTransformControl { LayoutTransform = new ScaleTransform(scale, scale), Child = view };
        var window = new Window { Width = width, Height = 1000, Content = root };
        window.Show();
        var refresh = vm.RefreshAsync();
        Assert.True(PumpUntil(() => refresh.IsCompleted, 30_000));
        Pump(150);
        return (vm, view, window);
    }

    private static double Right(Visual v, Visual relativeTo) => v.TranslatePoint(new Point(v.Bounds.Width, 0), relativeTo)!.Value.X;

    /// <summary>
    /// Lead review 12-05: side by side, the playlist hour chart was cut at the right (the 23:00
    /// bar half wide). The UniformGrid rounded each of its 24 cells up to a whole pixel and laid
    /// them end to end: at 641 px, 24 x 27 = 648. Every hour now ends inside its column and the
    /// card, stacked or side by side and at Interface Size 200%; the Play History tab's chart too.
    /// </summary>
    [AvaloniaTheory]
    [InlineData(901, 1.0)]
    [InlineData(1000, 1.0)]
    [InlineData(1400, 1.0)]
    [InlineData(2400, 1.0)]
    [InlineData(1920, 2.0)]
    [InlineData(2400, 2.0)]
    public void HourCharts_EndInsideTheirCards(double width, double scale)
    {
        var (vm, view, window) = ShowPage(width, scale);
        try
        {
            var card = view.FindControl<Border>("PlaylistsCard")!;
            var panel = view.FindControl<StatsPlaylistsPanel>("PlaylistsPanel")!;
            var layout = panel.FindControl<Grid>("Layout")!;
            var hours = panel.FindControl<StackPanel>("HoursColumn")!;
            var grid = panel.FindControl<ItemsControl>("PlaylistHours")!.GetVisualDescendants().OfType<Panel>()
                .First(p => p.Children.Count == 24);
            var inner = card.Bounds.Width - card.Padding.Right;
            Assert.Equal(layout.Bounds.Width < StatsPlaylistsPanel.StackBelow, Grid.GetRow(hours) == 1);
            Assert.True(Right(hours, card) <= inner + 0.01, $"hours column ends at {Right(hours, card):0.0}, card inside at {inner:0.0}");
            var last = grid.Children[^1];
            Assert.True(Right(last, grid) <= grid.Bounds.Width + 0.01,
                $"{width}@{scale:0%}: 23:00 ends at {Right(last, grid):0.0} of {grid.Bounds.Width:0.0}");

            vm.SelectedTab = StatisticsViewModel.TabHistory;
            Pump(200);
            var history = view.FindControl<ItemsControl>("HistoryList")!.GetVisualDescendants().OfType<Grid>()
                .First(g => g.ColumnDefinitions.Count == 24);
            var historyLast = history.Children[^1];
            Assert.True(Right(historyLast, history) <= history.Bounds.Width + 0.01,
                $"Play History {width}@{scale:0%}: 23:00 ends at {Right(historyLast, history):0.0} of {history.Bounds.Width:0.0}");
        }
        finally { window.Close(); }
    }

    /// <summary>The picked playlist's row wears the page's chosen-segment fill and a hand, and
    /// keeps the mark after a refresh.</summary>
    [AvaloniaFact]
    public void PickedRow_IsMarked_AndStaysMarked()
    {
        var (vm, view, window) = ShowPage(1400, 1);
        try
        {
            var list = view.FindControl<StatsPlaylistsPanel>("PlaylistsPanel")!.FindControl<StatsTopList>("PlaylistList")!;
            Border RowOf(int i) => list.GetVisualDescendants().OfType<Border>()
                .Single(b => b.Classes.Contains("stats-item") && ReferenceEquals(b.DataContext, vm.TopPlaylists[i]));
            Assert.True(vm.TopPlaylists[0].IsPicked);
            Assert.Contains("picked", RowOf(0).Classes);
            Assert.DoesNotContain("picked", RowOf(1).Classes);
            Assert.NotNull(RowOf(1).Cursor); // Border.stats-item.linked: the hand

            vm.SelectPlaylistCommand.Execute(vm.TopPlaylists[1]);
            Pump(100);
            Assert.False(vm.TopPlaylists[0].IsPicked);
            Assert.True(vm.TopPlaylists[1].IsPicked);
            Assert.Contains("picked", RowOf(1).Classes);
            Assert.True(RowOf(1).Background is ISolidColorBrush { Color.A: > 0 }, "picked row has no fill");
            Assert.DoesNotContain("picked", RowOf(0).Classes);
            var picked = vm.SelectedPlaylistId;

            var refresh = vm.RefreshAsync();
            Assert.True(PumpUntil(() => refresh.IsCompleted, 30_000));
            Pump(100);
            Assert.Equal(picked, vm.SelectedPlaylistId);
            Assert.Equal(new[] { false, true }, vm.TopPlaylists.Take(2).Select(r => r.IsPicked));
            Assert.Contains("picked", RowOf(1).Classes);
        }
        finally { window.Close(); }
    }
}
