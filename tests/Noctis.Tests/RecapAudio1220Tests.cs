using Noctis.Models;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-20b Wrapped music: which song each slide plays (a song starts on its own slide, never
/// before; a slide that names none keeps the song before it; a song that cannot play gives way to
/// the next of its subject), the fade-in counted from the first samples (not from the cue), the next
/// slide's song opened ahead, and Save video's sound on the live story's own timeline.
/// </summary>
public class RecapAudio1220Tests
{
    // ── Fakes for the music ──

    private sealed class Clock
    {
        public double Now;
        public Func<double> Read => () => Now;
    }

    private sealed class FakeVoice : IRecapVoice
    {
        public FakeVoice(string path, TimeSpan start, bool sounding) { Path = path; Start = start; Sounding = sounding; }
        public string Path { get; }
        public TimeSpan Start { get; }
        public float Gain { get; private set; } = -1;
        public bool Paused { get; private set; }
        public bool Disposed { get; private set; }
        public bool Failed { get; set; }
        public bool Sounding { get; set; }
        public float MaxGain { get; private set; }
        public void SetGain(float gain) { Gain = gain; MaxGain = Math.Max(MaxGain, gain); }
        public void SetPaused(bool paused) => Paused = paused;
        public void Dispose() => Disposed = true;
        public bool WaitReleased(TimeSpan timeout) => Disposed;
    }

    private sealed class Voices : IRecapVoiceFactory
    {
        public bool Sounding = true;
        public List<FakeVoice> Made { get; } = new();
        public IRecapVoice? Start(string path, TimeSpan start)
        {
            var v = new FakeVoice(path, start, Sounding);
            Made.Add(v);
            return v;
        }
        public int Open => Made.Count(v => !v.Disposed);
    }

    private static RecapClip Clip(string name, int offsetSeconds = 60, bool fadeOut = false) =>
        new(new Guid(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(name))), name, "Artist",
            $@"C:\music\{name}.flac", TimeSpan.FromSeconds(offsetSeconds), fadeOut);

    private static readonly TimeSpan Slide = TimeSpan.FromSeconds(7);

    private static void Run(RecapMusic music, Clock clock, double ms, double step = 25)
    {
        for (var t = 0.0; t < ms - 1e-9; t += step)
        {
            clock.Now += Math.Min(step, ms - t);
            music.Pump();
        }
    }

    // ── The fade-in counts from the first samples ──

    [Fact]
    public void SlowOpen_StaysSilentUntilItsFirstSamples_ThenFadesInFromZero()
    {
        var clock = new Clock();
        var voices = new Voices { Sounding = false };
        var music = new RecapMusic(voices, null, clock.Read);
        music.Cue(Clip("A"), Slide);
        var a = voices.Made[0];
        Run(music, clock, 1000); // the file takes a second to open (a hard disk, LibVLC's caching)
        Assert.Equal(0f, a.Gain);
        a.Sounding = true;
        Run(music, clock, 25);
        Assert.InRange(a.Gain, 0f, 0.05f);   // from silence, not at the level the cue's ramp had reached
        Run(music, clock, 300);
        Assert.InRange(a.Gain, 0.45f, 0.6f);
        Run(music, clock, 400);
        Assert.Equal(1f, a.Gain);
    }

    // ── The next slide's song, opened ahead ──

    [Fact]
    public void NextSlidesSong_IsOpenedAheadPausedAndSilent_AndGoesOnAtItsSlide()
    {
        var clock = new Clock();
        var voices = new Voices();
        var music = new RecapMusic(voices, null, clock.Read);
        music.Cue(Clip("A"), Slide, Clip("B", 30));
        Assert.Equal(2, voices.Made.Count);
        var b = voices.Made[1];
        Assert.Equal(@"C:\music\B.flac", b.Path);
        Assert.Equal(TimeSpan.FromSeconds(30), b.Start);
        Assert.True(b.Paused);
        Run(music, clock, 7000);
        Assert.Equal(0f, b.Gain);
        Assert.True(b.Paused);

        music.Cue(Clip("B", 30), Slide, null);
        Assert.Equal(2, voices.Made.Count);  // no new player: the one opened ahead goes on
        Assert.False(b.Paused);
        Run(music, clock, 300);
        Assert.InRange(b.Gain, 0.45f, 0.55f);
        Run(music, clock, 325);
        Assert.Equal(1f, b.Gain);
        Assert.True(voices.Made[0].Disposed);
        music.Dispose();
        Assert.Equal(0, voices.Open);
    }

    [Fact]
    public void Ahead_NotForTheSameSong_NorMuted_DroppedOnAJumpStopMuteAndRelease()
    {
        var clock = new Clock();
        var voices = new Voices();
        var music = new RecapMusic(voices, null, clock.Read);
        music.Cue(Clip("A"), Slide, Clip("A"));          // the same song carries on: nothing to open
        Assert.Single(voices.Made);
        music.Cue(Clip("A"), Slide, Clip("B"));
        var b = voices.Made[1];
        music.Cue(Clip("C"), Slide, Clip("D"));          // a jump elsewhere: B is not next any more
        Assert.True(b.Disposed);
        Assert.Equal(@"C:\music\D.flac", voices.Made[^1].Path);
        Assert.True(music.Open <= 3);
        var d = voices.Made[^1];
        music.Release(@"C:\music\D.flac");               // a tag edit wants the file
        Assert.True(d.Disposed);
        music.Cue(Clip("C"), Slide, Clip("E"));
        var e = voices.Made[^1];
        music.SetMuted(true);
        Assert.True(e.Disposed);
        var made = voices.Made.Count;
        music.Cue(Clip("F"), Slide, Clip("G"));          // muted: nothing opens
        Assert.Equal(made, voices.Made.Count);
        music.SetMuted(false);
        music.Cue(Clip("F"), Slide, Clip("G"));
        var g = voices.Made[^1];
        Assert.EndsWith("G.flac", g.Path);
        music.Stop();
        Assert.True(g.Disposed);
        music.Dispose();
        Assert.Equal(0, voices.Open);
    }

    // ── Save video's sound = the live story's ──

    private static float Expected(IEnumerable<RecapAudioPart> parts, string path, double t)
    {
        var sum = 0.0;
        foreach (var p in parts.Where(p => p.FilePath == path))
        {
            var u = t - p.AtMs;
            if (u < 0 || u > p.LengthMs) continue;
            var fin = Math.Min(1, u / p.FadeInMs);
            var fout = u < p.FadeOutAtMs ? 1 : Math.Max(0, 1 - (u - p.FadeOutAtMs) / p.FadeOutMs);
            sum += fin * fout;
        }
        return (float)sum;
    }

    private static void AssertVideoEqualsLive(RecapStory story)
    {
        var clock = new Clock();
        var voices = new Voices();
        var music = new RecapMusic(voices, null, clock.Read);
        var parts = RecapVideo.AudioParts(story, _ => true);
        var paths = story.Slides.Select(s => s.Clip?.FilePath).OfType<string>().Distinct().ToList();
        double at = 0;
        var worst = 0f;
        var where = "";
        for (var i = 0; i < story.Slides.Count; i++)
        {
            var s = story.Slides[i];
            music.Cue(s.Clip, s.Duration, i + 1 < story.Slides.Count ? story.Slides[i + 1].Clip : null);
            for (var t = 0.0; t < s.Duration.TotalMilliseconds; t += 5)
            {
                if (t > 0) { clock.Now += 5; music.Pump(); }
                foreach (var path in paths)
                {
                    var live = voices.Made.Where(v => v.Path == path && !v.Disposed).Sum(v => Math.Max(0, v.Gain));
                    var video = Expected(parts, path, at + t);
                    if (Math.Abs(live - video) > worst) { worst = Math.Abs(live - video); where = $"{Path.GetFileName(path)} at {at + t} ms: live {live:0.000}, video {video:0.000}"; }
                }
            }
            at += s.Duration.TotalMilliseconds;
            clock.Now = at;
            music.Pump();
        }
        Assert.True(worst <= 0.03f, where);
        // The same songs from the same points of their files.
        Assert.Equal(parts.Select(p => (p.FilePath, p.FileStartMs)).ToHashSet(),
            voices.Made.Where(v => v.MaxGain > 0).Select(v => (v.Path, v.Start.TotalMilliseconds)).ToHashSet());
        music.Dispose();
    }

    [Fact]
    public void VideoSound_FollowsTheLivePlan_CrossFadesCarryOnTailAndEnd()
    {
        var a = Clip("A", 54);
        var slides = new List<RecapSlide>
        {
            new() { Kind = RecapSlideKind.Opening, Duration = TimeSpan.FromSeconds(4), Clip = a },
            new() { Kind = RecapSlideKind.Minutes, Duration = TimeSpan.FromSeconds(7), Clip = a },
            new() { Kind = RecapSlideKind.Artists, Duration = TimeSpan.FromSeconds(7), Clip = Clip("B", 40) },
            new() { Kind = RecapSlideKind.Genres, Duration = TimeSpan.FromSeconds(6), Clip = Clip("C", 20) },
            new() { Kind = RecapSlideKind.Quality, Duration = TimeSpan.FromSeconds(6), Clip = Clip("C", 20, fadeOut: true) },
            new() { Kind = RecapSlideKind.End, Duration = TimeSpan.FromSeconds(6), Clip = null },
        };
        AssertVideoEqualsLive(new RecapStory { IsEnough = true, Slides = slides });

        // A song straight into the end card (no fade-out slide): it fades out over the card's start.
        AssertVideoEqualsLive(new RecapStory
        {
            IsEnough = true,
            Slides = new List<RecapSlide>
            {
                new() { Kind = RecapSlideKind.Opening, Duration = TimeSpan.FromSeconds(4), Clip = a },
                new() { Kind = RecapSlideKind.Quality, Duration = TimeSpan.FromSeconds(5), Clip = Clip("Q", 12) },
                new() { Kind = RecapSlideKind.End, Duration = TimeSpan.FromSeconds(6), Clip = null },
            },
        });
    }

    [Fact]
    public void VideoSound_OfABuiltYearStory_EqualsTheLivePlan()
    {
        var f = new Fixture();
        var story = RecapStoryBuilder.Build(f.TwoYears(), f.ById, Year2026, Now);
        AssertVideoEqualsLive(story);
    }

    // ── Which song each slide plays ──

    private static readonly DateTime Now = new(2026, 12, 19, 20, 0, 0, DateTimeKind.Local);
    private static readonly WrapPeriod Year2026 = new(WrapPeriodKind.Year, new DateTime(2026, 1, 1));

    private sealed class Fixture
    {
        public readonly List<Track> Tracks;
        public readonly Dictionary<Guid, Track> ById;

        public Fixture()
        {
            Track T(string title, string artist, string album, Guid albumId, string genre, string ext, int rate = 44100, int bits = 16) => new()
            {
                Id = Guid.NewGuid(), Title = title, Artist = artist, Album = album, AlbumId = albumId, Genre = genre,
                Codec = ext == ".flac" ? "Flac Audio" : "MPEG Version 1 Audio, Layer 3",
                FilePath = $@"B:\FLAC\{title}{ext}", Duration = TimeSpan.FromMinutes(3), SampleRate = rate, BitsPerSample = bits,
            };
            var legends = Guid.NewGuid(); var views = Guid.NewGuid(); var t1989 = Guid.NewGuid(); var bunny = Guid.NewGuid();
            var silk = Guid.NewGuid(); var nav = Guid.NewGuid();
            Tracks = new List<Track>
            {
                T("Lucid Dreams", "Juice WRLD", "Legends Never Die", legends, "Emo Rap; Hip-Hop", ".flac", 96000, 24),
                T("Come & Go", "Juice WRLD & Marshmello", "Legends Never Die", legends, "Emo Rap", ".flac", 96000, 24),
                T("Bandit", "Juice WRLD", "Legends Never Die", legends, "Emo Rap", ".flac", 96000, 24),
                T("Wishing Well", "Juice WRLD", "Legends Never Die", legends, "Emo Rap", ".flac", 96000, 24),
                T("Hotline Bling", "Drake", "Views", views, "Hip-Hop", ".mp3"),
                T("One Dance", "Drake", "Views", views, "Hip-Hop", ".mp3"),
                T("Controlla", "Drake", "Views", views, "Hip-Hop", ".mp3"),
                T("Style", "Taylor Swift", "1989", t1989, "Pop", ".flac"),
                T("Blank Space", "Taylor Swift", "1989", t1989, "Pop", ".flac"),
                T("Callaita", "Bad Bunny", "YHLQMDLG", bunny, "Latin", ".mp3"),
                T("Leave the Door Open", "Silk Sonic", "An Evening with Silk Sonic", silk, "R&B", ".flac"),
                T("Interstellar", "Nav", "Good Intentions", nav, "Hip-Hop", ".mp3"),
            };
            ById = Tracks.ToDictionary(t => t.Id);
        }

        public Track S(string title) => Tracks.First(t => t.Title == title);

        public static PlayHistoryEvent Play(Track t, DateTime local) => new()
        {
            Id = Guid.NewGuid(), TrackId = t.Id, Title = t.Title, Artist = t.Artist, PlayedAtUtc = local.ToUniversalTime(),
        };

        /// <summary>A play of a song no longer in the library (its id and its name match nothing).</summary>
        public static PlayHistoryEvent Gone(string title, string artist, DateTime local) => new()
        {
            Id = Guid.NewGuid(), TrackId = Guid.NewGuid(), Title = title, Artist = artist, PlayedAtUtc = local.ToUniversalTime(),
        };

        private static void Session(List<PlayHistoryEvent> log, DateTime start, params Track[] songs)
        {
            for (var i = 0; i < songs.Length; i++) log.Add(Play(songs[i], start.AddMinutes(4 * i)));
        }

        /// <summary>Recap1219Tests' two years: 2025 (so 2026 compares with it), then 2026.</summary>
        public List<PlayHistoryEvent> TwoYears()
        {
            var log = new List<PlayHistoryEvent>();
            for (var m = 1; m <= 12; m++)
                Session(log, new DateTime(2025, m, 1, 0, 30, 0), S("Lucid Dreams"), S("Come & Go"), S("Bandit"), S("Hotline Bling"), S("Style"), S("Callaita"));
            for (var d = 0; d < 40; d++)
            {
                var day = new DateTime(2026, 1, 1).AddDays(d * 8);
                Session(log, day.AddHours(23).AddMinutes(1), S("Lucid Dreams"), S("Lucid Dreams"), S("One Dance"), S("Blank Space"));
                if (d % 2 == 0) Session(log, day.AddHours(9), S("Come & Go"), S("Hotline Bling"), S("Wishing Well"));
                if (d % 5 == 0) Session(log, day.AddHours(14), S("Leave the Door Open"), S("Interstellar"), S("Callaita"), S("Controlla"));
            }
            log.Sort((a, b) => a.PlayedAtUtc.CompareTo(b.PlayedAtUtc));
            return log;
        }
    }

    private static string?[] SongsOf(RecapStory story) => story.Slides.Select(s => s.Clip?.Title).ToArray();

    private static void Print(ITestOutputHelper o, RecapStory story)
    {
        foreach (var s in story.Slides) o.WriteLine($"{s.Kind,-12} {s.Clip?.Title ?? "(silence)"}{(s.Clip?.FadeOut == true ? " (fades out)" : "")}");
    }

    private readonly ITestOutputHelper _o;
    public RecapAudio1220Tests(ITestOutputHelper o) => _o = o;

    [Fact]
    public void FullStory_EachSlidePlaysTheSongItShows_StartingOnItsOwnSlide()
    {
        var f = new Fixture();
        var story = RecapStoryBuilder.Build(f.TwoYears(), f.ById, Year2026, Now);
        Print(_o, story);
        // The "bands" order (12-20); no milestone reached, so no Milestones slide.
        Assert.Equal(new[]
        {
            RecapSlideKind.Opening, RecapSlideKind.Minutes, RecapSlideKind.Artists, RecapSlideKind.TopArtist,
            RecapSlideKind.Songs, RecapSlideKind.Album, RecapSlideKind.Genres, RecapSlideKind.Quality, RecapSlideKind.End,
        }, story.Slides.Select(s => s.Kind));
        Assert.Equal("Come & Go", story.FirstSong!.Title);
        Assert.Equal(new string?[]
        {
            "Come & Go",            // Opening: the year's first song
            "Come & Go",            // Minutes names it
            "One Dance",            // Top artists: the #2 artist's (Drake's) most played
            "Lucid Dreams",         // Top artist: Juice WRLD's most played
            "Lucid Dreams",         // Top songs: #1
            "Lucid Dreams",         // Top album: Legends Never Die's most played
            "Lucid Dreams",         // Top genres: Hip-Hop's most played
            "Lucid Dreams",         // Sound quality: the hi-res album's most played (its own: no fade)
            null,                   // Summary: silence
        }, SongsOf(story));
        Assert.Equal("Hip-Hop", story.Genres[0].Name);
        Assert.Equal(story.Artists[1].TopSong!.Title, story.Slides[2].Clip!.Title);
        Assert.Equal(story.Artists[0].TopSong!.Title, story.Slides[3].Clip!.Title);
        Assert.Equal(story.Songs[0].Title, story.Slides[4].Clip!.Title);
        Assert.Equal(story.Album!.TopSong!.Title, story.Slides[5].Clip!.Title);
        Assert.False(story.Slides[7].Clip!.FadeOut);

        // The #1 song no longer plays slides early: before its own slides it is nowhere.
        Assert.DoesNotContain(story.Slides.Take(3), s => s.Clip?.Title == "Lucid Dreams");
    }

    /// <summary>Milestones has no song: the one playing carries on. Sound quality without a hi-res
    /// song of its own carries on too and fades out over its end (the summary is silent).</summary>
    [Fact]
    public void Milestones_CarriesOn_QualityWithoutHiRes_CarriesOnAndFadesOut()
    {
        var f = new Fixture();
        // No hi-res: every track 16-bit / 44.1 kHz.
        foreach (var t in f.Tracks) { t.SampleRate = 44100; t.BitsPerSample = 16; }
        var log = f.TwoYears();
        // Enough minutes for a milestone (1,000): Style played 340 times in 2026.
        var at = new DateTime(2026, 3, 1, 10, 0, 0);
        for (var i = 0; i < 340; i++) log.Add(Fixture.Play(f.S("Style"), at.AddMinutes(4 * i)));
        log.Sort((a, b) => a.PlayedAtUtc.CompareTo(b.PlayedAtUtc));
        var story = RecapStoryBuilder.Build(log, f.ById, Year2026, Now);
        Print(_o, story);
        var m = story.IndexOf(RecapSlideKind.Milestones);
        var q = story.IndexOf(RecapSlideKind.Quality);
        Assert.True(m > 0 && q == m + 1);
        Assert.Same(story.Slides[m - 1].Clip, story.Slides[m].Clip);
        Assert.NotNull(story.Slides[q].Clip);
        Assert.True(story.Slides[q].Clip!.SameSong(story.Slides[m].Clip));
        Assert.True(story.Slides[q].Clip!.FadeOut);
        Assert.Null(story.Slides[q + 1].Clip);
    }

    [Fact]
    public void SameSongOnNeighbouringSlides_IsOneClip_ThatCarriesOn()
    {
        var f = new Fixture();
        var story = RecapStoryBuilder.Build(f.TwoYears(), f.ById, Year2026, Now);
        // Opening -> Minutes, and Top artist -> Top songs -> Top album -> Top genres: the same song carries on.
        Assert.Same(story.Slides[0].Clip, story.Slides[1].Clip);
        Assert.Same(story.Slides[3].Clip, story.Slides[4].Clip);
        Assert.Same(story.Slides[4].Clip, story.Slides[5].Clip);
        Assert.Same(story.Slides[5].Clip, story.Slides[6].Clip);
        // ... and the live music keeps one player over them.
        var clock = new Clock();
        var voices = new Voices();
        var music = new RecapMusic(voices, null, clock.Read);
        for (var i = 3; i <= 6; i++)
        {
            music.Cue(story.Slides[i].Clip, story.Slides[i].Duration, story.Slides[i + 1].Clip);
            Run(music, clock, story.Slides[i].Duration.TotalMilliseconds);
        }
        Assert.Single(voices.Made, v => v.Path.EndsWith("Lucid Dreams.flac"));
    }

    [Fact]
    public void MissingFiles_TheNextSongOfTheSameSubjectThatCanPlay()
    {
        var f = new Fixture();
        var gone = new HashSet<string> { @"B:\FLAC\Lucid Dreams.flac", @"B:\FLAC\Come & Go.flac" };
        var asked = new List<string>();
        var story = RecapStoryBuilder.Build(f.TwoYears(), f.ById, Year2026, Now,
            fileExists: p => { asked.Add(p); return !gone.Contains(p); });
        Print(_o, story);
        Assert.NotEmpty(asked);
        var songs = SongsOf(story);
        Assert.Equal("Hotline Bling", songs[0]);   // the next song played after the first (Jan 1, 09:04)
        Assert.Equal("Hotline Bling", songs[1]);
        Assert.Equal("One Dance", songs[2]);       // Drake's most played
        Assert.Equal("Wishing Well", songs[3]);    // Juice WRLD's next that can play
        Assert.Equal(story.Songs.First(s => !gone.Contains(s.FilePath ?? "")).Title, songs[4]);
        Assert.Equal("Wishing Well", songs[5]);    // the album's next
        Assert.Equal("One Dance", songs[6]);       // Hip-Hop's next
        Assert.Equal("Wishing Well", songs[7]);    // the hi-res album's next
        Assert.Null(songs[8]);
        Assert.All(story.Slides.Where(s => s.Clip != null), s => Assert.DoesNotContain(s.Clip!.FilePath!, gone));

        // Nothing can play at all: every slide silent, nothing thrown.
        var none = RecapStoryBuilder.Build(f.TwoYears(), f.ById, Year2026, Now, fileExists: _ => false);
        Assert.All(none.Slides, s => Assert.Null(s.Clip));
        // A predicate that throws counts as "not there".
        var broken = RecapStoryBuilder.Build(f.TwoYears(), f.ById, Year2026, Now, fileExists: _ => throw new IOException());
        Assert.All(broken.Slides, s => Assert.Null(s.Clip));
    }

    /// <summary>The owner's 2026 (12-20): the year's first song and the top two songs were removed
    /// from the library (their plays match no track, so no file); the next plays and the #3 song
    /// resolve. Before: Opening, Time listened, When, Genres, Artists, #1 artist and Top songs all
    /// silent ("Nothing playing").</summary>
    [Fact]
    public void SongsRemovedFromTheLibrary_FirstAndTopTwo_TheSlidesPlayTheNextThatCan()
    {
        var f = new Fixture();
        var righteous = new Track { Id = Guid.NewGuid(), Title = "Righteous", Artist = "Juice WRLD", Album = "Righteous", AlbumId = Guid.NewGuid(),
            Genre = "Hip-Hop", Codec = "Flac Audio", FilePath = @"B:\FLAC\Righteous.flac", Duration = TimeSpan.FromMinutes(4) };
        var slide = new Track { Id = Guid.NewGuid(), Title = "Slide", Artist = "Juice WRLD", Album = "Slide", AlbumId = Guid.NewGuid(),
            Genre = "Hip-Hop", Codec = "Flac Audio", FilePath = @"B:\FLAC\Slide.flac", Duration = TimeSpan.FromMinutes(3) };
        var ratito = new Track { Id = Guid.NewGuid(), Title = "Un Ratito", Artist = "Bad Bunny", Album = "Un Verano Sin Ti", AlbumId = Guid.NewGuid(),
            Genre = "Latin", Codec = "Flac Audio", FilePath = @"B:\FLAC\Un Ratito.flac", Duration = TimeSpan.FromMinutes(3) };
        var byId = new[] { righteous, slide, ratito }.ToDictionary(t => t.Id);
        var log = new List<PlayHistoryEvent>
        {
            Fixture.Gone("Bad and Dangerous (feat. Rozei)", "404vincent & Rozei", new DateTime(2026, 1, 1, 10, 0, 0)),
            Fixture.Play(righteous, new DateTime(2026, 1, 1, 10, 4, 0)),
            Fixture.Play(slide, new DateTime(2026, 1, 1, 10, 9, 0)),
        };
        var at = new DateTime(2026, 2, 1, 20, 0, 0);
        void Add(Func<DateTime, PlayHistoryEvent> make, int n) { for (var i = 0; i < n; i++) { log.Add(make(at)); at = at.AddMinutes(5); } }
        Add(t => Fixture.Gone("ANGELS", "Chase Atlantic", t), 88);
        Add(t => Fixture.Gone("INTRO", "Chase Atlantic", t), 87);
        Add(t => Fixture.Play(ratito, t), 30);
        Add(t => Fixture.Play(righteous, t), 5);
        var story = RecapStoryBuilder.Build(log, byId, Year2026, Now);
        Print(_o, story);

        Assert.Equal("Bad and Dangerous (feat. Rozei)", story.FirstSong!.Title);
        Assert.Equal(new[] { "ANGELS", "INTRO", "Un Ratito" }, story.Songs.Take(3).Select(s => s.Title));
        Assert.Equal("Chase Atlantic", story.Artists[0].Name);
        string? SongOn(RecapSlideKind k) => story.Slides[story.IndexOf(k)].Clip?.Title;
        Assert.Equal("Righteous", SongOn(RecapSlideKind.Opening));   // the earliest song that can play
        Assert.Equal("Righteous", SongOn(RecapSlideKind.Minutes));
        Assert.Equal("Un Ratito", SongOn(RecapSlideKind.Songs));     // the highest-ranked that can play (#3)
        // Every slide but the end card has a song that can play, and it names it (the chip shows the clip).
        Assert.All(story.Slides.Where(s => s.Kind != RecapSlideKind.End), s =>
        {
            Assert.NotNull(s.Clip);
            Assert.False(string.IsNullOrEmpty(s.Clip!.FilePath));
            Assert.Contains(s.Clip.Title, new[] { "Righteous", "Slide", "Un Ratito" });
        });
        // The #1 artist (Chase Atlantic) has nothing that can play: the slide keeps the song before it.
        var top = story.IndexOf(RecapSlideKind.TopArtist);
        Assert.Same(story.Slides[top - 1].Clip, story.Slides[top].Clip);
    }
}
