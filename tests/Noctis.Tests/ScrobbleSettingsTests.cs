using System.Diagnostics;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #291, Settings › Integrations › the Scrobbling card both services share: "Scrobble
/// after" (a share of the song on top of Last.fm's rule), "Show Now Playing" (off: no now-playing
/// call, finished plays still sent) and "Not scrobbled" (the menus' Don't Scrobble keys, listed
/// and undone; the list follows a change made from a menu). Nothing here reaches the network:
/// both services are fakes that record what they were asked to send.
/// </summary>
public sealed class ScrobbleSettingsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "NoctisTests", "scrob-" + Guid.NewGuid().ToString("N"));
    private readonly ITestOutputHelper _o;

    public ScrobbleSettingsTests(ITestOutputHelper o)
    {
        _o = o;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    internal sealed class RecordingLastFm : ILastFmService
    {
        public List<Track> NowPlaying { get; } = new();
        public List<ScrobbleEntry> Sent { get; } = new();
        /// <summary>What a send answers: Retry is "offline", the plays stay in the queue file.</summary>
        public ScrobbleSendResult Result { get; set; } = ScrobbleSendResult.Ok;
        public bool IsAuthenticated => true;
        public string? Username => "ben";
        public void Configure(string? sessionKey) { }
        public Task<string> GetAuthUrlAsync() => Task.FromResult(string.Empty);
        public Task<bool> CompleteAuthAsync() => Task.FromResult(false);
        public string? GetSessionKey() => null;
        public void Logout() { }
        public Task ScrobbleAsync(Track track, DateTime startedAt) => Task.CompletedTask;
        public Task<ScrobbleSendResult> SendScrobblesAsync(IReadOnlyList<ScrobbleEntry> plays, CancellationToken ct = default)
        {
            if (Result == ScrobbleSendResult.Ok) lock (Sent) Sent.AddRange(plays);
            return Task.FromResult(Result);
        }
        public Task UpdateNowPlayingAsync(Track track) { NowPlaying.Add(track); return Task.CompletedTask; }
        public Task<string?> GetAlbumDescriptionAsync(string artistName, string albumName, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<string?> GetAlbumDescriptionFullAsync(string artistName, string albumName, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task SetAlbumDescriptionOverrideAsync(string artistName, string albumName, string? description, CancellationToken ct = default) => Task.CompletedTask;
        public Task ClearAlbumDescriptionOverrideAsync(string artistName, string albumName, CancellationToken ct = default) => Task.CompletedTask;
    }

    internal sealed class RecordingListenBrainz : IListenBrainzService
    {
        public List<Track> NowPlaying { get; } = new();
        public List<ScrobbleEntry> Sent { get; } = new();
        public ScrobbleSendResult Result { get; set; } = ScrobbleSendResult.Ok;
        public bool IsAuthenticated => true;
        public string? Username => "ben";
        public string ApiUrl => "https://api.listenbrainz.org";
        public ListenBrainzValidationError LastValidationError => ListenBrainzValidationError.None;
        public void Configure(string? userToken) { }
        public void SetApiUrl(string? apiUrl) { }
        public Task<string?> ValidateTokenAsync(CancellationToken ct = default) => Task.FromResult<string?>("ben");
        public void Logout() { }
        public Task ScrobbleAsync(Track track, DateTime startedAt) => Task.CompletedTask;
        public Task<ScrobbleSendResult> SendListensAsync(IReadOnlyList<ScrobbleEntry> plays, CancellationToken ct = default)
        {
            if (Result == ScrobbleSendResult.Ok) lock (Sent) Sent.AddRange(plays);
            return Task.FromResult(Result);
        }
        public Task UpdateNowPlayingAsync(Track track) { NowPlaying.Add(track); return Task.CompletedTask; }
    }

    internal sealed class Shell : IDisposable
    {
        public required MainWindowViewModel Vm;
        public required RecordingLastFm LastFm;
        public required RecordingListenBrainz ListenBrainz;
        public required FakeLibraryService Library;
        public required ServiceProvider Provider;
        public required IServiceProvider? Previous;

        public void Dispose()
        {
            App.Services = Previous!;
            Provider.Dispose();
        }

        /// <summary>Pretends the playing song started <paramref name="ago"/> earlier (time actually played).</summary>
        public void Played(TimeSpan ago) =>
            ((ScrobblePlayClock)typeof(MainWindowViewModel).GetField("_scrobbleClock", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(Vm)!).Start(DateTime.UtcNow - ago);

        /// <summary>The scrobble posts started by the last song change.</summary>
        public Task Pending =>
            (Task)typeof(MainWindowViewModel).GetField("_pendingScrobbles", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Vm)!;
    }

    internal static Shell BuildShell(IPersistenceService? persistence = null)
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var lastFm = new RecordingLastFm();
        var listenBrainz = new RecordingListenBrainz();
        var library = new FakeLibraryService();
        var services = new ServiceCollection();
        typeof(App).Assembly.GetType("Noctis.Program")!
            .GetMethod("ConfigureServices", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [services]);
        services.AddSingleton<IAudioPlayer>(new FakeAudioPlayer());
        services.AddSingleton<ILibraryService>(library);
        services.AddSingleton<IPersistenceService>(persistence ?? new TestPersistenceService());
        services.AddSingleton<ILastFmService>(lastFm);
        services.AddSingleton<IListenBrainzService>(listenBrainz);
        var provider = services.BuildServiceProvider();
        var previous = App.Services;
        App.Services = provider;
        var vm = provider.GetRequiredService<MainWindowViewModel>();
        vm.Settings.LastFmScrobblingEnabled = true;
        vm.Settings.ListenBrainzScrobblingEnabled = true;
        return new Shell { Vm = vm, LastFm = lastFm, ListenBrainz = listenBrainz, Library = library, Provider = provider, Previous = previous };
    }

    private Track Song(string title, TimeSpan duration, string artist = "Lorde", Guid? albumId = null)
    {
        var path = Path.Combine(_dir, title + ".mp3");
        File.WriteAllBytes(path, new byte[] { 0 });
        return new Track { Id = Guid.NewGuid(), Title = title, Artist = artist, Album = "Melodrama", AlbumId = albumId ?? Guid.NewGuid(), FilePath = path, Duration = duration };
    }

    /// <summary>Plays <paramref name="song"/> for <paramref name="played"/>, then Next; what was sent for it.</summary>
    private async Task<(int LastFm, int ListenBrainz)> PlayThenNext(Shell shell, Track song, TimeSpan played)
    {
        var next = Song("next " + Guid.NewGuid().ToString("N")[..6], TimeSpan.FromMinutes(3));
        shell.Vm.Player.ReplaceQueueAndPlay(new[] { song, next }, 0);
        Dispatcher.UIThread.RunJobs();
        shell.Played(played);
        shell.Vm.Player.NextCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        await shell.Pending.WaitAsync(TimeSpan.FromSeconds(5));
        return (shell.LastFm.Sent.Count(p => p.Title == song.Title), shell.ListenBrainz.Sent.Count(p => p.Title == song.Title));
    }

    [AvaloniaTheory]
    [InlineData(50, 1)]
    [InlineData(75, 0)]
    [InlineData(90, 0)]
    public async Task ScrobbleAfter_SixtyPercentOfASong_IsSentAtHalf_NotAt75Or90(int percent, int expected)
    {
        using var shell = BuildShell();
        shell.Vm.Settings.ScrobbleThresholdPercent = percent;

        var sent = await PlayThenNext(shell, Song("Green Light", TimeSpan.FromSeconds(200)), TimeSpan.FromSeconds(120));

        Assert.Equal((expected, expected), sent);
    }

    /// <summary>The 4 minutes of Last.fm's rule stand in for half a long song only at 50: above it
    /// the share is asked for as well. And the setting never sends less than Last.fm's rule would.</summary>
    [AvaloniaFact]
    public async Task ScrobbleAfter_AboveHalf_TheFourMinutesNoLongerStandIn_AndNothingLooserThanLastFm()
    {
        using (var shell = BuildShell())
        {
            Assert.Equal(50, shell.Vm.Settings.ScrobbleThresholdPercent); // default: Last.fm's own rule
            Assert.Equal((1, 1), await PlayThenNext(shell, Song("Long Song", TimeSpan.FromMinutes(12)), TimeSpan.FromMinutes(5)));
        }
        using (var shell = BuildShell())
        {
            shell.Vm.Settings.ScrobbleThresholdPercent = 75;
            Assert.Equal((0, 0), await PlayThenNext(shell, Song("Long Song", TimeSpan.FromMinutes(12)), TimeSpan.FromMinutes(5)));
            Assert.Equal((1, 1), await PlayThenNext(shell, Song("Long Song 2", TimeSpan.FromMinutes(12)), TimeSpan.FromMinutes(9.5)));
            // 40 % of a short song is under Last.fm's half: never sent, whatever the choice.
            Assert.Equal((0, 0), await PlayThenNext(shell, Song("Short", TimeSpan.FromSeconds(100)), TimeSpan.FromSeconds(40)));
        }
    }

    [AvaloniaFact]
    public async Task ShowNowPlaying_Off_SendsNoNowPlaying_ButTheFinishedPlayStillGoesOut()
    {
        using (var on = BuildShell())
        {
            var song = Song("Royals", TimeSpan.FromSeconds(200));
            Assert.True(on.Vm.Settings.ScrobbleNowPlaying); // default
            Assert.Equal((1, 1), await PlayThenNext(on, song, TimeSpan.FromSeconds(150)));
            Assert.Contains(on.LastFm.NowPlaying, t => t.Id == song.Id);
            Assert.Contains(on.ListenBrainz.NowPlaying, t => t.Id == song.Id);
        }
        using (var off = BuildShell())
        {
            off.Vm.Settings.ScrobbleNowPlaying = false;
            var song = Song("Royals", TimeSpan.FromSeconds(200));
            Assert.Equal((1, 1), await PlayThenNext(off, song, TimeSpan.FromSeconds(150)));
            Assert.Empty(off.LastFm.NowPlaying);
            Assert.Empty(off.ListenBrainz.NowPlaying);
        }
    }

    /// <summary>The song's menu writes the key (ScrobbleMenu.ToggleCommand, the real path) while
    /// Settings' list is open: the list shows it at once; its button takes it out, the menu's
    /// header reads "Don't Scrobble" again, and the song is scrobbled again.</summary>
    [AvaloniaFact]
    public async Task NotScrobbled_FollowsTheMenu_AndItsButtonUndoesIt()
    {
        using var shell = BuildShell();
        var settings = shell.Vm.Settings;
        var song = Song("Liability", TimeSpan.FromSeconds(200));
        shell.Library.TrackList.Add(song);
        var changes = 0;
        settings.ScrobbleExclusionsChanged += (_, _) => changes++;
        Assert.False(settings.HasNotScrobbled);
        Assert.Equal(Loc.T("Settings.NotScrobbledNone"), settings.NotScrobbledSummary);

        ScrobbleMenu.ToggleCommand.Execute(new ScrobbleToggle(ScrobbleExclusionKeys.ForArtist("Someone Else"), true));
        settings.ToggleNotScrobbledListCommand.Execute(null);
        Assert.True(settings.IsNotScrobbledListOpen);
        ScrobbleMenu.ToggleCommand.Execute(new ScrobbleToggle(ScrobbleExclusionKeys.ForTrack(song.Id), true));

        Assert.Equal(2, changes);
        var row = Assert.Single(settings.NotScrobbledEntries, e => e.Key == ScrobbleExclusionKeys.ForTrack(song.Id));
        Assert.Equal(("Liability", "Lorde", Loc.T("Settings.NotScrobbledKindSong")), (row.Title, row.Subtitle, row.Kind));
        Assert.Equal("1 song, 1 artist", settings.NotScrobbledSummary);
        Assert.Equal((0, 0), await PlayThenNext(shell, song, TimeSpan.FromSeconds(150)));

        settings.ResumeScrobblingCommand.Execute(row);

        Assert.DoesNotContain(settings.NotScrobbledEntries, e => e.Key == row.Key);
        Assert.False(settings.IsScrobbleExcluded(song));
        var item = new MenuItem();
        ScrobbleMenu.BindTrack(item, song);
        Assert.Equal(Loc.T("Scrobble.DontSong"), item.Header);
        Assert.Equal((1, 1), await PlayThenNext(shell, song, TimeSpan.FromSeconds(150)));

        // The last one out closes the list; the row says there are none.
        settings.ResumeScrobblingCommand.Execute(Assert.Single(settings.NotScrobbledEntries));
        Assert.False(settings.IsNotScrobbledListOpen);
        Assert.False(settings.HasNotScrobbled);
        Assert.Equal(Loc.T("Settings.NotScrobbledNone"), settings.NotScrobbledSummary);
    }

    /// <summary>
    /// Bug next to #291: the last song's scrobble was queued after the server stop (up to 2 s) and
    /// the scan checkpoint (up to 5 s), and App abandons the exit save after 4 s, so a quit during a
    /// scan lost the play. And the plugins were unloaded before it, so their OnTrackScrobbled never
    /// heard the last song. Now the play is in pending_scrobbles.json (sent at the next start) and
    /// the plugins have it before any slow step.
    /// </summary>
    [AvaloniaFact]
    public async Task Exit_DuringASlowScanCheckpoint_TheLastSongIsStillQueued_AndPluginsHearIt()
    {
        using var shell = BuildShell();
        shell.LastFm.Result = ScrobbleSendResult.Retry;        // offline: the play stays in the file
        shell.ListenBrainz.Result = ScrobbleSendResult.Retry;
        var scanReleased = new TaskCompletionSource();
        shell.Library.PauseScanForShutdown = timeout => scanReleased.Task.WaitAsync(timeout);
        var heard = new List<string>();
        var settings = shell.Vm.Settings.GetSettings();
        settings.CommunityPluginsEnabled = true;
        settings.PluginPermissionGrants["dev.test.plugin"] = new List<string>();
        var dir = Path.Combine(_dir, "plugins", "dev.test.plugin");
        Directory.CreateDirectory(dir);
        shell.Vm.Plugins.AddInProcess(dir, PluginSandbox.ParseManifest(PluginSandbox.Manifest()),
            () => new ScriptedPlugin { OnInit = h => h.OnTrackScrobbled((t, _) => heard.Add(t.Title)) });
        Assert.True(shell.Vm.Plugins.HasScrobbleListeners);

        var song = Song("Exit Song", TimeSpan.FromSeconds(200));
        shell.Vm.Player.ReplaceQueueAndPlay(new[] { song }, 0);
        Dispatcher.UIThread.RunJobs();
        shell.Played(TimeSpan.FromSeconds(150));

        var shutdown = App.RunShutdownSequenceAsync(shell.Vm.SilencePlaybackForExit, () => Task.CompletedTask,
            shell.Vm.ShutdownAsync, TimeSpan.FromSeconds(1));
        while (!shutdown.IsCompleted) { Dispatcher.UIThread.RunJobs(); await Task.Delay(20); }

        // Where App stops waiting and the process exits.
        var queueFile = Path.Combine(shell.Provider.GetRequiredService<IPersistenceService>().DataDirectory!, "pending_scrobbles.json");
        var queued = File.Exists(queueFile) ? File.ReadAllText(queueFile) : "(no file)";
        var pluginsHeard = heard.ToList();
        scanReleased.TrySetResult();
        Assert.Contains("Exit Song", queued);
        Assert.Equal(new[] { "Exit Song" }, pluginsHeard);
    }

    /// <summary>
    /// Bug next to #291: Previous after 3 s restarts the song with a seek to 0 and nothing else,
    /// so two full listens gave one scrobble with the first start time. The listen that ended at
    /// the restart is judged now like a song that was left, and a new one starts there (new start
    /// time, the clock at zero, Now Playing sent again), as a Repeat One restart does.
    /// </summary>
    [AvaloniaFact]
    public async Task Previous_AfterThreeSeconds_TwoFullListens_AreTwoScrobbles()
    {
        using var shell = BuildShell();
        var song = Song("Twice", TimeSpan.FromSeconds(200));
        shell.Vm.Player.ReplaceQueueAndPlay(new[] { song, Song("After", TimeSpan.FromSeconds(200)) }, 0);
        Dispatcher.UIThread.RunJobs();
        shell.Played(TimeSpan.FromSeconds(190));
        shell.Vm.Player.Position = TimeSpan.FromSeconds(190);

        var restartedAt = DateTime.UtcNow;
        shell.Vm.Player.PreviousCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(song, shell.Vm.Player.CurrentTrack);
        var clock = (ScrobblePlayClock)typeof(MainWindowViewModel).GetField("_scrobbleClock", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(shell.Vm)!;
        Assert.True(clock.StartedAt >= restartedAt, "a new listen starts at the restart");
        Assert.True(clock.Played(DateTime.UtcNow) < TimeSpan.FromSeconds(2), "the clock is back at zero");
        await shell.Pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(shell.LastFm.Sent, p => p.Title == "Twice");           // the first listen, at the restart
        Assert.Equal(2, shell.LastFm.NowPlaying.Count(t => t.Id == song.Id)); // and Now Playing again

        shell.Played(TimeSpan.FromSeconds(110)); // the second listen started 80 s after the first
        shell.Vm.Player.NextCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        await shell.Pending.WaitAsync(TimeSpan.FromSeconds(5));

        var plays = shell.LastFm.Sent.Where(p => p.Title == "Twice").ToList();
        Assert.Equal(2, plays.Count);
        Assert.InRange(plays[1].Timestamp - plays[0].Timestamp, 78, 82);
        Assert.Equal(2, shell.ListenBrainz.Sent.Count(p => p.Title == "Twice"));
    }

    /// <summary>
    /// Found by reading the code: the shutdown scrobbles the playing song when it is past the
    /// rule, and Play at the next start resumes it there and starts a new listen, so the last
    /// 8 minutes of a 20-minute song left at 12 were a second scrobble (4 minutes played). The
    /// listen counted at the quit goes on now; one left before the scrobble point still counts
    /// once its rest is heard. Two sessions over one data folder, as the app has them.
    /// </summary>
    [AvaloniaTheory]
    [InlineData(12, 1, 0)] // counted at the quit: the resumed rest is not a second play
    [InlineData(2, 0, 1)]  // not counted at the quit: the resumed 8 minutes count
    public async Task QuitPastTheScrobblePoint_ResumedAtTheNextStart_IsScrobbledOnce(int quitAtMinutes, int atQuit, int afterResume)
    {
        var data = Path.Combine(_dir, "data-" + quitAtMinutes);
        var song = Song("Long Song", TimeSpan.FromMinutes(20));
        var after = Song("After", TimeSpan.FromMinutes(3));

        using (var first = BuildShell(new PersistenceService(data)))
        {
            first.Library.TrackList.AddRange(new[] { song, after });
            first.Vm.Player.ReplaceQueueAndPlay(new[] { song, after }, 0);
            Dispatcher.UIThread.RunJobs();
            first.Played(TimeSpan.FromMinutes(quitAtMinutes));
            first.Vm.Player.Position = TimeSpan.FromMinutes(quitAtMinutes);
            var shutdown = first.Vm.ShutdownAsync();
            while (!shutdown.IsCompleted) { Dispatcher.UIThread.RunJobs(); await Task.Delay(20); }
            await shutdown;
            Assert.Equal(atQuit, first.LastFm.Sent.Count(p => p.Title == "Long Song"));
        }

        using var second = BuildShell(new PersistenceService(data));
        second.Library.TrackList.AddRange(new[] { song, after });
        await second.Vm.Player.RestoreQueueStateAsync();
        Assert.Equal(song.Id, second.Vm.Player.CurrentTrack?.Id);
        second.Vm.Player.PlayPauseCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(PlaybackState.Playing, second.Vm.Player.State);
        Assert.Equal(TimeSpan.FromMinutes(quitAtMinutes), second.Vm.Player.Position); // resumed where it was left
        second.Played(TimeSpan.FromMinutes(20 - quitAtMinutes));
        second.Vm.Player.NextCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        await second.Pending.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(afterResume, second.LastFm.Sent.Count(p => p.Title == "Long Song"));
        Assert.Equal(afterResume, second.ListenBrainz.Sent.Count(p => p.Title == "Long Song"));

        // The next listen of it is a play of its own again.
        second.Vm.Player.ReplaceQueueAndPlay(new[] { song, after }, 0);
        Dispatcher.UIThread.RunJobs();
        second.Played(TimeSpan.FromMinutes(11));
        second.Vm.Player.NextCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        await second.Pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(afterResume + 1, second.LastFm.Sent.Count(p => p.Title == "Long Song"));
    }

    /// <summary>A restart while paused starts the new listen paused: the paused time is not played time.</summary>
    [AvaloniaFact]
    public async Task Previous_WhilePaused_TheNewListenWaitsForPlay()
    {
        using var shell = BuildShell();
        var song = Song("Paused", TimeSpan.FromSeconds(200));
        shell.Vm.Player.ReplaceQueueAndPlay(new[] { song, Song("After", TimeSpan.FromSeconds(200)) }, 0);
        Dispatcher.UIThread.RunJobs();
        shell.Vm.Player.Position = TimeSpan.FromSeconds(20);
        shell.Vm.Player.PlayPauseCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(PlaybackState.Paused, shell.Vm.Player.State);

        shell.Vm.Player.PreviousCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        var clock = (ScrobblePlayClock)typeof(MainWindowViewModel).GetField("_scrobbleClock", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(shell.Vm)!;
        await Task.Delay(300);
        Assert.Equal(TimeSpan.Zero, clock.Played(DateTime.UtcNow));
        Assert.Empty(shell.LastFm.Sent);
    }

    private sealed class Plays(params PlayHistoryEvent[] events) : IPlayHistoryService
    {
        public IReadOnlyList<PlayHistoryEvent> Events { get; } = events;
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }

    /// <summary>Each kind as the user knows it, songs then albums then artists; a song or album no
    /// longer in the library still shows (a song by its last play here, else a plain line) and can
    /// be taken out.</summary>
    [AvaloniaFact]
    public async Task NotScrobbled_ShowsEveryKind_AndWhatIsNoLongerInTheLibrary()
    {
        var library = new FakeLibraryService();
        var song = Song("Ribs", TimeSpan.FromMinutes(4));
        library.TrackList.Add(song);
        var album = new Album { Id = Guid.NewGuid(), Name = "Pure Heroine", Artist = "Lorde" };
        ((List<Album>)library.Albums).Add(album);
        library.ArtistList.Add(new Artist { Id = Guid.NewGuid(), Name = "Daft Punk" });
        var gonePlayed = Guid.NewGuid();
        var history = new Plays(new PlayHistoryEvent { TrackId = gonePlayed, Title = "Old Song", Artist = "Old Artist", PlayedAtUtc = DateTime.UtcNow });
        var persistence = new PersistenceService(Path.Combine(_dir, Guid.NewGuid().ToString("N")));
        await persistence.SaveSettingsAsync(new AppSettings
        {
            ScrobbleExcludedKeys = new List<string>
            {
                ScrobbleExclusionKeys.ForArtist("DAFT PUNK"), ScrobbleExclusionKeys.ForArtist("nobody known"),
                ScrobbleExclusionKeys.ForAlbum(album.Id), ScrobbleExclusionKeys.ForAlbum(Guid.NewGuid()),
                ScrobbleExclusionKeys.ForTrack(song.Id), ScrobbleExclusionKeys.ForTrack(gonePlayed), ScrobbleExclusionKeys.ForTrack(Guid.NewGuid()),
            },
        });
        var settings = new SettingsViewModel(persistence, library, history);
        await settings.LoadAsync();

        Assert.Equal("3 songs, 2 albums, 2 artists", settings.NotScrobbledSummary);
        Assert.Empty(settings.NotScrobbledEntries); // resolved only while open
        settings.ToggleNotScrobbledListCommand.Execute(null);

        Assert.Equal(new[]
        {
            ("Old Song", "Old Artist", "Song"),
            ("Ribs", "Lorde", "Song"),
            ("Song no longer in the library", "", "Song"),
            ("Album no longer in the library", "", "Album"),
            ("Pure Heroine", "Lorde", "Album"),
            ("Daft Punk", "", "Artist"),
            ("nobody known", "", "Artist"),
        }, settings.NotScrobbledEntries.Select(e => (e.Title, e.Subtitle, e.Kind)));

        foreach (var entry in settings.NotScrobbledEntries.ToList())
            settings.ResumeScrobblingCommand.Execute(entry);
        Assert.Empty(settings.NotScrobbledEntries);
        await settings.SaveAsync();
        Assert.Null((await persistence.LoadSettingsAsync()).ScrobbleExcludedKeys);
    }

    [AvaloniaFact]
    public async Task ScrobbleAfter_And_ShowNowPlaying_AreSaved_Loaded_AndSnapped()
    {
        var persistence = new PersistenceService(Path.Combine(_dir, Guid.NewGuid().ToString("N")));
        await persistence.SaveSettingsAsync(new AppSettings { ScrobbleThresholdPercent = 80, ScrobbleNowPlaying = false });
        var settings = new SettingsViewModel(persistence, new FakeLibraryService(), new Plays());
        await settings.LoadAsync();

        Assert.Equal(75, settings.ScrobbleThresholdPercent); // a hand-edited 80 snaps to the nearest choice
        Assert.False(settings.ScrobbleNowPlaying);
        Assert.Equal(new[] { 50, 75, 90 }, settings.ScrobbleThresholdOptions.Select(o => o.Percent));
        Assert.Equal(new[] { "Half the song or 4 minutes", "75% of the song", "90% of the song" },
            settings.ScrobbleThresholdOptions.Select(o => o.Label));
        Assert.Equal(75, settings.SelectedScrobbleThresholdOption!.Percent);

        settings.SelectedScrobbleThresholdOption = settings.ScrobbleThresholdOptions[2];
        settings.ScrobbleNowPlaying = true;
        await settings.SaveAsync();
        var saved = await persistence.LoadSettingsAsync();
        Assert.Equal((90, true), (saved.ScrobbleThresholdPercent, saved.ScrobbleNowPlaying));
    }

    /// <summary>Owner's rule for long lists: the list resolves each key through the library's id
    /// index and builds the artist-name lookup once per open, never a walk of the library per row.
    /// Measured over the real LibraryService loaded with 50,000 songs.</summary>
    [AvaloniaFact]
    public async Task NotScrobbledList_500Keys_On50000Songs_IsCheap()
    {
        var root = Path.Combine(_dir, "big");
        var persistence = new PersistenceService(root);
        var tracks = new List<Track>(50_000);
        for (var i = 0; i < 50_000; i++)
        {
            var artist = $"Artist {i % 2_000}";
            var albumName = $"Album {i % 5_000}";
            tracks.Add(new Track
            {
                Id = Guid.NewGuid(), Title = $"Song {i}", Artist = artist, AlbumArtist = artist, Album = albumName,
                AlbumId = Track.ComputeAlbumId(artist, albumName), FilePath = Path.Combine(root, "m", $"{i}.mp3"),
                Duration = TimeSpan.FromMinutes(3),
            });
        }
        await persistence.SaveLibraryAsync(tracks);
        var library = new LibraryService(new MetadataService(), persistence,
            new SqliteLibraryIndexService(persistence), new NoctisAccountLibraryTests.NoOpAudit());
        await library.LoadAsync();
        Assert.Equal(50_000, library.AllTracks.Count);
        Assert.True(library.Albums.Count >= 1_000, $"albums {library.Albums.Count}");
        Assert.True(library.Artists.Count >= 1_000, $"artists {library.Artists.Count}");

        var keys = new List<string>();
        keys.AddRange(tracks.Take(300).Select(t => ScrobbleExclusionKeys.ForTrack(t.Id)));
        keys.AddRange(Enumerable.Range(0, 10).Select(_ => ScrobbleExclusionKeys.ForTrack(Guid.NewGuid()))); // gone
        keys.AddRange(library.Albums.Take(140).Select(a => ScrobbleExclusionKeys.ForAlbum(a.Id)));
        keys.AddRange(library.Artists.Take(50).Select(a => ScrobbleExclusionKeys.ForArtist(a.Name)));
        Assert.Equal(500, keys.Count);
        var history = new Plays(tracks.Select(t => new PlayHistoryEvent { TrackId = t.Id, Title = t.Title, Artist = t.Artist }).ToArray());

        SettingsViewModel.BuildNotScrobbledEntries(keys, library, history); // warm-up (JIT)
        var times = new List<double>();
        List<NotScrobbledEntry> rows = new();
        for (var i = 0; i < 5; i++)
        {
            var sw = Stopwatch.StartNew();
            rows = SettingsViewModel.BuildNotScrobbledEntries(keys, library, history);
            times.Add(sw.Elapsed.TotalMilliseconds);
        }
        _o.WriteLine($"500 keys over {library.AllTracks.Count:N0} songs, {library.Albums.Count:N0} albums, {library.Artists.Count:N0} artists, " +
                     $"{history.Events.Count:N0} plays: {string.Join(", ", times.Select(t => t.ToString("F2")))} ms (median {times.OrderBy(t => t).ElementAt(2):F2} ms)");

        Assert.Equal(500, rows.Count);
        Assert.Equal(10, rows.Count(r => r.Title == Loc.T("Settings.NotScrobbledSongGone")));
        Assert.Contains(rows, r => r.Title == "Artist 0" && r.Kind == Loc.T("Settings.NotScrobbledKindArtist"));
        Assert.True(times.OrderBy(t => t).ElementAt(2) < 100, "the list must not walk the library per row");
    }

    /// <summary>The Scrobble settings pop-up of the Integrations page: its three rows, the picker with
    /// the three choices and the saved one picked, the switch bound, and the list that opens and whose
    /// button removes.</summary>
    [AvaloniaFact]
    public async Task Card_HasItsRows_ThePickerAndSwitchAreBound_AndTheListOpensAndRemoves()
    {
        ArtistOverviewShotsTests.EnsureAppStyles();
        AddToPlaylistDialogTests.EnsureAppStyles();
        var library = new FakeLibraryService();
        var song = Song("Ribs", TimeSpan.FromMinutes(4));
        library.TrackList.Add(song);
        var persistence = new PersistenceService(Path.Combine(_dir, Guid.NewGuid().ToString("N")));
        await persistence.SaveSettingsAsync(new AppSettings
        {
            ScrobbleThresholdPercent = 90,
            ScrobbleExcludedKeys = new List<string> { ScrobbleExclusionKeys.ForTrack(song.Id), ScrobbleExclusionKeys.ForArtist("lorde") },
        });
        var vm = new SettingsViewModel(persistence, library, new Plays());
        await vm.LoadAsync();
        vm.SelectedSettingsTab = SettingsViewModel.TabIntegrations;
        var view = new SettingsView { DataContext = vm };
        var window = new Window { Width = 1100, Height = 900, Content = view };
        window.Show();
        try
        {
            ArtistOverviewShotsTests.Pump(300);
            T Named<T>(string name) where T : Control =>
                view.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);

            // Integrations design C (owner 12-17): the rows live in the Scrobble settings pop-up.
            vm.OpenIntegrationPopupCommand.Execute(SettingsViewModel.IntegrationScrobble);
            ArtistOverviewShotsTests.Pump(400);
            var card = Named<StackPanel>("ScrobbleRulesCard");
            Assert.True(card.IsEffectivelyVisible);
            var texts = card.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text).ToList();
            Assert.Contains(Loc.T("Settings.ScrobbleAfter"), texts);
            Assert.Contains(Loc.T("Settings.ScrobbleNowPlaying"), texts);
            Assert.Contains(Loc.T("Settings.NotScrobbled"), texts);
            Assert.Contains("1 song, 1 artist", texts);

            var box = Named<ComboBox>("ScrobbleAfterBox");
            Assert.Equal(3, box.ItemCount);
            Assert.Equal(90, ((SettingsViewModel.ScrobbleThresholdOption)box.SelectedItem!).Percent);
            box.SelectedIndex = 1;
            Assert.Equal(75, vm.ScrobbleThresholdPercent);

            var toggle = Named<Noctis.Controls.LottieToggle>("ScrobbleNowPlayingToggle");
            Assert.True(toggle.IsChecked);
            toggle.IsChecked = false;
            Assert.False(vm.ScrobbleNowPlaying);

            var open = Named<Button>("NotScrobbledToggleButton");
            Assert.True(open.IsEffectivelyVisible);
            open.Command!.Execute(open.CommandParameter);
            ArtistOverviewShotsTests.Pump(500);
            var list = Named<ItemsControl>("NotScrobbledList");
            Assert.True(list.IsEffectivelyVisible);
            var removes = list.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToList();
            Assert.Equal(2, removes.Count);
            Assert.Contains(list.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Ribs");

            removes[0].Command!.Execute(removes[0].CommandParameter); // the song (songs come first)
            ArtistOverviewShotsTests.Pump(200);
            Assert.False(vm.IsScrobbleExcluded(ScrobbleExclusionKeys.ForTrack(song.Id)));
            Assert.Single(list.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible));
            Assert.Contains(view.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "1 artist");
        }
        finally { window.Close(); }
    }
}
