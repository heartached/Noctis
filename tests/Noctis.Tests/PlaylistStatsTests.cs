using System.Diagnostics;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Xunit;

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
}
