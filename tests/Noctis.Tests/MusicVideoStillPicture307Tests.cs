using Noctis.Models;
using Noctis.Services.YouTube;
using SkiaSharp;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #307 ("Video mode kinda sucks"): the automatic match was sometimes a still picture,
/// "Frank Ocean - Skyline To" (CtkUJb22oSQ) on the artist's own channel. Its storyboard (the
/// preview tiles yt-dlp lists) shows the same picture again and again; the automatic match now
/// reads it and passes a still over for the next candidate. Sheets here are drawn with SkiaSharp
/// and encoded as JPEG like YouTube's (48 x 27 tiles, 10 x 10). All offline.
/// </summary>
public class MusicVideoStillPicture307Tests : IDisposable
{
    private const int W = 48, H = 27, R = 10, C = 10;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "noctis-mvstill-" + Guid.NewGuid().ToString("N")[..8]);

    public MusicVideoStillPicture307Tests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    // ── Sheets ──

    /// <summary>A 10 x 10 sheet: <paramref name="draw"/> paints tile k (0..99) in its own 48 x 27
    /// box; tiles at or past <paramref name="tiles"/> stay black, like the end of a short video.</summary>
    private static byte[] Sheet(Action<SKCanvas, int> draw, int tiles = R * C, int noise = 0, int quality = 60)
    {
        using var bmp = new SKBitmap(W * C, H * R, SKColorType.Rgba8888, SKAlphaType.Opaque);
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(SKColors.Black);
            for (var k = 0; k < tiles; k++)
            {
                canvas.Save();
                canvas.ClipRect(SKRect.Create(k % C * W, k / C * H, W, H));
                canvas.Translate(k % C * W, k / C * H);
                draw(canvas, k);
                canvas.Restore();
            }
        }
        if (noise > 0)
        {
            var rnd = new Random(7);
            for (var y = 0; y < bmp.Height; y++)
            for (var x = 0; x < bmp.Width; x++)
            {
                var p = bmp.GetPixel(x, y);
                var d = rnd.Next(-noise, noise + 1);
                bmp.SetPixel(x, y, new SKColor(Clamp(p.Red + d), Clamp(p.Green + d), Clamp(p.Blue + d)));
            }
        }
        using var image = SKImage.FromBitmap(bmp);
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, quality);
        return data.ToArray();

        static byte Clamp(int v) => (byte)Math.Clamp(v, 0, 255);
    }

    /// <summary>A cover: a gradient, a disc and a block, the same in every tile.</summary>
    private static void Cover(SKCanvas c, int k)
    {
        using var shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(W, H),
            new[] { new SKColor(40, 60, 120), new SKColor(200, 120, 60) }, SKShaderTileMode.Clamp);
        using var bg = new SKPaint { Shader = shader };
        c.DrawRect(0, 0, W, H, bg);
        using var p = new SKPaint { Color = new SKColor(230, 230, 210), IsAntialias = true };
        c.DrawCircle(16, 13, 8, p);
        p.Color = new SKColor(20, 20, 20);
        c.DrawRect(30, 6, 12, 14, p);
    }

    /// <summary>A scene that changes every tile: a moving disc over a shifting background.</summary>
    private static void Scene(SKCanvas c, int k)
    {
        c.Clear(new SKColor((byte)(30 + k * 37 % 120), (byte)(40 + k * 53 % 90), (byte)(60 + k * 29 % 100)));
        using var p = new SKPaint { Color = new SKColor(240, 200, (byte)(k * 41 % 255)), IsAntialias = true };
        c.DrawCircle(k * 11 % W, 6 + k * 7 % 16, 7, p);
    }

    private static StillPictureReading Read(byte[]? sheet, int realTiles = R * C) =>
        StillPictureCheck.Classify(sheet, W, H, R, C, realTiles);

    // ── The check ──

    [Fact]
    public void AStill_IsStill() => Assert.Equal(StillPictureVerdict.Still, Read(Sheet(Cover)).Verdict);

    [Fact]
    public void AStill_WithNoiseAndRoughJpeg_IsStill()
    {
        var reading = Read(Sheet(Cover, noise: 6, quality: 35));
        Assert.Equal(StillPictureVerdict.Still, reading.Verdict);
    }

    [Fact]
    public void AStill_ThatFadesIn_IsStill()
    {
        // Black, dark, then the cover: two changed pairs, as the measured "Official Audio" uploads.
        var reading = Read(Sheet((c, k) =>
        {
            Cover(c, k);
            if (k < 2) c.DrawColor(new SKColor(0, 0, 0, (byte)(k == 0 ? 255 : 140)));
        }));
        Assert.Equal(StillPictureVerdict.Still, reading.Verdict);
        Assert.InRange(reading.ChangedPairs, 1, StillPictureCheck.MaxChangedPairsForStill);
    }

    [Fact]
    public void AMovingVideo_IsMoving() => Assert.Equal(StillPictureVerdict.Moving, Read(Sheet(Scene)).Verdict);

    [Fact]
    public void ALyricVideo_OnlyALineChanging_IsMoving_ThroughTheBlocks()
    {
        // A still background and one short line of "text" that changes every tile: too small to
        // move the whole tile's mean past the threshold, but its block changes a lot.
        var reading = Read(Sheet((c, k) =>
        {
            Cover(c, k);
            using var p = new SKPaint { Color = SKColors.White };
            c.DrawRect(4 + k % 4 * 9, 21, 4 + k % 2 * 2, 2, p);
        }));
        Assert.Equal(StillPictureVerdict.Moving, reading.Verdict);
        Assert.True(reading.MaxMean < StillPictureCheck.MeanThreshold, reading.ToString());
        Assert.True(reading.MaxBlock > StillPictureCheck.BlockThreshold, reading.ToString());
    }

    [Fact]
    public void Letterboxed_TheBarsChangeNothing()
    {
        void Bars(SKCanvas c)
        {
            using var black = new SKPaint { Color = SKColors.Black };
            c.DrawRect(0, 0, W, 5, black);
            c.DrawRect(0, H - 5, W, 5, black);
        }
        Assert.Equal(StillPictureVerdict.Moving, Read(Sheet((c, k) => { Scene(c, k); Bars(c); })).Verdict);
        Assert.Equal(StillPictureVerdict.Still, Read(Sheet((c, k) => { Cover(c, k); Bars(c); })).Verdict);
    }

    [Fact]
    public void AShortVideo_OnlyItsRealTilesAreRead()
    {
        var still = Read(Sheet(Cover, tiles: 37), realTiles: 37);
        Assert.Equal(StillPictureVerdict.Still, still.Verdict);
        Assert.Equal(37, still.Tiles);
        var moving = Read(Sheet(Scene, tiles: 37), realTiles: 37);
        Assert.Equal(StillPictureVerdict.Moving, moving.Verdict);
        Assert.Equal(37, moving.Tiles);
    }

    [Fact]
    public void AStillStart_ThenMoving_IsMoving_WhenTheLaterSheetsAreRead()
    {
        var first = Sheet(Cover);
        var later = Sheet(Scene);
        Assert.Equal(StillPictureVerdict.Still, Read(first).Verdict);
        var reading = StillPictureCheck.Classify(new (byte[]?, int)[] { (first, 100), (later, 100), (later, 100) }, W, H, R, C);
        Assert.Equal(StillPictureVerdict.Moving, reading.Verdict);
    }

    [Fact]
    public void Broken_IsUnknown()
    {
        Assert.Equal(StillPictureVerdict.Unknown, Read(new byte[] { 1, 2, 3, 4 }).Verdict);
        Assert.Equal(StillPictureVerdict.Unknown, Read(null).Verdict);
        Assert.Equal(StillPictureVerdict.Unknown, Read(Sheet(Cover), realTiles: 3).Verdict); // too few tiles
        Assert.Equal(StillPictureVerdict.Unknown, StillPictureCheck.Classify(Sheet(Cover), 480, 270, 10, 10, 100).Verdict); // tiles bigger than the sheet
    }

    // ── Parsing ──

    [Fact]
    public void Storyboard_TheSmallestIsKept_FlatResultsHaveNone()
    {
        const string page = """
            {"id":"CtkUJb22oSQ","title":"Frank Ocean - Skyline To","channel":"Blonded","duration":185,"formats":[
             {"format_id":"sb2","format_note":"storyboard","width":80,"height":45,"rows":10,"columns":10,"fps":0.508,"fragments":[{"url":"https://i.ytimg.com/sb/CtkUJb22oSQ/storyboard3_L1/M0.jpg?sqp=x","duration":185.0}]},
             {"format_id":"sb3","format_note":"storyboard","width":48,"height":27,"rows":10,"columns":10,"fps":0.5405,"fragments":[{"url":"https://i.ytimg.com/sb/CtkUJb22oSQ/storyboard3_L0/default.jpg?sqp=y","duration":185.0}]},
             {"format_id":"137","format_note":"1080p","width":1920,"height":1080}]}
            """;
        var info = YtDlpParsing.ParseVideoInfos(page.ReplaceLineEndings(" ")).Single();
        Assert.NotNull(info.Storyboard);
        Assert.Equal((48, 27, 10, 10), (info.Storyboard!.TileWidth, info.Storyboard.TileHeight, info.Storyboard.Rows, info.Storyboard.Columns));
        Assert.Equal(100, info.Storyboard.RealTiles(info.Storyboard.Sheets.Single()));
        Assert.Contains("storyboard3_L0", info.Storyboard.Sheets[0].Url);

        var flat = YtDlpParsing.ParseVideoInfos("""{"id":"CtkUJb22oSQ","title":"Frank Ocean - Skyline To","duration":185}""").Single();
        Assert.Null(flat.Storyboard);

        var none = YtDlpParsing.ParseVideoInfos("""{"id":"CtkUJb22oSQ","title":"x","formats":[{"format_id":"sb0","format_note":"storyboard","width":48,"height":27,"rows":10,"columns":10,"fragments":[{"url":"http://evil.example/a.jpg"}]}]}""").Single();
        Assert.Same(YouTubeStoryboard.None, none.Storyboard); // a sheet off YouTube's image host is not read
    }

    [Fact]
    public void RealTiles_TheLastSheetIsFilledUpToTheEnd()
    {
        var sb = new YouTubeStoryboard(80, 45, 10, 10, 0.504, new[] { new YouTubeStoryboardSheet("https://i.ytimg.com/a", 198.4), new YouTubeStoryboardSheet("https://i.ytimg.com/b", 55.6) });
        Assert.Equal(100, sb.RealTiles(sb.Sheets[0]));
        Assert.Equal(29, sb.RealTiles(sb.Sheets[1]));
    }

    // ── The automatic match ──

    private sealed class PictureSource : IYouTubeVideoSource
    {
        public List<YouTubeVideoInfo> Results { get; } = new();
        public Dictionary<string, byte[]?> Sheets { get; } = new();
        public bool StoryboardInResults { get; set; }
        public List<string> Searches { get; } = new();
        public List<string> InfoCalls { get; } = new();
        public List<string> SheetCalls { get; } = new();
        public List<string> ResolveCalls { get; } = new();
        /// <summary>Holds every page read until it completes (null: none held).</summary>
        public Task? PageGate { get; set; }
        public Action<CancellationToken>? OnSheet { get; set; }
        public bool IsAvailable => true;

        public static YouTubeStoryboard BoardFor(string id) =>
            new(W, H, R, C, 0.5, new[] { new YouTubeStoryboardSheet($"https://i.ytimg.com/sb/{id}/storyboard3_L0/default.jpg", 200) });

        public Task<IReadOnlyList<YouTubeVideoInfo>> SearchAsync(string query, int count, CancellationToken ct)
        {
            Searches.Add(query);
            return Task.FromResult<IReadOnlyList<YouTubeVideoInfo>>(StoryboardInResults
                ? Results.Select(r => r with { Storyboard = BoardFor(r.Id) }).ToList()
                : Results.ToList());
        }

        public async Task<YouTubeVideoInfo?> GetInfoAsync(string url, CancellationToken ct)
        {
            var id = YouTubeLinks.TryGetVideoId(url)!;
            InfoCalls.Add(id);
            if (PageGate is { } gate) await gate;
            var r = Results.FirstOrDefault(v => v.Id == id);
            return r is null ? null : r with { Storyboard = BoardFor(id) };
        }

        public Task<string> ResolveStreamUrlAsync(string videoId, int maxHeight, CancellationToken ct)
        {
            ResolveCalls.Add(videoId);
            return Task.FromResult($"https://rr1---sn-x.googlevideo.com/videoplayback?expire=1795679982&id={videoId}");
        }

        public Task<byte[]?> GetStoryboardSheetAsync(string url, CancellationToken ct)
        {
            var id = url.Split('/')[4];
            SheetCalls.Add(id);
            OnSheet?.Invoke(ct);
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(Sheets.GetValueOrDefault(id));
        }
    }

    private static readonly string[] Ids = { "stillAAAAA1", "movingBBBB2", "stillCCCCC3", "stillDDDDD4", "stillEEEEE5" };

    /// <summary>Candidates best first: the artist's verified upload, then other official-looking uploads.</summary>
    private static PictureSource Source(params byte[]?[] sheets)
    {
        var s = new PictureSource();
        for (var i = 0; i < sheets.Length; i++)
        {
            s.Results.Add(i == 0
                ? new YouTubeVideoInfo(Ids[i], "Artist - Song", "Artist", 210, 5_000_000, true)
                : new YouTubeVideoInfo(Ids[i], "Artist - Song (Official Music Video)", "Channel " + i, 210 + i, 10_000 - i));
            s.Sheets[Ids[i]] = sheets[i];
        }
        return s;
    }

    private static Track Song() => new()
    {
        Id = Guid.NewGuid(), Title = "Song", Artist = "Artist", Duration = TimeSpan.FromSeconds(210),
        FilePath = @"C:\Music\Artist\Song.flac",
    };

    private MusicVideoStreamService Service(PictureSource source) =>
        new(source, new MusicVideoChoiceStore(Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".json")));

    private static readonly byte[] Still = Sheet(Cover);
    private static readonly byte[] Moving = Sheet(Scene);

    // Discord 12-18 ("loading times are way slower now at first"): the picture's page read and the
    // stream address are two runs of 4 to 5 s each; they run side by side.
    [Fact]
    public async Task TheStreamAddress_IsAskedForWhileThePictureIsRead_AndOnlyOnce()
    {
        var source = Source(Moving);
        var gate = new TaskCompletionSource();
        source.PageGate = gate.Task;
        var service = Service(source);
        var lookup = service.FindForTrackAsync(Song(), autoFind: true, CancellationToken.None);
        Assert.False(lookup.IsCompleted);
        Assert.Equal(new[] { Ids[0] }, source.InfoCalls);    // the page read is still out
        Assert.Equal(new[] { Ids[0] }, source.ResolveCalls); // and the address is on its way
        gate.SetResult();
        Assert.Equal(Ids[0], (await lookup)?.VideoId);
        Assert.Equal(new[] { Ids[0] }, source.ResolveCalls);
    }

    [Fact]
    public async Task TheBestIsAStill_TheNextIsTaken()
    {
        var source = Source(Still, Moving);
        var service = Service(source);
        var track = Song();
        Assert.Equal(Ids[0], MusicVideoMatcher.PickBest(source.Results, "Artist", "Song", 210)?.Id); // the still was the pick before
        var stream = await service.FindForTrackAsync(track, autoFind: true, CancellationToken.None);
        Assert.Equal(Ids[1], stream?.VideoId);
        Assert.Equal(Ids[1], service.GetChoice(track)?.VideoId);
        Assert.Equal(new[] { Ids[0], Ids[1] }, source.InfoCalls);
        Assert.Equal(new[] { Ids[0], Ids[1] }, source.SheetCalls);
    }

    [Fact]
    public async Task EveryCandidateIsAStill_NoVideoIsRemembered()
    {
        var source = Source(Still, Still);
        var service = Service(source);
        var track = Song();
        Assert.Null(await service.FindForTrackAsync(track, autoFind: true, CancellationToken.None));
        var choice = service.GetChoice(track);
        Assert.Equal(MusicVideoChoiceKind.NoVideo, choice?.Kind);
        Assert.Equal(MusicVideoChoiceSource.Auto, choice?.Source);
        // Remembered: the next play does not search again.
        Assert.Null(await service.FindForTrackAsync(track, autoFind: true, CancellationToken.None));
        Assert.Single(source.Searches);
    }

    [Theory]
    [InlineData(false)] // no sheet (offline, no storyboard)
    [InlineData(true)]  // a sheet that does not decode
    public async Task Unknown_TakesTheBestAsBefore(bool broken)
    {
        var source = Source(broken ? new byte[] { 1, 2, 3 } : null, Moving);
        var stream = await Service(source).FindForTrackAsync(Song(), autoFind: true, CancellationToken.None);
        Assert.Equal(Ids[0], stream?.VideoId);
        Assert.Single(source.SheetCalls);
    }

    [Fact]
    public async Task TheStoryboardInHand_IsNotReadAgain()
    {
        var source = Source(Still, Moving);
        source.StoryboardInResults = true;
        var stream = await Service(source).FindForTrackAsync(Song(), autoFind: true, CancellationToken.None);
        Assert.Equal(Ids[1], stream?.VideoId);
        Assert.Empty(source.InfoCalls);
    }

    [Fact]
    public async Task AUsersVideo_IsNeverChecked()
    {
        var source = Source(Still, Moving);
        var service = Service(source);
        var track = Song();
        service.SetUserVideo(track, source.Results[0]);
        var stream = await service.FindForTrackAsync(track, autoFind: true, CancellationToken.None);
        Assert.Equal(Ids[0], stream?.VideoId);
        Assert.True(stream!.IsUserChoice);
        Assert.Empty(source.Searches);
        Assert.Empty(source.InfoCalls);
        Assert.Empty(source.SheetCalls);
    }

    [Fact]
    public async Task AtMost_MaxPictureChecks_AreRead()
    {
        var source = Source(Still, Still, Still, Still, Still);
        var service = Service(source);
        var track = Song();
        Assert.Equal(5, MusicVideoMatcher.Candidates(source.Results, "Artist", "Song", 210).Count);
        Assert.Null(await service.FindForTrackAsync(track, autoFind: true, CancellationToken.None));
        Assert.Equal(MusicVideoStreamService.MaxPictureChecks, source.SheetCalls.Count);
        Assert.Equal(MusicVideoStreamService.MaxPictureChecks, source.InfoCalls.Count);
        Assert.Equal(MusicVideoChoiceKind.NoVideo, service.GetChoice(track)?.Kind);
    }

    [Fact]
    public async Task Cancellation_IsHonoured_AndNothingIsRemembered()
    {
        using var cts = new CancellationTokenSource();
        var source = Source(Still, Moving);
        source.OnSheet = _ => cts.Cancel();
        var service = Service(source);
        var track = Song();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.FindForTrackAsync(track, autoFind: true, cts.Token));
        Assert.Null(service.GetChoice(track));
        Assert.Single(source.SheetCalls);
    }

    [Fact]
    public async Task AnOlderAutomaticMatch_IsSearchedAgain_AndItsStillDropped()
    {
        var source = Source(Still, Moving);
        var store = new MusicVideoChoiceStore(Path.Combine(_dir, "old.json"));
        var track = Song();
        store.Set(new MusicVideoChoice
        {
            TrackKey = MusicVideoChoiceStore.KeyFor(track.Id), Kind = MusicVideoChoiceKind.Video, Source = MusicVideoChoiceSource.Auto,
            VideoId = Ids[0], UpdatedUtc = DateTime.UtcNow, MatcherVersion = MusicVideoMatcher.Version - 1,
        });
        var service = new MusicVideoStreamService(source, store);
        var stream = await service.FindForTrackAsync(track, autoFind: true, CancellationToken.None);
        Assert.Single(source.Searches);
        Assert.Equal(Ids[1], stream?.VideoId);
        Assert.Equal(MusicVideoMatcher.Version, store.Get(track.Id)?.MatcherVersion);
    }
}
