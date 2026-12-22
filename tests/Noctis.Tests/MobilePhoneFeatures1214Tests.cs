using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia;
using Noctis.Mobile.Services;
using Noctis.Mobile.ViewModels;
using Noctis.Mobile.Views;
using Noctis.Models;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Discord #mobile-beta requests of 11-26 to 12-07 (Duckyvictus): a custom sleep timer length,
/// Search Lyrics for one song whatever the automatic setting says, Listening Stats with a Home
/// card (the desktop page's own calculation), and the artist biography from the desktop's source.
/// </summary>
public class MobilePhoneFeatures1214Tests
{
    // ── 1. Sleep timer: Custom ──

    [Theory]
    [InlineData(1, true, 2)]
    [InlineData(9, true, 10)]
    [InlineData(10, true, 15)]
    [InlineData(55, true, 60)]
    [InlineData(60, true, 75)]
    [InlineData(240, true, 240)]
    [InlineData(1, false, 1)]
    [InlineData(10, false, 9)]
    [InlineData(15, false, 10)]
    [InlineData(60, false, 55)]
    [InlineData(75, false, 60)]
    [InlineData(22, true, 25)]
    [InlineData(22, false, 20)]
    public void CustomLength_StepsByTheMinute_ThenFive_ThenFifteen(int from, bool up, int expected) =>
        Assert.Equal(expected, NowPlayingViewModel.StepCustomSleepMinutes(from, up));

    [Fact]
    public async Task SleepMenu_CustomRow_StepsInPlace_StartsItsLength_AndRemembersIt()
    {
        var tracks = new[] { MobileFixtures.Song("A") };
        using var rig = MobileFixtures.MakeRig(tracks);
        var player = rig.Shell.Player;
        player.ScheduleSleepTick = _ => new CancellationTokenSource();   // no real clock
        player.PlayTracks(tracks, 0);

        var menu = OptionsMenuViewModel.ForSleepTimer(rig.Shell, player);
        var row = Assert.Single(menu.Items, i => i.HasStepper);
        var custom = row.Stepper!;
        Assert.Equal("20 Minutes", custom.Label);
        Assert.False(row.IsChecked);
        // After 1 Hour, before End of Current Song: the lengths stay together.
        var labels = menu.Items.Select(i => i.HasStepper ? "custom" : i.Label).ToList();
        Assert.Equal(new[] { "15 Minutes", "30 Minutes", "45 Minutes", "1 Hour", "custom", "End of Current Song" }, labels);

        custom.LessCommand.Execute(null);   // 20 → 15 → 10 → 9
        custom.LessCommand.Execute(null);
        custom.LessCommand.Execute(null);
        Assert.Equal("9 Minutes", custom.Label);
        Assert.Equal("Custom, 9 Minutes", custom.AccessibleName);

        custom.StartCommand.Execute(null);
        Assert.True(player.IsSleepTimerActive);
        Assert.Equal(9, player.SleepTimerMinutes);
        Assert.Equal("9:00", player.SleepTimerRemainingText);
        await player.PendingSleepCustomSave;
        Assert.Equal(9, (await rig.Persistence.LoadSettingsAsync()).MobileSleepTimerCustomMinutes);

        // Opened again while it runs: the Custom row is the one ticked, and shows its length.
        var again = OptionsMenuViewModel.ForSleepTimer(rig.Shell, player);
        var running = again.Items.Single(i => i.HasStepper);
        Assert.True(running.IsChecked);
        Assert.Equal("9 Minutes", running.Stepper!.Label);
        Assert.False(again.Items.Where(i => !i.HasStepper).Take(4).Any(i => i.IsChecked));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(7, 7)]
    [InlineData(999, 240)]
    public void CustomLength_SavedValue_IsReadBackWithinRange(int saved, int expected)
    {
        using var rig = MobileFixtures.MakeRig();
        rig.Shell.Player.ApplySleepTimerSettings(new AppSettings { MobileSleepTimerCustomMinutes = saved });
        Assert.Equal(expected, rig.Shell.Player.SleepTimerCustomMinutes);
    }

    [Fact]
    public void CustomRow_MinusAndPlus_StopAtTheEnds()
    {
        using var rig = MobileFixtures.MakeRig();
        rig.Shell.Player.ApplySleepTimerSettings(new AppSettings { MobileSleepTimerCustomMinutes = 1 });
        var custom = new SleepTimerCustomRow(rig.Shell, rig.Shell.Player);
        Assert.False(custom.CanLess);
        Assert.True(custom.CanMore);
        Assert.Equal("1 minute", custom.Label);
    }

    // ── 2. Search Lyrics ──

    private sealed class FakeOnline : IOnlineLyricsSource
    {
        public Func<Track, OnlineLyrics?> Answer { get; set; } = _ => null;
        public Func<Track, OnlineLyrics?> Kept { get; set; } = _ => null;
        public int Asked;

        public Task<OnlineLyrics?> FindAsync(Track track, CancellationToken ct)
        {
            Asked++;
            return Task.FromResult(Answer(track));
        }

        public Task<OnlineLyrics?> FindCachedAsync(Track track, CancellationToken ct) => Task.FromResult(Kept(track));
    }

    private const string SyncedLrc = "[00:01.00]first online line\n[00:04.00]second online line";

    /// <summary>A shell whose lyrics page has an online source (the shared rig's has none).</summary>
    private static (ShellViewModel Shell, FakeTrackFiles Files, string Root) LyricsShell(FakeOnline online, params Track[] tracks)
    {
        var root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
        var library = new FakeLibraryService();
        library.TrackList.AddRange(tracks);
        var persistence = new PersistenceService(root);
        var player = new FakeAudioPlayer();
        var nowPlaying = new NowPlayingViewModel(player, library, persistence, new FakeHistoryLog(), marshal: a => a());
        var files = new FakeTrackFiles();
        var lyrics = new LyricsPageViewModel(player, nowPlaying, files, persistence, work => Task.FromResult(work())) { Online = online };
        var shell = new ShellViewModel(new LibraryViewModel(library, persistence, new MobileFixtures.NoPicker(), new FakeHistoryLog(), marshal: a => a()),
            nowPlaying, lyrics);
        Task.Run(shell.Library.InitializeAsync).GetAwaiter().GetResult();
        return (shell, files, root);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(15);
        Assert.True(condition());
    }

    [Fact]
    public async Task LyricsPage_FindOnlineOff_SearchLyricsLooksThisSongUp_AndShowsWhatItFound()
    {
        var online = new FakeOnline { Answer = _ => new OnlineLyrics(SyncedLrc, false) };
        var song = MobileFixtures.Song("A");
        var (shell, _, root) = LyricsShell(online, song);
        try
        {
            var vm = shell.Lyrics;
            await vm.InitializeAsync();
            vm.FindLyricsOnline = false;
            shell.Player.PlayTracks(new[] { song }, 0);
            await WaitForAsync(() => !vm.IsLoading);
            Assert.Equal(0, online.Asked);
            Assert.True(vm.CanSearchOnline);

            await vm.SearchOnlineCommand.ExecuteAsync(null);

            Assert.Equal(1, online.Asked);
            Assert.True(vm.HasLyrics);
            Assert.Equal(LyricsSource.Online, vm.Source);
            Assert.False(vm.CanSearchOnline);
            Assert.False(vm.FindLyricsOnline);   // the setting itself is left as it was
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task LyricsPage_FindOnlineOff_NoneFound_SaysNoneWereFoundOnline()
    {
        var online = new FakeOnline();
        var song = MobileFixtures.Song("A");
        var (shell, _, root) = LyricsShell(online, song);
        try
        {
            var vm = shell.Lyrics;
            await vm.InitializeAsync();
            vm.FindLyricsOnline = false;
            shell.Player.PlayTracks(new[] { song }, 0);
            await WaitForAsync(() => !vm.IsLoading);
            Assert.Equal("This song has no lyrics file or lyrics in its tags.", vm.StatusDetail);

            await vm.SearchOnlineCommand.ExecuteAsync(null);
            Assert.Equal("This song has no lyrics file or lyrics in its tags, and none were found online.", vm.StatusDetail);
            Assert.True(vm.CanSearchOnline);   // can be asked again

            online.Answer = _ => OnlineLyrics.Unreachable;
            await vm.SearchOnlineCommand.ExecuteAsync(null);
            Assert.True(vm.OnlineLookupFailed);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task LyricsPage_FindOnlineOff_KeptLyricsStillShow_WithoutAskingTheService()
    {
        var online = new FakeOnline { Kept = _ => new OnlineLyrics(SyncedLrc, false) };
        var song = MobileFixtures.Song("A");
        var (shell, _, root) = LyricsShell(online, song);
        try
        {
            var vm = shell.Lyrics;
            await vm.InitializeAsync();
            vm.FindLyricsOnline = false;
            shell.Player.PlayTracks(new[] { song }, 0);
            await WaitForAsync(() => vm.HasLyrics);
            Assert.Equal(0, online.Asked);
            Assert.Equal(LyricsSource.Online, vm.Source);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task SongMenu_SearchLyrics_AnotherSong_TellsWhatCameOfIt()
    {
        var online = new FakeOnline();
        var playing = MobileFixtures.Song("Playing");
        var other = MobileFixtures.Song("Other");
        var (shell, files, root) = LyricsShell(online, playing, other);
        try
        {
            await shell.Lyrics.InitializeAsync();
            shell.Lyrics.FindLyricsOnline = false;
            shell.Player.PlayTracks(new[] { playing }, 0);

            var menu = ContextSheetViewModel.ForTrack(shell, other);
            Assert.True(menu.CanSearchLyrics);

            online.Answer = _ => new OnlineLyrics(SyncedLrc, false);
            await menu.SearchLyricsCommand.ExecuteAsync(null);
            Assert.Equal("Lyrics found for “Other”", shell.Player.Notice);
            Assert.Equal(1, online.Asked);

            online.Answer = _ => null;
            await menu.SearchLyricsCommand.ExecuteAsync(null);
            Assert.Equal("No lyrics found online for “Other”", shell.Player.Notice);

            online.Answer = _ => OnlineLyrics.Unreachable;
            await menu.SearchLyricsCommand.ExecuteAsync(null);
            Assert.Equal("Search failed — check your internet connection.", shell.Player.Notice);

            // A song with lyrics of its own is never sent.
            files.Sidecars[".lrc"] = "[00:01.00]local";
            shell.Lyrics.ForgetLookups();   // a rescan finds the new file
            var asked = online.Asked;
            Assert.Equal(LyricsSearchOutcome.HasOwn, await shell.Lyrics.SearchSongAsync(other));
            Assert.Equal(asked, online.Asked);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void SongMenu_SearchLyrics_HiddenWithoutAnOnlineSource()
    {
        var song = MobileFixtures.Song("A");
        using var rig = MobileFixtures.MakeRig(new[] { song });
        Assert.False(ContextSheetViewModel.ForTrack(rig.Shell, song).CanSearchLyrics);
    }

    private sealed class CountingLrcLib : ILrcLibService
    {
        public int Calls;
        public Task<LrcLibResult?> GetLyricsAsync(string artist, string trackName, double durationSeconds, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult<LrcLibResult?>(new LrcLibResult
            {
                TrackName = trackName, ArtistName = artist, Duration = durationSeconds, SyncedLyrics = SyncedLrc,
            });
        }
        public Task<System.Collections.Generic.List<LrcLibResult>> SearchLyricsAsync(string artist, string trackName, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(new System.Collections.Generic.List<LrcLibResult>());
        }
    }

    [Fact]
    public async Task LrcLibSource_FindCached_ReadsWhatALookupKept_WithoutAsking()
    {
        var dir = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
        try
        {
            var lrclib = new CountingLrcLib();
            var source = new LrcLibOnlineLyricsSource(lrclib, dir);
            var song = MobileFixtures.Song("A");

            Assert.Null(await source.FindCachedAsync(song, CancellationToken.None));
            Assert.NotNull(await source.FindAsync(song, CancellationToken.None));
            var calls = lrclib.Calls;

            var kept = await source.FindCachedAsync(song, CancellationToken.None);
            Assert.Equal(SyncedLrc, kept!.Text);
            Assert.Equal(calls, lrclib.Calls);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    // ── 3. Listening Stats ──

    private static (MobileFixtures.Rig Rig, Track A, Track B, DateTime Now) StatsRig()
    {
        var a = MobileFixtures.Song("Work", "Rihanna");
        var b = MobileFixtures.Song("Other", "Someone");
        a.Duration = TimeSpan.FromMinutes(3);
        b.Duration = TimeSpan.FromMinutes(4);
        var now = new DateTime(2026, 12, 14, 12, 0, 0, DateTimeKind.Local);
        var rig = MobileFixtures.MakeRig(new[] { a, b }, log: h =>
        {
            h.Seed(b, now.AddDays(-10).ToUniversalTime());
            h.Seed(a, now.AddHours(-3).ToUniversalTime());
            h.Seed(a, now.AddHours(-2).ToUniversalTime());
            h.Seed(a, now.AddHours(-1).ToUniversalTime());
        });
        var stats = rig.Shell.ListeningStats;
        stats.RunBackground = work => Task.FromResult(work());
        stats.NowLocal = () => now;
        return (rig, a, b, now);
    }

    [Fact]
    public async Task ListeningStats_ThePeriods_FromTheDesktopsCalculation()
    {
        var (rig, a, _, now) = StatsRig();
        using var lease = rig;
        var stats = rig.Shell.ListeningStats;
        stats.Refresh();
        await stats.PendingRefresh;

        Assert.True(stats.HasHistory);
        Assert.True(stats.IsAllTime);
        Assert.Equal("4", stats.PlaysText);
        Assert.Equal("2", stats.SongsText);
        Assert.Equal("Work", stats.TopSongTitle);
        Assert.Equal("All time", stats.RangeText);
        // The same figures the desktop page builds from the same log (no second implementation).
        var desktop = ListeningReportBuilder.Build(rig.History.Events, new PlayEventResolver(rig.Library.Tracks), ListeningPeriod.AllTime, now);
        Assert.Equal(desktop.Plays.ToString(), stats.PlaysText);
        Assert.Equal(ListeningHistoryViewModel.FormatTotal(desktop.ListenedTicks), stats.ListenedText);

        stats.SetPeriodCommand.Execute(ListeningPeriod.Today);
        await stats.PendingRefresh;
        Assert.Equal("3", stats.PlaysText);
        Assert.Equal("1", stats.SongsText);
        Assert.Equal("Today", stats.RangeText);
        Assert.Equal("3 plays · 9 min", Assert.Single(stats.TopSongs).PlaysText);
        Assert.Same(a, stats.TopSongs[0].Track);

        stats.SetPeriodCommand.Execute(ListeningPeriod.Last7Days);
        await stats.PendingRefresh;
        Assert.Equal("3", stats.PlaysText);
        stats.SetPeriodCommand.Execute(ListeningPeriod.Last30Days);
        await stats.PendingRefresh;
        Assert.Equal("4", stats.PlaysText);
        Assert.Equal(2, stats.TopArtists.Count);
    }

    [Fact]
    public void TodayPeriod_ComparesWithYesterday()
    {
        var today = new DateTime(2026, 12, 14);
        var (start, prevStart, prevEnd) = ListeningReportBuilder.Range(ListeningPeriod.Today, today);
        Assert.Equal(today, start);
        Assert.Equal(today.AddDays(-1), prevStart);
        Assert.Equal(today.AddDays(-1), prevEnd);
    }

    [Fact]
    public async Task ListeningStats_NoPlays_NoCard()
    {
        using var rig = MobileFixtures.MakeRig(new[] { MobileFixtures.Song("A") });
        var stats = rig.Shell.ListeningStats;
        stats.RunBackground = work => Task.FromResult(work());
        await stats.PendingRefresh;
        stats.Refresh();
        await stats.PendingRefresh;
        Assert.False(stats.HasHistory);
        Assert.False(stats.HasPlays);
    }

    [AvaloniaFact]
    public async Task HomeCard_ShowsTheFigures_AndOpensListeningHistory_WithTheStats()
    {
        var (rig, _, _, _) = StatsRig();
        using var lease = rig;
        var stats = rig.Shell.ListeningStats;
        stats.Refresh();
        await stats.PendingRefresh;
        var window = MobileFixtures.Mount(rig.Shell, out var view);

        var home = MobileFixtures.Find<HomePage>(view);
        Assert.True(MobileFixtures.Named<StackPanel>(home, "ListeningStatsSection").IsEffectivelyVisible);
        Assert.Equal("4", MobileFixtures.Named<TextBlock>(home, "CardPlays").Text);
        Assert.Equal("Work", MobileFixtures.Named<TextBlock>(home, "CardTopSong").Text);

        MobileFixtures.Named<Button>(home, "ListeningStatsCard").Command!.Execute(null);
        MobileFixtures.Land(window);
        // The card opens the phone's existing history page (Settings › Listening History), which
        // holds the stats under This Week; no second page.
        var settings = Assert.IsType<SettingsPageViewModel>(rig.Shell.CurrentPage);
        Assert.Equal(SettingsPane.History, settings.Pane);
        await stats.PendingRefresh;
        MobileFixtures.Land(window);
        var pane = MobileFixtures.Find<ListeningHistoryPane>(view);
        Assert.True(MobileFixtures.Named<StackPanel>(pane, "StatsSection").IsEffectivelyVisible);
        Assert.Equal("4", MobileFixtures.Named<TextBlock>(pane, "PlaysValue").Text);
        Assert.True(MobileFixtures.Named<Border>(pane, "WeekCard").IsEffectivelyVisible);   // the week card stays

        // All Time, the default and the last chip, stands whole in its row (cut off at the edge, 12-17).
        var periods = MobileFixtures.Named<ScrollViewer>(pane, "PeriodScroll");
        var allTime = MobileFixtures.Named<Button>(pane, "PeriodAll");
        var chipRight = allTime.TranslatePoint(new Point(allTime.Bounds.Width, 0), periods)!.Value.X;
        Assert.True(chipRight <= periods.Bounds.Width + 0.5, $"{chipRight} in {periods.Bounds.Width}");

        MobileFixtures.Named<Button>(pane, "PeriodDay").Command!.Execute(ListeningPeriod.Today);
        await stats.PendingRefresh;
        window.UpdateLayout();
        Assert.Equal("3", MobileFixtures.Named<TextBlock>(pane, "PlaysValue").Text);
        Assert.True(stats.IsToday);
        Assert.Contains("on this phone", MobileFixtures.Named<TextBlock>(pane, "PhoneOnlyNote").Text);
        // A top song shows its plays and the time it was heard (Duckyvictus 11-21).
        Assert.Equal("3 plays · 9 min", stats.TopSongs[0].PlaysText);
        window.Close();
    }

    // ── 4. Artist biography: the desktop's source and cache ──

    private sealed class NoNetwork : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            throw new HttpRequestException("offline");
        }
    }

    private static void Keep(string dataDir, string artist, string bio)
    {
        var dir = Path.Combine(dataDir, "artist_info");
        Directory.CreateDirectory(dir);
        var info = new ArtistInfo { Name = artist, Bio = bio, Found = true, FetchedAtUtc = DateTime.UtcNow, Schema = ArtistInfoService.CurrentSchema };
        File.WriteAllText(Path.Combine(dir, $"{LibraryService.ComputeArtistId(artist)}.json"), JsonSerializer.Serialize(info));
    }

    [Fact]
    public async Task Biography_ComesFromTheDesktopsArtistInfoCache_ByArtistId()
    {
        var root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
        try
        {
            var persistence = new PersistenceService(root);
            Keep(persistence.DataDirectory, "Radiohead", "Radiohead are an English rock band.");
            var net = new NoNetwork();
            var source = ArtistInfoBiographySource.Create(persistence, new HttpClient(net));

            Assert.Equal("Radiohead are an English rock band.", await source.GetBiographyAsync("Radiohead", CancellationToken.None));
            Assert.Equal(0, net.Calls);
            Assert.Null(await source.GetBiographyAsync("Unknown Artist", CancellationToken.None));
            Assert.Equal(0, net.Calls);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task Biography_JointCredit_FallsBackToItsFirstArtist_AndOfflineIsNull()
    {
        var root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
        try
        {
            var persistence = new PersistenceService(root);
            Keep(persistence.DataDirectory, "Bruno Mars", "Peter Gene Hernandez, known as Bruno Mars...");
            var net = new NoNetwork();
            var source = new ArtistInfoBiographySource(new ArtistInfoService(new HttpClient(net), persistence), TimeSpan.FromSeconds(30));

            Assert.Equal("Peter Gene Hernandez, known as Bruno Mars...",
                await source.GetBiographyAsync("Bruno Mars, Anderson .Paak", CancellationToken.None));
            Assert.Null(await source.GetBiographyAsync("Nobody Known", CancellationToken.None));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }
}
