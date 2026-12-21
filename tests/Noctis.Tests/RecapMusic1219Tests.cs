using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using SkiaSharp;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-19 recap story, phase 2: the music under the slides (<see cref="RecapMusic"/>) on fake clip
/// players and a fake clock. Which clip plays at which level at which story moment, the fades, the
/// same-song carry-over, pause / mute / speed / jump / replay, the main player paused and resumed,
/// failures kept quiet, every player released. No real audio device is opened.
/// </summary>
[Collection("Localization")]
public class RecapMusic1219Tests
{
    // ── Fakes ──

    private sealed class Clock
    {
        public double Now;
        public Func<double> Read => () => Now;
    }

    private sealed class FakeVoice : IRecapVoice
    {
        public FakeVoice(string path, TimeSpan start) { Path = path; Start = start; }
        public string Path { get; }
        public TimeSpan Start { get; }
        public float Gain { get; private set; } = -1;
        public bool Paused { get; private set; }
        public bool Disposed { get; private set; }
        public bool Failed { get; set; }
        public void SetGain(float gain) => Gain = gain;
        public void SetPaused(bool paused) => Paused = paused;
        public void Dispose() => Disposed = true;
        public bool WaitReleased(TimeSpan timeout) => Disposed;
    }

    private sealed class Voices : IRecapVoiceFactory
    {
        public List<FakeVoice> Made { get; } = new();
        public HashSet<string> Unreadable { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool NoOutput { get; set; }
        public IRecapVoice? Start(string path, TimeSpan start)
        {
            if (NoOutput) return null;
            var v = new FakeVoice(path, start) { Failed = Unreadable.Contains(path) };
            Made.Add(v);
            return v;
        }
        public int Open => Made.Count(v => !v.Disposed);
        public FakeVoice Last => Made[^1];
    }

    private sealed class Main : IRecapMainPlayer
    {
        public bool IsPlaying { get; set; } = true;
        public bool IsPaused { get; set; }
        public object? Current { get; set; } = "song";
        public float Level { get; set; } = 1f;
        public bool ExclusiveHoldsDevice { get; set; }
        public bool IsExiting { get; set; }
        public int Pauses, Resumes;
        public void Pause() { Pauses++; IsPlaying = false; IsPaused = true; }
        public void Resume() { Resumes++; IsPlaying = true; IsPaused = false; }
    }

    private static RecapClip Clip(string name, int offsetSeconds = 60, bool fadeOut = false) =>
        new(GuidOf(name), name, "Artist", Path.Combine(MusicRoot, name + ".flac"), TimeSpan.FromSeconds(offsetSeconds), fadeOut);

    // A folder path in the running system's own form (a Windows path is one file name elsewhere).
    private static readonly string MusicRoot = OperatingSystem.IsWindows() ? @"C:\music" : "/music";

    private static Guid GuidOf(string name)
    {
        var bytes = new byte[16];
        var s = System.Text.Encoding.UTF8.GetBytes(name);
        Array.Copy(s, bytes, Math.Min(16, s.Length));
        return new Guid(bytes);
    }

    private static readonly TimeSpan Slide = TimeSpan.FromSeconds(7);

    private static (RecapMusic Music, Voices Voices, Main Main, Clock Clock) Make(bool muted = false, bool mainPlaying = true)
    {
        var clock = new Clock();
        var voices = new Voices();
        var main = new Main { IsPlaying = mainPlaying, IsPaused = !mainPlaying };
        return (new RecapMusic(voices, main, clock.Read, muted), voices, main, clock);
    }

    private static void Run(RecapMusic music, Clock clock, double ms)
    {
        // The app pumps every 25 ms.
        for (var t = 0.0; t < ms; t += 25)
        {
            clock.Now += Math.Min(25, ms - t);
            music.Pump();
        }
    }

    // ── The first clip, the main player, the close ──

    [Fact]
    public void FirstClip_PausesMain_FadesInFromItsOffset_CloseReleasesAndResumesMain()
    {
        var (music, voices, main, clock) = Make();
        main.Level = 0.5f;

        music.Cue(Clip("A", 50), Slide);
        Assert.Equal(1, main.Pauses);
        var a = voices.Last;
        Assert.Equal(Path.Combine(MusicRoot, "A.flac"), a.Path);
        Assert.Equal(TimeSpan.FromSeconds(50), a.Start);
        Assert.Equal(0f, a.Gain);

        Run(music, clock, 300);
        Assert.InRange(a.Gain, 0.24f, 0.26f); // half way through the 600 ms fade, at the main volume
        Run(music, clock, 400);
        Assert.Equal(0.5f, a.Gain);            // the main player's level, not louder
        Assert.Equal(RecapMusicState.Playing, music.State);

        music.Dispose();
        Assert.True(a.Disposed);
        Assert.Equal(0, voices.Open);
        Assert.Equal(1, main.Resumes);
        Assert.True(main.IsPlaying);
    }

    [Fact]
    public void MainPausedByTheUser_StaysPaused_AfterTheStory()
    {
        var (music, _, main, clock) = Make(mainPlaying: false);
        music.Cue(Clip("A"), Slide);
        Run(music, clock, 1000);
        music.Dispose();
        Assert.Equal(0, main.Pauses);
        Assert.Equal(0, main.Resumes);
        Assert.False(main.IsPlaying);
    }

    [Fact]
    public void MainOnAnotherSong_AtClose_IsNotResumed()
    {
        var (music, _, main, _) = Make();
        music.Cue(Clip("A"), Slide);
        main.Current = "another song";
        music.Dispose();
        Assert.Equal(0, main.Resumes);
    }

    [Fact]
    public void UserPlaysTheMainPlayerDuringTheStory_StoryStepsAside_AndDoesNotResumeAgain()
    {
        var (music, voices, main, clock) = Make();
        music.Cue(Clip("A"), Slide);
        Run(music, clock, 1000);
        main.Resume(); // a media key
        Run(music, clock, 200);
        Assert.Equal(0, voices.Open);
        Assert.Equal(RecapMusicState.Silent, music.State);
        music.Cue(Clip("B"), Slide);
        Assert.Equal(0, voices.Open);
        music.Dispose();
        Assert.Equal(1, main.Resumes); // only the user's own
    }

    [Fact]
    public void AppExit_StopsTheMusicAtOnce_AndNothingResumes()
    {
        var (music, voices, main, clock) = Make();
        music.Cue(Clip("A"), Slide);
        Run(music, clock, 1000);
        main.IsExiting = true;
        music.OnAppExiting();
        Assert.Equal(0, voices.Open);
        music.Cue(Clip("B"), Slide);
        Assert.Single(voices.Made);
        music.Dispose();
        Assert.Equal(0, main.Resumes);
    }

    // ── Same song, cross-fades, the end ──

    [Fact]
    public void SameSongOnTheNextSlide_CarriesOn_WithoutANewPlayer()
    {
        var (music, voices, _, clock) = Make();
        music.Cue(Clip("A"), Slide);
        Run(music, clock, 7000);
        music.Cue(Clip("A"), Slide);
        Run(music, clock, 7000);
        music.Cue(Clip("A") with { FadeOut = false }, Slide);
        Assert.Single(voices.Made);
        Assert.Equal(1f, voices.Last.Gain);
        Assert.False(voices.Last.Disposed);
    }

    [Fact]
    public void AnotherSong_CrossFades_600msOut_600msIn()
    {
        var (music, voices, _, clock) = Make();
        music.Cue(Clip("A"), Slide);
        Run(music, clock, 7000);
        var a = voices.Last;
        music.Cue(Clip("B", 30), Slide);
        var b = voices.Last;
        Assert.NotSame(a, b);
        Assert.Equal(TimeSpan.FromSeconds(30), b.Start);
        Assert.Equal(2, voices.Open);
        Run(music, clock, 300);
        Assert.InRange(a.Gain, 0.45f, 0.55f);
        Assert.InRange(b.Gain, 0.45f, 0.55f);
        Run(music, clock, 325);
        Assert.True(a.Disposed);   // let go once faded out
        Assert.Equal(1f, b.Gain);
        Assert.Equal(1, voices.Open);
    }

    [Fact]
    public void EndCard_FadesTheMusicOut_AndIsSilent()
    {
        var (music, voices, _, clock) = Make();
        music.Cue(Clip("A"), Slide);
        Run(music, clock, 7000);
        music.Cue(null, Slide);
        Run(music, clock, 300);
        Assert.InRange(voices.Last.Gain, 0.45f, 0.55f);
        Run(music, clock, 325);
        Assert.Equal(0, voices.Open);
        Assert.Single(voices.Made);
    }

    [Fact]
    public void FadeOutClip_FadesOverTheLastSecondsOfItsSlide_FollowingTheSpeed()
    {
        foreach (var speed in new[] { 1.0, 1.5 })
        {
            var (music, voices, _, clock) = Make();
            music.SetSpeed(speed);
            music.Cue(Clip("A"), Slide);
            Run(music, clock, 2000);
            music.Cue(Clip("A", fadeOut: true), Slide); // same song: carries on, fading
            var real = 7000 / speed;
            Run(music, clock, real - RecapMusic.TailFadeMs - 25);
            Assert.Equal(1f, voices.Last.Gain);
            Run(music, clock, RecapMusic.TailFadeMs / 2 + 25);
            Assert.InRange(voices.Last.Gain, 0.45f, 0.55f);
            Run(music, clock, RecapMusic.TailFadeMs / 2);
            Assert.Equal(0f, voices.Last.Gain);
            Assert.Single(voices.Made);
        }
    }

    // ── Steps, jumps, replay ──

    [Fact]
    public void RapidSkipping_NeverOpensMoreThanTwoPlayers_AndAllAreReleased()
    {
        var (music, voices, _, clock) = Make();
        foreach (var name in new[] { "A", "B", "C", "D", "E", "F" })
        {
            music.Cue(Clip(name), Slide);
            Run(music, clock, 50);
            Assert.True(voices.Open <= RecapMusic.MaxVoices);
        }
        Assert.Equal(6, voices.Made.Count);
        Assert.Equal("F", Path.GetFileNameWithoutExtension(voices.Made.Last(v => !v.Disposed).Path));
        music.Dispose();
        Assert.All(voices.Made, v => Assert.True(v.Disposed)); // created == released
    }

    [Fact]
    public void GoingBackToAnotherSong_StartsItAgainAtItsOffset_Replay_RestartsTheFirst()
    {
        var (music, voices, _, clock) = Make();
        music.Cue(Clip("A", 40), Slide);
        Run(music, clock, 7000);
        music.Cue(Clip("B", 20), Slide);
        Run(music, clock, 2000);
        music.Cue(Clip("A", 40), Slide); // back
        Assert.Equal(TimeSpan.FromSeconds(40), voices.Last.Start);

        music.Stop(); // Replay
        music.Cue(Clip("A", 40), Slide);
        Assert.Equal(4, voices.Made.Count);
        Assert.Equal(TimeSpan.FromSeconds(40), voices.Last.Start);
        Run(music, clock, 700);
        Assert.Equal(1, voices.Open);
    }

    // ── Pause, hold, mute ──

    [Fact]
    public void Pause_HoldsThePlayerAndTheFades_ResumeGoesOn()
    {
        var (music, voices, _, clock) = Make();
        music.Cue(Clip("A"), Slide);
        Run(music, clock, 300);
        var a = voices.Last;
        var g = a.Gain;
        music.SetPaused(true);
        Assert.True(a.Paused);
        Run(music, clock, 5000);
        Assert.Equal(g, a.Gain); // the fade-in waits
        music.SetPaused(false);
        Assert.False(a.Paused);
        Run(music, clock, 325);
        Assert.Equal(1f, a.Gain);
    }

    [Fact]
    public void StepWhilePaused_LetsTheOldSongGoAtOnce_TheNewOneWaitsPaused()
    {
        var (music, voices, _, clock) = Make();
        music.Cue(Clip("A"), Slide);
        Run(music, clock, 1000);
        music.SetPaused(true);
        music.Cue(Clip("B"), Slide);
        Assert.True(voices.Made[0].Disposed);
        Assert.True(voices.Last.Paused);
        Assert.Equal(1, voices.Open);
    }

    [Fact]
    public void StartedMuted_OpensNothing_UnmuteFadesTheSongInWhereItWouldBe()
    {
        var (music, voices, main, clock) = Make(muted: true);
        music.Cue(Clip("A", 60), Slide);
        Assert.Equal(1, main.Pauses);   // the story still takes the main player's place
        Assert.Empty(voices.Made);
        Run(music, clock, 3000);
        music.SetMuted(false);
        var a = voices.Last;
        Assert.Equal(TimeSpan.FromSeconds(63), a.Start);
        Assert.Equal(0f, a.Gain);
        Run(music, clock, 600);
        Assert.Equal(1f, a.Gain);
    }

    [Fact]
    public void Mute_FadesOutQuickly_AndReleasesThePlayer_PausedMuteReleasesAtOnce()
    {
        var (music, voices, _, clock) = Make();
        music.Cue(Clip("A"), Slide);
        Run(music, clock, 1000);
        music.SetMuted(true);
        Run(music, clock, RecapMusic.MuteFadeMs + 25);
        Assert.Equal(0, voices.Open);
        Assert.Equal(RecapMusicState.Playing, music.State); // the chip says muted, not "nothing"

        music.SetMuted(false);
        Run(music, clock, 100);
        music.SetPaused(true);
        music.SetMuted(true);
        Assert.Equal(0, voices.Open);
    }

    // ── Failure is quiet ──

    [Fact]
    public void UnreadableFile_SilencesItsSlide_TheNextSongPlays()
    {
        var (music, voices, _, clock) = Make();
        voices.Unreadable.Add(Path.Combine(MusicRoot, "A.flac"));
        music.Cue(Clip("A"), Slide);
        Run(music, clock, 50);
        Assert.Equal(0, voices.Open);
        Assert.Equal(RecapMusicState.Silent, music.State);
        music.Cue(Clip("A"), Slide); // the same song on the next slide stays silent
        Assert.Single(voices.Made);
        music.Cue(Clip("B"), Slide);
        Run(music, clock, 700);
        Assert.Equal(RecapMusicState.Playing, music.State);
        Assert.Equal(1f, voices.Last.Gain);
    }

    [Fact]
    public void NoFilePath_OrNoOutput_IsSilent_WithoutThrowing()
    {
        var (music, voices, _, clock) = Make();
        music.Cue(Clip("A") with { FilePath = null }, Slide);
        Assert.Equal(RecapMusicState.Silent, music.State);
        voices.NoOutput = true;
        music.Cue(Clip("B"), Slide);
        Run(music, clock, 100);
        Assert.Equal(RecapMusicState.Silent, music.State);
        Assert.Empty(voices.Made);
        var lines = new List<string>();
        var quiet = new RecapMusic(null, null, clock.Read, log: lines.Add);
        quiet.Cue(Clip("A"), Slide);
        quiet.Pump();
        quiet.Dispose();
        Assert.Single(lines); // one log line per story
    }

    [Fact]
    public void ExclusiveMode_KeepsTheStorySilent_WithItsOwnState()
    {
        var (music, voices, main, clock) = Make();
        main.ExclusiveHoldsDevice = true;
        music.Cue(Clip("A"), Slide);
        Run(music, clock, 700);
        Assert.Empty(voices.Made);
        Assert.Equal(RecapMusicState.Exclusive, music.State);
        music.Dispose();
        Assert.Equal(1, main.Resumes);
    }

    [Fact]
    public void TagEditOnAPlayingClip_ReleasesItsFile_AndTheSlideGoesSilent()
    {
        var (music, voices, _, clock) = Make();
        music.Cue(Clip("A"), Slide);
        Run(music, clock, 700);
        var gone = music.Release(Path.Combine(MusicRoot, "A.flac"));
        Assert.Single(gone);
        Assert.True(gone[0].WaitReleased(TimeSpan.Zero));
        Assert.Equal(RecapMusicState.Silent, music.State);
        Assert.Empty(music.Release(Path.Combine(MusicRoot, "Other.flac")));
    }

    // ── With the real player view model: nothing of the main player changes but pause / resume ──

    private sealed class CountingHistory : IPlayHistoryService
    {
        public CountingHistory(IReadOnlyList<PlayHistoryEvent>? events = null) => Events = events ?? new List<PlayHistoryEvent>();
        public int Plays, Skips;
        public IReadOnlyList<PlayHistoryEvent> Events { get; }
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) => Plays++;
        public void RecordSkip(Track track) => Skips++;
        public Task FlushAsync() => Task.CompletedTask;
    }

    private static Track Song(string title) => new()
    {
        Id = Guid.NewGuid(), Title = title, Artist = "A", FilePath = TestPaths.Primary("m", $"{title}.mp3"),
        SourceType = SourceType.Local, Duration = TimeSpan.FromMinutes(3),
    };

    [AvaloniaFact]
    public void Story_NeverTouchesTheQueueThePositionOrThePlayLog_PausesAndResumesTheMainPlayer()
    {
        var audio = new FakeAudioPlayer();
        var library = new FakeLibraryService();
        var history = new CountingHistory();
        var player = new PlayerViewModel(audio, library, new TestPersistenceService(), new FakeAnimatedCoverService());
        audio.Volume = 64;
        player.SetPlayHistory(history);
        var a = Song("First"); var b = Song("Second"); var c = Song("Third");
        library.TrackList.AddRange(new[] { a, b, c });
        player.ReplaceQueueAndPlay(new[] { a, b, c }, 0);
        player.Position = TimeSpan.FromSeconds(95);
        var played = audio.PlayedPaths.Count;
        var plays = history.Plays; // the main player's own start (Count a play after: at start)
        var skips = history.Skips;
        var upNext = player.UpNext.ToList();
        var shuffle = player.IsShuffleEnabled;
        var repeat = player.RepeatMode;
        Assert.Equal(PlaybackState.Playing, player.State);

        var clock = new Clock();
        var voices = new Voices();
        var main = new RecapMainPlayer(player, audio);
        Assert.Equal(VlcAudioPlayer.LevelForVolume(64), main.Level);
        var music = new RecapMusic(voices, main, clock.Read);
        music.Cue(Clip("A"), Slide);
        Assert.Equal(PlaybackState.Paused, player.State);
        Assert.Equal(PlaybackState.Paused, audio.State);
        Run(music, clock, 700);
        Assert.Equal(main.Level, voices.Last.Gain);
        music.Cue(Clip("B"), Slide);
        music.SetMuted(true);
        music.SetMuted(false);
        music.SetPaused(true);
        music.SetPaused(false);
        music.Stop();
        music.Cue(Clip("A"), Slide);
        Run(music, clock, 2000);
        music.Cue(null, Slide);
        music.Dispose();

        Assert.Equal(PlaybackState.Playing, player.State); // resumed where it was
        Assert.Same(a, player.CurrentTrack);
        Assert.Equal(TimeSpan.FromSeconds(95), player.Position);
        Assert.Equal(upNext, player.UpNext.ToList());
        Assert.Equal(shuffle, player.IsShuffleEnabled);
        Assert.Equal(repeat, player.RepeatMode);
        Assert.Equal(played, audio.PlayedPaths.Count);     // no clip went through the main player
        Assert.Empty(audio.Seeks);
        Assert.Equal(plays, history.Plays);                 // never logged, so never scrobbled
        Assert.Equal(skips, history.Skips);
        Assert.All(voices.Made, v => Assert.True(v.Disposed));
    }

    [AvaloniaFact]
    public void AppExit_MarksThePlayer_AndTheStoryDoesNotResumeIt()
    {
        var audio = new FakeAudioPlayer();
        var library = new FakeLibraryService();
        var player = new PlayerViewModel(audio, library, new TestPersistenceService(), new FakeAnimatedCoverService());
        var a = Song("First");
        library.TrackList.Add(a);
        player.ReplaceQueueAndPlay(new[] { a }, 0);
        var main = new RecapMainPlayer(player, audio);
        var music = new RecapMusic(new Voices(), main, new Clock().Read);
        var exiting = 0;
        main.Exiting += (_, _) => { exiting++; music.OnAppExiting(); };
        music.Cue(Clip("A"), Slide);
        Assert.Equal(PlaybackState.Paused, player.State);

        player.PauseForShutdown();
        Assert.True(player.IsExiting);
        Assert.Equal(1, exiting);
        music.Dispose();
        Assert.Equal(PlaybackState.Paused, player.State);
    }

    /// <summary>Five songs over twelve weeks of 2026: Song 0 heard first (the opening's song),
    /// Song 1 played most (the top songs' song).</summary>
    private static (List<PlayHistoryEvent> Events, FakeLibraryService Library) StoryData()
    {
        var tracks = Enumerable.Range(0, 5).Select(i => Song("Song " + i)).ToList();
        var events = new List<PlayHistoryEvent>();
        var day = new DateTime(2026, 3, 1, 20, 0, 0, DateTimeKind.Local);
        var order = new[] { 0, 1, 2, 3, 4, 1, 1 };
        for (var d = 0; d < 12; d++)
            for (var k = 0; k < order.Length; k++)
                events.Add(new PlayHistoryEvent
                {
                    Id = Guid.NewGuid(), TrackId = tracks[order[k]].Id, Title = tracks[order[k]].Title, Artist = tracks[order[k]].Artist,
                    PlayedAtUtc = day.AddDays(d * 7).AddMinutes(4 * k).ToUniversalTime(),
                });
        var library = new FakeLibraryService();
        library.TrackList.AddRange(tracks);
        return (events, library);
    }

    // ── The story's view model: mute remembered, the music follows the story ──
    // (12-20d: the painted song chip and its words are gone with the painted controls.)

    [AvaloniaFact]
    public async Task ViewModel_MuteIsRemembered_AndTheMusicFollowsTheStory()
    {
        var (events, library) = StoryData();
        var dir = Path.Combine(Path.GetTempPath(), $"recap_music_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var wasMuted = RecapViewModel.SessionMuted;
        RecapViewModel.SessionMuted = false;
        var clock = new Clock();
        var voices = new Voices();
        var main = new Main();
        var music = new RecapMusic(voices, main, clock.Read);
        var vm = new RecapViewModel(new CountingHistory(events), library, new WrapArchiveService(Path.Combine(dir, "wrap_archive.json")),
            new WrapPeriod(WrapPeriodKind.Year, new DateTime(2026, 1, 1)), _ => null, music, new DateTime(2026, 12, 19), SKColors.Red);
        try
        {
            await vm.Loading;
            Assert.True(vm.Story!.IsEnough);
            var first = vm.Story.Slides[0].Clip!;
            Assert.Equal(1, main.Pauses);
            Assert.Equal(first.FilePath, voices.Last.Path);
            Assert.Equal(first.StartOffset, voices.Last.Start);

            vm.ToggleMuteCommand.Execute(null);
            Assert.True(RecapViewModel.SessionMuted);
            vm.ToggleMuteCommand.Execute(null);

            voices.Last.Failed = true;
            Run(music, clock, 50);
            Assert.Equal(RecapMusicState.Silent, music.State);

            main.ExclusiveHoldsDevice = true;
            vm.JumpToCommand.Execute(vm.SlideRows.First(r => !r.IsSkipped && vm.Story.Slides[r.Index].Clip is { } c && !c.SameSong(first)));
            Assert.Equal(RecapMusicState.Exclusive, music.State);
            main.ExclusiveHoldsDevice = false;

            vm.SetFastSpeedCommand.Execute(null);
            vm.ReplayCommand.Execute(null);
            Assert.Equal(first.StartOffset, voices.Last.Start);
            vm.JumpToCommand.Execute(vm.SlideRows.First(r => r.Kind == RecapSlideKind.End));
            Run(music, clock, 700);
            Assert.Equal(0, voices.Open); // the end card is silent
        }
        finally
        {
            vm.Dispose();
            RecapViewModel.SessionMuted = wasMuted;
            try { Directory.Delete(dir, true); } catch { }
        }
        Assert.All(voices.Made, v => Assert.True(v.Disposed));
        Assert.Equal(1, main.Resumes);
    }

    // ── Stepping while paused (lead, live 12-19): the target shows built, no change, still paused ──

    [Fact]
    public void Playback_StepWhilePaused_ShowsTheTargetBuilt_StaysPaused_PlaysOnFromThere()
    {
        var ms = new[] { 4000.0, 7000, 7000, 6000 }; // the last one: the end card
        var p = new RecapPlayback(ms.Select(TimeSpan.FromMilliseconds).ToList());
        var changes = new List<int>();
        p.SlideChanged += changes.Add;
        p.Advance(1000);
        p.SetPaused(true);

        p.Jump(2); // forward
        Assert.Equal(new RecapFrame(2, RecapPlayback.SettledMs, -1, p.FromT, 1), p.Frame);
        Assert.True(p.Paused);
        p.Advance(5000);
        Assert.Equal(RecapPlayback.SettledMs, p.T);

        p.Previous(); // back
        Assert.Equal(1, p.Frame.Slide);
        Assert.Equal(-1, p.Frame.From);
        Assert.Equal(RecapPlayback.SettledMs, p.T);

        p.Jump(3); // the end card
        Assert.Equal(3, p.Index);
        Assert.Equal(-1, p.From);
        Assert.Equal(p.Settled(3), p.T);
        Assert.False(p.Finished);

        p.Next(); // nothing after the end card
        Assert.Equal(3, p.Index);

        p.Jump(0); // the first slide, shorter than the settle point: its end
        Assert.Equal(0, p.Index);
        Assert.Equal(-1, p.From);
        Assert.Equal(Math.Min(4000, RecapPlayback.SettledMs), p.T);
        Assert.Equal(new[] { 2, 1, 3, 0 }, changes);

        // Play: the rest of the slide's time, then the next one with today's change.
        p.SetPaused(false);
        p.Advance(4000 - RecapPlayback.SettledMs - 1);
        Assert.Equal(0, p.Index);
        p.Advance(2);
        Assert.Equal(1, p.Index);
        Assert.Equal(0, p.From);
        Assert.Equal(1, p.T, 6);

        // A step while playing keeps the change animation from the start.
        p.Next();
        Assert.Equal(2, p.Index);
        Assert.Equal(1, p.From);
        Assert.Equal(0, p.T);

        // Held (the pointer down) counts as paused too.
        p.SetHeld(true);
        p.Previous();
        Assert.Equal(-1, p.From);
        Assert.Equal(RecapPlayback.SettledMs, p.T);
        p.SetHeld(false);

        // Replay always plays from the very start.
        p.SetPaused(true);
        p.Replay();
        Assert.False(p.Paused);
        Assert.Equal(0, p.T);
    }

    private static void EnsureAppResources()
    {
        var app = Avalonia.Application.Current!;
        if (app.Resources.TryGetResource("HeartFillIcon", null, out _)) return;
        app.Resources["InterSemiBold"] = Avalonia.Media.FontFamily.Default;
        app.Resources.MergedDictionaries.Add(new Avalonia.Markup.Xaml.Styling.ResourceInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
        app.Styles.Add(new Avalonia.Markup.Xaml.Styling.StyleInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Styles.axaml") });
    }

    private static bool PumpUntil(Func<bool> condition, int budgetMs = 5000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < budgetMs)
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            if (condition()) return true;
            Thread.Sleep(5);
        }
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        return condition();
    }

    /// <summary>In the pop-up: paused, a key or a row click redraws the story once at the target's
    /// built pose (no frame loop runs while paused), the music cues the target's song paused.</summary>
    [AvaloniaFact]
    public void Dialog_StepWhilePaused_RedrawsOnceAtTheBuiltTarget_MusicCuedPaused()
    {
        EnsureAppResources();
        var (events, library) = StoryData();
        var dir = Path.Combine(Path.GetTempPath(), $"recap_music_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var clock = new Clock();
        var voices = new Voices();
        var main = new Main();
        var music = new RecapMusic(voices, main, clock.Read);
        var vm = new RecapViewModel(new CountingHistory(events), library, new WrapArchiveService(Path.Combine(dir, "wrap_archive.json")),
            new WrapPeriod(WrapPeriodKind.Year, new DateTime(2026, 1, 1)), _ => null, music, new DateTime(2026, 12, 19), SKColors.Red);
        var win = new Views.RecapDialog(vm) { RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark, Width = 1400, Height = 1000 };
        try
        {
            win.Show();
            Assert.True(PumpUntil(() => vm.HasStory && !vm.IsLoading));
            var view = win.FindControl<Controls.RecapView>("StoryView")!;
            Assert.True(PumpUntil(() => view.Renders > 0));

            win.KeyPressQwerty(Avalonia.Input.PhysicalKey.Space, Avalonia.Input.RawInputModifiers.None);
            Assert.True(vm.IsPaused);
            Assert.True(PumpUntil(() => !vm.IsAnimating));
            var frames = view.FramesRequested;
            var renders = view.Renders;

            win.KeyPressQwerty(Avalonia.Input.PhysicalKey.ArrowRight, Avalonia.Input.RawInputModifiers.None);
            Assert.Equal(1, vm.CurrentIndex);
            Assert.True(PumpUntil(() => view.Renders > renders));
            Assert.Equal(new RecapFrame(1, vm.Playback!.Settled(1), -1, vm.Playback.FromT, 1), vm.Playback.Frame);
            Assert.True(vm.IsPaused);
            Assert.Equal(frames, view.FramesRequested); // no frame loop: one picture

            var end = vm.SlideRows.First(r => r.Kind == RecapSlideKind.End);
            renders = view.Renders;
            vm.JumpToCommand.Execute(end);
            Assert.True(PumpUntil(() => view.Renders > renders));
            Assert.Equal(end.Index, vm.Playback.Frame.Slide);
            Assert.Equal(-1, vm.Playback.Frame.From);
            Assert.True(vm.IsOnEndCard);

            var songs = vm.SlideRows.First(r => r.Kind == RecapSlideKind.Songs && !r.IsSkipped);
            vm.JumpToCommand.Execute(songs);
            var clip = vm.Story!.Slides[songs.Index].Clip!;
            Assert.Equal(clip.FilePath, voices.Last.Path);
            Assert.True(voices.Last.Paused);   // the music follows: cued, paused
            Assert.Equal(1, voices.Open);

            win.KeyPressQwerty(Avalonia.Input.PhysicalKey.Space, Avalonia.Input.RawInputModifiers.None);
            Assert.False(vm.IsPaused);
            Assert.False(voices.Last.Paused);
            Assert.True(PumpUntil(() => view.FramesRequested > frames));
        }
        finally
        {
            win.Close();
            vm.Dispose();
            try { Directory.Delete(dir, true); } catch { }
        }
        Assert.All(voices.Made, v => Assert.True(v.Disposed));
    }
}
