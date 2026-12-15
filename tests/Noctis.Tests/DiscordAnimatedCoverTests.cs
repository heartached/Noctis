using System.Diagnostics;
using Noctis.Models;
using Noctis.Services;
using Noctis.Services.Loon;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// "Animated Artwork on Discord" (owner 12-13): an album's loop becomes a small GIF, the relay
/// serves it, and the card gets its link. Measured that day against the live relay and Discord's
/// image proxy: the relay lists image/png, image/jpeg and image/webp and ends the connection over
/// image/gif; a GIF labelled image/png came back from the proxy as image/gif with all 225 frames;
/// an animated WebP came back as one frame. ffmpeg is faked here, bar one test that runs the
/// real one when it is installed.
/// </summary>
public class DiscordAnimatedCoverTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", "discord-motion-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly ITestOutputHelper _o;

    public DiscordAnimatedCoverTests(ITestOutputHelper o)
    {
        _o = o;
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private string Folder => Path.Combine(_root, "discord_covers");

    private string NewLoop(string name = "loop.mp4", int bytes = 64)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllBytes(path, new byte[bytes]);
        return path;
    }

    // ── The relay ──

    [Fact]
    public void TheLiveRelaysHello_ListsItsContentTypes_AndGifIsNotOne()
    {
        // The frame LoonMessageDecodingTests holds, captured from noctis-loon.duckdns.org.
        const string hello =
            "0AAC010A1F68747470733A2F2F6E6F637469732D6C6F6F6E2E6475636B646E732E6F7267" +
            "121671654A717A71384E64476473495F464C4A6964714A411A408D6932D4E98DF14F4639" +
            "1434101AAA58F04FBA1C9981C30EB7C69322A32733B81BE9AF1939DF26FBF85ED002C25E" +
            "ABF005BD41E21B396CBAFE0F9C632BDC381A222F0880800410808080201A09696D616765" +
            "2F706E671A0A696D6167652F6A7065671A0A696D6167652F7765627020901C";
        var accepted = LoonMessageCodec.DecodeServerMessage(Convert.FromHexString(hello)).Hello!.Constraints.AcceptedContentTypes;

        Assert.Equal(new[] { "image/png", "image/jpeg", "image/webp" }, accepted);
        // So the GIF goes out labelled PNG there (the relay passes the bytes on unread).
        Assert.Equal("image/png", LoonClient.MotionContentType(accepted));
    }

    [Fact]
    public void MotionContentType_IsGifWhereTheRelayTakesIt_AndNothingWhereItTakesNeither()
    {
        Assert.Equal("image/gif", LoonClient.MotionContentType(new[] { "image/png", "IMAGE/GIF" }));
        Assert.Equal("image/png", LoonClient.MotionContentType(new[] { "image/jpeg", "image/png" }));
        Assert.Null(LoonClient.MotionContentType(new[] { "image/jpeg" }));
        Assert.Null(LoonClient.MotionContentType(Array.Empty<string>()));
    }

    [Theory]
    [InlineData("motion/1a2b-3c/abc123.gif", "abc123.gif")]
    [InlineData("motion/v0/ABC.GIF", "ABC.GIF")]
    [InlineData("motion/abc123.gif", null)]              // no version segment: not a link this client makes
    [InlineData("motion/v0/abc123.png", null)]           // only GIFs
    [InlineData("motion/v0/sub/abc123.gif", null)]       // deeper than anything made
    [InlineData("motion/v0/../abc123.gif", null)]
    [InlineData("motion/../artwork/x.gif", null)]
    [InlineData("motion/v0/..\\..\\secret.gif", null)]
    [InlineData("motion/v0/C:evil.gif", null)]
    [InlineData("motion/v0/", null)]
    [InlineData("artwork/v0/abc123.gif", null)]
    [InlineData("", null)]
    public void ResolveMotionPath_OnlyAGifDirectlyInTheFolder(string request, string? expectedFile)
    {
        var resolved = LoonClient.ResolveMotionPath(Folder, request);
        Assert.Equal(expectedFile is null ? null : Path.Combine(Path.GetFullPath(Folder), expectedFile), resolved);
        Assert.Null(LoonClient.ResolveMotionPath(null, request));
    }

    [Fact]
    public void WithoutAConnection_ThereIsNoMotionLink()
    {
        Directory.CreateDirectory(Folder);
        var gif = Path.Combine(Folder, "abc.gif");
        File.WriteAllBytes(gif, "GIF89a"u8.ToArray());
        using var loon = new LoonClient(Path.Combine(_root, "artwork"), null, Folder);
        Assert.Null(loon.GetMotionUrl(gif));
    }

    // ── Making the GIF ──

    /// <summary>ffmpeg faked: each run writes its output file with the next size in the list.</summary>
    private sealed class FakeFfmpeg(params long[] gifSizes)
    {
        public readonly List<IReadOnlyList<string>> Runs = new();
        public int RawExit;
        public TaskCompletionSource? Gate;
        private int _gif;

        public async Task<int> Run(string exe, IReadOnlyList<string> args, TimeSpan allowed, CancellationToken ct)
        {
            lock (Runs) Runs.Add(args);
            if (Gate is { } gate) await gate.Task;
            var output = args[^1];
            if (output.EndsWith(".nut", StringComparison.Ordinal))
            {
                if (RawExit != 0) return RawExit;
                File.WriteAllBytes(output, new byte[16]);
                return 0;
            }
            var size = gifSizes[Math.Min(_gif++, gifSizes.Length - 1)];
            using (var fs = File.Create(output)) fs.SetLength(size);
            return 0;
        }
    }

    private DiscordMotionCovers NewCovers(FakeFfmpeg ffmpeg, bool hasFfmpeg = true)
        => new(Folder, () => hasFfmpeg ? "ffmpeg" : null) { Runner = ffmpeg.Run };

    private static (int Size, int Fps, int Colors) StepOf(IReadOnlyList<string> gifArgs)
    {
        var filter = gifArgs[gifArgs.ToList().IndexOf("-filter_complex") + 1];
        var m = System.Text.RegularExpressions.Regex.Match(filter, @"fps=(\d+),scale=(\d+):\d+.*max_colors=(\d+)");
        return (int.Parse(m.Groups[2].Value), int.Parse(m.Groups[1].Value), int.Parse(m.Groups[3].Value));
    }

    [Fact]
    public async Task ALoopThatFits_IsMadeAtTheFirstStep_AndKept()
    {
        var loop = NewLoop();
        var ffmpeg = new FakeFfmpeg(400_000);
        var covers = NewCovers(ffmpeg);
        Assert.Null(covers.TryGet(loop));

        var gif = await covers.EnsureAsync(loop);

        Assert.NotNull(gif);
        Assert.Equal(gif, covers.TryGet(loop));
        Assert.Equal(Folder, Path.GetDirectoryName(gif));
        Assert.EndsWith(".gif", gif);
        Assert.Equal(400_000, new FileInfo(gif!).Length);
        Assert.Equal(2, ffmpeg.Runs.Count);                         // the loop once, then one GIF
        Assert.Contains(loop, ffmpeg.Runs[0]);
        Assert.Equal(DiscordMotionCovers.Steps[0], StepOf(ffmpeg.Runs[1]));
        // The raw clip and the half-made GIF are gone.
        Assert.Equal(new[] { Path.GetFileName(gif) }, Directory.GetFiles(Folder).Select(Path.GetFileName));

        // Asked again: the file, no ffmpeg.
        Assert.Equal(gif, await covers.EnsureAsync(loop));
        Assert.Equal(2, ffmpeg.Runs.Count);
    }

    [Fact]
    public async Task ABusyLoop_StepsDown_UntilItFits_WithoutDecodingTheLoopAgain()
    {
        var loop = NewLoop();
        var ffmpeg = new FakeFfmpeg(5_600_000, 2_100_000);
        var covers = NewCovers(ffmpeg);

        var gif = await covers.EnsureAsync(loop);

        Assert.Equal(2_100_000, new FileInfo(gif!).Length);
        Assert.Equal(3, ffmpeg.Runs.Count);
        Assert.Single(ffmpeg.Runs, r => r.Contains(loop));          // the 4K loop is read once
        Assert.Equal(DiscordMotionCovers.Steps[1], StepOf(ffmpeg.Runs[2]));
    }

    [Fact]
    public async Task TheSmallestStep_IsTakenALittleOverTheTarget_ButNotPastTheLimit()
    {
        var loop = NewLoop("a.mp4");
        var ffmpeg = new FakeFfmpeg(9_000_000, 5_000_000, 3_200_000);
        var covers = NewCovers(ffmpeg);
        var gif = await covers.EnsureAsync(loop);
        Assert.Equal(3_200_000, new FileInfo(gif!).Length);
        Assert.Equal(DiscordMotionCovers.Steps[^1], StepOf(ffmpeg.Runs[^1]));

        // Over the limit at every step: no GIF, and that is remembered.
        var big = NewLoop("b.mp4");
        var hopeless = new FakeFfmpeg(9_000_000, 7_000_000, 4_500_000);
        var second = NewCovers(hopeless);
        Assert.Null(await second.EnsureAsync(big));
        Assert.Null(second.TryGet(big));
        Assert.True(second.IsKnownUnusable(big));
        Assert.False(second.IsKnownUnusable(loop));
        Assert.DoesNotContain(Directory.GetFiles(Folder), f => f.EndsWith(".nut") || f.EndsWith(".part.gif"));
    }

    [Fact]
    public async Task ALoopFfmpegCannotRead_GetsNoGif_AndIsRemembered()
    {
        var loop = NewLoop();
        var ffmpeg = new FakeFfmpeg(100) { RawExit = 1 };
        var covers = NewCovers(ffmpeg);
        Assert.Null(await covers.EnsureAsync(loop));
        Assert.True(covers.IsKnownUnusable(loop));
        Assert.Single(ffmpeg.Runs);
    }

    [Fact]
    public async Task WithoutFfmpeg_NothingIsMade_AndNothingIsRemembered()
    {
        var loop = NewLoop();
        var ffmpeg = new FakeFfmpeg(100);
        var covers = NewCovers(ffmpeg, hasFfmpeg: false);
        Assert.Null(await covers.EnsureAsync(loop));
        Assert.Empty(ffmpeg.Runs);
        // Tried again once ffmpeg is there.
        Assert.False(covers.IsKnownUnusable(loop));
    }

    [Fact]
    public async Task TheSameLoopAskedTwice_IsConvertedOnce()
    {
        var loop = NewLoop();
        var ffmpeg = new FakeFfmpeg(100_000) { Gate = new TaskCompletionSource() };
        var covers = NewCovers(ffmpeg);

        var first = covers.EnsureAsync(loop);
        var second = covers.EnsureAsync(loop);
        ffmpeg.Gate.SetResult();

        Assert.Equal(await first, await second);
        Assert.Equal(2, ffmpeg.Runs.Count);
    }

    [Fact]
    public void AReplacedLoop_GetsANewGif()
    {
        var loop = NewLoop(bytes: 64);
        var before = DiscordMotionCovers.KeyFor(loop);
        Assert.Equal(before, DiscordMotionCovers.KeyFor(loop));
        File.WriteAllBytes(loop, new byte[65]);
        Assert.NotEqual(before, DiscordMotionCovers.KeyFor(loop));
        Assert.Null(DiscordMotionCovers.KeyFor(Path.Combine(_root, "missing.mp4")));
    }

    [Fact]
    public void TheGifIsASquare_CutAtAMinute_WithItsOwnPalette_AndLoopsForever()
    {
        var raw = DiscordMotionCovers.RawArgs("in.mp4", "out.nut", 160, 15);
        Assert.Contains("fps=15,scale=160:160:force_original_aspect_ratio=increase:flags=lanczos,crop=160:160", raw);
        Assert.Equal("60", raw[raw.ToList().IndexOf("-t") + 1]);
        Assert.Contains("-an", raw);

        var gif = DiscordMotionCovers.GifArgs("out.nut", "out.gif", 128, 12, 64);
        Assert.Equal((128, 12, 64), StepOf(gif));
        Assert.Equal("0", gif[gif.ToList().IndexOf("-loop") + 1]);
        Assert.Equal("out.gif", gif[^1]);
    }

    /// <summary>The real ffmpeg, when this computer has one: a 3 s test clip becomes a moving GIF.</summary>
    [Fact]
    public async Task RealFfmpeg_MakesAMovingSquareGif()
    {
        var ffmpeg = FindFfmpeg();
        if (ffmpeg is null)
        {
            _o.WriteLine("ffmpeg not installed: skipped");
            return;
        }
        var loop = Path.Combine(_root, "real.mp4");
        var make = Process.Start(new ProcessStartInfo(ffmpeg,
            $"-v error -y -f lavfi -i testsrc2=size=640x360:rate=30:duration=3 -pix_fmt yuv420p \"{loop}\"") { UseShellExecute = false, CreateNoWindow = true })!;
        await make.WaitForExitAsync();
        Assert.True(File.Exists(loop), "could not make the test clip");

        var covers = new DiscordMotionCovers(Folder, () => ffmpeg);
        var sw = Stopwatch.StartNew();
        var gif = await covers.EnsureAsync(loop);
        _o.WriteLine($"made in {sw.ElapsedMilliseconds} ms: {(gif is null ? 0 : new FileInfo(gif).Length)} bytes");

        Assert.NotNull(gif);
        var bytes = File.ReadAllBytes(gif!);
        Assert.Equal("GIF89a", System.Text.Encoding.ASCII.GetString(bytes, 0, 6));
        // Logical screen: 160 x 160 (little-endian words after the signature).
        Assert.Equal((160, 160), (BitConverter.ToUInt16(bytes, 6), BitConverter.ToUInt16(bytes, 8)));
        // It loops (the NETSCAPE2.0 block) and has many frames (one graphic control block each).
        Assert.Contains("NETSCAPE2.0", System.Text.Encoding.ASCII.GetString(bytes));
        var frames = 0;
        for (var i = 0; i < bytes.Length - 3; i++)
            if (bytes[i] == 0x21 && bytes[i + 1] == 0xF9 && bytes[i + 2] == 0x04) frames++;
        Assert.InRange(frames, 30, 60);
        Assert.InRange(bytes.Length, 1, DiscordMotionCovers.TargetBytes);
        Assert.Equal(new[] { Path.GetFileName(gif) }, Directory.GetFiles(Folder).Select(Path.GetFileName));
    }

    /// <summary>
    /// Opt-in (NOCTIS_LIVE_RELAY_LOOP = an animated cover file): the real relay client serves the
    /// GIF made from that loop over the live relay. The link is written to NOCTIS_LIVE_RELAY_OUT
    /// and kept alive for NOCTIS_LIVE_RELAY_HOLD seconds, so a script can hand it to Discord
    /// and fetch it back through Discord's image proxy. Does nothing without the variables.
    /// </summary>
    [Fact]
    public async Task LiveRelay_ServesTheGifOfARealLoop()
    {
        var loop = Environment.GetEnvironmentVariable("NOCTIS_LIVE_RELAY_LOOP");
        var ffmpeg = FindFfmpeg();
        if (string.IsNullOrWhiteSpace(loop) || !File.Exists(loop) || ffmpeg is null) return;

        var covers = new DiscordMotionCovers(Folder, () => ffmpeg);
        var sw = Stopwatch.StartNew();
        var gif = await covers.EnsureAsync(loop);
        Assert.NotNull(gif);
        _o.WriteLine($"gif {new FileInfo(gif!).Length} bytes in {sw.ElapsedMilliseconds} ms");

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(40) };
        using var loon = new LoonClient(Path.Combine(_root, "artwork"), http, Folder);
        await loon.ConnectAsync("https://noctis-loon.duckdns.org");
        Assert.True(await WaitFor(() => loon.IsConnected, 15000), "relay not reachable");

        var url = loon.GetMotionUrl(gif);
        Assert.NotNull(url);
        Assert.EndsWith(".gif", url);

        using var response = await http.GetAsync(url);
        var body = await response.Content.ReadAsByteArrayAsync();
        _o.WriteLine($"relay answered {(int)response.StatusCode} {response.Content.Headers.ContentType} {body.Length} bytes, cache-control: {response.Headers.CacheControl}");
        Assert.Equal(200, (int)response.StatusCode);
        Assert.Equal(File.ReadAllBytes(gif!), body);
        // The relay is still connected after serving it (a refused content type ends the connection).
        Assert.True(loon.IsConnected);

        if (Environment.GetEnvironmentVariable("NOCTIS_LIVE_RELAY_OUT") is { Length: > 0 } outFile)
        {
            File.WriteAllText(outFile, url);
            var hold = int.TryParse(Environment.GetEnvironmentVariable("NOCTIS_LIVE_RELAY_HOLD"), out var s) ? s : 60;
            await Task.Delay(TimeSpan.FromSeconds(hold));
            Assert.True(loon.IsConnected, "the relay dropped the client while Discord fetched");
        }
    }

    private static string? FindFfmpeg()
    {
        var exe = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var p = Path.Combine(dir.Trim(), exe);
                if (File.Exists(p)) return p;
            }
            catch { }
        }
        return null;
    }

    // ── Which picture the card gets ──

    private sealed class PickerBox
    {
        public bool On;
        public string? Loop;
        public bool RelayUp = true;
        /// <summary>The loops said ready, in order.</summary>
        public readonly List<string> Ready = new();
        public DiscordArtworkPicker Picker = null!;
    }

    private PickerBox NewPicker(DiscordMotionCovers covers)
    {
        var box = new PickerBox();
        box.Picker = new DiscordArtworkPicker(
            () => box.On,
            _ => box.Loop,
            cover => cover is null ? null : "https://relay/artwork/" + Path.GetFileName(cover),
            gif => box.RelayUp ? "https://relay/motion/" + Path.GetFileName(gif) : null,
            covers);
        box.Picker.AnimatedReady += loop => { lock (box.Ready) box.Ready.Add(loop); };
        return box;
    }

    private static readonly Track Song = new() { Title = "Lavender Haze", Artist = "Taylor Swift", Album = "Midnights", AlbumArtworkPath = "C:/art/album.jpg" };

    private static async Task<bool> WaitFor(Func<bool> condition, int budgetMs = 5000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < budgetMs)
        {
            if (condition()) return true;
            await Task.Delay(10);
        }
        return condition();
    }

    [Fact]
    public async Task SwitchedOff_OrNoLoop_TheCardGetsTheCover_AndNothingIsConverted()
    {
        var ffmpeg = new FakeFfmpeg(100_000);
        var box = NewPicker(NewCovers(ffmpeg));
        box.Loop = NewLoop();

        Assert.Equal("https://relay/artwork/album.jpg", box.Picker.UrlFor(Song));   // off, has a loop

        box.On = true;
        box.Loop = null;
        Assert.Equal("https://relay/artwork/album.jpg", box.Picker.UrlFor(Song));   // on, no loop

        await Task.Delay(100);
        Assert.Empty(ffmpeg.Runs);
        Assert.Empty(box.Ready);
    }

    [Fact]
    public async Task ANewLoop_TheCoverGoesUpAtOnce_ThenTheMovingOne_ConvertedOnce()
    {
        var ffmpeg = new FakeFfmpeg(100_000) { Gate = new TaskCompletionSource() };
        var box = NewPicker(NewCovers(ffmpeg));
        box.On = true;
        box.Loop = NewLoop();

        // The song starts, then a seek and a pause ask again while ffmpeg still runs.
        Assert.Equal("https://relay/artwork/album.jpg", box.Picker.UrlFor(Song));
        Assert.Equal("https://relay/artwork/album.jpg", box.Picker.UrlFor(Song));
        Assert.Equal("https://relay/artwork/album.jpg", box.Picker.UrlFor(Song));
        Assert.Empty(box.Ready);

        ffmpeg.Gate.SetResult();
        Assert.True(await WaitFor(() => box.Ready.Count > 0), "never said the moving cover was ready");
        await Task.Delay(100);
        Assert.Equal(box.Loop, Assert.Single(box.Ready));
        Assert.Equal(2, ffmpeg.Runs.Count);

        var url = box.Picker.UrlFor(Song);
        Assert.StartsWith("https://relay/motion/", url);
        Assert.EndsWith(".gif", url);

        // The relay is down: the still cover's link is tried instead (it is null too then, in the app).
        box.RelayUp = false;
        Assert.Equal("https://relay/artwork/album.jpg", box.Picker.UrlFor(Song));
        await Task.Delay(100);
        Assert.Equal(2, ffmpeg.Runs.Count);
    }

    [Fact]
    public async Task ALoopThatGetsNoGif_IsNotTriedOnEveryUpdate()
    {
        var ffmpeg = new FakeFfmpeg(9_000_000);
        var box = NewPicker(NewCovers(ffmpeg));
        box.On = true;
        box.Loop = NewLoop();

        Assert.Equal("https://relay/artwork/album.jpg", box.Picker.UrlFor(Song));
        Assert.True(await WaitFor(() => ffmpeg.Runs.Count == 1 + DiscordMotionCovers.Steps.Length));
        Assert.True(await WaitFor(() => box.Picker.UrlFor(Song) != null && Directory.GetFiles(Folder, "*.none").Length == 1));
        var runs = ffmpeg.Runs.Count;

        for (var i = 0; i < 5; i++) Assert.Equal("https://relay/artwork/album.jpg", box.Picker.UrlFor(Song));
        await Task.Delay(150);
        Assert.Equal(runs, ffmpeg.Runs.Count);
        Assert.Empty(box.Ready);
    }

    // ── Owner 12-13: "it still shows the regular artwork" ──

    /// <summary>
    /// A fetched loop's write time is set by Noctis each time the loop is used (the cache keeps
    /// the ones used last). With the write time in the GIF's name, every visit to the album page
    /// threw the GIF away: the card went back to the still cover and the loop was converted again.
    /// </summary>
    [Fact]
    public async Task ALoopThatIsUsedAgain_KeepsItsGif()
    {
        var loop = NewLoop(bytes: 50_000);
        var ffmpeg = new FakeFfmpeg(100_000);
        var covers = NewCovers(ffmpeg);
        var gif = await covers.EnsureAsync(loop);
        Assert.NotNull(gif);

        File.SetLastWriteTimeUtc(loop, DateTime.UtcNow.AddHours(1));   // AnimatedArtworkCache.Touch

        Assert.Equal(gif, covers.TryGet(loop));
        Assert.Equal(gif, await covers.EnsureAsync(loop));
        Assert.Equal(2, ffmpeg.Runs.Count);
    }

    [Fact]
    public void TheGifsName_FollowsTheLoopsBytes_NotItsWriteTime()
    {
        var loop = NewLoop(bytes: 50_000);
        var key = DiscordMotionCovers.KeyFor(loop);
        File.SetLastWriteTimeUtc(loop, DateTime.UtcNow.AddDays(-3));
        Assert.Equal(key, DiscordMotionCovers.KeyFor(loop));

        // Another loop of the very same size, saved over it: a new GIF. The start, then the end.
        var bytes = new byte[50_000];
        bytes[10] = 7;
        File.WriteAllBytes(loop, bytes);
        var changedStart = DiscordMotionCovers.KeyFor(loop);
        Assert.NotEqual(key, changedStart);
        bytes[10] = 0;
        bytes[^10] = 7;
        File.WriteAllBytes(loop, bytes);
        // Two saves inside one clock step carry the same write time (the CI runner's did), and
        // the name is only read again when the size or the write time changed.
        File.SetLastWriteTimeUtc(loop, DateTime.UtcNow.AddSeconds(2));
        Assert.NotEqual(key, DiscordMotionCovers.KeyFor(loop));
        Assert.NotEqual(changedStart, DiscordMotionCovers.KeyFor(loop));

        // The same bytes elsewhere are another album's loop.
        var copy = Path.Combine(_root, "copy.mp4");
        File.Copy(loop, copy);
        Assert.NotEqual(DiscordMotionCovers.KeyFor(loop), DiscordMotionCovers.KeyFor(copy));
    }

    /// <summary>
    /// A loop saved or fetched is made into its GIF right then (PrepareLoop), so the first song
    /// played from that album gets the moving cover with its first card. Before, the GIF was
    /// only started by that first card, which went up still.
    /// </summary>
    [Fact]
    public async Task ALoopPreparedWhenItIsSaved_TheFirstCardIsAlreadyMoving()
    {
        var ffmpeg = new FakeFfmpeg(100_000);
        var box = NewPicker(NewCovers(ffmpeg));
        box.On = true;
        var loop = NewLoop();

        box.Picker.PrepareLoop(loop);                                  // the save
        Assert.True(await WaitFor(() => box.Ready.Count == 1), "the saved loop was never made");
        Assert.Equal(loop, box.Ready[0]);

        box.Loop = loop;                                               // a song of that album starts
        var first = box.Picker.UrlFor(Song);
        Assert.StartsWith("https://relay/motion/", first);
        Assert.EndsWith(".gif", first);
        Assert.Equal(2, ffmpeg.Runs.Count);

        // Saved again, or said twice: made once.
        box.Picker.PrepareLoop(loop);
        await Task.Delay(100);
        Assert.Equal(2, ffmpeg.Runs.Count);
        Assert.Single(box.Ready);
    }

    [Fact]
    public async Task SwitchedOff_ASavedLoopIsNotConverted()
    {
        var ffmpeg = new FakeFfmpeg(100_000);
        var box = NewPicker(NewCovers(ffmpeg));
        var loop = NewLoop();
        box.Loop = loop;

        box.Picker.PrepareLoop(loop);
        box.Picker.Prepare(Song);
        await Task.Delay(150);

        Assert.Empty(ffmpeg.Runs);
        Assert.Empty(box.Ready);
    }

    /// <summary>The next song in the queue: its loop is made while the song before it plays.</summary>
    [Fact]
    public async Task TheNextSongsLoop_IsMadeAhead()
    {
        var ffmpeg = new FakeFfmpeg(100_000);
        var box = NewPicker(NewCovers(ffmpeg));
        box.On = true;
        box.Loop = NewLoop();

        box.Picker.Prepare(Song);
        Assert.True(await WaitFor(() => box.Ready.Count == 1));
        Assert.StartsWith("https://relay/motion/", box.Picker.UrlFor(Song));

        // A song without a loop: nothing to make.
        box.Loop = null;
        box.Picker.Prepare(Song);
        await Task.Delay(100);
        Assert.Equal(2, ffmpeg.Runs.Count);
    }

    /// <summary>
    /// The song starts while its loop is still being made for another reason (saved a moment
    /// ago, or queued next): its card goes up still, and the ready call names the loop, so the
    /// playing song's card is sent again whoever asked for the GIF first.
    /// </summary>
    [Fact]
    public async Task ASongThatStartsWhileItsLoopIsBeingMade_IsStillToldWhenItIsReady()
    {
        var ffmpeg = new FakeFfmpeg(100_000) { Gate = new TaskCompletionSource() };
        var box = NewPicker(NewCovers(ffmpeg));
        box.On = true;
        var loop = NewLoop();

        box.Picker.PrepareLoop(loop);                                  // saved: ffmpeg starts
        Assert.True(await WaitFor(() => ffmpeg.Runs.Count == 1));
        box.Loop = loop;
        Assert.Equal("https://relay/artwork/album.jpg", box.Picker.UrlFor(Song));   // the song starts meanwhile
        Assert.Equal(loop, box.Picker.LoopOf(Song));

        ffmpeg.Gate.SetResult();
        Assert.True(await WaitFor(() => box.Ready.Count == 1));
        await Task.Delay(100);
        Assert.Equal(loop, Assert.Single(box.Ready));
        Assert.StartsWith("https://relay/motion/", box.Picker.UrlFor(Song));
    }

    /// <summary>Saving a loop (the editor, a song's pick) and fetching one (opening an album) both
    /// say which file was stored, which is what starts its GIF.</summary>
    [Fact]
    public async Task SavingOrFetchingALoop_SaysWhichFileWasStored()
    {
        using var persistence = new TestPersistenceService();
        var stored = new List<string>();
        void OnStored(string path)
        {
            // Other tests store loops at the same time: only this test's data folder counts.
            if (path.StartsWith(persistence.DataDirectory, StringComparison.OrdinalIgnoreCase)) lock (stored) stored.Add(path);
        }
        AnimatedCoverService.LoopStored += OnStored;
        try
        {
            var folder = Path.Combine(_root, "music");
            Directory.CreateDirectory(folder);
            var track = new Track { Title = "Song", Artist = "Artist", Album = "Album", AlbumId = Guid.NewGuid(), FilePath = Path.Combine(folder, "song.flac") };
            var src = NewLoop("picked.mp4");

            var saved = await new AnimatedCoverService(persistence).ImportAsync(track, src, AnimatedCoverScope.Album);
            Assert.Equal(new[] { saved }, stored);

            stored.Clear();
            var part = NewLoop("fetched.part");
            var other = Guid.NewGuid();
            persistence.EnsureAnimatedCoverDir();
            var cache = new AnimatedArtworkCache(persistence, null);
            Directory.CreateDirectory(Path.GetDirectoryName(cache.PathFor(other))!);
            var fetched = cache.Commit(other, part);
            Assert.Equal(new[] { fetched }, stored);
            Assert.Equal(cache.PathFor(other), fetched);
        }
        finally { AnimatedCoverService.LoopStored -= OnStored; }
    }

    [Fact]
    public void OffByDefault() => Assert.False(new AppSettings().DiscordAnimatedArtwork);
}
