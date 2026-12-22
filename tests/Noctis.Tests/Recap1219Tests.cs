using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using SkiaSharp;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-19 recap story, phase 1: the story built from the Wrap's figures, the one painter that
/// draws every slide at any moment (live and export), the player's clock, and the image export.
/// </summary>
[Collection("Localization")]
public class Recap1219Tests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"recap_test_{Guid.NewGuid():N}");

    public Recap1219Tests(ITestOutputHelper output)
    {
        _out = output;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    // ── A small library and two years of listening ──

    private static readonly DateTime Now = new(2026, 12, 19, 20, 0, 0, DateTimeKind.Local);

    private sealed class History : IPlayHistoryService
    {
        public History(IReadOnlyList<PlayHistoryEvent> events) => Events = events;
        public IReadOnlyList<PlayHistoryEvent> Events { get; }
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }

    private string Cover(string name, SKColor a, SKColor b)
    {
        var path = Path.Combine(_dir, name + ".png");
        if (File.Exists(path)) return path;
        using var bmp = new SKBitmap(200, 200);
        using (var c = new SKCanvas(bmp))
        {
            c.Clear(a);
            using var p = new SKPaint { Color = b };
            c.DrawCircle(120, 90, 60, p);
            c.DrawRect(0, 150, 200, 50, p);
        }
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 90);
        File.WriteAllBytes(path, data.ToArray());
        return path;
    }

    private sealed record Lib(List<Track> Tracks, Dictionary<Guid, Track> ById);

    private Lib Library()
    {
        Track T(string title, string artist, string album, Guid albumId, string genre, string codec, string ext, string cover,
            int rate = 44100, int bits = 16) => new()
        {
            Id = Guid.NewGuid(), Title = title, Artist = artist, Album = album, AlbumId = albumId, Genre = genre,
            Codec = codec, FilePath = Path.Combine(_dir, title + ext), Duration = TimeSpan.FromMinutes(3),
            AlbumArtworkPath = cover, SampleRate = rate, BitsPerSample = bits,
        };
        var legends = Guid.NewGuid(); var views = Guid.NewGuid(); var t1989 = Guid.NewGuid(); var yhlqmdlg = Guid.NewGuid();
        var silk = Guid.NewGuid(); var nav = Guid.NewGuid();
        var cLegends = Cover("legends", new SKColor(200, 60, 90), new SKColor(250, 200, 80));
        var cViews = Cover("views", new SKColor(40, 60, 120), new SKColor(220, 220, 240));
        var c1989 = Cover("1989", new SKColor(230, 220, 200), new SKColor(120, 80, 60));
        var cBunny = Cover("bunny", new SKColor(30, 160, 90), new SKColor(250, 240, 60));
        var cSilk = Cover("silk", new SKColor(120, 120, 120), new SKColor(30, 30, 30)); // black and white
        var tracks = new List<Track>
        {
            T("Lucid Dreams", "Juice WRLD", "Legends Never Die", legends, "Emo Rap; Hip-Hop", "Flac Audio", ".flac", cLegends, 96000, 24),
            T("Come & Go", "Juice WRLD & Marshmello", "Legends Never Die", legends, "Emo Rap", "Flac Audio", ".flac", cLegends, 96000, 24),
            T("Bandit", "Juice WRLD", "Legends Never Die", legends, "Emo Rap", "Flac Audio", ".flac", cLegends, 96000, 24),
            T("Wishing Well", "Juice WRLD", "Legends Never Die", legends, "Emo Rap", "Flac Audio", ".flac", cLegends, 96000, 24),
            T("Hotline Bling", "Drake", "Views", views, "Hip-Hop", "MPEG Version 1 Audio, Layer 3", ".mp3", cViews),
            T("One Dance", "Drake", "Views", views, "Hip-Hop", "MPEG Version 1 Audio, Layer 3", ".mp3", cViews),
            T("Controlla", "Drake", "Views", views, "Hip-Hop", "MPEG Version 1 Audio, Layer 3", ".mp3", cViews),
            T("Style", "Taylor Swift", "1989", t1989, "Pop", "MPEG-4 Audio (alac)", ".m4a", c1989),
            T("Blank Space", "Taylor Swift", "1989", t1989, "Pop", "MPEG-4 Audio (alac)", ".m4a", c1989),
            T("Callaita", "Bad Bunny", "YHLQMDLG", yhlqmdlg, "Latin Urban and Reggaeton", "MPEG-4 Audio (aac)", ".m4a", cBunny),
            T("Leave the Door Open", "Silk Sonic", "An Evening with Silk Sonic", silk, "R&B and Soul", "Flac Audio", ".flac", cSilk),
            T("Interstellar", "Nav", "Good Intentions", nav, "Hip-Hop", "MPEG Version 1 Audio, Layer 3", ".mp3", null!),
        };
        return new Lib(tracks, tracks.ToDictionary(t => t.Id));
    }

    private static PlayHistoryEvent Play(Track t, DateTime local, string? device = null) => new()
    {
        Id = Guid.NewGuid(), TrackId = t.Id, Title = t.Title, Artist = t.Artist, PlayedAtUtc = local.ToUniversalTime(), Device = device,
    };

    /// <summary>A session: the songs back to back, one every 4 minutes (each 3-minute song heard whole).</summary>
    private static void Session(List<PlayHistoryEvent> log, DateTime start, params Track[] songs)
    {
        for (var i = 0; i < songs.Length; i++) log.Add(Play(songs[i], start.AddMinutes(4 * i)));
    }

    /// <summary>2025 from its first day (so 2026 compares with it), then 2026 with two new artists
    /// and one new song of an old artist.</summary>
    private List<PlayHistoryEvent> TwoYears(Lib lib)
    {
        Track S(string title) => lib.Tracks.First(t => t.Title == title);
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

    private static readonly WrapPeriod Year2026 = new(WrapPeriodKind.Year, new DateTime(2026, 1, 1));

    // ── Story builder ──

    [Fact]
    public void Year_HasEverySlide_InOrder_WithTheWrapsNumbers()
    {
        var lib = Library();
        var log = TwoYears(lib);
        var story = RecapStoryBuilder.Build(log, lib.ById, Year2026, Now);
        var wrap = WrapStatsBuilder.Build(log, lib.ById, Year2026, Now);

        Assert.True(story.IsEnough);
        Assert.Equal(new[]
        {
            // 12-20 "bands": When folded into Minutes, Discoveries and Compare gone; no milestone
            // reached (756 minutes, 12 songs, 7 artists), so no Milestones slide.
            RecapSlideKind.Opening, RecapSlideKind.Minutes, RecapSlideKind.Artists, RecapSlideKind.TopArtist,
            RecapSlideKind.Songs, RecapSlideKind.Album, RecapSlideKind.Genres, RecapSlideKind.Quality, RecapSlideKind.End,
        }, story.Slides.Select(s => s.Kind));
        Assert.Equal(66, story.TotalDuration.TotalSeconds);
        Assert.Empty(story.Milestones);

        // The Wrap's own figures and lists, unchanged.
        Assert.Equal(wrap.TotalPlays, story.Stats.TotalPlays);
        Assert.Equal(wrap.TotalMinutes, story.Stats.TotalMinutes);
        Assert.Equal(wrap.TopTracks.Select(t => (t.Name, t.Plays)), story.Songs.Select(s => (s.Title, s.Plays)));
        Assert.Equal(wrap.TopArtists.Select(a => (a.Name, a.Plays)), story.Artists.Select(a => (a.Name, a.Plays)));
        Assert.Equal(wrap.TopAlbums[0].Name, story.Album!.Name);

        // What only the story adds.
        Assert.Equal("Come & Go", story.FirstSong!.Title); // Jan 1, 09:00
        Assert.Equal(new DateTime(2026, 1, 1, 9, 0, 0), story.FirstSongAt);
        Assert.Equal(23, story.PeakHour);
        var juice = story.Artists.First(a => a.Name == "Juice WRLD");
        Assert.Equal(juice.Plays * 3.0, juice.Minutes, 3); // every play heard whole (3 min)
        Assert.Equal(new DateTime(2025, 1, 1, 0, 30, 0), juice.FirstPlayed);
        Assert.Equal(4, story.Album.SongCount);
        Assert.Equal(3, story.Album.SongsHeard); // Lucid Dreams, Come & Go, Wishing Well (Bandit not in 2026)
        Assert.Equal("Lucid Dreams", story.Album.TopSong!.Title);
        Assert.NotNull(story.HiRes);
        Assert.Contains("FLAC", story.Formats.Select(f => f.Name));
        Assert.Equal(100, story.Formats.Sum(f => f.Percent), 6);
    }

    [Fact]
    public void AllTime_HasTheSameSlides_FromTheLogsFirstDay()
    {
        var lib = Library();
        var log = TwoYears(lib);
        var story = RecapStoryBuilder.Build(log, lib.ById, WrapPeriod.AllTime, Now);
        Assert.True(story.IsEnough);
        Assert.Equal(RecapStoryBuilder.Build(log, lib.ById, Year2026, Now).Slides.Select(s => s.Kind), story.Slides.Select(s => s.Kind));
        Assert.Equal(new DateTime(2025, 1, 1), story.FirstDay);
        Assert.True(story.IsRunning);
    }

    [Fact]
    public void RunningPeriod_SaysSoFar_FinishedOneStartToFinish()
    {
        var lib = Library();
        var log = TwoYears(lib);
        var running = RecapStoryBuilder.Build(log, lib.ById, Year2026, Now);
        var done = RecapStoryBuilder.Build(log, lib.ById, new WrapPeriod(WrapPeriodKind.Year, new DateTime(2025, 1, 1)), Now);

        Assert.True(running.IsRunning);
        Assert.Equal(Now.Date, running.LastDay);
        Assert.False(done.IsRunning);
        Assert.Equal(new DateTime(2025, 12, 31), done.LastDay);
    }

    [Fact]
    public void TooLittleListening_GivesTheNotEnoughCard()
    {
        var lib = Library();
        var log = new List<PlayHistoryEvent>();
        Session(log, new DateTime(2026, 12, 2, 10, 0, 0), lib.Tracks.Take(RecapStoryBuilder.MinimumPlays - 1).ToArray());
        var month = new WrapPeriod(WrapPeriodKind.Month, new DateTime(2026, 12, 1));
        var story = RecapStoryBuilder.Build(log, lib.ById, month, Now);
        Assert.False(story.IsEnough);
        Assert.Equal(RecapSlideKind.NotEnough, Assert.Single(story.Slides).Kind);

        Session(log, new DateTime(2026, 12, 3, 10, 0, 0), lib.Tracks[0]);
        Assert.True(RecapStoryBuilder.Build(log, lib.ById, month, Now).IsEnough);
    }

    [Fact]
    public void EveryPeriodKind_Builds_AndPaints()
    {
        var lib = Library();
        var log = TwoYears(lib);
        foreach (var kind in Enum.GetValues<WrapPeriodKind>())
        {
            var period = kind == WrapPeriodKind.AllTime ? WrapPeriod.AllTime : WrapPeriod.Containing(kind, new DateTime(2026, 9, 10), DayOfWeek.Monday);
            var story = RecapStoryBuilder.Build(log, lib.ById, period, Now);
            Assert.NotEmpty(story.Slides);
            using var assets = new AssetsHolder(story);
            for (var i = 0; i < story.Slides.Count; i++)
            {
                using var bmp = RecapPainter.RenderBitmap(assets.A, new RecapFrame(i, RecapPainter.BuiltPose(story, i)), 480, 270);
                Assert.Equal(480, bmp.Width);
            }
        }
    }

    [Fact]
    public void TwoDevicesAtOnce_CountAsTheStatisticsCountThem()
    {
        var lib = Library();
        var song = lib.Tracks[0];
        var events = new List<PlayHistoryEvent>();
        var start = Now.Date.AddHours(10);
        for (var i = 0; i < 12; i++)
        {
            events.Add(Play(song, start.AddMinutes(3 * i)));
            events.Add(Play(lib.Tracks[4], start.AddMinutes(3 * i).AddSeconds(10), "phone-1"));
        }
        events.Add(Play(lib.Tracks[7], start.AddHours(2)));
        var month = WrapPeriod.Containing(WrapPeriodKind.Month, Now, DayOfWeek.Sunday);
        var story = RecapStoryBuilder.Build(events, lib.ById, month, Now);
        var wrap = WrapStatsBuilder.Build(events, lib.ById, month, Now);

        Assert.Equal(25, story.Stats.TotalPlays); // none cut off by the other device's play
        Assert.Equal(wrap.TotalMinutes, story.Stats.TotalMinutes);
        Assert.Equal(12 * 3.0, story.Artists.First(a => a.Name == "Juice WRLD").Minutes, 3);
    }

    [Fact]
    public void Clips_NameASongAndStartAtThirtyPercent_EndCardIsSilent()
    {
        var lib = Library();
        var story = RecapStoryBuilder.Build(TwoYears(lib), lib.ById, Year2026, Now);
        foreach (var slide in story.Slides)
        {
            if (slide.Kind == RecapSlideKind.End) { Assert.Null(slide.Clip); continue; }
            Assert.NotNull(slide.Clip);
            Assert.Equal(TimeSpan.FromMinutes(3 * 0.3), slide.Clip!.StartOffset);
            Assert.NotNull(slide.Clip.FilePath);
        }
        Assert.Equal(story.FirstSong!.Title, story.Slides[0].Clip!.Title);
        // Sound quality has a hi-res song of its own (Legends Never Die, 24-bit FLAC): no fade.
        Assert.False(story.Slides[story.IndexOf(RecapSlideKind.Quality)].Clip!.FadeOut);
    }

    // ── Painter ──

    /// <summary>Assets built and released around a test.</summary>
    private sealed class AssetsHolder : IDisposable
    {
        public readonly RecapAssets A;
        public AssetsHolder(RecapStory story) => A = new RecapAssets(story, new RecapTexts(story), new SKColor(0xE8, 0x4A, 0x5A));
        public void Dispose() => A.Release();
    }

    private RecapStory YearStory() { var lib = Library(); return RecapStoryBuilder.Build(TwoYears(lib), lib.ById, Year2026, Now); }

    [Fact]
    public void EverySlide_RendersAtEveryMoment_AtExportAndSmallSize()
    {
        var story = YearStory();
        using var h = new AssetsHolder(story);
        for (var i = 0; i < story.Slides.Count; i++)
        {
            var dur = story.Slides[i].Duration.TotalMilliseconds;
            var frames = new[]
            {
                new RecapFrame(i, 0), new RecapFrame(i, dur / 2), new RecapFrame(i, dur),
                new RecapFrame(i, 500, i > 0 ? i - 1 : 1, 4000, i > 0 ? 1 : -1),
            };
            foreach (var f in frames)
            // The export's size, a small one, and a rotated screen (12-20d: one layout for all).
            foreach (var (w, ht) in new[] { (1920, 1080), (320, 180), (1080, 1920) })
            foreach (var reduced in new[] { false, true })
            {
                using var bmp = RecapPainter.RenderBitmap(h.A, f, w, ht, reduced);
                Assert.Equal(w, bmp.Width);
            }
        }
    }

    [Fact]
    public void BuiltPose_TextStaysInsideItsBoxAndTheCard()
    {
        AssertTextInside(YearStory());
    }

    private void AssertTextInside(RecapStory story)
    {
        using var h = new AssetsHolder(story);
        for (var i = 0; i < story.Slides.Count; i++)
        {
            var log = new List<RecapTextBox>();
            // The saved image: 1920 x 1080, the bands look (12-20d; was the portrait card).
            using var bmp = RecapPainter.RenderBitmap(h.A, new RecapFrame(i, RecapPainter.BuiltPose(story, i)), RecapPainter.ExportWidth, RecapPainter.ExportHeight, textLog: log);
            Assert.NotEmpty(log);
            foreach (var box in log)
            {
                Assert.True(box.Drawn.Left >= box.Allowed.Left - 2 && box.Drawn.Right <= box.Allowed.Right + 2,
                    $"slide {story.Slides[i].Kind}: \"{box.Text}\" {box.Drawn} outside {box.Allowed}");
                Assert.True(box.Drawn.Left >= -1 && box.Drawn.Right <= 1921 && box.Drawn.Top >= -1 && box.Drawn.Bottom <= 1081,
                    $"slide {story.Slides[i].Kind}: \"{box.Text}\" {box.Drawn} outside the picture");
            }
        }
    }

    // On the UI thread: a language switch notifies the controls other tests left bound.
    [AvaloniaFact]
    public void LongNames_AreCut_RightToLeftAndCjkDrawInside()
    {
        var lib = Library();
        var log = TwoYears(lib);
        lib.Tracks[0].Title = "Cold Hands, Warm Car (Extended Night Version) With A Very Long Subtitle Indeed";
        lib.Tracks[4].Title = "ساعت‌ها گذشت و من هنوز اینجا منتظر تو هستم";
        lib.Tracks[7].Title = "夜に駆ける 夜に駆ける 夜に駆ける 夜に駆ける";
        lib.Tracks[7].Artist = "米津玄師とYOASOBIとその他の大勢のアーティストたち";
        foreach (var e in log) { var t = lib.ById[e.TrackId]; e.Title = t.Title; e.Artist = t.Artist; }
        AssertTextInside(RecapStoryBuilder.Build(log, lib.ById, Year2026, Now));
        foreach (var culture in new[] { "fa", "ja", "ar" })
        {
            try
            {
                Loc.Instance.SetCulture(culture);
                AssertTextInside(RecapStoryBuilder.Build(log, lib.ById, Year2026, Now));
            }
            finally { Loc.Instance.SetCulture("en"); }
        }
    }

    [Fact]
    public void BuiltPose_DiffersFromTheFirstFrame_AndSameInputsGiveSamePixels()
    {
        var story = YearStory();
        using var h = new AssetsHolder(story);
        for (var i = 0; i < story.Slides.Count; i++)
        {
            using var first = RecapPainter.RenderBitmap(h.A, new RecapFrame(i, 0), 480, 270);
            using var built = RecapPainter.RenderBitmap(h.A, new RecapFrame(i, RecapPainter.BuiltPose(story, i)), 480, 270);
            using var again = RecapPainter.RenderBitmap(h.A, new RecapFrame(i, RecapPainter.BuiltPose(story, i)), 480, 270);
            Assert.True(Differing(first, built) > 2000, $"slide {story.Slides[i].Kind} does not move");
            Assert.Equal(0, Differing(built, again));
        }
    }

    private static int Differing(SKBitmap a, SKBitmap b)
    {
        var pa = a.Pixels; var pb = b.Pixels;
        var n = 0;
        for (var i = 0; i < pa.Length; i++)
            if (Math.Abs(pa[i].Red - pb[i].Red) + Math.Abs(pa[i].Green - pb[i].Green) + Math.Abs(pa[i].Blue - pb[i].Blue) > 12) n++;
        return n;
    }

    [Fact]
    public void BlackAndWhiteArtwork_TakesTheAppAccent()
    {
        var path = Cover("grey", new SKColor(130, 130, 130), new SKColor(20, 20, 20));
        using var art = SkiaSharp.SKBitmap.Decode(path);
        var accent = new SKColor(0x30, 0x80, 0xF0); // blue
        var look = RecapAssets.LookOf(art, path, accent);
        look.Accent.ToHsl(out var h, out var s, out _);
        accent.ToHsl(out var ah, out _, out _);
        Assert.InRange(Math.Abs(h - ah), 0, 2);
        look.Wash.ToHsl(out var wh, out var ws, out _);
        Assert.True(ws > 5, "the wash takes the accent's colour, not grey");

        var colourful = RecapAssets.LookOf(SKBitmap.Decode(Cover("legends", new SKColor(200, 60, 90), new SKColor(250, 200, 80))),
            Path.Combine(_dir, "legends.png"), accent);
        colourful.Wash.ToHsl(out var ch, out _, out _);
        Assert.True(Math.Abs(ch - ah) > 40, "a colourful cover keeps its own colours");
    }

    /// <summary>Not a pass / fail: the painter's cost per frame at the export size (1920 x 1080), for the report.</summary>
    [Fact]
    public void FrameCost_IsMeasured()
    {
        var story = YearStory();
        using var h = new AssetsHolder(story);
        foreach (var kind in new[] { RecapSlideKind.Songs, RecapSlideKind.Opening, RecapSlideKind.Minutes })
        foreach (var (w, ht) in new[] { (1920, 1080), (960, 540) })
        {
            var i = story.IndexOf(kind);
            using var bitmap = new SKBitmap(new SKImageInfo(w, ht, SKColorType.Rgba8888, SKAlphaType.Premul));
            using var canvas = new SKCanvas(bitmap);
            for (var k = 0; k < 10; k++) RecapPainter.Draw(canvas, h.A, new RecapFrame(i, 1000 + k), w, ht);
            var times = new List<double>();
            var sw = new Stopwatch();
            for (var k = 0; k < 200; k++)
            {
                sw.Restart();
                RecapPainter.Draw(canvas, h.A, new RecapFrame(i, 500 + k * 16.7), w, ht);
                canvas.Flush();
                times.Add(sw.Elapsed.TotalMilliseconds);
            }
            times.Sort();
            _out.WriteLine($"RECAP FRAME COST {kind} {w}x{ht}: median {times[100]:0.00} ms, p90 {times[180]:0.00} ms");
        }
    }

    // ── Playback clock ──

    private static RecapPlayback Clock() => new(new[] { 4000, 7000, 6000 }.Select(ms => TimeSpan.FromMilliseconds(ms)).ToList());

    [Fact]
    public void Playback_AutoAdvances_StepsPausesHoldsAndJumps()
    {
        var p = Clock();
        var changes = new List<int>();
        p.SlideChanged += changes.Add;
        p.Advance(3999);
        Assert.Equal(0, p.Index);
        p.Advance(2);
        Assert.Equal(1, p.Index);
        Assert.Equal(1, p.T, 6);
        Assert.Equal(0, p.From);
        Assert.Equal(1, p.Direction);

        p.Speed = 1.5;
        p.Advance(1000);
        Assert.Equal(1501, p.T, 6);

        p.SetPaused(true);
        p.Advance(5000);
        Assert.Equal(1501, p.T, 6);
        p.SetPaused(false);
        p.SetHeld(true);
        p.Advance(5000);
        Assert.Equal(1501, p.T, 6);
        p.SetHeld(false);

        p.Next();
        Assert.Equal(2, p.Index);
        p.Next(); // the end card stays
        Assert.Equal(2, p.Index);
        p.Previous();
        Assert.Equal(1, p.Index);
        Assert.Equal(-1, p.Direction);
        p.Jump(2);
        Assert.Equal(2, p.Index);
        p.Advance(60000);
        Assert.True(p.Finished);
        Assert.Equal(6000, p.T, 6);
        Assert.Equal(new[] { 1.0, 1.0, 1.0 }, p.Fills());

        p.Replay();
        Assert.Equal(0, p.Index);
        Assert.Equal(0, p.T);
        Assert.Equal(-1, p.Direction);
        Assert.Equal(new[] { 1, 2, 1, 2, 0 }, changes);
        // Previous on the first slide restarts it without a change animation.
        p.Advance(1000);
        p.Previous();
        Assert.Equal(-1, p.From);
        Assert.Equal(0, p.T);
    }

    // ── View-model ──

    private async Task<(RecapViewModel Vm, NullRecapAudio Audio)> OpenAsync(WrapPeriod? period = null)
    {
        var lib = Library();
        var log = TwoYears(lib);
        var library = new FakeLibraryService();
        library.TrackList.AddRange(lib.Tracks);
        var audio = new NullRecapAudio();
        var vm = new RecapViewModel(new History(log), library, new WrapArchiveService(Path.Combine(_dir, "wrap_archive.json")),
            period ?? Year2026, _ => null, audio, Now.Date, SKColors.Red);
        await vm.Loading;
        Assert.NotNull(vm.Assets);
        return (vm, audio);
    }

    [Fact]
    public async Task ViewModel_Plays_Steps_Pauses_Mutes_AndCuesTheSlidesSong()
    {
        var (vm, audio) = await OpenAsync();
        try
        {
            var story = vm.Story!;
            // 12-20 bands: nine slides (no milestone reached), a row for each of the ten kinds.
            Assert.Equal(9, story.Slides.Count);
            Assert.Equal(10, vm.SlideRows.Count);
            Assert.Equal(story.Slides[0].Clip, audio.Current);

            vm.Tick(6000);
            Assert.Equal(1, vm.CurrentIndex);
            Assert.True(vm.SlideRows.Single(r => r.IsCurrent).Kind == RecapSlideKind.Minutes);
            Assert.Equal(story.Slides[1].Clip, audio.Current);

            vm.TogglePauseCommand.Execute(null);
            Assert.True(vm.IsPaused);
            Assert.True(audio.Paused);
            Assert.False(vm.IsAnimating);
            vm.Tick(10000);
            Assert.Equal(1, vm.CurrentIndex);
            vm.TogglePauseCommand.Execute(null);

            vm.SetFastSpeedCommand.Execute(null);
            vm.Tick(7000 / 1.5 + 1);
            Assert.Equal(2, vm.CurrentIndex);

            var wasMuted = vm.IsMuted;
            vm.ToggleMuteCommand.Execute(null);
            Assert.Equal(!wasMuted, audio.Muted);
            vm.ToggleMuteCommand.Execute(null);

            vm.JumpToCommand.Execute(vm.SlideRows.First(r => r.Kind == RecapSlideKind.End));
            Assert.True(vm.IsOnEndCard);
            Assert.Null(audio.Current);
            vm.Tick(100000);
            Assert.True(vm.IsOnEndCard);
            Assert.False(vm.IsAnimating);

            vm.ReplayCommand.Execute(null);
            Assert.Equal(0, vm.CurrentIndex);
            Assert.True(vm.IsAnimating);
            vm.PreviousCommand.Execute(null);
            Assert.Equal(0, vm.CurrentIndex);
            vm.NextCommand.Execute(null);
            Assert.Equal(1, vm.CurrentIndex);

            vm.SetHeld(true);
            Assert.True(audio.Paused);
            vm.Tick(10000);
            Assert.Equal(1, vm.CurrentIndex);
            vm.SetHeld(false);
            Assert.False(audio.Paused);
        }
        finally { vm.Dispose(); }
    }

    [Fact]
    public async Task ViewModel_NoMilestoneReached_SkipsTheMilestones()
    {
        var (vm, _) = await OpenAsync(WrapPeriod.AllTime);
        try
        {
            Assert.True(vm.SlideRows.Single(r => r.Kind == RecapSlideKind.Milestones).IsSkipped);
            Assert.DoesNotContain(vm.Story!.Slides, s => s.Kind == RecapSlideKind.Milestones);
        }
        finally { vm.Dispose(); }
    }

    private static bool PumpUntil(Func<bool> condition, int budgetMs = 5000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < budgetMs)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            if (condition()) return true;
            Thread.Sleep(5);
        }
        Dispatcher.UIThread.RunJobs();
        return condition();
    }

    /// <summary>The story opens over the whole window, the keys step / pause / mute, and Esc closes it.</summary>
    [AvaloniaFact]
    public void Dialog_Opens_KeysDriveTheStory_EscCloses()
    {
        var app = Application.Current!;
        if (!app.Resources.TryGetResource("HeartFillIcon", null, out _))
        {
            app.Resources["InterSemiBold"] = FontFamily.Default;
            app.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
            app.Styles.Add(new StyleInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Styles.axaml") });
        }
        var lib = Library();
        var library = new FakeLibraryService();
        library.TrackList.AddRange(lib.Tracks);
        var vm = new RecapViewModel(new History(TwoYears(lib)), library, new WrapArchiveService(Path.Combine(_dir, "wrap_archive.json")),
            Year2026, _ => null, new NullRecapAudio(), Now.Date, SKColors.Red);
        var win = new Views.RecapDialog(vm) { RequestedThemeVariant = ThemeVariant.Dark, Width = 1400, Height = 1000 };
        var closed = 0;
        win.Closed += (_, _) => closed++;
        win.Show();
        Assert.True(PumpUntil(() => vm.HasStory && !vm.IsLoading));
        var view = win.FindControl<Controls.RecapView>("StoryView")!;
        Assert.Same(vm, view.Player);
        Assert.True(PumpUntil(() => view.Bounds.Height > 400));
        // 12-20: the story is painted over the whole window.
        Assert.Equal(win.ClientSize, view.Bounds.Size);

        win.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
        Assert.Equal(1, vm.CurrentIndex);
        win.KeyPressQwerty(PhysicalKey.ArrowLeft, RawInputModifiers.None);
        Assert.Equal(0, vm.CurrentIndex);
        win.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
        Assert.True(vm.IsPaused);
        var muted = vm.IsMuted;
        win.KeyPressQwerty(PhysicalKey.M, RawInputModifiers.None);
        Assert.NotEqual(muted, vm.IsMuted);
        win.KeyPressQwerty(PhysicalKey.M, RawInputModifiers.None);
        win.KeyPressQwerty(PhysicalKey.R, RawInputModifiers.None);
        Assert.False(vm.IsPaused);
        Assert.True(win.FindControl<Button>("ShareButton")!.IsEnabled);

        win.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        Assert.True(PumpUntil(() => closed > 0, 3000));
        Assert.Null(view.Player); // the story stops drawing once closed
        vm.Dispose();
        Assert.Null(vm.Assets);
    }

    /// <summary>12-20d: what the user saves is what the user sees: every saved image (Save image,
    /// Copy image: <see cref="RecapViewModel.RenderPng"/>; Save all images) is 1920 x 1080 in the
    /// bands look, the slide built, the same pixels as the screen's own drawing at that moment.
    /// The window's pictures made at its own size (here 2560 x 1440) are still there, the same
    /// ones, after the saves.</summary>
    [Fact]
    public async Task SaveAll_WritesA1920x1080PngPerSlide_TheScreensLook_AndTheWindowKeepsItsPictures()
    {
        var (vm, _) = await OpenAsync();
        try
        {
            var assets = vm.Assets!;
            // The window drawing at its own size first (the opening's rows, the bands' names, the backdrops).
            using (var screen = new SKBitmap(new SKImageInfo(2560, 1440, SKColorType.Rgba8888, SKAlphaType.Premul)))
            using (var canvas = new SKCanvas(screen))
                for (var i = 0; i < vm.Story!.Slides.Count; i++)
                    RecapPainter.Draw(canvas, assets, new RecapFrame(i, 1500), 2560, 1440);
            await Task.Delay(500); // a next slide's backdrop made ahead lands first
            var windows = assets.Live.Snapshot();
            Assert.NotEmpty(windows);

            var folder = Path.Combine(_dir, "out");
            Directory.CreateDirectory(folder);
            var written = await vm.SaveAllAsync(folder);
            Assert.Equal(vm.Story!.Slides.Count, written.Count);
            Assert.Equal(written.Count, written.Distinct().Count());
            for (var i = 0; i < written.Count; i++)
            {
                using var codec = SKCodec.Create(written[i]);
                Assert.Equal(SKEncodedImageFormat.Png, codec.EncodedFormat);
                Assert.Equal(1920, codec.Info.Width);
                Assert.Equal(1080, codec.Info.Height);
                if (i is 0 or 2)
                {
                    using var saved = SKBitmap.Decode(written[i]).Copy(SKColorType.Rgba8888);
                    using var mine = assets.NewPictures(); // not the window's: this is a third size
                    using var drawn = RecapPainter.RenderBitmap(assets, new RecapFrame(i, RecapPainter.BuiltPose(vm.Story, i)), 1920, 1080, pictures: mine);
                    Assert.Equal(0, Differing(saved, drawn));
                }
            }
            var one = vm.RenderPng(vm.CurrentIndex);
            Assert.NotNull(one);
            using (var copy = SKBitmap.Decode(one))
                Assert.Equal((1920, 1080), (copy.Width, copy.Height));
            // The window's own pictures were neither thrown away nor replaced by the saves.
            var after = assets.Live.Snapshot();
            Assert.Equal(windows.Count, after.Count);
            Assert.All(windows, img => Assert.Contains(after, a => ReferenceEquals(a, img)));
            Assert.All(after, img => Assert.NotEqual(IntPtr.Zero, img.Handle));
            Assert.EndsWith(".png", vm.FileNameFor(6));
            Assert.Contains(Loc.T("Recap.Name"), vm.FileNameFor(6));
        }
        finally { vm.Dispose(); }
    }
}
