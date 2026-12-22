using System.Diagnostics;
using Noctis.Models;
using Noctis.Services;
using SkiaSharp;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-20c "Wrapped", look "bands" (the owner's approved mockup): the ten slides in their order,
/// the new figures (top artist by month, milestones) counted from hand-made logs by the Wrap's
/// rules, every wide slide in its boxes at three screens, the motion through the real Draw (a
/// digit's roll, a band's slide, a strip's slide, a bar's growth, a ring's sweep, the change's
/// sweep), reduced motion, portrait for every kind, and each slide's frame cost.
/// </summary>
[Collection("Localization")]
public class RecapBands1220Tests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"recap_bands_{Guid.NewGuid():N}");

    public RecapBands1220Tests(ITestOutputHelper output)
    {
        _out = output;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private static readonly DateTime Now = new(2026, 12, 19, 20, 0, 0, DateTimeKind.Local);
    private static readonly WrapPeriod Year2026 = new(WrapPeriodKind.Year, new DateTime(2026, 1, 1));
    private static readonly (int W, int H)[] Screens = { (1920, 1080), (2560, 1080), (1280, 800) };

    private static readonly RecapSlideKind[] Order =
    {
        RecapSlideKind.Opening, RecapSlideKind.Minutes, RecapSlideKind.Artists, RecapSlideKind.TopArtist, RecapSlideKind.Songs,
        RecapSlideKind.Album, RecapSlideKind.Genres, RecapSlideKind.Milestones, RecapSlideKind.Quality, RecapSlideKind.End,
    };

    // ── Hand-counted logs ──

    private static Track T(string title, string artist, double minutes = 3, string genre = "Pop", string codec = "Flac Audio") => new()
    {
        Id = Guid.NewGuid(), Title = title, Artist = artist, Album = title + " album", AlbumId = Guid.NewGuid(), Genre = genre,
        Codec = codec, FilePath = $@"C:\m\{title}.flac", Duration = TimeSpan.FromMinutes(minutes), SampleRate = 44100, BitsPerSample = 16,
    };

    private static PlayHistoryEvent P(Track t, DateTime local, bool skipped = false) => new()
    {
        Id = Guid.NewGuid(), TrackId = t.Id, Title = t.Title, Artist = t.Artist, PlayedAtUtc = local.ToUniversalTime(), Skipped = skipped,
    };

    [Fact]
    public void TopArtistByMonth_HandCounted_TiesByTimeThenFirstPlay_ShortPlaysDontCount()
    {
        var a1 = T("A one", "Ava"); var a2 = T("A two", "Ava feat. Ben"); // credited to Ava, the Wrap's primary artist
        Assert.Equal("Ava", a2.PrimaryArtist);
        var b1 = T("B one", "Ben", minutes: 5);
        var c1 = T("C one", "Cleo");
        var ById = new[] { a1, a2, b1, c1 }.ToDictionary(t => t.Id);
        var log = new List<PlayHistoryEvent>();
        void At(Track t, DateTime when, bool skipped = false) => log.Add(P(t, when, skipped));
        // January: Ava 3 (one of them "Ava feat. Ben"), Ben 2 -> Ava.
        At(a1, new(2026, 1, 3, 10, 0, 0)); At(a2, new(2026, 1, 3, 10, 10, 0)); At(a1, new(2026, 1, 3, 10, 20, 0));
        At(b1, new(2026, 1, 4, 10, 0, 0)); At(b1, new(2026, 1, 4, 10, 10, 0));
        // February: Ava 2, Ben 2; Ben's songs are longer (5 min against 3) -> Ben.
        At(a1, new(2026, 2, 1, 9, 0, 0)); At(a1, new(2026, 2, 1, 9, 10, 0));
        At(b1, new(2026, 2, 2, 9, 0, 0)); At(b1, new(2026, 2, 2, 9, 10, 0));
        // March: Cleo 2 and Ava 2, both 3-minute songs heard whole: the earlier first play (Cleo, Mar 2).
        At(a1, new(2026, 3, 5, 9, 0, 0)); At(a1, new(2026, 3, 5, 9, 10, 0));
        At(c1, new(2026, 3, 2, 9, 0, 0)); At(c1, new(2026, 3, 2, 9, 10, 0));
        // April: Ben 3 plays all cut off within 10 s by the next (not plays), Cleo 1 -> Cleo.
        At(b1, new(2026, 4, 1, 9, 0, 0)); At(b1, new(2026, 4, 1, 9, 0, 10)); At(b1, new(2026, 4, 1, 9, 0, 20));
        At(c1, new(2026, 4, 1, 9, 0, 30));
        // May: a skipped play still counts as a play (the Wrap's count): Ava 1 skipped + 1, Ben 1 -> Ava.
        At(a1, new(2026, 5, 1, 9, 0, 0), skipped: true); At(a1, new(2026, 5, 1, 9, 10, 0)); At(b1, new(2026, 5, 1, 9, 20, 0));
        log.Sort((x, y) => x.PlayedAtUtc.CompareTo(y.PlayedAtUtc));

        var story = RecapStoryBuilder.Build(log, ById, Year2026, Now);
        Assert.True(story.IsEnough);
        Assert.Equal(new[]
        {
            (new DateTime(2026, 1, 1), "Ava", 3),
            (new DateTime(2026, 2, 1), "Ben", 2),
            (new DateTime(2026, 3, 1), "Cleo", 2),
            (new DateTime(2026, 4, 1), "Cleo", 1),
            (new DateTime(2026, 5, 1), "Ava", 2),
        }, story.TopArtistByMonth.Select(m => (m.Month, m.Artist, m.Plays)));

        // A month or a week: no list (one line would repeat the top artist).
        var may = RecapStoryBuilder.Build(log, ById, new WrapPeriod(WrapPeriodKind.Month, new DateTime(2026, 1, 1)), Now);
        Assert.Empty(may.TopArtistByMonth);
        var week = RecapStoryBuilder.Build(log, ById, WrapPeriod.Containing(WrapPeriodKind.Week, new DateTime(2026, 1, 3), DayOfWeek.Monday), Now);
        Assert.Empty(week.TopArtistByMonth);
        // A quarter: its own months only.
        var q1 = RecapStoryBuilder.Build(log, ById, WrapPeriod.Containing(WrapPeriodKind.Quarter, new DateTime(2026, 2, 1), DayOfWeek.Monday), Now);
        Assert.Equal(new[] { "Ava", "Ben", "Cleo" }, q1.TopArtistByMonth.Select(m => m.Artist));
    }

    [Theory]
    [InlineData(999, 99, 49, null, null, null)]
    [InlineData(1000, 100, 50, 1000L, 100L, 50L)]
    [InlineData(4999, 499, 99, 1000L, 100L, 50L)]
    [InlineData(5000, 500, 100, 5000L, 500L, 100L)]
    [InlineData(9999, 999, 249, 5000L, 500L, 100L)]
    [InlineData(10000, 1000, 250, 10000L, 1000L, 250L)]
    [InlineData(24999, 2499, 499, 10000L, 1000L, 250L)]
    [InlineData(25000, 2500, 500, 25000L, 2500L, 500L)]
    [InlineData(50000, 4999, 9000, 50000L, 2500L, 500L)]
    [InlineData(99999, 5000, 500, 50000L, 5000L, 500L)]
    [InlineData(100000, 90000, 500, 100000L, 5000L, 500L)]
    [InlineData(1000, 99, 50, 1000L, null, 50L)]
    public void Milestones_TheHighestReachedPerKind_AtAndJustUnderEachEdge(long minutes, int songs, int artists, long? m, long? s, long? a)
    {
        var (log, byId) = SmallYear();
        var live = WrapStatsBuilder.Build(log, byId, Year2026, Now);
        var stats = new WrapStats
        {
            TotalPlays = live.TotalPlays, TotalMinutes = minutes, UniqueTracks = songs, UniqueArtists = artists,
            TopTracks = live.TopTracks, TopArtists = live.TopArtists, TopAlbums = live.TopAlbums, TopGenres = live.TopGenres,
            PlaysByHour = live.PlaysByHour, Timeline = live.Timeline,
        };
        var story = RecapStoryBuilder.Build(log, byId, Year2026, Now, stats);
        long? Of(RecapMilestoneKind k) => story.Milestones.FirstOrDefault(x => x.Kind == k)?.Threshold;
        Assert.Equal(m, Of(RecapMilestoneKind.Minutes));
        Assert.Equal(s, Of(RecapMilestoneKind.Songs));
        Assert.Equal(a, Of(RecapMilestoneKind.Artists));
        Assert.Equal(story.Milestones.Count > 0, story.IndexOf(RecapSlideKind.Milestones) >= 0);
    }

    /// <summary>Different songs played, counted by the Wrap's rules from a real log: 100 songs heard
    /// reach the first threshold; a 100th song cut off after 10 s does not.</summary>
    [Fact]
    public void Milestones_DifferentSongs_CountedFromTheLog_ACutOffPlayIsNotASong()
    {
        var tracks = Enumerable.Range(0, 100).Select(i => T($"Song {i}", $"Artist {i % 7}")).ToList();
        var byId = tracks.ToDictionary(t => t.Id);
        var log = new List<PlayHistoryEvent>();
        var at = new DateTime(2026, 6, 1, 8, 0, 0);
        for (var i = 0; i < 99; i++) { log.Add(P(tracks[i], at)); at = at.AddMinutes(4); }
        // The 100th song: the next play starts 10 s later.
        log.Add(P(tracks[99], at)); log.Add(P(tracks[0], at.AddSeconds(10)));
        var story = RecapStoryBuilder.Build(log, byId, Year2026, Now);
        Assert.Equal(99, story.Stats.UniqueTracks);
        Assert.DoesNotContain(story.Milestones, x => x.Kind == RecapMilestoneKind.Songs);

        log.Add(P(tracks[99], at.AddHours(1)));
        story = RecapStoryBuilder.Build(log, byId, Year2026, Now);
        Assert.Equal(100, story.Stats.UniqueTracks);
        Assert.Equal(100, story.Milestones.Single(x => x.Kind == RecapMilestoneKind.Songs).Threshold);
        // 101 plays of 3 minutes (one cut to 10 s): 300 minutes, no minutes ring; 7 artists, no artists ring.
        Assert.DoesNotContain(story.Milestones, x => x.Kind is RecapMilestoneKind.Minutes or RecapMilestoneKind.Artists);
    }

    private static (List<PlayHistoryEvent> Log, Dictionary<Guid, Track> ById) SmallYear()
    {
        var tracks = new[] { T("One", "Ava", genre: "Pop"), T("Two", "Ben", genre: "Rock"), T("Three", "Cleo", genre: "Jazz", codec: "MPEG Version 1 Audio, Layer 3") };
        var log = new List<PlayHistoryEvent>();
        for (var i = 0; i < 12; i++) log.Add(P(tracks[i % 3], new DateTime(2026, 1 + i, 2, 20, 0, 0)));
        return (log, tracks.ToDictionary(t => t.Id));
    }

    [Fact]
    public void SlideList_TheOrder_ForEveryPeriodKind_MissingDataSkipped()
    {
        var (log, byId) = SmallYear();
        foreach (var kind in Enum.GetValues<WrapPeriodKind>())
        {
            var period = kind == WrapPeriodKind.AllTime ? WrapPeriod.AllTime : WrapPeriod.Containing(kind, new DateTime(2026, 12, 2), DayOfWeek.Monday);
            var all = log.Concat(Enumerable.Range(0, 12).Select(i => P(byId.Values.ElementAt(i % 3), new DateTime(2026, 12, 1, 8, 0, 0).AddMinutes(4 * i)))).ToList();
            var story = RecapStoryBuilder.Build(all, byId, period, Now);
            Assert.True(story.IsEnough, kind.ToString());
            var kinds = story.Slides.Select(s => s.Kind).ToList();
            // Always in the bands order, the opening first, the summary last.
            Assert.Equal(Order.Where(kinds.Contains), kinds);
            Assert.Equal(RecapSlideKind.Opening, kinds[0]);
            Assert.Equal(RecapSlideKind.Minutes, kinds[1]);
            Assert.Equal(RecapSlideKind.End, kinds[^1]);
            Assert.Contains(RecapSlideKind.Genres, kinds);
            Assert.Contains(RecapSlideKind.Quality, kinds);
            Assert.DoesNotContain(RecapSlideKind.Milestones, kinds); // nothing reached
        }

        // No genre tag: no Top genres. Nothing the library can place: no Sound quality, no Top album.
        foreach (var t in byId.Values) t.Genre = null!;
        var noGenres = RecapStoryBuilder.Build(log, byId, Year2026, Now);
        Assert.DoesNotContain(noGenres.Slides, s => s.Kind == RecapSlideKind.Genres);
        var gone = RecapStoryBuilder.Build(log, new Dictionary<Guid, Track>(), Year2026, Now);
        Assert.True(gone.IsEnough);
        Assert.DoesNotContain(gone.Slides, s => s.Kind is RecapSlideKind.Quality or RecapSlideKind.Album or RecapSlideKind.Genres);
        Assert.Equal(Order.Where(gone.Slides.Select(s => s.Kind).Contains), gone.Slides.Select(s => s.Kind));
    }

    // ── A story like a real one (RecapWide1220Tests' library), with three milestones ──

    private string Cover(string name, SKColor a, SKColor b, int size = 300)
    {
        var path = Path.Combine(_dir, name + ".png");
        if (File.Exists(path)) return path;
        using var bmp = new SKBitmap(size, size);
        using (var c = new SKCanvas(bmp))
        {
            c.Clear(a);
            using var p = new SKPaint { Color = b, IsAntialias = true };
            c.DrawCircle(size * 0.6f, size * 0.45f, size * 0.3f, p);
            c.DrawRect(0, size * 0.75f, size, size * 0.25f, p);
        }
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 90);
        File.WriteAllBytes(path, data.ToArray());
        return path;
    }

    private (RecapStory Story, string Portrait) RealStory(bool milestones = true)
    {
        Track L(string title, string artist, string album, Guid albumId, string genre, string codec, string? cover, int rate = 44100, int bits = 16) => new()
        {
            Id = Guid.NewGuid(), Title = title, Artist = artist, Album = album, AlbumId = albumId, Genre = genre, Codec = codec,
            FilePath = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".flac"), Duration = TimeSpan.FromMinutes(3),
            AlbumArtworkPath = cover, SampleRate = rate, BitsPerSample = bits,
        };
        var a1 = Guid.NewGuid(); var a2 = Guid.NewGuid(); var a3 = Guid.NewGuid(); var a4 = Guid.NewGuid(); var a5 = Guid.NewGuid();
        var tracks = new List<Track>
        {
            L("Cold Hands, Warm Car (Extended Night Version) With A Very Long Subtitle Indeed", "Juice WRLD", "Legends Never Die (Complete Edition With Bonus Tracks)", a1, "Emo Rap; Hip-Hop", "Flac Audio", Cover("legends", new SKColor(200, 60, 90), new SKColor(250, 200, 80)), 96000, 24),
            L("Bandit", "Juice WRLD", "Legends Never Die (Complete Edition With Bonus Tracks)", a1, "Emo Rap", "Flac Audio", Cover("legends", new SKColor(200, 60, 90), new SKColor(250, 200, 80)), 96000, 24),
            L("One Dance", "The Extraordinarily Long Named Orchestra Of The Northern Lights", "Views", a2, "Hip-Hop", "MPEG Version 1 Audio, Layer 3", Cover("views", new SKColor(40, 60, 120), new SKColor(220, 220, 240))),
            L("ساعت‌ها گذشت و من هنوز اینجا منتظر تو هستم", "Shadmehr Aghili", "Tasvir", a3, "Persian Pop", "Flac Audio", Cover("persian", new SKColor(230, 210, 170), new SKColor(120, 60, 40))),
            L("Interstellar", "Nav", "Good Intentions", a4, "Hip-Hop", "MPEG Version 1 Audio, Layer 3", null), // no cover
            L("夜に駆ける", "YOASOBI", "THE BOOK", a5, "J-Pop", "MPEG-4 Audio (aac)", Cover("green", new SKColor(30, 140, 90), new SKColor(240, 240, 100))),
        };
        var byId = tracks.ToDictionary(t => t.Id);
        var log = new List<PlayHistoryEvent>();
        void Add(Track t, DateTime at) => log.Add(P(t, at));
        // The year's first song is gone from the library; an artist with nothing in it ("bloom").
        log.Add(new PlayHistoryEvent { Id = Guid.NewGuid(), TrackId = Guid.NewGuid(), Title = "Gone Song", Artist = "Chase Atlantic", PlayedAtUtc = new DateTime(2026, 1, 1, 0, 5, 0).ToUniversalTime() });
        for (var d = 0; d < 40; d++)
        {
            var day = new DateTime(2026, 1, 2).AddDays(d * 8).AddHours(19 + d % 5);
            Add(tracks[0], day); Add(tracks[0], day.AddMinutes(4)); Add(tracks[3], day.AddMinutes(8));
            if (d % 2 == 0) { Add(tracks[2], day.AddMinutes(12)); log.Add(new PlayHistoryEvent { Id = Guid.NewGuid(), TrackId = Guid.NewGuid(), Title = "Not Enough", Artist = "bloom", PlayedAtUtc = day.AddMinutes(16).ToUniversalTime() }); }
            if (d % 3 == 0) { Add(tracks[4], day.AddMinutes(20)); Add(tracks[5], day.AddMinutes(24)); Add(tracks[1], day.AddMinutes(28)); }
        }
        log.Sort((a, b) => a.PlayedAtUtc.CompareTo(b.PlayedAtUtc));
        var portrait = Cover("portrait", new SKColor(90, 70, 160), new SKColor(250, 220, 200), 400);
        WrapStats? stats = null;
        if (milestones)
        {
            var live = WrapStatsBuilder.Build(log, byId, Year2026, Now);
            stats = new WrapStats
            {
                TotalPlays = live.TotalPlays, TotalMinutes = 123_456, UniqueTracks = 5_210, UniqueArtists = 640,
                TopTracks = live.TopTracks, TopArtists = live.TopArtists, TopAlbums = live.TopAlbums, TopGenres = live.TopGenres,
                PlaysByHour = live.PlaysByHour, Timeline = live.Timeline, ActiveDays = live.ActiveDays, DaysCovered = live.DaysCovered,
                AverageMinutesPerDay = 338, LosslessPercent = live.LosslessPercent, HiResPercent = live.HiResPercent,
            };
        }
        var story = RecapStoryBuilder.Build(log, byId, Year2026, Now, stats, artistImage: n => n == "Juice WRLD" ? portrait : null);
        return (story, portrait);
    }

    private sealed class Holder : IDisposable
    {
        public readonly RecapAssets A;
        public Holder(RecapStory story) => A = new RecapAssets(story, new RecapTexts(story), new SKColor(0xE8, 0x4A, 0x5A));
        public void Dispose() => A.Release();
    }

    private static List<RecapTextBox> Log(RecapAssets a, RecapFrame f, int w, int h, bool reduced = false)
    {
        var log = new List<RecapTextBox>();
        RecapPainter.RenderBitmap(a, f, w, h, reduced, textLog: log).Dispose();
        return log;
    }

    [Fact]
    public void RealStory_HasAllTenSlides_InOrder_WithThreeRings()
    {
        var (story, _) = RealStory();
        Assert.Equal(Order, story.Slides.Select(s => s.Kind));
        Assert.Equal(new long[] { 100_000, 5_000, 500 }, story.Milestones.Select(m => m.Threshold));
        Assert.Equal(73, story.TotalDuration.TotalSeconds);
    }

    [Fact]
    public void Wide_EverySlide_InItsBoxes_OutOfTheControlsBands_PicturesDrawn_AtThreeScreens()
    {
        var (story, _) = RealStory();
        using var h = new Holder(story);
        foreach (var (w, ht) in Screens)
        {
            var stage = RecapPainter.StageRect(w, ht);
            var k = stage.Height / RecapPainter.StageHeight;
            var bandTop = stage.Top + RecapPainter.StageTopBand * k;
            var bandBottom = stage.Bottom - RecapPainter.StageBottomBand * k;
            for (var i = 0; i < story.Slides.Count; i++)
            {
                var kind = story.Slides[i].Kind;
                var log = Log(h.A, new RecapFrame(i, RecapPainter.BuiltPose(story, i)), w, ht);
                Assert.NotEmpty(log);
                foreach (var box in log.Where(b => !b.Text.StartsWith('[')))
                {
                    Assert.True(box.Drawn.Left >= box.Allowed.Left - 2 && box.Drawn.Right <= box.Allowed.Right + 2, $"{w}x{ht} {kind}: \"{box.Text}\" {box.Drawn} outside {box.Allowed}");
                    Assert.True(box.Drawn.Left >= stage.Left - 1 && box.Drawn.Right <= stage.Right + 1, $"{w}x{ht} {kind}: \"{box.Text}\" off the stage");
                    Assert.True(box.Drawn.Top >= bandTop - 1 && box.Drawn.Bottom <= bandBottom + 1, $"{w}x{ht} {kind}: \"{box.Text}\" {box.Drawn} in the controls' band");
                    Assert.InRange(box.Alpha, 0.999f, 1.001f);
                }
                var pictures = log.Where(b => b.Text is "[picture]" or "[placeholder]").ToList();
                switch (kind)
                {
                    case RecapSlideKind.Artists:
                        // A band each, a picture or the placeholder disc each (bloom has none).
                        Assert.Equal(Math.Min(5, story.Artists.Count), pictures.Count);
                        Assert.Contains(pictures, b => b.Text == "[placeholder]");
                        Assert.All(pictures, p => Assert.True(p.Drawn.Top >= bandTop - 1 && p.Drawn.Bottom <= bandBottom + 1));
                        break;
                    case RecapSlideKind.TopArtist or RecapSlideKind.Album:
                        Assert.Equal(5, pictures.Count(b => b.Text == "[picture]")); // five strips, closed
                        Assert.Single(pictures.Select(p => p.Drawn).Distinct());
                        break;
                    case RecapSlideKind.Songs:
                        Assert.Equal(Math.Min(5, story.Songs.Count), pictures.Count);
                        break;
                    case RecapSlideKind.End:
                        Assert.Equal(4, pictures.Count);
                        break;
                }
                if (kind == RecapSlideKind.Milestones)
                {
                    var x = new RecapTexts(story);
                    Assert.Contains(log, b => b.Text == "100,000");
                    Assert.Contains(log, b => b.Text == x.MilestoneLabels[0]);
                    Assert.Equal("minutes listened", x.MilestoneLabels[0]);
                }
            }
        }
    }

    [Fact]
    public void Wide_TopArtistsBands_RunEdgeToEdge_InTheirOwnColours()
    {
        var (story, _) = RealStory();
        using var h = new Holder(story);
        var i = story.IndexOf(RecapSlideKind.Artists);
        using var bmp = RecapPainter.RenderBitmap(h.A, new RecapFrame(i, RecapPainter.BuiltPose(story, i)), 2560, 1080);
        var stage = RecapPainter.StageRect(2560, 1080);
        var k = stage.Height / 720;
        // Band 1's row, at both screen edges: its colour (from the cover of Chase Atlantic's top song, or neutral), not the backdrop.
        var bandMid = (int)(stage.Top + (76 + 36 + 16 + 94.4f / 2) * k);
        var colour = h.A.BandColor(story.Artists[0].ImagePath ?? story.Artists[0].ArtworkPath);
        foreach (var px in new[] { 2, 2557 })
        {
            var p = bmp.GetPixel(px, bandMid);
            Assert.True(Math.Abs(p.Red - colour.Red) + Math.Abs(p.Green - colour.Green) + Math.Abs(p.Blue - colour.Blue) < 12, $"x {px}: {p} vs {colour}");
        }
        // Dark enough for white type: lightness at most a third.
        foreach (var a in story.Artists)
        {
            h.A.BandColor(a.ImagePath ?? a.ArtworkPath).ToHsl(out _, out _, out var l);
            Assert.InRange(l, 0, 34);
        }
    }

    // ── Motion through the real Draw ──

    [Fact]
    public void Motion_TheYearsDigitsRollIntoPlace_OneAfterAnother()
    {
        var (story, _) = RealStory();
        using var h = new Holder(story);
        List<RecapTextBox> Digits(double t) => Log(h.A, new RecapFrame(0, t), 1280, 720).Where(b => b.Text.Length == 1 && char.IsDigit(b.Text[0])).ToList();
        var built = Digits(6000);
        Assert.Equal(new[] { "2", "0", "2", "6" }, built.Select(b => b.Text));
        Assert.All(built, b => Assert.InRange(b.Drawn.Top - b.Allowed.Top, -0.5f, 0.5f));
        // 1000 ms after the first digit starts (swap + 300): digit 0 rolled Open(1000/1500) of nine lines.
        const double t = RecapPainter.WipeSwapMs + 300 + 1000;
        var line = built[0].Allowed.Height;
        var expected = 9 * line * RecapPainter.Open.Ease(1000.0 / 1500);
        var mid = Digits(t);
        // Column 0: the digit at row j sits at top + j * line - offset.
        var col0 = mid.Where(b => Math.Abs(b.Allowed.Left - built[0].Allowed.Left) < 0.5f).ToList();
        Assert.NotEmpty(col0);
        foreach (var b in col0)
        {
            var j = ((b.Text[0] - '0') - 2 - 1 + 10) % 10; // digit 2: row j shows (2 + 1 + j) % 10
            Assert.InRange(b.Drawn.Top, b.Allowed.Top + j * line - expected - 1, b.Allowed.Top + j * line - expected + 1);
        }
        // The last digit starts 330 ms later: it has rolled less.
        var col3 = mid.Where(b => Math.Abs(b.Allowed.Left - built[3].Allowed.Left) < 0.5f).ToList();
        var off3 = col3.Select(b => ((b.Text[0] - '0') - 6 - 1 + 20) % 10 * line - (b.Drawn.Top - b.Allowed.Top)).First();
        Assert.True(off3 < expected - 5, $"last digit {off3} vs first {expected}");
        // Before it starts nothing of it has moved: row 0 ("3" for a 2) at the window.
        var early = Digits(RecapPainter.WipeSwapMs + 250);
        Assert.Contains(early, b => b.Text == "3" && Math.Abs(b.Drawn.Top - b.Allowed.Top) < 0.5f);
    }

    [Fact]
    public void Motion_TheBandsSlideIn_FromAlternatingSides()
    {
        var (story, _) = RealStory();
        using var h = new Holder(story);
        var i = story.IndexOf(RecapSlideKind.Artists);
        RecapTextBox Rank(double t, string n) => Log(h.A, new RecapFrame(i, t), 1920, 1080).First(b => b.Text == n);
        var built1 = Rank(6000, "1");
        var built2 = Rank(6000, "2");
        // Band 0 starts at swap + 300, band 1 90 ms later; each 900 ms on the out-curve, 102 % of the screen.
        const double t = RecapPainter.WipeSwapMs + 300 + 400;
        var k = 1920f / 1280;
        var screenU = 1920 / k;
        var exp1 = -(1 - RecapPainter.Open.Ease(400.0 / 900)) * 1.02 * screenU * k;
        var exp2 = (1 - RecapPainter.Open.Ease(310.0 / 900)) * 1.02 * screenU * k;
        Assert.InRange(Rank(t, "1").Drawn.Left - built1.Drawn.Left, exp1 - 1, exp1 + 1);
        Assert.InRange(Rank(t, "2").Drawn.Left - built2.Drawn.Left, exp2 - 1, exp2 + 1);
        Assert.True(exp1 < -20 && exp2 > 20);
    }

    [Fact]
    public void Motion_TheStripsSlideIn_FromAlternatingSides_AndCloseIntoThePicture()
    {
        var (story, _) = RealStory();
        using var h = new Holder(story);
        var i = story.IndexOf(RecapSlideKind.TopArtist);
        List<RecapTextBox> Strips(double t) => Log(h.A, new RecapFrame(i, t), 1280, 720).Where(b => b.Text == "[picture]").ToList();
        var built = Strips(6000);
        Assert.Equal(5, built.Count);
        var t = RecapPainter.WipeSwapMs + 350 + 500.0;
        var mid = Strips(t);
        for (var s = 0; s < 5; s++)
        {
            var p = RecapPainter.Open.Ease(Math.Clamp((t - (RecapPainter.WipeSwapMs + 350 + s * 80)) / 1000, 0, 1));
            var exp = (1 - p) * 1.04 * 480 * (s % 2 == 0 ? -1 : 1);
            Assert.InRange(mid[s].Drawn.Left - built[s].Drawn.Left, exp - 1, exp + 1);
        }
    }

    [Fact]
    public void Motion_TheBusiestHoursBarGrows_ThroughThePixels()
    {
        var (story, _) = RealStory();
        using var h = new Holder(story);
        var i = story.IndexOf(RecapSlideKind.Minutes);
        var peak = story.PeakHour;
        Assert.InRange(peak, 0, 23);
        int WhiteRun(double t)
        {
            using var bmp = RecapPainter.RenderBitmap(h.A, new RecapFrame(i, t), 1280, 720);
            // The bar's column: the right half's chart (x 668..1216), 24 bars 7 apart.
            const float colW = (1152 - 56) / 2f, bw = (colW - 23 * 7) / 24f;
            var x = (int)(668 + peak * (bw + 7) + bw / 2);
            var run = 0;
            for (var y = 0; y < 720; y++)
            {
                var p = bmp.GetPixel(x, y);
                if (p.Red > 235 && p.Green > 235 && p.Blue > 235) run++;
            }
            return run;
        }
        var full = WhiteRun(6000);
        Assert.InRange(full, 245, 252); // 250 units
        // At 1900 ms the column's entrance is over and the bar (from swap + 700 + 22 ms an hour, 1 s) is mid-flight.
        const double t = 1900;
        var exp = 250 * RecapPainter.Open.Ease((t - (RecapPainter.WipeSwapMs + 700 + peak * 22)) / 1000);
        Assert.InRange(exp, 20, 240);
        Assert.InRange(WhiteRun(t), exp - 3, exp + 3);
        Assert.Equal(0, WhiteRun(RecapPainter.WipeSwapMs + 700 + peak * 22 - 50.0));
    }

    [Fact]
    public void Motion_TheRingsClose_TheSweepThroughThePixels()
    {
        var (story, _) = RealStory();
        using var h = new Holder(story);
        var i = story.IndexOf(RecapSlideKind.Milestones);
        var r = RecapPainter.RingRect(0, 3);
        var radius = (RecapPainter.RingSize - RecapPainter.RingStroke) / 2 - 1;
        bool WhiteAt(SKBitmap bmp, double deg)
        {
            var a = (deg - 90) * Math.PI / 180;
            var p = bmp.GetPixel((int)Math.Round(r.MidX + radius * Math.Cos(a)), (int)Math.Round(r.MidY + radius * Math.Sin(a)));
            return p.Red > 170 && p.Green > 170 && p.Blue > 170; // the arc (white, the ring still fading in), not the faint track
        }
        using (var built = RecapPainter.RenderBitmap(h.A, new RecapFrame(i, 6000), 1280, 720))
            foreach (var deg in new[] { 10.0, 90, 180, 270, 350 }) Assert.True(WhiteAt(built, deg), $"built {deg}");
        var t = RecapPainter.WipeSwapMs + 600 + 300.0;
        var sweep = 360 * RecapPainter.Open.Ease(300.0 / 1500);
        using var mid = RecapPainter.RenderBitmap(h.A, new RecapFrame(i, t), 1280, 720);
        Assert.True(WhiteAt(mid, sweep * 0.5), $"inside the sweep {sweep}");
        Assert.False(WhiteAt(mid, Math.Min(355, sweep + 25)), $"past the sweep {sweep}");
    }

    [Fact]
    public void Motion_TheChange_EachBandCoversItsRowAtItsMiddle_NothingAtTheEnds_TheSlidesSwapUnderIt()
    {
        var (story, _) = RealStory();
        using var h = new Holder(story);
        const int w = 640, ht = 360;
        for (var to = 1; to < story.Slides.Count; to++)
        {
            var colour = h.A.WipeColor(to);
            for (var band = 0; band < 5; band++)
            {
                using var bmp = RecapPainter.RenderBitmap(h.A, new RecapFrame(to, RecapPainter.WipeBandMs / 2 + band * RecapPainter.WipeStaggerMs, to - 1, 3000), w, ht);
                var y = (int)((band * 0.2 + 0.1) * ht);
                foreach (var x in new[] { 0, w / 4, w / 2, 3 * w / 4, w - 1 })
                {
                    var p = bmp.GetPixel(x, y);
                    Assert.True(Math.Abs(p.Red - colour.Red) + Math.Abs(p.Green - colour.Green) + Math.Abs(p.Blue - colour.Blue) < 6,
                        $"{story.Slides[to].Kind} band {band} at {x}: {p} vs {colour}");
                }
            }
            // Its first frame is the slide before, its last the slide alone.
            using (var last = RecapPainter.RenderBitmap(h.A, new RecapFrame(to - 1, 3000, to - 2, 0), w, ht))
            using (var first = RecapPainter.RenderBitmap(h.A, new RecapFrame(to, 0, to - 1, 3000), w, ht))
                Assert.Equal(0, Differing(last, first));
            using (var end = RecapPainter.RenderBitmap(h.A, new RecapFrame(to, RecapPainter.WideChangeMs, to - 1, 3000), w, ht))
            using (var alone = RecapPainter.RenderBitmap(h.A, new RecapFrame(to, RecapPainter.WideChangeMs), w, ht))
                Assert.Equal(0, Differing(end, alone));
        }
        Assert.Equal(1.01f * -1, RecapPainter.WipeBandX(0.001, 0)!.Value, 2);
        Assert.Null(RecapPainter.WipeBandX(0, 0));
        Assert.Null(RecapPainter.WipeBandX(RecapPainter.WideChangeMs, 4));
        Assert.Equal(0f, RecapPainter.WipeBandX(RecapPainter.WipeBandMs / 2 + 100, 2)!.Value);
        Assert.True(RecapPainter.WipeBandX(100, 1) > 0); // the second band comes from the right
    }

    [Fact]
    public void ReducedMotion_APlainCrossFade_NoSweep_TheNewSlideBuilt()
    {
        var (story, _) = RealStory();
        using var h = new Holder(story);
        var i = story.IndexOf(RecapSlideKind.Artists);
        var built = Log(h.A, new RecapFrame(i, 6000), 1280, 720, reduced: true).Where(b => !b.Text.StartsWith('[')).ToList();
        // Reduced: the bands do not slide; each fades in in its place (as today's reduced entrances).
        var mid = Log(h.A, new RecapFrame(i, 1200, i - 1, 3000), 1280, 720, reduced: true);
        foreach (var b in built.Where(b => b.Text is "1" or "5"))
        {
            var m = mid.First(x => x.Text == b.Text && Math.Abs(x.Drawn.Left - b.Drawn.Left) < 0.5f && Math.Abs(x.Drawn.Top - b.Drawn.Top) < 0.5f);
            if (b.Text == "5") Assert.InRange(m.Alpha, 0.05f, 0.95f);
            else Assert.InRange(m.Alpha, 0.999f, 1.001f);
        }
        using var bmp = RecapPainter.RenderBitmap(h.A, new RecapFrame(i, 150, i - 1, 3000), 1280, 720, reduced: true);
        var colour = h.A.WipeColor(i);
        var y = 36;
        var same = Enumerable.Range(0, 32).Select(k => bmp.GetPixel(k * 40, y)).Count(p => Math.Abs(p.Red - colour.Red) + Math.Abs(p.Green - colour.Green) + Math.Abs(p.Blue - colour.Blue) < 6);
        Assert.True(same < 32, "no sweep band across the top row");
        // Reduced, the year is in place at once (no roll), fading in.
        var year = Log(h.A, new RecapFrame(0, 1200), 1280, 720, reduced: true).Where(b => b.Text.Length == 1 && char.IsDigit(b.Text[0])).ToList();
        Assert.Equal(new[] { "2", "0", "2", "6" }, year.Select(b => b.Text));
    }

    /// <summary>12-20d: the portrait layout is gone; a portrait or square area (a window on a
    /// rotated screen) gets the same slides, the 1280 x 720 stage fitted and centred, its backdrop
    /// over the whole area: every word in its box, nothing outside the stage or the area, the
    /// corners the backdrop, every moment of a change drawable.</summary>
    [Fact]
    public void PortraitAndSquare_EverySlide_TheStageFittedAndCentred_NothingCutNothingOutside()
    {
        var (story, _) = RealStory();
        using var h = new Holder(story);
        var x = new RecapTexts(story);
        foreach (var (w, ht) in new[] { (1080, 1920), (1000, 1000) })
        {
            var stage = RecapPainter.StageRect(w, ht);
            Assert.InRange(stage.Left, -0.5f, 0.5f); // as wide as the area
            Assert.InRange(stage.MidY, ht / 2f - 0.5f, ht / 2f + 0.5f); // centred
            foreach (var kind in Order)
            {
                var i = story.IndexOf(kind);
                Assert.True(i >= 0, kind.ToString());
                var log = new List<RecapTextBox>();
                using (var bmp = RecapPainter.RenderBitmap(h.A, new RecapFrame(i, RecapPainter.BuiltPose(story, i)), w, ht, textLog: log))
                {
                    foreach (var (px, py) in new[] { (1, 1), (w - 2, 1), (1, ht - 2), (w - 2, ht - 2) })
                    {
                        var p = bmp.GetPixel(px, py);
                        Assert.False(p.Red == 0x11 && p.Green == 0x11 && p.Blue == 0x11, $"{w}x{ht} {kind} corner {px},{py} is bare");
                    }
                }
                Assert.NotEmpty(log);
                foreach (var b in log)
                {
                    Assert.True(b.Drawn.Left >= b.Allowed.Left - 2 && b.Drawn.Right <= b.Allowed.Right + 2, $"{w}x{ht} {kind}: \"{b.Text}\" {b.Drawn} outside {b.Allowed}");
                    Assert.True(b.Drawn.Left >= stage.Left - 1 && b.Drawn.Right <= stage.Right + 1
                        && b.Drawn.Top >= stage.Top - 1 && b.Drawn.Bottom <= stage.Bottom + 1, $"{w}x{ht} {kind}: \"{b.Text}\" {b.Drawn} off the stage {stage}");
                    Assert.InRange(b.Alpha, 0.999f, 1.001f);
                }
                if (kind == RecapSlideKind.Milestones)
                {
                    Assert.Contains(log, b => b.Text == x.MilestonesTitle);
                    Assert.Contains(log, b => b.Text == "100,000");
                }
                if (kind == RecapSlideKind.Minutes)
                {
                    Assert.Contains(log, b => b.Text == x.PlaysByHour);
                    Assert.Contains(log, b => b.Text == x.PeakTitle);
                }
                if (i > 0)
                    foreach (var t in new[] { 0.0, 410, 900 })
                        RecapPainter.RenderBitmap(h.A, new RecapFrame(i, t, i - 1, 5000), w, ht).Dispose();
            }
        }
    }

    // ── Exports (12-20d): what the user saves is what the screen shows ──

    /// <summary>
    /// A saved image is the slide built: at <see cref="RecapPainter.BuiltPose"/> every entrance is
    /// over, so every word, picture, bar and ring sits exactly where it sits at the slide's very
    /// end (no half-risen title, half-closed ring, half-grown bar or half-rolled digit). Only what
    /// moves for the whole slide (the backdrop's pan, the opening's rows, the bands' running
    /// names) may differ. A moment inside the entrances does differ: the check can see one.
    /// </summary>
    [Fact]
    public void Export_BuiltPose_EveryEntranceIsOver_AsAtTheSlidesEnd()
    {
        var (story, _) = RealStory();
        using var h = new Holder(story);
        static List<string> Shape(List<RecapTextBox> log) => log
            .Select(b => $"{b.Text} {Math.Round(b.Drawn.Left)} {Math.Round(b.Drawn.Top)} {Math.Round(b.Drawn.Right)} {Math.Round(b.Drawn.Bottom)} {Math.Round(b.Alpha, 3)}")
            .OrderBy(t => t, StringComparer.Ordinal).ToList();
        foreach (var kind in Order)
        {
            var i = story.IndexOf(kind);
            var built = RecapPainter.BuiltPose(story, i);
            var end = story.Slides[i].Duration.TotalMilliseconds;
            Assert.True(built < end, $"{kind}: the built pose comes before the slide's end");
            var atBuilt = Shape(Log(h.A, new RecapFrame(i, built), 1920, 1080));
            var atEnd = Shape(Log(h.A, new RecapFrame(i, end), 1920, 1080));
            Assert.Equal(atEnd, atBuilt);
            Assert.NotEqual(atEnd, Shape(Log(h.A, new RecapFrame(i, 1500), 1920, 1080)));
            if (kind == RecapSlideKind.Milestones)
                Assert.Equal(3, atBuilt.Count(t => t.StartsWith("[ring 360]", StringComparison.Ordinal)));
            if (kind == RecapSlideKind.Minutes)
                Assert.Equal(24, atBuilt.Count(t => t.StartsWith("[bar]", StringComparison.Ordinal)));
        }
        // The image export draws exactly that moment, at 1920 x 1080.
        var s = story.IndexOf(RecapSlideKind.Songs);
        using var png = SKBitmap.Decode(RecapPainter.RenderPng(h.A, s));
        using var saved = png.Copy(SKColorType.Rgba8888);
        using var drawn = RecapPainter.RenderBitmap(h.A, new RecapFrame(s, RecapPainter.BuiltPose(story, s)), 1920, 1080);
        Assert.Equal((1920, 1080), (saved.Width, saved.Height));
        Assert.Equal(0, Differing(saved, drawn));
    }

    /// <summary>
    /// The pictures made once at the screen's size (backdrops, the opening's rows, the bands'
    /// running names) are kept per size. An export at 1920 x 1080 while the window shows the story
    /// at 2560 x 1440 draws with its own set: the window's pictures are the same objects after
    /// it, none freed (before 12-20d the export would have gone through the window's set, which
    /// keeps one size only: it threw the window's away under its render thread and the window
    /// made them again, a stutter, as the control below shows).
    /// </summary>
    [Fact]
    public void Export_LeavesTheWindowsPicturesAsTheyAre()
    {
        var (story, _) = RealStory();
        using var h = new Holder(story);
        using var screen = new SKBitmap(new SKImageInfo(2560, 1440, SKColorType.Rgba8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(screen);
        var opening = story.IndexOf(RecapSlideKind.Opening);
        var artists = story.IndexOf(RecapSlideKind.Artists);
        void Window()
        {
            RecapPainter.Draw(canvas, h.A, new RecapFrame(opening, 2000), 2560, 1440);
            RecapPainter.Draw(canvas, h.A, new RecapFrame(artists, 2000, artists - 1, 6000), 2560, 1440);
            Thread.Sleep(300); // the next slide's backdrop, made ahead, lands
        }
        Window();
        var windows = h.A.Live.Snapshot();
        Assert.True(windows.Count >= 5, $"rows, running names and backdrops at 2560 x 1440: {windows.Count}");

        // Every image and frames of a video at 1920 x 1080, each with its own set, as the exports do.
        using (var pictures = h.A.NewPictures())
        {
            for (var i = 0; i < story.Slides.Count; i++) RecapPainter.RenderPng(h.A, i, pictures: pictures);
            using var frame = new SKBitmap(new SKImageInfo(1920, 1080, SKColorType.Rgba8888, SKAlphaType.Premul));
            using var vc = new SKCanvas(frame);
            var schedule = new RecapVideoSchedule(story.Slides.Select(x => x.Duration).ToList());
            for (var k = 0; k < schedule.FrameCount; k += 15)
                RecapPainter.Draw(vc, h.A, schedule.FrameAt(k), 1920, 1080, pictures: pictures);
            Assert.True(pictures.Count > 0);
        }
        var after = h.A.Live.Snapshot();
        Assert.Equal(windows.Count, after.Count);
        Assert.All(windows, img => Assert.Contains(after, a => ReferenceEquals(a, img)));
        Assert.All(after, img => Assert.NotEqual(IntPtr.Zero, img.Handle));
        // Drawing on goes on with them: nothing made again.
        RecapPainter.Draw(canvas, h.A, new RecapFrame(artists, 2100, artists - 1, 6000), 2560, 1440);
        Thread.Sleep(100);
        Assert.All(h.A.Live.Snapshot(), img => Assert.Contains(windows, w => ReferenceEquals(w, img)));

        // The control: the same 1920 x 1080 frame through the window's own set replaces its pictures.
        RecapPainter.Draw(canvas, h.A, new RecapFrame(opening, 2000), 1920, 1080);
        Assert.Contains(windows, img => img.Handle == IntPtr.Zero);
    }

    /// <summary>Every slide built at three screens, three moments of its entrance and four of the
    /// change into it, written when NOCTIS_RECAP_PNG names a folder (for the eye).</summary>
    [Fact]
    public void Pictures_ForTheEye()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_RECAP_PNG");
        if (string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        var (story, _) = RealStory();
        using var h = new Holder(story);
        void Save(SKBitmap bmp, string name)
        {
            using (bmp)
            using (var img = SKImage.FromBitmap(bmp))
            using (var data = img.Encode(SKEncodedImageFormat.Png, 90))
                File.WriteAllBytes(Path.Combine(dir, name), data.ToArray());
        }
        for (var i = 0; i < story.Slides.Count; i++)
        {
            var kind = story.Slides[i].Kind;
            foreach (var (w, ht) in Screens)
                Save(RecapPainter.RenderBitmap(h.A, new RecapFrame(i, RecapPainter.BuiltPose(story, i)), w, ht), $"b_{i:00}_{kind}_{w}x{ht}.png");
            foreach (var t in new[] { 1000.0, 1400, 1900 })
                Save(RecapPainter.RenderBitmap(h.A, new RecapFrame(i, t), 960, 540), $"b_{i:00}_{kind}_t{t}.png");
            if (i > 0)
                foreach (var t in new[] { 200.0, 420, 600, 850 })
                    Save(RecapPainter.RenderBitmap(h.A, new RecapFrame(i, t, i - 1, 4000), 960, 540), $"b_{i:00}_{kind}_wipe{t}.png");
        }
        Save(RecapPainter.RenderBitmap(h.A, new RecapFrame(story.IndexOf(RecapSlideKind.Milestones), 7000), 540, 960), "b_portrait_Milestones.png");
        Save(RecapPainter.RenderBitmap(h.A, new RecapFrame(story.IndexOf(RecapSlideKind.Minutes), 7000), 540, 960), "b_portrait_Minutes.png");
    }

    private static int Differing(SKBitmap a, SKBitmap b)
    {
        var pa = a.Pixels; var pb = b.Pixels;
        var n = 0;
        for (var i = 0; i < pa.Length; i++)
            if (Math.Abs(pa[i].Red - pb[i].Red) + Math.Abs(pa[i].Green - pb[i].Green) + Math.Abs(pa[i].Blue - pb[i].Blue) > 6) n++;
        return n;
    }

    /// <summary>Seen live 12-20: with ten covers the opening's second and third rows showed the same
    /// covers in the same places. The first and third rows (same drift) never share a cover in a
    /// column, and the middle row runs another order, for every wall size.</summary>
    [Fact]
    public void OpeningRows_NeverShowTheSameCoversInTwoRows()
    {
        for (var count = 2; count <= 15; count++)
        {
            for (var k = -40; k <= 40; k++)
            {
                var first = RecapAssets.OpeningCoverIndex(0, k, count);
                var third = RecapAssets.OpeningCoverIndex(2, k, count);
                Assert.InRange(first, 0, count - 1);
                Assert.InRange(third, 0, count - 1);
                Assert.True(first != third, $"{count} covers, place {k}: rows 1 and 3 both show cover {first}");
            }
            if (count < 3) continue;
            // The middle row starts five places on (it drifts from -1250): whatever its start, its
            // run of covers is not the first or third row's run.
            for (var shift = 0; shift < count; shift++)
            {
                var middle = Enumerable.Range(0, count).Select(k => RecapAssets.OpeningCoverIndex(1, k + shift, count)).ToArray();
                foreach (var row in new[] { 0, 2 })
                {
                    var other = Enumerable.Range(0, count).Select(k => RecapAssets.OpeningCoverIndex(row, k, count)).ToArray();
                    Assert.False(middle.SequenceEqual(other), $"{count} covers, shift {shift}: the middle row equals row {row + 1}");
                }
            }
        }
        Assert.Equal(0, RecapAssets.OpeningCoverIndex(1, 3, 0));
    }

    // ── Cost ──

    /// <summary>Each slide's frame and the change's at 2560 x 1440 (raster, the screen's own format),
    /// mid-motion; written for the report. Fails above 12 ms (best tenth of 90 frames) for a slide alone,
    /// 20 ms on GitHub's machines: the End slide is 9.2 ms on the owner's PC and 13.3 to 15.3 ms there.</summary>
    [Fact]
    public void FrameCost_EverySlideAndTheChange_At2560x1440()
    {
        var (story, _) = RealStory();
        using var h = new Holder(story);
        const int w = 2560, ht = 1440;
        using var bitmap = new SKBitmap(new SKImageInfo(w, ht, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(bitmap);
        var frames = new List<(string Name, Func<double, RecapFrame> F, bool Gate)>();
        for (var i = 0; i < story.Slides.Count; i++)
        {
            var s = i;
            frames.Add((story.Slides[i].Kind.ToString(), t => new RecapFrame(s, 900 + t), true));
        }
        frames.Add(("change Songs>Album (sweep)", t => new RecapFrame(5, t % RecapPainter.WideChangeMs, 4, 4000), false));
        frames.Add(("change Opening>Minutes (sweep)", t => new RecapFrame(1, t % RecapPainter.WideChangeMs, 0, 4000), false));
        var slow = new List<string>();
        var limit = Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" ? 20 : 12;
        foreach (var (name, frame, gate) in frames)
        {
            for (var k = 0; k < 10; k++) RecapPainter.Draw(canvas, h.A, frame(k * 16.7), w, ht);
            var times = new List<double>();
            var sw = new Stopwatch();
            for (var k = 0; k < 90; k++)
            {
                sw.Restart();
                RecapPainter.Draw(canvas, h.A, frame(k * 16.7), w, ht);
                canvas.Flush();
                times.Add(sw.Elapsed.TotalMilliseconds);
            }
            times.Sort();
            _out.WriteLine($"BANDS FRAME COST {name} {w}x{ht}: best tenth {times[9]:0.00} ms, median {times[45]:0.00} ms, p90 {times[81]:0.00} ms");
            // The gate reads the best tenth: what the drawing costs, not how busy the machine is
            // (the median sat at 12.0 in a run beside 600 other tests and 10.4 alone).
            if (gate && times[9] > limit) slow.Add($"{name} {times[9]:0.0} ms");
        }
        Assert.True(slow.Count == 0, string.Join(", ", slow));
    }
}
