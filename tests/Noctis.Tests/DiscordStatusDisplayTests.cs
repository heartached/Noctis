using System.Collections.Concurrent;
using System.Reflection;
using Avalonia.Headless.XUnit;
using DiscordRPC;
using DiscordRPC.IO;
using DiscordRPC.Logging;
using Newtonsoft.Json.Linq;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Discord ask (2026-10-14): "switch the Discord presence from showing the artist to the
/// title". Settings ▸ Integrations ▸ Status on Discord picks what the one-line status reads
/// after "Listening to": the artist (default, as before), the song title or the app name.
/// </summary>
public class DiscordStatusDisplayTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", "discord-status-" + Guid.NewGuid().ToString("N"));

    public DiscordStatusDisplayTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    /// <summary>Connected presence service that records what it was asked to publish.</summary>
    private sealed class RecordingDiscord : IDiscordPresenceService
    {
        public List<DiscordPresenceTrack> Updates { get; } = new();
        public bool IsConnected => true;
        public Func<bool>? IsEnabled { get; set; }
        public Task<bool> ConnectAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task DisconnectAsync() => Task.CompletedTask;
        public Task UpdateAsync(DiscordPresenceTrack track, TimeSpan position, TimeSpan? duration, bool isPlaying)
        {
            Updates.Add(track);
            return Task.CompletedTask;
        }
        public Task ClearAsync() => Task.CompletedTask;
        public void InvalidateArtworkCache() { }
        public void Dispose() { }
    }

    private SettingsViewModel NewVm() => new(new PersistenceService(_root), new FakeLibraryService(), new FakeHistoryLog());

    [Theory]
    [InlineData(DiscordStatusDisplay.Artist, StatusDisplayType.State)]
    [InlineData(DiscordStatusDisplay.Title, StatusDisplayType.Details)]
    [InlineData(DiscordStatusDisplay.AppName, StatusDisplayType.Name)]
    public void EachChoice_MapsToTheFieldThatCarriesIt(DiscordStatusDisplay choice, StatusDisplayType expected)
    {
        // Details carries the title and State the artist (DiscordPresenceService.UpdateAsync).
        Assert.Equal(expected, DiscordPresenceService.MapStatusDisplay(choice));
    }

    [Fact]
    public void Default_IsTheArtist_LikeBeforeTheSettingExisted()
    {
        Assert.Equal(DiscordStatusDisplay.Artist, new DiscordPresenceTrack("Song", "Artist", null).StatusDisplay);
        Assert.Equal(DiscordStatusDisplay.Artist, DiscordPresenceOptions.ParseStatusDisplay(new AppSettings().DiscordStatusDisplay));
        Assert.Equal(DiscordStatusDisplay.Artist, DiscordPresenceOptions.ParseStatusDisplay(null));
        Assert.Equal(DiscordStatusDisplay.Artist, DiscordPresenceOptions.ParseStatusDisplay("Karaoke"));
        Assert.Equal(DiscordStatusDisplay.Artist, DiscordPresenceOptions.ParseStatusDisplay("7"));
        Assert.Equal(DiscordStatusDisplay.Title, DiscordPresenceOptions.ParseStatusDisplay("title"));
    }

    /// <summary>
    /// DiscordRpcClient.SetPresence skips a presence that Matches the last one sent
    /// (SkipIdenticalPresence), and Matches never reads StatusDisplay. A paused song has no
    /// timestamps to differ, so changing only the status line was dropped until the next
    /// song. The service turns the skip off for exactly that case.
    /// </summary>
    [Fact]
    public void LibrarySkip_IgnoresTheStatusLine_SoTheServiceForcesThatSend()
    {
        var sent = new RichPresence { Type = ActivityType.Listening, Details = "Song", State = "Artist", StatusDisplay = StatusDisplayType.State };
        var next = new RichPresence { Type = ActivityType.Listening, Details = "Song", State = "Artist", StatusDisplay = StatusDisplayType.Details };

        var matches = typeof(RichPresence).GetMethod("Matches", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null, new[] { typeof(RichPresence) }, null);
        Assert.NotNull(matches);
        Assert.True((bool)matches!.Invoke(sent, new object[] { next })!,
            "DiscordRPC now compares StatusDisplay; the forced send in DiscordPresenceService.UpdateAsync can go");

        Assert.True(DiscordPresenceService.StatusDisplayChanged(sent, next));
        Assert.False(DiscordPresenceService.StatusDisplayChanged(sent, sent));
        Assert.False(DiscordPresenceService.StatusDisplayChanged(null, next));
    }

    [AvaloniaFact]
    public async Task Choice_SurvivesSaveAndReload_AndResetPutsTheArtistBack()
    {
        var vm = NewVm();
        await vm.LoadAsync();

        Assert.Equal("Artist", vm.SelectedDiscordStatusDisplayOption?.Value);
        Assert.Equal(new[] { "Artist", "Title", "AppName" }, vm.DiscordStatusDisplayOptions.Select(o => o.Value));
        Assert.Equal(new[] { Loc.T("Settings.DiscordStatusDisplay.Artist"), Loc.T("Settings.DiscordStatusDisplay.Title"), Loc.T("Settings.DiscordStatusDisplay.AppName") },
            vm.DiscordStatusDisplayOptions.Select(o => o.Label));

        vm.SelectedDiscordStatusDisplayOption = vm.DiscordStatusDisplayOptions.Single(o => o.Value == "Title");
        await vm.SaveAsync();

        var reloaded = NewVm();
        await reloaded.LoadAsync();
        Assert.Equal("Title", reloaded.SelectedDiscordStatusDisplayOption?.Value);
        Assert.Equal("Title", reloaded.GetSettings().DiscordStatusDisplay);

        reloaded.ResetSettingsToDefaults(new AppSettings());
        Assert.Equal("Artist", reloaded.SelectedDiscordStatusDisplayOption?.Value);
    }

    [AvaloniaFact]
    public async Task HandEditedUnknownValue_ReadsAsTheArtist()
    {
        await new PersistenceService(_root).SaveSettingsAsync(new AppSettings { DiscordStatusDisplay = "Album" });

        var vm = NewVm();
        await vm.LoadAsync();

        Assert.Equal("Artist", vm.SelectedDiscordStatusDisplayOption?.Value);
    }

    [AvaloniaFact]
    public async Task ChangingTheChoice_RepublishesTheCurrentSongAtOnce()
    {
        var vm = NewVm();
        await vm.LoadAsync();
        var player = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(), new TestPersistenceService(), new FakeAnimatedCoverService());
        vm.SetPlayer(player);
        var discord = new RecordingDiscord();
        vm.SetDiscordPresence(discord);

        var song = new Track { Title = "Never Gonna Give You Up", Artist = "Rick Astley", FilePath = "a.flac" };
        player.ReplaceQueueAndPlay(new List<Track> { song }, 0);
        Assert.Equal(PlaybackState.Playing, player.State);

        vm.SelectedDiscordStatusDisplayOption = vm.DiscordStatusDisplayOptions.Single(o => o.Value == "Title");
        var update = Assert.Single(discord.Updates);
        Assert.Equal(DiscordStatusDisplay.Title, update.StatusDisplay);
        Assert.Equal("Never Gonna Give You Up", update.Title);

        vm.SelectedDiscordStatusDisplayOption = vm.DiscordStatusDisplayOptions.Single(o => o.Value == "AppName");
        Assert.Equal(DiscordStatusDisplay.AppName, discord.Updates[^1].StatusDisplay);

        // The album toggle's re-publish carries the status choice along instead of resetting it.
        vm.DiscordShowAlbum = false;
        Assert.Equal(DiscordStatusDisplay.AppName, discord.Updates[^1].StatusDisplay);
        Assert.False(discord.Updates[^1].ShowAlbum);
    }
    /// <summary>
    /// Stands in for Discord's IPC pipe: answers the handshake with READY and every
    /// SET_ACTIVITY with the activity echoed back, as the real client does, and records the
    /// activities the library actually wrote.
    /// </summary>
    private sealed class FakeDiscordPipe : INamedPipeClient
    {
        private readonly ConcurrentQueue<PipeFrame> _inbox = new();
        public ConcurrentQueue<JObject?> Activities { get; } = new();
        public ILogger Logger { get; set; } = new NullLogger();
        public bool IsConnected { get; private set; }
        [Obsolete] public int ConnectedPipe => 0;
        public bool Connect(int pipe) => IsConnected = true;
        public bool ReadFrame(out PipeFrame frame) => _inbox.TryDequeue(out frame);

        public bool WriteFrame(PipeFrame frame)
        {
            var body = JObject.Parse(frame.Message);
            if (frame.Opcode == Opcode.Handshake)
            {
                _inbox.Enqueue(new PipeFrame(Opcode.Frame, new JObject
                {
                    ["cmd"] = "DISPATCH", ["evt"] = "READY", ["nonce"] = null,
                    ["data"] = new JObject
                    {
                        ["v"] = 1,
                        ["config"] = new JObject { ["cdn_host"] = "cdn.discordapp.com", ["api_endpoint"] = "//discord.com/api", ["environment"] = "production" },
                        ["user"] = new JObject { ["id"] = "1", ["username"] = "test", ["discriminator"] = "0" },
                    },
                }));
            }
            else if (frame.Opcode == Opcode.Frame && (string?)body["cmd"] == "SET_ACTIVITY")
            {
                var activity = body["args"]?["activity"] as JObject;
                Activities.Enqueue(activity);
                _inbox.Enqueue(new PipeFrame(Opcode.Frame, new JObject
                {
                    ["cmd"] = "SET_ACTIVITY", ["evt"] = null, ["nonce"] = body["nonce"],
                    ["data"] = activity == null ? null : (JToken)activity.DeepClone(),
                }));
            }
            return true;
        }

        public void Close() => IsConnected = false;
        public void Dispose() => IsConnected = false;
    }

    private static async Task<JObject> NextActivityAsync(FakeDiscordPipe pipe)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (pipe.Activities.TryDequeue(out var a) && a != null) return a;
            await Task.Delay(10);
        }
        throw new TimeoutException("No SET_ACTIVITY reached the pipe");
    }

    /// <summary>
    /// Discord opened after Noctis: nothing published the playing song until the next play, pause
    /// or track change. The service now says when a connection is made (once per connection, and
    /// after its gate is free so the handler can publish straight away).
    /// </summary>
    [Fact]
    public async Task Connecting_RaisesConnectedOnce_AndTheHandlerCanPublishAtOnce()
    {
        var pipe = new FakeDiscordPipe();
        var service = new DiscordPresenceService(() => new DiscordRpcClient("1470224696976085096", client: pipe));
        var raised = 0;
        Task? publish = null;
        service.Connected += () =>
        {
            raised++;
            publish = service.UpdateAsync(new DiscordPresenceTrack("Song", "Artist", "Album"), TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(3), true);
        };

        Assert.True(await service.ConnectAsync());
        Assert.Equal(1, raised);
        Assert.NotNull(publish);
        await publish!.WaitAsync(TimeSpan.FromSeconds(10));
        var activity = await NextActivityAsync(pipe);
        Assert.Equal("Song", (string?)activity["details"]);

        // Already connected: no second signal.
        Assert.True(await service.ConnectAsync());
        Assert.Equal(1, raised);
        service.Dispose();
    }

    private static async Task<DiscordPresenceService> ConnectedServiceAsync(FakeDiscordPipe pipe)
    {
        var service = new DiscordPresenceService(() => new DiscordRpcClient("1470224696976085096", client: pipe));
        Assert.True(await service.ConnectAsync());
        return service;
    }

    /// <summary>
    /// Owner (2026-10-18): changing Status on Discord didn't seem to change Discord. The
    /// frame DiscordRPC writes must carry status_display_type (Discord: 0 Name, 1 State,
    /// 2 Details) and a change must go out at once — here while paused, where nothing else
    /// in the activity differs and the library's identical-presence skip would eat it.
    /// </summary>
    [Fact]
    public async Task ChangingTheChoiceWhilePaused_WritesTheNewStatusDisplayTypeToThePipe()
    {
        var pipe = new FakeDiscordPipe();
        using var service = await ConnectedServiceAsync(pipe);

        var song = new DiscordPresenceTrack("Please Please Please", "Sabrina Carpenter", "Short n' Sweet");
        await service.UpdateAsync(song, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(3), isPlaying: false);
        var first = await NextActivityAsync(pipe);
        Assert.Equal(2, (int)first["type"]!);                 // Listening
        Assert.Equal(1, (int)first["status_display_type"]!); // State = artist (default)
        Assert.Equal("Please Please Please", (string?)first["details"]);
        Assert.Equal("\u23F8 Sabrina Carpenter \u00B7 0:30", (string?)first["state"]);

        foreach (var (choice, wire) in new[] { (DiscordStatusDisplay.Title, 2), (DiscordStatusDisplay.AppName, 0), (DiscordStatusDisplay.Artist, 1) })
        {
            await service.UpdateAsync(song with { StatusDisplay = choice }, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(3), isPlaying: false);
            var sent = await NextActivityAsync(pipe);
            Assert.Equal(wire, (int)sent["status_display_type"]!);
            Assert.Equal("Please Please Please", (string?)sent["details"]);
        }
    }

    // ── Discord ask 12-13 (Riri): the card's own title, "Listening to Noctis" ──

    private static async Task<DiscordPresenceService> NamingServiceAsync(FakeDiscordPipe pipe)
    {
        DiscordPresenceService? service = null;
        service = new DiscordPresenceService(() => new DiscordRpcClient("1470224696976085096", client: service!.WrapPipe(pipe)));
        Assert.True(await service.ConnectAsync());
        return service;
    }

    /// <summary>
    /// Artist or Song as Card Title: the activity goes out with "name" set to the artist or the
    /// song title, as Status on Discord picks (App name: no name, Discord shows "Noctis"). Off,
    /// no name is sent. Each change goes out at once, here while paused, where nothing else in
    /// the activity differs. The paused marker stays on the state line only.
    /// </summary>
    [Fact]
    public async Task CardTitleOption_SendsTheArtistOrTheSongAsTheActivityName()
    {
        var pipe = new FakeDiscordPipe();
        using var service = await NamingServiceAsync(pipe);
        var song = new DiscordPresenceTrack("Janice STFU", "Drake", "ICEMAN");
        var at = TimeSpan.FromSeconds(30);
        var length = TimeSpan.FromMinutes(3);

        await service.UpdateAsync(song, at, length, isPlaying: false);
        var off = await NextActivityAsync(pipe);
        Assert.Null(off["name"]);
        Assert.Equal("Janice STFU", (string?)off["details"]);

        await service.UpdateAsync(song with { SongInfoAsCardTitle = true }, at, length, isPlaying: false);
        var artist = await NextActivityAsync(pipe);
        Assert.Equal("Drake", (string?)artist["name"]);
        Assert.Equal("\u23F8 Drake \u00B7 0:30", (string?)artist["state"]);
        Assert.Equal("Janice STFU", (string?)artist["details"]);
        Assert.Equal(1, (int)artist["status_display_type"]!);
        Assert.Equal(2, (int)artist["type"]!);

        await service.UpdateAsync(song with { SongInfoAsCardTitle = true, StatusDisplay = DiscordStatusDisplay.Title }, at, length, isPlaying: false);
        Assert.Equal("Janice STFU", (string?)(await NextActivityAsync(pipe))["name"]);

        await service.UpdateAsync(song with { SongInfoAsCardTitle = true, StatusDisplay = DiscordStatusDisplay.AppName }, at, length, isPlaying: false);
        Assert.Null((await NextActivityAsync(pipe))["name"]);

        await service.UpdateAsync(song with { SongInfoAsCardTitle = true }, at, length, isPlaying: false);
        Assert.Equal("Drake", (string?)(await NextActivityAsync(pipe))["name"]);

        // Switched off while paused: one activity, without the name.
        await service.UpdateAsync(song, at, length, isPlaying: false);
        Assert.Null((await NextActivityAsync(pipe))["name"]);

        // The next song takes its own artist.
        await service.UpdateAsync(new DiscordPresenceTrack("Espresso", "Sabrina Carpenter", null, SongInfoAsCardTitle: true), at, length, isPlaying: true);
        var next = await NextActivityAsync(pipe);
        Assert.Equal("Sabrina Carpenter", (string?)next["name"]);
        Assert.NotNull(next["timestamps"]);
    }

    [Fact]
    public void ActivityName_IsOnlyAddedToAnActivity_AndLeavesTheRestAsWritten()
    {
        const string set = """{"cmd":"SET_ACTIVITY","args":{"pid":7,"activity":{"type":2,"details":"2020-01-01T00:00:00Z","state":"A","timestamps":{"start":1765600000000,"end":1765600180000}}},"nonce":"5"}""";
        var named = JObject.Parse(DiscordPresenceService.WithActivityName(set, "Drake"));
        Assert.Equal("Drake", (string?)named["args"]!["activity"]!["name"]);
        var expected = JObject.Parse(set);
        ((JObject)expected["args"]!["activity"]!)["name"] = "Drake";
        Assert.True(JToken.DeepEquals(expected, named), named.ToString());
        Assert.Contains("\"details\":\"2020-01-01T00:00:00Z\"", DiscordPresenceService.WithActivityName(set, "Drake"));

        // No name, a clear, another command, not JSON: the same text back.
        Assert.Same(set, DiscordPresenceService.WithActivityName(set, null));
        const string clear = """{"cmd":"SET_ACTIVITY","args":{"pid":7,"activity":null},"nonce":"6"}""";
        Assert.Same(clear, DiscordPresenceService.WithActivityName(clear, "Drake"));
        const string other = """{"cmd":"SUBSCRIBE","evt":"ACTIVITY_JOIN","args":{"note":"SET_ACTIVITY"},"nonce":"7"}""";
        Assert.Same(other, DiscordPresenceService.WithActivityName(other, "Drake"));
        Assert.Same("SET_ACTIVITY {", DiscordPresenceService.WithActivityName("SET_ACTIVITY {", "Drake"));
    }

    [Theory]
    [InlineData(false, DiscordStatusDisplay.Artist, null)]
    [InlineData(true, DiscordStatusDisplay.Artist, "Drake")]
    [InlineData(true, DiscordStatusDisplay.Title, "Janice STFU")]
    [InlineData(true, DiscordStatusDisplay.AppName, null)]
    public void ActivityName_FollowsTheStatusLinesChoice(bool on, DiscordStatusDisplay choice, string? expected) =>
        Assert.Equal(expected, DiscordPresenceService.ActivityName(
            new DiscordPresenceTrack("Janice STFU", "Drake", null, StatusDisplay: choice, SongInfoAsCardTitle: on), "Janice STFU", "Drake"));

    /// <summary>Off by default, saved, reloaded, reset; flipping it re-publishes the playing song.</summary>
    [AvaloniaFact]
    public async Task CardTitleOption_IsOffByDefault_Survives_AndRepublishesAtOnce()
    {
        Assert.False(new AppSettings().DiscordSongInfoAsCardTitle);
        var vm = NewVm();
        await vm.LoadAsync();
        Assert.False(vm.DiscordSongInfoAsCardTitle);
        var player = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(), new TestPersistenceService(), new FakeAnimatedCoverService());
        vm.SetPlayer(player);
        var discord = new RecordingDiscord();
        vm.SetDiscordPresence(discord);
        player.ReplaceQueueAndPlay(new List<Track> { new() { Title = "Janice STFU", Artist = "Drake", FilePath = "a.flac" } }, 0);

        vm.DiscordSongInfoAsCardTitle = true;
        Assert.True(Assert.Single(discord.Updates).SongInfoAsCardTitle);
        // Another option's re-publish carries it along.
        vm.DiscordShowAlbum = false;
        Assert.True(discord.Updates[^1].SongInfoAsCardTitle);
        vm.DiscordSongInfoAsCardTitle = false;
        Assert.False(discord.Updates[^1].SongInfoAsCardTitle);
        vm.DiscordSongInfoAsCardTitle = true;
        await vm.SaveAsync();

        var reloaded = NewVm();
        await reloaded.LoadAsync();
        Assert.True(reloaded.DiscordSongInfoAsCardTitle);
        Assert.True(reloaded.GetSettings().DiscordSongInfoAsCardTitle);
        reloaded.ResetSettingsToDefaults(new AppSettings());
        Assert.False(reloaded.DiscordSongInfoAsCardTitle);
        GC.KeepAlive(player);
    }

    [Fact]
    public async Task ChangingTheChoiceWhilePlaying_WritesTheNewStatusDisplayType()
    {
        var pipe = new FakeDiscordPipe();
        using var service = await ConnectedServiceAsync(pipe);

        var song = new DiscordPresenceTrack("Espresso", "Sabrina Carpenter", null);
        await service.UpdateAsync(song, TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(3), isPlaying: true);
        Assert.Equal(1, (int)(await NextActivityAsync(pipe))["status_display_type"]!);

        await service.UpdateAsync(song with { StatusDisplay = DiscordStatusDisplay.Title }, TimeSpan.FromSeconds(11), TimeSpan.FromMinutes(3), isPlaying: true);
        var sent = await NextActivityAsync(pipe);
        Assert.Equal(2, (int)sent["status_display_type"]!);
        Assert.NotNull(sent["timestamps"]);
    }

    /// <summary>
    /// Owner 11-26: "make sure the Status on Discord option is actually working and is it
    /// supposed to update in real time". The whole path, Settings to the pipe: a song playing,
    /// its presence on Discord, then each option changed in Settings. Each change writes
    /// exactly one new activity with the new status_display_type (or album line) and the
    /// song's timestamps as they were.
    /// </summary>
    [AvaloniaFact]
    public async Task ChangingTheOptionsWhilePlaying_SendsOneActivityEach_WithTheTimestampsKept()
    {
        var (vm, player, pipe, service) = await PlayingThroughThePipeAsync();
        using var _ = service;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var first = await NextActivityAsync(pipe);
        Assert.Equal(1, (int)first["status_display_type"]!);
        Assert.Equal("Short n' Sweet", (string?)first["assets"]?["large_text"]);

        foreach (var (choice, wire) in new[] { ("Title", 2), ("AppName", 0), ("Artist", 1) })
        {
            player.Position = clock.Elapsed; // the song plays on meanwhile
            vm.SelectedDiscordStatusDisplayOption = vm.DiscordStatusDisplayOptions.Single(o => o.Value == choice);
            var sent = await NextActivityAsync(pipe);
            Assert.Equal(wire, (int)sent["status_display_type"]!);
            Assert.Equal(2, (int)sent["type"]!);
            Assert.Equal("Espresso", (string?)sent["details"]);
            Assert.Equal("Sabrina Carpenter", (string?)sent["state"]);
            AssertSameTimestamps(first, sent);
            await AssertNothingMoreAsync(pipe);
        }

        player.Position = clock.Elapsed;
        vm.DiscordShowAlbum = false;
        var noAlbum = await NextActivityAsync(pipe);
        Assert.Null((string?)noAlbum["assets"]?["large_text"]);
        Assert.Equal(1, (int)noAlbum["status_display_type"]!);
        AssertSameTimestamps(first, noAlbum);
        await AssertNothingMoreAsync(pipe);

        player.Position = clock.Elapsed;
        vm.DiscordShowAlbum = true;
        Assert.Equal("Short n' Sweet", (string?)(await NextActivityAsync(pipe))["assets"]?["large_text"]);
        await AssertNothingMoreAsync(pipe);
        GC.KeepAlive(player);
    }

    /// <summary>
    /// A stop clears the presence (MainWindowViewModel: Stopped → ClearAsync). Changing an
    /// option then must not bring the card back.
    /// </summary>
    [AvaloniaFact]
    public async Task ChangingTheOptions_WhileStopped_SendsNothing()
    {
        var (vm, player, pipe, service) = await PlayingThroughThePipeAsync();
        using var _ = service;
        await NextActivityAsync(pipe);
        player.StopPlaybackCommand.Execute(null);
        Assert.Equal(PlaybackState.Stopped, player.State);
        await service.ClearAsync(); // what the window does on stop
        for (var waited = 0; !pipe.Activities.Contains(null) && waited < 10_000; waited += 20) await Task.Delay(20);
        Assert.Contains(null, pipe.Activities);
        pipe.Activities.Clear();

        vm.SelectedDiscordStatusDisplayOption = vm.DiscordStatusDisplayOptions.Single(o => o.Value == "Title");
        vm.DiscordShowAlbum = false;
        await AssertNothingMoreAsync(pipe, includeClears: true);
    }

    /// <summary>
    /// "Show paused songs" is off by default (GitHub #294): a pause clears the card, and an
    /// option changed then must not bring it back (it once showed the song while nothing played).
    /// </summary>
    [AvaloniaFact]
    public async Task ChangingTheOptions_WhilePaused_WithShowPausedOff_SendsNothing()
    {
        var (vm, player, pipe, service) = await PlayingThroughThePipeAsync();
        using var _ = service;
        await NextActivityAsync(pipe);
        Assert.False(vm.DiscordShowWhenPaused);
        player.PlayPauseCommand.Execute(null);
        Assert.Equal(PlaybackState.Paused, player.State);
        await service.ClearAsync(); // what the window does on pause with the option off
        for (var waited = 0; !pipe.Activities.Contains(null) && waited < 10_000; waited += 20) await Task.Delay(20);
        Assert.Contains(null, pipe.Activities);
        pipe.Activities.Clear();

        vm.SelectedDiscordStatusDisplayOption = vm.DiscordStatusDisplayOptions.Single(o => o.Value == "Title");
        vm.DiscordShowAlbum = false;
        await AssertNothingMoreAsync(pipe, includeClears: true);
    }

    [AvaloniaFact]
    public async Task ShowPausedOn_PutsThePausedCardUp_AndOptionChangesKeepIt()
    {
        var (vm, player, pipe, service) = await PlayingThroughThePipeAsync();
        using var _ = service;
        await NextActivityAsync(pipe);
        player.PlayPauseCommand.Execute(null);
        Assert.Equal(PlaybackState.Paused, player.State);

        // Flipped on while paused: the card goes up now, marked paused, with a time bar that
        // stands still (GitHub #311: no timestamps drew Discord's own running counter).
        vm.DiscordShowWhenPaused = true;
        var paused = await NextActivityAsync(pipe);
        Assert.StartsWith("\u23F8 Sabrina Carpenter", (string?)paused["state"]);
        AssertStillBar(paused);
        Assert.Equal(2, (int)paused["type"]!); // Listening, the type that draws a bar

        vm.SelectedDiscordStatusDisplayOption = vm.DiscordStatusDisplayOptions.Single(o => o.Value == "Title");
        var sent = await NextActivityAsync(pipe);
        Assert.StartsWith("\u23F8 Sabrina Carpenter", (string?)sent["state"]);
        AssertStillBar(sent);

        // Flipped off while paused: the card comes down.
        pipe.Activities.Clear();
        vm.DiscordShowWhenPaused = false;
        for (var waited = 0; !pipe.Activities.Contains(null) && waited < 10_000; waited += 20) await Task.Delay(20);
        Assert.Contains(null, pipe.Activities);
    }

    [Theory]
    [InlineData(PlaybackState.Playing, false, true)]
    [InlineData(PlaybackState.Playing, true, true)]
    [InlineData(PlaybackState.Paused, false, false)]
    [InlineData(PlaybackState.Paused, true, true)]
    [InlineData(PlaybackState.Stopped, false, false)]
    [InlineData(PlaybackState.Stopped, true, false)]
    public void ACardIsUp_OnlyWhilePlaying_OrPausedWithTheOptionOn(PlaybackState state, bool showWhenPaused, bool expected)
    {
        Assert.Equal(expected, DiscordPresenceOptions.ShowsCard(state, showWhenPaused));
        Assert.False(new AppSettings().DiscordShowWhenPaused);
    }

    [Theory]
    [InlineData(83, "\u23F8 Artist \u00B7 1:23")]
    [InlineData(0, "\u23F8 Artist \u00B7 0:00")]
    [InlineData(3723, "\u23F8 Artist \u00B7 1:02:03")]
    public void PausedLine_CarriesTheMarkerAndThePosition(int seconds, string expected) =>
        Assert.Equal(expected, DiscordPresenceService.BuildPausedState(" Artist ", TimeSpan.FromSeconds(seconds)));

    /// <summary>
    /// "Animated Artwork on Discord" (owner 12-13): switched on while a song with an animated
    /// cover plays, the card is sent again with the moving cover's link, and with the still
    /// cover's again when switched off. Off by default.
    /// </summary>
    [AvaloniaFact]
    public async Task AnimatedArtworkSwitch_ResendsTheCard_WithTheMovingCover_AndBackAgain()
    {
        var (vm, player, pipe, service) = await PlayingThroughThePipeAsync();
        using var _ = service;
        var first = await NextActivityAsync(pipe);
        Assert.Equal("https://loon.example/a.jpg", (string?)first["assets"]!["large_image"]);
        Assert.False(vm.DiscordAnimatedArtwork);

        // The album's loop, with its GIF made already.
        var folder = Path.Combine(_root, "discord_covers");
        Directory.CreateDirectory(folder);
        var loop = Path.Combine(_root, "loop.mp4");
        File.WriteAllBytes(loop, new byte[] { 1, 2, 3 });
        File.WriteAllBytes(Path.Combine(folder, DiscordMotionCovers.KeyFor(loop) + ".gif"), "GIF89a"u8.ToArray());
        vm.SetDiscordArtwork(new DiscordArtworkPicker(() => vm.DiscordAnimatedArtwork, _ => loop,
            _ => "https://loon.example/a.jpg", gif => "https://loon.example/motion/v/" + Path.GetFileName(gif),
            new DiscordMotionCovers(folder, () => null)));

        vm.DiscordAnimatedArtwork = true;
        var moving = await NextActivityAsync(pipe);
        Assert.StartsWith("https://loon.example/motion/v/", (string?)moving["assets"]!["large_image"]);
        Assert.EndsWith(".gif", (string?)moving["assets"]!["large_image"]);
        Assert.Equal("Espresso", (string?)moving["details"]);
        Assert.NotNull(moving["timestamps"]);

        vm.DiscordAnimatedArtwork = false;
        var still = await NextActivityAsync(pipe);
        Assert.Equal("https://loon.example/a.jpg", (string?)still["assets"]!["large_image"]);
    }

    private async Task<(SettingsViewModel Vm, PlayerViewModel Player, FakeDiscordPipe Pipe, DiscordPresenceService Service)> PlayingThroughThePipeAsync()
    {
        var vm = NewVm();
        await vm.LoadAsync();
        var player = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(), new TestPersistenceService(), new FakeAnimatedCoverService());
        vm.SetPlayer(player);
        var pipe = new FakeDiscordPipe();
        var service = await ConnectedServiceAsync(pipe);
        vm.SetDiscordPresence(service);

        var song = new Track { Title = "Espresso", Artist = "Sabrina Carpenter", Album = "Short n' Sweet", FilePath = "a.flac", Duration = TimeSpan.FromMinutes(3) };
        player.ReplaceQueueAndPlay(new List<Track> { song }, 0);
        Assert.Equal(PlaybackState.Playing, player.State);
        // The window's publish for the song (MainWindowViewModel.UpdateDiscordPresenceAsync),
        // with a cover so the album line shows.
        await service.UpdateAsync(new DiscordPresenceTrack(song.Title, song.Artist, song.Album, "https://loon.example/a.jpg"),
            player.Position, song.Duration, isPlaying: true);
        return (vm, player, pipe, service);
    }

    // ── GitHub #311: the paused card's time ──

    /// <summary>
    /// What Discord draws for a Listening activity, as its web client (the desktop app's) does
    /// it (discord.com/assets/web.*.js, read 2026-12-16): with both start and end a time bar,
    /// left = clamp(now - start, 0, end - start), right = end - start; without both, a green
    /// counter (the "♫ 0:09" of #311) from start, or from when Discord got the activity.
    /// </summary>
    private static (long Left, long Right)? DiscordTimeBar(JObject activity, DateTimeOffset now)
    {
        if ((int)activity["type"]! != 2 || activity["timestamps"]?["start"] is null || activity["timestamps"]?["end"] is null)
            return null; // the running counter
        var start = (long)activity["timestamps"]!["start"]!;
        var end = (long)activity["timestamps"]!["end"]!;
        var total = (end - start) / 1000.0;
        var left = Math.Max(Math.Min((now.ToUnixTimeMilliseconds() - start) / 1000.0, total), 0);
        return ((long)Math.Floor(left), (long)Math.Floor(total));
    }

    private static void AssertStillBar(JObject activity)
    {
        var now = DateTimeOffset.UtcNow;
        var bar = DiscordTimeBar(activity, now);
        Assert.NotNull(bar);
        Assert.Equal(bar, DiscordTimeBar(activity, now.AddMinutes(10)));
        Assert.Equal(bar, DiscordTimeBar(activity, now.AddDays(2)));
    }

    /// <summary>
    /// GitHub #311: paused at 2:47 the card showed "⏸ Worm Shepherd · 2:47" and a green "♫ 0:09"
    /// that counted up: the paused activity went out without timestamps, and Discord then counts
    /// from when it got the activity. A bar can only stand still at one of its ends, so the paused
    /// card's bar ends at the paused position: it reads 2:47 and does not move, minutes or days on.
    /// </summary>
    [Theory]
    [InlineData(167, 178)]
    [InlineData(83, 0)]       // the length unknown: the bar needs only the position
    [InlineData(3723, 4000)]
    public async Task PausedCard_TimeBarStandsStill_AtThePausedPosition(int at, int length)
    {
        var pipe = new FakeDiscordPipe();
        using var service = await ConnectedServiceAsync(pipe);

        await service.UpdateAsync(new DiscordPresenceTrack("Worm Shepherd", "Worm Shepherd", null), TimeSpan.FromSeconds(at + 0.6),
            length > 0 ? TimeSpan.FromSeconds(length) : null, isPlaying: false);
        var sent = await NextActivityAsync(pipe);

        Assert.Equal(2, (int)sent["type"]!);
        var now = DateTimeOffset.UtcNow;
        Assert.Equal(((long)at, (long)at), DiscordTimeBar(sent, now));
        Assert.Equal(((long)at, (long)at), DiscordTimeBar(sent, now.AddMinutes(10)));
        Assert.Equal(((long)at, (long)at), DiscordTimeBar(sent, now.AddDays(2)));
        // Viewers whose clock runs up to a minute behind see it standing still too.
        Assert.Equal(((long)at, (long)at), DiscordTimeBar(sent, now.AddSeconds(-55)));
    }

    /// <summary>Paused at the very start (a restored song, or Previous then pause): the bar stands
    /// at 0:00 of the song's length. Without a length there is no bar to draw, and the card goes
    /// out as before.</summary>
    [Fact]
    public async Task PausedAtTheStart_TheBarStandsAtZero_OfTheSongsLength()
    {
        var pipe = new FakeDiscordPipe();
        using var service = await ConnectedServiceAsync(pipe);
        var song = new DiscordPresenceTrack("Worm Shepherd", "Worm Shepherd", null);

        await service.UpdateAsync(song, TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(178), isPlaying: false);
        var sent = await NextActivityAsync(pipe);
        var now = DateTimeOffset.UtcNow;
        Assert.Equal((0L, 178L), DiscordTimeBar(sent, now));
        Assert.Equal((0L, 178L), DiscordTimeBar(sent, now.AddDays(2)));
        Assert.Equal((0L, 178L), DiscordTimeBar(sent, now.AddDays(-2)));

        await service.UpdateAsync(song with { Album = "x" }, TimeSpan.Zero, null, isPlaying: false);
        Assert.Null((await NextActivityAsync(pipe))["timestamps"]);
    }

    /// <summary>Playing is unchanged: the bar runs from the position to the song's end.</summary>
    [Fact]
    public async Task Playing_TheBarStillRuns()
    {
        var pipe = new FakeDiscordPipe();
        using var service = await ConnectedServiceAsync(pipe);

        await service.UpdateAsync(new DiscordPresenceTrack("Worm Shepherd", "Worm Shepherd", null), TimeSpan.FromSeconds(162), TimeSpan.FromSeconds(178), isPlaying: true);
        var sent = await NextActivityAsync(pipe);
        var now = DateTimeOffset.UtcNow;
        var bar = DiscordTimeBar(sent, now)!.Value;
        Assert.InRange(bar.Left, 161, 163);
        Assert.Equal(178, bar.Right);
        Assert.InRange(DiscordTimeBar(sent, now.AddSeconds(10))!.Value.Left, 171, 173);
    }

    private static void AssertSameTimestamps(JObject first, JObject sent)
    {
        // Rebuilt from the player's position, so equal to within the time between the two sends.
        Assert.InRange(Math.Abs((long)sent["timestamps"]!["start"]! - (long)first["timestamps"]!["start"]!), 0, 1000);
        Assert.InRange(Math.Abs((long)sent["timestamps"]!["end"]! - (long)first["timestamps"]!["end"]!), 0, 1000);
    }

    private static async Task AssertNothingMoreAsync(FakeDiscordPipe pipe, bool includeClears = false)
    {
        // DiscordRPC writes from its own worker loop, a few hundred ms after the call.
        await Task.Delay(1500);
        var left = pipe.Activities.ToArray();
        Assert.Empty(includeClears ? left : left.Where(a => a != null));
    }

    /// <summary>
    /// Discord answers a 1-character details/state with error 4000 and drops the whole
    /// activity (checked against the desktop client 2026-10-18). DiscordRPC trims fields, so
    /// a tag with a stray space ("A ") must still reach the pipe as 2+ characters.
    /// </summary>
    [Fact]
    public async Task OneLetterTagWithAStraySpace_StillGoesOutAsTwoCharacters()
    {
        var pipe = new FakeDiscordPipe();
        using var service = await ConnectedServiceAsync(pipe);

        await service.UpdateAsync(new DiscordPresenceTrack("A ", " B", null), TimeSpan.Zero, TimeSpan.FromMinutes(3), isPlaying: false);
        var sent = await NextActivityAsync(pipe);
        Assert.True(((string?)sent["details"])!.Length >= 2, (string?)sent["details"]);
        Assert.True(((string?)sent["state"])!.Length >= 2, (string?)sent["state"]);
        Assert.StartsWith("A", (string?)sent["details"]);
        Assert.StartsWith("\u23F8 B", (string?)sent["state"]);
    }
}
