using System.Diagnostics;
using Avalonia.Headless.XUnit;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using SkiaSharp;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-20b "Wrapped" slides: the wide layout a landscape screen gets (backdrops edge to edge, the
/// slide on a 1280 x 720 stage, nothing in the bands the window's controls use), the plain words,
/// the artwork every slide finds, and the motion through the real Draw path.
/// </summary>
[Collection("Localization")]
public class RecapWide1220Tests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"recap_wide_{Guid.NewGuid():N}");

    public RecapWide1220Tests(ITestOutputHelper output)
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

    private sealed record Lib(List<Track> Tracks, Dictionary<Guid, Track> ById, string Portrait);

    /// <summary>A library like a real one: long titles and names, a Persian title, an album without
    /// a cover, one artist with a picture, the others without.</summary>
    private Lib Library()
    {
        Track T(string title, string artist, string album, Guid albumId, string genre, string codec, string ext, string? cover,
            int rate = 44100, int bits = 16) => new()
        {
            Id = Guid.NewGuid(), Title = title, Artist = artist, Album = album, AlbumId = albumId, Genre = genre,
            Codec = codec, FilePath = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ext), Duration = TimeSpan.FromMinutes(3),
            AlbumArtworkPath = cover, SampleRate = rate, BitsPerSample = bits,
        };
        var a1 = Guid.NewGuid(); var a2 = Guid.NewGuid(); var a3 = Guid.NewGuid(); var a4 = Guid.NewGuid(); var a5 = Guid.NewGuid();
        var a6 = Guid.NewGuid();
        var c1 = Cover("legends", new SKColor(200, 60, 90), new SKColor(250, 200, 80));
        var c2 = Cover("views", new SKColor(40, 60, 120), new SKColor(220, 220, 240));
        var c3 = Cover("persian", new SKColor(230, 210, 170), new SKColor(120, 60, 40));
        var c4 = Cover("phantom", new SKColor(20, 20, 30), new SKColor(140, 40, 200));
        var c6 = Cover("green", new SKColor(30, 140, 90), new SKColor(240, 240, 100));
        var tracks = new List<Track>
        {
            T("Cold Hands, Warm Car (Extended Night Version) With A Very Long Subtitle Indeed", "Juice WRLD", "Legends Never Die (Complete Edition With Bonus Tracks)", a1, "Emo Rap; Hip-Hop", "Flac Audio", ".flac", c1, 96000, 24),
            T("Bandit", "Juice WRLD", "Legends Never Die (Complete Edition With Bonus Tracks)", a1, "Emo Rap", "Flac Audio", ".flac", c1, 96000, 24),
            T("Wishing Well", "Juice WRLD", "Legends Never Die (Complete Edition With Bonus Tracks)", a1, "Emo Rap", "Flac Audio", ".flac", c1, 96000, 24),
            T("One Dance", "The Extraordinarily Long Named Orchestra Of The Northern Lights", "Views", a2, "Hip-Hop", "MPEG Version 1 Audio, Layer 3", ".mp3", c2),
            T("Controlla", "The Extraordinarily Long Named Orchestra Of The Northern Lights", "Views", a2, "Hip-Hop", "MPEG Version 1 Audio, Layer 3", ".mp3", c2),
            T("ساعت‌ها گذشت و من هنوز اینجا منتظر تو هستم", "Shadmehr Aghili", "Tasvir", a3, "Persian Pop", "Flac Audio", ".flac", c3),
            T("Into It", "Chase Atlantic", "Phases", a4, "Alternative R&B", "MPEG-4 Audio (alac)", ".m4a", c4),
            T("Interstellar", "Nav", "Good Intentions", a5, "Hip-Hop", "MPEG Version 1 Audio, Layer 3", ".mp3", null), // album without a cover
            T("夜に駆ける", "YOASOBI", "THE BOOK", a6, "J-Pop", "MPEG-4 Audio (aac)", ".m4a", c6),
        };
        var portrait = Cover("portrait-juice", new SKColor(90, 70, 160), new SKColor(250, 220, 200), 400);
        return new Lib(tracks, tracks.ToDictionary(t => t.Id), portrait);
    }

    private static PlayHistoryEvent Play(Guid id, string title, string artist, DateTime local) => new()
    {
        Id = Guid.NewGuid(), TrackId = id, Title = title, Artist = artist, PlayedAtUtc = local.ToUniversalTime(),
    };

    /// <summary>
    /// 2025 then 2026. The owner's log (12-20): most of 2026's plays carry ids the library no longer
    /// has after the music moved; the top songs ("ANGELS", Chase Atlantic) and the year's first song
    /// are gone from the library, and one artist ("bloom") has nothing left in it at all.
    /// </summary>
    private List<PlayHistoryEvent> Listening(Lib lib)
    {
        Track S(string start) => lib.Tracks.First(t => t.Title.StartsWith(start, StringComparison.Ordinal));
        var log = new List<PlayHistoryEvent>();
        void Add(Track t, DateTime at) => log.Add(Play(t.Id, t.Title, t.Artist, at));
        for (var m = 1; m <= 12; m++)
        {
            var d = new DateTime(2025, m, 1, 0, 30, 0);
            Add(S("Cold Hands"), d); Add(S("Bandit"), d.AddMinutes(4)); Add(S("One Dance"), d.AddMinutes(8));
        }
        var angels = Guid.NewGuid();
        var notEnough = Guid.NewGuid();
        // The year's first song: gone from the library.
        log.Add(Play(Guid.NewGuid(), "Bad and Dangerous (feat. Rozei)", "Chase Atlantic", new DateTime(2026, 1, 1, 0, 5, 0)));
        for (var d = 0; d < 40; d++)
        {
            var day = new DateTime(2026, 1, 2).AddDays(d * 8).AddHours(23);
            log.Add(Play(angels, "ANGELS", "Chase Atlantic", day));
            log.Add(Play(angels, "ANGELS", "Chase Atlantic", day.AddMinutes(4)));
            Add(S("Cold Hands"), day.AddMinutes(8));
            Add(S("ساعت"), day.AddMinutes(12));
            if (d % 2 == 0)
            {
                Add(S("One Dance"), day.AddMinutes(16));
                log.Add(Play(notEnough, "Not Enough", "bloom", day.AddMinutes(20)));
            }
            if (d % 3 == 0) { Add(S("Into It"), day.AddMinutes(24)); Add(S("Interstellar"), day.AddMinutes(28)); }
            if (d % 4 == 0) { Add(S("夜に駆ける"), day.AddMinutes(32)); Add(S("Controlla"), day.AddMinutes(36)); Add(S("Wishing Well"), day.AddMinutes(40)); }
        }
        log.Sort((a, b) => a.PlayedAtUtc.CompareTo(b.PlayedAtUtc));
        return log;
    }

    private (RecapStory Story, Lib Lib) Story()
    {
        var lib = Library();
        var story = RecapStoryBuilder.Build(Listening(lib), lib.ById, Year2026, Now,
            artistImage: name => name == "Juice WRLD" ? lib.Portrait : null);
        return (story, lib);
    }

    private sealed class AssetsHolder : IDisposable
    {
        public readonly RecapAssets A;
        public AssetsHolder(RecapStory story) => A = new RecapAssets(story, new RecapTexts(story), new SKColor(0xE8, 0x4A, 0x5A));
        public void Dispose() => A.Release();
    }

    // ── Artwork ──

    [Fact]
    public void SongsTheLibraryLost_TakeTheirArtistsCover_SoTopSongsAndFirstSongShowAPicture()
    {
        var (story, lib) = Story();
        var chase = lib.Tracks.First(t => t.Artist == "Chase Atlantic").AlbumArtworkPath;

        Assert.Equal("ANGELS", story.Songs[0].Title);
        Assert.Equal(chase, story.Songs[0].ArtworkPath); // was null: an empty box on Top songs
        Assert.Equal("Bad and Dangerous (feat. Rozei)", story.FirstSong!.Title);
        Assert.Equal(chase, story.FirstSong.ArtworkPath); // was null: Time listened's cover and backdrop
        Assert.Equal(chase, story.Slides[story.IndexOf(RecapSlideKind.Minutes)].ArtworkPath);
        // An artist whose plays the library can't place still shows their cover when no picture.
        Assert.Equal(chase, story.Artists.First(a => a.Name == "Chase Atlantic").ArtworkPath);
        // Nothing of "bloom" is left in the library: no cover to borrow (the placeholder draws).
        var bloom = story.Songs.FirstOrDefault(s => s.Artist == "bloom");
        if (bloom != null) Assert.Null(bloom.ArtworkPath);
        // A song the library still has keeps its own cover.
        var kept = story.Songs.First(s => s.Title.StartsWith("Cold Hands", StringComparison.Ordinal));
        Assert.Equal(lib.Tracks[0].AlbumArtworkPath, kept.ArtworkPath);
    }

    [Fact]
    public void ASavedYear_TakesTheAlbumCoverTheLibraryHasNow_NotTheOneItWasSavedWith()
    {
        var lib = Library();
        var log = Listening(lib);
        var live = WrapStatsBuilder.Build(log, lib.ById, Year2026, Now);
        var gone = Path.Combine(_dir, "regrouped-album-that-no-longer-exists.jpg");
        var saved = new WrapStats
        {
            TotalPlays = live.TotalPlays, UniqueTracks = live.UniqueTracks, TotalMinutes = live.TotalMinutes,
            TopTracks = live.TopTracks, TopArtists = live.TopArtists, TopGenres = live.TopGenres, PlaysByHour = live.PlaysByHour,
            Timeline = live.Timeline,
            TopAlbums = live.TopAlbums.Select(a => new WrapEntry { Name = a.Name, Subtitle = a.Subtitle, Plays = a.Plays, ArtworkPath = gone, Share = a.Share }).ToList(),
        };
        var story = RecapStoryBuilder.Build(log, lib.ById, Year2026, Now, saved);
        Assert.NotNull(story.Album);
        Assert.NotEqual(gone, story.Album!.ArtworkPath);
        Assert.True(File.Exists(story.Album.ArtworkPath), story.Album.ArtworkPath);
        // The wall keeps only covers that can be read: no empty tile on the opening.
        using var h = new AssetsHolder(story);
        Assert.DoesNotContain(gone, h.A.Wall);
        Assert.All(h.A.Wall, p => Assert.NotNull(h.A.Image(p)));
    }

    [Fact]
    public void AMissingPicture_IsATileInTheSlidesColours_NotAnEmptyBox()
    {
        var (story, _) = Story();
        using var h = new AssetsHolder(story);
        using var bmp = new SKBitmap(new SKImageInfo(200, 200, SKColorType.Rgba8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(SKColors.Black);
        using (var ctx = new RecapPainter.Ctx(canvas, h.A, false, null))
        {
            ctx.Look = new RecapLook(new SKColor(120, 40, 160), new SKColor(20, 6, 30), new SKColor(250, 200, 120));
            ctx.Picture(null, SKRect.Create(0, 0, 200, 200), 0, false, "bloom");
        }
        canvas.Flush();
        var corner = bmp.GetPixel(4, 4);
        var far = bmp.GetPixel(196, 196);
        Assert.True(corner.Red > 140 && corner.Blue > 180, $"top left is the wash, lighter: {corner}");
        Assert.True(far.Red < 40 && far.Blue < 50, $"bottom right is the deep colour: {far}");
    }

    // ── Wide layout ──

    [Fact]
    public void Wide_EverySlide_KeepsItsWordsInTheirBoxes_AndOutOfTheControlsBands_AtThreeScreens()
    {
        var (story, _) = Story();
        AssertWideInside(story);
    }

    // On the UI thread: a language switch notifies the controls other tests left bound.
    [AvaloniaFact]
    public void Wide_RightToLeftAndJapanese_StayInside()
    {
        var (story, _) = Story();
        foreach (var culture in new[] { "fa", "ja" })
        {
            try
            {
                Loc.Instance.SetCulture(culture);
                AssertWideInside(RecapStoryBuilder.Build(Listening(Library()), Library().ById, Year2026, Now));
            }
            finally { Loc.Instance.SetCulture("en"); }
        }
        _ = story;
    }

    private void AssertWideInside(RecapStory story)
    {
        using var h = new AssetsHolder(story);
        foreach (var (w, ht) in Screens)
        {
            var stage = RecapPainter.StageRect(w, ht);
            var k = stage.Height / RecapPainter.StageHeight;
            var bandTop = stage.Top + RecapPainter.StageTopBand * k;
            var bandBottom = stage.Bottom - RecapPainter.StageBottomBand * k;
            for (var i = 0; i < story.Slides.Count; i++)
            {
                var kind = story.Slides[i].Kind;
                var log = new List<RecapTextBox>();
                using var bmp = RecapPainter.RenderBitmap(h.A, new RecapFrame(i, RecapPainter.BuiltPose(story, i)), w, ht, textLog: log);
                Assert.NotEmpty(log);
                foreach (var box in log)
                {
                    Assert.True(box.Drawn.Left >= box.Allowed.Left - 2 && box.Drawn.Right <= box.Allowed.Right + 2,
                        $"{w}x{ht} {kind}: \"{box.Text}\" {box.Drawn} outside {box.Allowed}");
                    Assert.True(box.Drawn.Left >= stage.Left - 1 && box.Drawn.Right <= stage.Right + 1,
                        $"{w}x{ht} {kind}: \"{box.Text}\" {box.Drawn} off the stage");
                    Assert.True(box.Drawn.Top >= bandTop - 1 && box.Drawn.Bottom <= bandBottom + 1,
                        $"{w}x{ht} {kind}: \"{box.Text}\" {box.Drawn} in the controls' band ({bandTop}..{bandBottom})");
                }
                // Built: everything at full opacity.
                Assert.All(log, b => Assert.InRange(b.Alpha, 0.999f, 1.001f));
                // Pictures: the slides that show artwork draw it (the story has a cover for each).
                if (kind is RecapSlideKind.Minutes or RecapSlideKind.Songs or RecapSlideKind.Album or RecapSlideKind.TopArtist
                    or RecapSlideKind.Artists or RecapSlideKind.Genres or RecapSlideKind.When)
                    Assert.Contains(log, b => b.Text == "[picture]");
            }
        }
    }

    [Fact]
    public void Wide_BackdropCoversTheWholeScreen_AtEveryAspect()
    {
        var (story, _) = Story();
        using var h = new AssetsHolder(story);
        foreach (var (w, ht) in Screens.Append((3440, 1440)))
        for (var i = 0; i < story.Slides.Count; i++)
        {
            using var bmp = RecapPainter.RenderBitmap(h.A, new RecapFrame(i, RecapPainter.BuiltPose(story, i)), w, ht);
            // The far corners are the slide's backdrop, not the plain dark fill under it.
            foreach (var (x, y) in new[] { (1, 1), (w - 2, 1), (1, ht - 2), (w - 2, ht - 2), (w / 2, 2) })
            {
                var p = bmp.GetPixel(x, y);
                Assert.False(p.Red == 0x11 && p.Green == 0x11 && p.Blue == 0x11, $"{w}x{ht} slide {story.Slides[i].Kind} corner {x},{y} is bare");
            }
        }
    }

    [Fact]
    public void Wide_HasNoLabelNorChrome_PortraitKeepsThem()
    {
        var (story, _) = Story();
        using var h = new AssetsHolder(story);
        var chrome = new RecapChrome(new double[story.Slides.Count], false, false, 0);
        var label = new RecapTexts(story).Label;
        var wide = new List<RecapTextBox>();
        RecapPainter.RenderBitmap(h.A, new RecapFrame(1, 6000), 1920, 1080, chrome: chrome, textLog: wide).Dispose();
        Assert.DoesNotContain(wide, b => b.Text == label);
        var tall = new List<RecapTextBox>();
        RecapPainter.RenderBitmap(h.A, new RecapFrame(1, 6000), 1080, 1920, chrome: chrome, textLog: tall).Dispose();
        Assert.Contains(tall, b => b.Text == label);
    }

    [Fact]
    public void PlainWords_TheOpeningSaysTheYearAndTheName_NoCuteLines()
    {
        var (story, _) = Story();
        var x = new RecapTexts(story);
        using var h = new AssetsHolder(story);
        var log = new List<RecapTextBox>();
        RecapPainter.RenderBitmap(h.A, new RecapFrame(0, 4000), 1920, 1080, textLog: log).Dispose();
        var texts = log.Select(b => b.Text).ToList();
        Assert.Contains("2026", texts);
        Assert.Contains(x.Name, texts);
        Assert.Contains(x.Range, texts);
        Assert.Equal("Most played at 11 PM", x.PeakTitle);
        Assert.Equal("Top genres", x.GenresTitle);
        Assert.Equal("Top artists", x.ArtistsTitle);
        Assert.Equal("Minutes listened", x.MinutesLabel);
        Assert.Equal("Lossless", x.LosslessLine);
        Assert.StartsWith("Compared with ", x.CompareTitle);
        Assert.Contains(story.Slides, sl => sl.Kind == RecapSlideKind.Compare);
        foreach (var gone in new[] { "Recap.SoFar", "Recap.Night", "Recap.CloseBehind", "Recap.WithYouSince", "Recap.SoundsTitle", "Recap.MoreThanLastTime" })
            Assert.Equal(gone, Loc.T(gone)); // the key is gone: Loc gives the key back
    }

    // ── Motion ──

    [Fact]
    public void Wide_TheYearRisesAndFadesIn_ThroughTheRealDraw()
    {
        var (story, _) = Story();
        using var h = new AssetsHolder(story);
        RecapTextBox Year(double t)
        {
            var log = new List<RecapTextBox>();
            RecapPainter.RenderBitmap(h.A, new RecapFrame(0, t), 1920, 1080, textLog: log).Dispose();
            return log.First(b => b.Text == "2026");
        }
        var built = Year(4000);
        var samples = new[] { 400.0, 650, 900, 1150, 1400 }.Select(Year).ToList();
        for (var i = 0; i < samples.Count; i++)
        {
            Assert.True(samples[i].Alpha > 0 && samples[i].Alpha < 1, $"alpha at sample {i}: {samples[i].Alpha}");
            Assert.True(samples[i].Drawn.Top > built.Drawn.Top, $"still below its place at sample {i}");
            if (i > 0)
            {
                Assert.True(samples[i].Alpha > samples[i - 1].Alpha, "the alpha only grows");
                Assert.True(samples[i].Drawn.Top < samples[i - 1].Drawn.Top, "it only rises");
            }
        }
        Assert.Equal(1f, built.Alpha, 3);
    }

    [Fact]
    public void Wide_NothingJumps_AtTheHandOverOrTheEndOfAChange_AndTheFirstFrameIsDark()
    {
        var (story, _) = Story();
        using var h = new AssetsHolder(story);
        const int w = 640, ht = 360;
        foreach (var reduced in new[] { false, true })
        for (var i = 1; i < story.Slides.Count; i++)
        {
            var before = 2500.0;
            using var last = RecapPainter.RenderBitmap(h.A, new RecapFrame(i - 1, before), w, ht, reduced);
            using var first = RecapPainter.RenderBitmap(h.A, new RecapFrame(i, 0, i - 1, before), w, ht, reduced);
            Assert.True(Differing(last, first) == 0, $"{story.Slides[i].Kind}: the first frame of the change differs from the last before it");

            var end = RecapPainter.TransitionMs(reduced);
            using var inChange = RecapPainter.RenderBitmap(h.A, new RecapFrame(i, end, i - 1, before), w, ht, reduced);
            using var settled = RecapPainter.RenderBitmap(h.A, new RecapFrame(i, end), w, ht, reduced);
            Assert.True(Differing(inChange, settled) == 0, $"{story.Slides[i].Kind}: the change's end differs from the slide alone");
        }
        using var start = RecapPainter.RenderBitmap(h.A, new RecapFrame(0, 0), w, ht);
        Assert.All(start.Pixels, p => Assert.True(p.Red == 0x11 && p.Green == 0x11 && p.Blue == 0x11));
    }

    [Fact]
    public void Wide_AChange_TheOldTitleLeavesSideways_TheNewComesInLater_ReducedOnlyFades()
    {
        var (story, _) = Story();
        using var h = new AssetsHolder(story);
        var x = new RecapTexts(story);
        var genres = story.IndexOf(RecapSlideKind.Genres);
        var artists = story.IndexOf(RecapSlideKind.Artists);
        List<RecapTextBox> At(double t, bool reduced = false)
        {
            var log = new List<RecapTextBox>();
            RecapPainter.RenderBitmap(h.A, new RecapFrame(artists, t, genres, 6000), 1920, 1080, reduced, textLog: log).Dispose();
            return log;
        }
        var oldBuilt = new List<RecapTextBox>();
        RecapPainter.RenderBitmap(h.A, new RecapFrame(genres, 6000), 1920, 1080, textLog: oldBuilt).Dispose();
        var oldLeft = oldBuilt.First(b => b.Text == x.GenresTitle).Drawn.Left;

        var mid = At(240);
        var leaving = mid.First(b => b.Text == x.GenresTitle);
        Assert.True(leaving.Drawn.Left < oldLeft - 5, "the old title moves left");
        Assert.InRange(leaving.Alpha, 0.05f, 0.97f);
        Assert.DoesNotContain(At(350), b => b.Text == x.GenresTitle); // gone after the exit
        var coming = At(450).First(b => b.Text == x.ArtistsTitle);
        var cameIn = At(3000).First(b => b.Text == x.ArtistsTitle);
        Assert.InRange(coming.Alpha, 0.05f, 0.95f);
        Assert.True(coming.Drawn.Left > cameIn.Drawn.Left, "the new title comes in from the right");

        var faded = At(150, reduced: true);
        var oldR = faded.First(b => b.Text == x.GenresTitle);
        Assert.Equal(oldLeft, oldR.Drawn.Left, 1);
        Assert.InRange(oldR.Alpha, 0.4f, 0.6f);
    }

    [Fact]
    public void Wide_TheMinutesCountUp_EasingOut()
    {
        var (story, _) = Story();
        using var h = new AssetsHolder(story);
        var x = new RecapTexts(story);
        var i = story.IndexOf(RecapSlideKind.Minutes);
        double ValueAt(double t)
        {
            var log = new List<RecapTextBox>();
            RecapPainter.RenderBitmap(h.A, new RecapFrame(i, t), 1920, 1080, textLog: log).Dispose();
            var shown = log.Select(b => b.Text).First(s => s.Length > 0 && s.All(c => char.IsDigit(c) || c == ','));
            return double.Parse(shown.Replace(",", ""));
        }
        var total = story.Stats.TotalMinutes;
        var quarter = ValueAt(450 + 1900 * 0.25);
        var half = ValueAt(450 + 1900 * 0.5);
        Assert.InRange(quarter, total * 0.4, total * 0.8); // ease-out: well past a quarter after a quarter of the time
        Assert.True(half > quarter && half < total);
        Assert.Equal(total, ValueAt(4000));
        _ = x;
    }

    private static int Differing(SKBitmap a, SKBitmap b)
    {
        var pa = a.Pixels; var pb = b.Pixels;
        var n = 0;
        for (var i = 0; i < pa.Length; i++)
            if (Math.Abs(pa[i].Red - pb[i].Red) + Math.Abs(pa[i].Green - pb[i].Green) + Math.Abs(pa[i].Blue - pb[i].Blue) > 6) n++;
        return n;
    }

    // ── Cost and pictures for the eye ──

    /// <summary>Not a pass / fail: a wide frame's cost at 2560 x 1440, for the report.</summary>
    [Fact]
    public void Wide_FrameCost_At2560x1440_IsMeasured()
    {
        var (story, _) = Story();
        using var h = new AssetsHolder(story);
        const int w = 2560, ht = 1440;
        using var bitmap = new SKBitmap(new SKImageInfo(w, ht, SKColorType.Bgra8888, SKAlphaType.Premul)); // the screen's own format
        using var canvas = new SKCanvas(bitmap);
        foreach (var (name, frame) in new (string, Func<double, RecapFrame>)[]
        {
            ("Opening", t => new RecapFrame(0, 500 + t)),
            ("Songs", t => new RecapFrame(story.IndexOf(RecapSlideKind.Songs), 500 + t)),
            ("When", t => new RecapFrame(story.IndexOf(RecapSlideKind.When), 500 + t)),
            ("change Opening>Minutes", t => new RecapFrame(1, t % 1000, 0, 3500)),
        })
        {
            for (var k = 0; k < 10; k++) RecapPainter.Draw(canvas, h.A, frame(k), w, ht);
            var times = new List<double>();
            var sw = new Stopwatch();
            for (var k = 0; k < 120; k++)
            {
                sw.Restart();
                RecapPainter.Draw(canvas, h.A, frame(k * 16.7), w, ht);
                canvas.Flush();
                times.Add(sw.Elapsed.TotalMilliseconds);
            }
            times.Sort();
            _out.WriteLine($"WIDE FRAME COST {name} {w}x{ht}: median {times[60]:0.00} ms, p90 {times[108]:0.00} ms");
        }
        // The backdrop alone: one stretched image per frame (two during a change).
        foreach (var (name, image) in new[] { ("plate", h.A.WideBackground(story.IndexOf(RecapSlideKind.Songs))!), ("wall", h.A.WallImage!) })
        {
            var times = new List<double>();
            var sw = new Stopwatch();
            using var ctx = new RecapPainter.Ctx(canvas, h.A, false, null);
            var dest = SKRect.Create(-100, -60, w + 200, ht + 120);
            for (var k = 0; k < 60; k++)
            {
                sw.Restart();
                ctx.Image(image, dest);
                canvas.Flush();
                times.Add(sw.Elapsed.TotalMilliseconds);
            }
            times.Sort();
            _out.WriteLine($"WIDE BACKDROP COST {name} {image.Width}x{image.Height} -> {w}x{ht}: median {times[30]:0.00} ms");
        }
    }

    /// <summary>Writes every slide (built and mid-change) at three screens when NOCTIS_RECAP_PNG names a folder.</summary>
    // On the UI thread: a language switch notifies the controls other tests left bound.
    [AvaloniaFact]
    public void Wide_Pictures_ForTheEye()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_RECAP_PNG");
        if (string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        var (story, _) = Story();
        using var h = new AssetsHolder(story);
        for (var i = 0; i < story.Slides.Count; i++)
            Save(RecapPainter.RenderBitmap(h.A, new RecapFrame(i, RecapPainter.BuiltPose(story, i)), 540, 960), $"portrait_{i:00}_{story.Slides[i].Kind}.png");
        foreach (var (w, ht) in Screens)
        for (var i = 0; i < story.Slides.Count; i++)
        {
            Save(RecapPainter.RenderBitmap(h.A, new RecapFrame(i, RecapPainter.BuiltPose(story, i)), w, ht), $"{w}x{ht}_{i:00}_{story.Slides[i].Kind}.png");
            if (i > 0 && w == 1920)
                Save(RecapPainter.RenderBitmap(h.A, new RecapFrame(i, 520, i - 1, 5000), w, ht), $"{w}x{ht}_{i:00}_{story.Slides[i].Kind}_change.png");
        }
        foreach (var culture in new[] { "fa" })
        {
            try
            {
                Loc.Instance.SetCulture(culture);
                var lib = Library();
                var s2 = RecapStoryBuilder.Build(Listening(lib), lib.ById, Year2026, Now);
                using var h2 = new AssetsHolder(s2);
                for (var i = 0; i < s2.Slides.Count; i++)
                    Save(RecapPainter.RenderBitmap(h2.A, new RecapFrame(i, RecapPainter.BuiltPose(s2, i)), 1920, 1080), $"{culture}_1920x1080_{i:00}_{s2.Slides[i].Kind}.png");
            }
            finally { Loc.Instance.SetCulture("en"); }
        }

        void Save(SKBitmap bmp, string name)
        {
            using (bmp)
            using (var img = SKImage.FromBitmap(bmp))
            using (var data = img.Encode(SKEncodedImageFormat.Png, 90))
                File.WriteAllBytes(Path.Combine(dir, name), data.ToArray());
        }
    }
}
