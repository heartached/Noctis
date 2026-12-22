using System.Reflection;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Noctis.Mobile.ViewModels;
using Noctis.Mobile.Views;
using Noctis.Models;
using Noctis.Services;
using Noctis.Services.Server;
using Noctis.ViewModels;
using Xunit;
using ToggleButton = Avalonia.Controls.Primitives.ToggleButton;

namespace Noctis.Tests;

/// <summary>
/// Discord ask (12-16): a way to turn off "Previous restarts the current song". Settings ›
/// Playback › Previous Restarts the Song, on by default (the behaviour so far: after 3 seconds
/// the first press starts the song over). Off, Previous always goes to the song before; with no
/// song before it still starts the song over rather than do nothing. Every Previous on the
/// computer (bar, mini player, lyrics page, tray, taskbar, media keys, MPRIS, shortcuts, web
/// remote, Local API, the phone's remote, plugins) runs the player's one Previous command.
/// </summary>
public class PreviousRestartsSongTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", "prev-restart-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static Track Trk(string name) => new()
    {
        Id = Guid.NewGuid(),
        Title = name,
        Artist = "A",
        FilePath = TestPaths.Primary("prev", $"{name}.mp3"),
        Duration = TimeSpan.FromMinutes(3),
    };

    private static (PlayerViewModel Player, FakeAudioPlayer Audio) NewPlayer()
    {
        var audio = new FakeAudioPlayer();
        return (new PlayerViewModel(audio, new FakeLibraryService(), new TestPersistenceService(), new FakeAnimatedCoverService()), audio);
    }

    // The seek-settle guard ignores ticks right after a start or seek (as PlayCountThresholdTests does).
    private static void PlayTo(PlayerViewModel player, FakeAudioPlayer audio, int seconds)
    {
        typeof(PlayerViewModel).GetField("_lastSeekTime", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(player, DateTime.UtcNow - TimeSpan.FromMinutes(10));
        audio.RaisePositionChanged(TimeSpan.FromSeconds(seconds));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(seconds, (int)player.Position.TotalSeconds);
    }

    /// <summary>Two songs, the second playing at <paramref name="at"/> s: there is a song before.</summary>
    private static (PlayerViewModel Player, FakeAudioPlayer Audio, Track First, Track Second) SecondSongAt(int at, bool restarts)
    {
        var (player, audio) = NewPlayer();
        player.PreviousRestartsSong = restarts;
        var a = Trk("a");
        var b = Trk("b");
        player.ReplaceQueueAndPlay(new List<Track> { a, b }, 0);
        player.NextCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Same(b, player.CurrentTrack);
        PlayTo(player, audio, at);
        return (player, audio, a, b);
    }

    [AvaloniaFact]
    public void OnByDefault_EverywhereItIsKept()
    {
        Assert.True(new AppSettings().PreviousRestartsSong);
        Assert.True(NewPlayer().Player.PreviousRestartsSong);
        Assert.True(new SettingsViewModel(new PersistenceService(_root), new FakeLibraryService(), new FakeHistoryLog()).PreviousRestartsSong);
    }

    [AvaloniaFact]
    public void On_After3Seconds_RestartsTheSong_AsBefore()
    {
        var (player, _, _, b) = SecondSongAt(100, restarts: true);
        var restarted = new List<Track>();
        player.TrackRestarted += (_, t) => restarted.Add(t);

        player.PreviousCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();

        Assert.Same(b, player.CurrentTrack);
        Assert.Equal(TimeSpan.Zero, player.Position);
        Assert.Equal(new[] { b }, restarted);
    }

    [AvaloniaFact]
    public void Off_After3Seconds_GoesToTheSongBefore()
    {
        var (player, _, a, _) = SecondSongAt(100, restarts: false);
        var restarted = new List<Track>();
        player.TrackRestarted += (_, t) => restarted.Add(t);

        player.PreviousCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();

        Assert.Same(a, player.CurrentTrack);
        Assert.Empty(restarted); // a change of song, not a new listen of the same one
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void WithinTheFirst3Seconds_GoesToTheSongBefore_EitherWay(bool restarts)
    {
        var (player, _, a, _) = SecondSongAt(2, restarts);
        player.PreviousCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Same(a, player.CurrentTrack);
    }

    /// <summary>Off, with nothing before the first song: Previous still starts it over (a new
    /// listen, as the restart always was: GitHub #291's play count and scrobble rule).</summary>
    [AvaloniaFact]
    public void Off_NothingBefore_After3Seconds_StillRestarts()
    {
        var (player, audio) = NewPlayer();
        player.PreviousRestartsSong = false;
        var a = Trk("a");
        player.ReplaceQueueAndPlay(new List<Track> { a, Trk("b") }, 0);
        Dispatcher.UIThread.RunJobs();
        PlayTo(player, audio, 100);
        var restarted = new List<Track>();
        player.TrackRestarted += (_, t) => restarted.Add(t);

        player.PreviousCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();

        Assert.Same(a, player.CurrentTrack);
        Assert.Equal(TimeSpan.Zero, player.Position);
        Assert.Equal(new[] { a }, restarted);
    }

    /// <summary>Within the first 3 seconds of the first song nothing happens, as before.</summary>
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void NothingBefore_Within3Seconds_DoesNothing(bool restarts)
    {
        var (player, audio) = NewPlayer();
        player.PreviousRestartsSong = restarts;
        var a = Trk("a");
        player.ReplaceQueueAndPlay(new List<Track> { a, Trk("b") }, 0);
        Dispatcher.UIThread.RunJobs();
        PlayTo(player, audio, 2);
        var restarted = 0;
        player.TrackRestarted += (_, _) => restarted++;

        player.PreviousCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();

        Assert.Same(a, player.CurrentTrack);
        Assert.Equal(0, restarted);
    }

    [AvaloniaFact]
    public async Task TheSetting_ReachesThePlayer_IsSaved_AndResetTurnsItBackOn()
    {
        var vm = new SettingsViewModel(new PersistenceService(_root), new FakeLibraryService(), new FakeHistoryLog());
        await vm.LoadAsync();
        var (player, _) = NewPlayer();
        vm.SetPlayer(player);
        Assert.True(player.PreviousRestartsSong);

        vm.PreviousRestartsSong = false;
        Assert.False(player.PreviousRestartsSong);
        await vm.SaveAsync();
        Assert.False((await new PersistenceService(_root).LoadSettingsAsync()).PreviousRestartsSong);

        var reloaded = new SettingsViewModel(new PersistenceService(_root), new FakeLibraryService(), new FakeHistoryLog());
        await reloaded.LoadAsync();
        Assert.False(reloaded.PreviousRestartsSong);
        var (player2, _) = NewPlayer();
        reloaded.SetPlayer(player2);
        Assert.False(player2.PreviousRestartsSong);

        reloaded.ResetSettingsToDefaults(new AppSettings());
        Assert.True(reloaded.PreviousRestartsSong);
        Assert.True(player2.PreviousRestartsSong);
    }

    /// <summary>A settings file from before the setting reads as on (today's behaviour).</summary>
    [Fact]
    public async Task ASettingsFileWithoutIt_ReadsAsOn()
    {
        Directory.CreateDirectory(_root);
        await File.WriteAllTextAsync(Path.Combine(_root, "settings.json"), "{\"keepShuffleOn\": true}");
        var loaded = await new PersistenceService(_root).LoadSettingsAsync();
        Assert.True(loaded.KeepShuffleOn); // the file was read
        Assert.True(loaded.PreviousRestartsSong);
    }

    // ── Every route on the computer runs the one rule ──

    [AvaloniaFact]
    public async Task PhoneRemote_AndShortcuts_FollowTheSetting()
    {
        var (player, _, a, _) = SecondSongAt(100, restarts: false);
        var remote = new PlayerServerRemote(player, act => { act(); return Task.CompletedTask; });
        Assert.True(await remote.ControlAsync(new RemoteCommand(RemoteAction.Previous)));
        Assert.Same(a, player.CurrentTrack);

        var (player2, _, a2, _) = SecondSongAt(100, restarts: false);
        Assert.True(PlayerShortcuts.Run(player2, ShortcutAction.PreviousTrack));
        Assert.Same(a2, player2.CurrentTrack);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Noctis.sln"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repo root from " + AppContext.BaseDirectory);
    }

    /// <summary>
    /// The routes that need the OS (SMTC media keys and taskbar buttons, MPRIS, macOS Now Playing,
    /// the tray and Dock menus) or a window (bar, mini player, the lyrics page's bar) are checked by
    /// their source: each one runs the player's Previous command and keeps no rule of its own.
    /// </summary>
    [Theory]
    [InlineData("src/Noctis/Views/PlaybackBarView.axaml", "Command=\"{Binding PreviousCommand}\"")]          // player bar and the lyrics page's bar
    [InlineData("src/Noctis/Views/LyricsView.axaml", "<views:PlaybackBarView x:Name=\"LyricsPlaybackBar\"")]
    [InlineData("src/Noctis/Views/MiniPlayerWindow.axaml", "{Binding Player.PreviousCommand}")]
    [InlineData("src/Noctis/Views/MainWindow.axaml.cs", "_taskbar.PreviousClicked += () =>\n                Dispatcher.UIThread.Post(() => vm.Player.PreviousCommand.Execute(null));")]
    [InlineData("src/Noctis/Views/MainWindow.axaml.cs", "previous.Click += (_, _) => vm.Player.PreviousCommand.Execute(null);")] // tray and macOS menus
    [InlineData("src/Noctis/Services/SmtcService.cs", "_player.PreviousCommand.Execute(null);")]               // media keys on Windows
    [InlineData("src/Noctis/Services/MprisService.cs", "_player.PreviousCommand.Execute(null);")]
    [InlineData("src/Noctis/Services/MacNowPlayingService.cs", "p => p.PreviousCommand.Execute(null)")]
    [InlineData("src/Noctis/Services/WebRemoteServer.cs", "_player.PreviousCommand.Execute(null)")]           // web remote
    [InlineData("src/Noctis/Services/WebRemoteServer.LocalApi.cs", "_player.PreviousCommand.Execute(null)")]  // Local API
    [InlineData("src/Noctis/Services/PlayerServerRemote.cs", "p.PreviousCommand.Execute(null);")]             // phone remote via the server
    [InlineData("src/Noctis/Services/Plugins/PluginHost.cs", "p => p.PreviousCommand.Execute(null)")]
    [InlineData("src/Noctis/ViewModels/CommandPaletteViewModel.cs", "_main.Player.PreviousCommand.Execute(null)")]
    [InlineData("src/Noctis/ViewModels/PlayerShortcuts.cs", "player.PreviousCommand.Execute(null);")]
    public void EachRoute_RunsThePlayersPreviousCommand(string file, string snippet)
    {
        var text = File.ReadAllText(Path.Combine(RepoRoot(), file)).Replace("\r\n", "\n");
        Assert.Contains(snippet, text);
    }

    [Fact]
    public void TheDesktopSwitch_SitsInPlayback_BesideKeepShuffleOn()
    {
        var xaml = File.ReadAllText(Path.Combine(RepoRoot(), "src/Noctis/Views/SettingsView.axaml"));
        var shuffle = xaml.IndexOf("IsChecked=\"{Binding KeepShuffleOn}\"", StringComparison.Ordinal);
        var previous = xaml.IndexOf("IsChecked=\"{Binding PreviousRestartsSong}\"", StringComparison.Ordinal);
        var output = xaml.IndexOf("Settings.Section.Output", StringComparison.Ordinal);
        Assert.True(shuffle > 0 && previous > shuffle && previous < output, "the switch belongs in Playback, after Keep Shuffle On");
        Assert.Contains("{loc:T Settings.PreviousRestartsSongHint}", xaml);
    }

    // ── The phone's own player ──

    private static Track[] PhoneTracks(int n) => Enumerable.Range(0, n)
        .Select(i => new Track { Id = Guid.NewGuid(), Title = $"t{i}", FilePath = $"content://x/t{i}", Duration = TimeSpan.FromSeconds(100 + i) })
        .ToArray();

    private NowPlayingViewModel PhonePlayer(Track[] tracks, out FakeAudioPlayer player)
    {
        player = new FakeAudioPlayer();
        var library = new FakeLibraryService();
        library.TrackList.AddRange(tracks);
        return new NowPlayingViewModel(player, library, new PersistenceService(_root), marshal: a => a());
    }

    [Fact]
    public void Phone_Off_After3Seconds_GoesBack_AndWithNothingBefore_Restarts()
    {
        var t = PhoneTracks(2);
        var vm = PhonePlayer(t, out _);
        Assert.True(vm.PreviousRestartsSong); // the default
        vm.PreviousRestartsSong = false;
        vm.PlayTracks(t, 0);

        vm.Seek(TimeSpan.FromSeconds(10));
        vm.PreviousCommand.Execute(null);   // first song, nothing before: starts over
        Assert.Same(t[0], vm.CurrentTrack);
        Assert.Equal(TimeSpan.Zero, vm.Position);

        vm.NextCommand.Execute(null);
        vm.Seek(TimeSpan.FromSeconds(10));
        vm.PreviousCommand.Execute(null);   // a song before: goes there
        Assert.Same(t[0], vm.CurrentTrack);

        vm.PreviousRestartsSong = true;
        vm.NextCommand.Execute(null);
        vm.Seek(TimeSpan.FromSeconds(10));
        vm.PreviousCommand.Execute(null);   // on: starts over
        Assert.Same(t[1], vm.CurrentTrack);
        Assert.Equal(TimeSpan.Zero, vm.Position);
    }

    [Fact]
    public async Task Phone_TheSetting_IsSaved_AndReadBack_UnderTheDesktopsKey()
    {
        using var rig = MobileFixtures.MakeRig(PhoneTracks(1), seed: async p =>
        {
            var s = await p.LoadSettingsAsync();
            Assert.True(s.PreviousRestartsSong);   // the default
            s.PreviousRestartsSong = false;
            await p.SaveSettingsAsync(s);
        });
        await rig.Shell.InitializeAsync();
        Assert.False(rig.Shell.PreviousRestartsSong);
        Assert.False(rig.Shell.Player.PreviousRestartsSong);

        rig.Shell.PreviousRestartsSong = true;
        Assert.True(rig.Shell.Player.PreviousRestartsSong);
        await rig.Shell.PendingPlayerBarSave;
        Assert.True((await rig.Persistence.LoadSettingsAsync()).PreviousRestartsSong);
    }

    [AvaloniaFact]
    public async Task Phone_TheSettingsSwitch_IsUnderListening_AndTurnsItOff()
    {
        using var rig = MobileFixtures.MakeRig(PhoneTracks(1));
        var shell = rig.Shell;
        var window = MobileFixtures.Mount(shell, out _);
        try
        {
            shell.OpenSettingsCommand.Execute(null);
            var vm = Assert.IsType<SettingsPageViewModel>(shell.CurrentPage);
            await vm.Loaded;
            MobileFixtures.Land(window);
            var page = MobileFixtures.PageView((ShellView)window.Content!, vm);
            var toggle = MobileFixtures.Named<ToggleButton>(page, "PreviousRestartsSwitch");
            Assert.True(toggle.IsEffectivelyVisible);
            Assert.Equal("Previous Restarts the Song", Avalonia.Automation.AutomationProperties.GetName(toggle));
            Assert.True(toggle.IsChecked);

            toggle.IsChecked = false;
            Assert.False(shell.PreviousRestartsSong);
            Assert.False(shell.Player.PreviousRestartsSong);
        }
        finally
        {
            window.Close();
        }
    }
}
