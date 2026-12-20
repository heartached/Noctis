using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using SkiaSharp;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-19 recap story, Save video: the frame schedule, the song parts and ffmpeg's arguments,
/// cancel / failure leave no file, progress to 100, the view-model's flow, and (only with ffmpeg
/// and NOCTIS_RECAP_VIDEO_TEST=1) real exports read back with ffprobe, and the 75-second story timed.
/// </summary>
[Collection("Localization")]
public class RecapVideo1219Tests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"recap_video_test_{Guid.NewGuid():N}");

    public RecapVideo1219Tests(ITestOutputHelper output)
    {
        _out = output;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    // ── A story: the year story of a small library, or a few of its slides with chosen clips ──

    private static readonly DateTime Now = new(2026, 12, 19, 20, 0, 0, DateTimeKind.Local);
    private static readonly WrapPeriod Year2026 = new(WrapPeriodKind.Year, new DateTime(2026, 1, 1));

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
        }
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 90);
        File.WriteAllBytes(path, data.ToArray());
        return path;
    }

    private List<Track> Tracks()
    {
        var a = Guid.NewGuid(); var b = Guid.NewGuid(); var c = Guid.NewGuid();
        var ca = Cover("a", new SKColor(200, 60, 90), new SKColor(250, 200, 80));
        var cb = Cover("b", new SKColor(40, 60, 120), new SKColor(220, 220, 240));
        var cc = Cover("c", new SKColor(30, 160, 90), new SKColor(250, 240, 60));
        Track T(string title, string artist, string album, Guid id, string genre, string cover, string ext) => new()
        {
            Id = Guid.NewGuid(), Title = title, Artist = artist, Album = album, AlbumId = id, Genre = genre, Codec = "Flac Audio",
            FilePath = Path.Combine(_dir, title + ext), Duration = TimeSpan.FromMinutes(3), AlbumArtworkPath = cover,
            SampleRate = 44100, BitsPerSample = 16,
        };
        return new List<Track>
        {
            T("Lucid Dreams", "Juice WRLD", "Legends", a, "Emo Rap", ca, ".flac"),
            T("Bandit", "Juice WRLD", "Legends", a, "Emo Rap", ca, ".flac"),
            T("Hotline Bling", "Drake", "Views", b, "Hip-Hop", cb, ".mp3"),
            T("One Dance", "Drake", "Views", b, "Hip-Hop", cb, ".mp3"),
            T("Callaita", "Bad Bunny", "YHLQMDLG", c, "Latin", cc, ".m4a"),
            T("Style", "Taylor Swift", "1989", c, "Pop", cc, ".m4a"),
            // First heard in 2026: the story has its Discoveries slide.
            T("Interstellar", "Nav", "Good Intentions", c, "Hip-Hop", cc, ".mp3"),
        };
    }

    private static List<PlayHistoryEvent> Log(List<Track> tracks)
    {
        var log = new List<PlayHistoryEvent>();
        void Play(Track t, DateTime at) => log.Add(new PlayHistoryEvent
        {
            Id = Guid.NewGuid(), TrackId = t.Id, Title = t.Title, Artist = t.Artist, PlayedAtUtc = at.ToUniversalTime(),
        });
        for (var m = 1; m <= 12; m++)
            for (var i = 0; i < tracks.Count - 1; i++) Play(tracks[i], new DateTime(2025, m, 1, 1, 0, 0).AddMinutes(4 * i));
        for (var d = 0; d < 40; d++)
        {
            var day = new DateTime(2026, 1, 1).AddDays(d * 8).AddHours(22);
            for (var i = 0; i < tracks.Count; i++)
                for (var r = 0; r <= tracks.Count - i; r++) Play(tracks[i], day.AddMinutes(4 * (i * 8 + r)));
        }
        log.Sort((x, y) => x.PlayedAtUtc.CompareTo(y.PlayedAtUtc));
        return log;
    }

    private RecapStory YearStory(List<Track>? tracks = null)
    {
        tracks ??= Tracks();
        return RecapStoryBuilder.Build(Log(tracks), tracks.ToDictionary(t => t.Id), Year2026, Now);
    }

    /// <summary>The year story's data with these slides instead (each the year story's slide of that kind).</summary>
    private RecapStory ShortStory(params (RecapSlideKind Kind, double Seconds, RecapClip? Clip)[] slides)
    {
        var year = YearStory();
        var clone = (RecapStory)typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(year, null)!;
        var list = slides.Select(s => new RecapSlide
        {
            Kind = s.Kind,
            Duration = TimeSpan.FromSeconds(s.Seconds),
            ArtworkPath = year.Slides[Math.Max(0, year.IndexOf(s.Kind))].ArtworkPath,
            Clip = s.Clip,
        }).ToList();
        typeof(RecapStory).GetProperty(nameof(RecapStory.Slides))!.SetValue(clone, list);
        return clone;
    }

    private static RecapClip Clip(string name, string? path, double startSeconds, bool fadeOut = false, Guid? id = null) =>
        new(id ?? NameId(name), name, "Artist " + name, path, TimeSpan.FromSeconds(startSeconds), fadeOut);

    private static Guid NameId(string name) => new(MD5.HashData(System.Text.Encoding.UTF8.GetBytes(name)));

    private static RecapAssets AssetsOf(RecapStory story) => new(story, new RecapTexts(story), new SKColor(0xE8, 0x4A, 0x5A));

    // ── The frame schedule ──

    [Fact]
    public void Schedule_FrameCountIsDurationTimes30_SlidesStartOnFixedFrames_AsThePlayerPlaysThem()
    {
        var durations = new[] { 4000, 7000, 6000 }.Select(ms => TimeSpan.FromMilliseconds(ms)).ToList();
        var s = new RecapVideoSchedule(durations);
        Assert.Equal(17 * 30, s.FrameCount);
        Assert.Equal(0, s.FirstFrameOf(0));
        Assert.Equal(120, s.FirstFrameOf(1));
        Assert.Equal(330, s.FirstFrameOf(2));
        Assert.Equal(0, s.FrameAt(119).Slide);
        Assert.Equal(new RecapFrame(1, 0, 0, 4000, 1), s.FrameAt(120));
        Assert.Equal(new RecapFrame(2, 0, 1, 7000, 1), s.FrameAt(330));
        Assert.Equal(2, s.FrameAt(s.FrameCount - 1).Slide);
        Assert.Equal(new RecapFrame(0, 0), s.FrameAt(0));

        // Every time the same frames, and the same moments the live player reaches by
        // Advance(1000 / 30) per frame (away from the exact change, where only a running sum's
        // last bit decides).
        var again = new RecapVideoSchedule(durations);
        var player = new RecapPlayback(durations);
        for (var k = 0; k < s.FrameCount; k++)
        {
            Assert.Equal(s.FrameAt(k), again.FrameAt(k));
            if (k > 0) player.Advance(1000.0 / 30);
            var f = s.FrameAt(k);
            if (k == s.FirstFrameOf(1) || k == s.FirstFrameOf(2)) continue;
            Assert.Equal(f.Slide, player.Index);
            Assert.Equal(f.T, player.T, 6);
            if (f.Slide > 0)
            {
                Assert.Equal(f.From, player.From);
                Assert.Equal(f.FromT, player.FromT, 6);
            }
        }

        // The year story: 75 s, 2,250 frames.
        var year = YearStory();
        var ys = new RecapVideoSchedule(year.Slides.Select(x => x.Duration).ToList());
        Assert.Equal(year.TotalDuration.TotalMilliseconds, ys.TotalMs);
        Assert.Equal((int)(year.TotalDuration.TotalSeconds * 30), ys.FrameCount);
        _out.WriteLine($"year story: {year.Slides.Count} slides, {year.TotalDuration.TotalSeconds} s, {ys.FrameCount} frames");
    }

    // ── A fake ffmpeg ──

    private sealed class FakeEncoder : IRecapEncoder
    {
        private const int FrameBytes = RecapVideo.Width * RecapVideo.Height * 4;
        private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly List<string> Args;
        public readonly List<byte[]> FrameHashes = new();
        public int FailAfterFrames = -1;
        public int FrameDelayMs;
        public bool Killed;
        public string Error = string.Empty;

        public FakeEncoder(IReadOnlyList<string> args)
        {
            Args = args.ToList();
            // As ffmpeg: the output file exists from the start.
            File.WriteAllBytes(Args[^1], new byte[] { 0, 0, 0, 8, (byte)'f', (byte)'t', (byte)'y', (byte)'p' });
            Input = new Sink(this);
        }

        public Stream Input { get; }
        public Task<int> Exited => _exit.Task;
        public string ErrorTail => Error;
        public void Kill() { Killed = true; _exit.TrySetResult(-1); }
        public void Dispose() { }

        private sealed class Sink : Stream
        {
            private readonly FakeEncoder _e;
            private IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            private long _inFrame;
            public Sink(FakeEncoder e) => _e = e;

            public override void Write(ReadOnlySpan<byte> buffer)
            {
                if (_e.Exited.IsCompleted) throw new IOException("The pipe has been ended.");
                while (buffer.Length > 0)
                {
                    var take = (int)Math.Min(buffer.Length, FrameBytes - _inFrame);
                    _hash.AppendData(buffer[..take]);
                    _inFrame += take;
                    buffer = buffer[take..];
                    if (_inFrame < FrameBytes) continue;
                    _e.FrameHashes.Add(_hash.GetHashAndReset());
                    _inFrame = 0;
                    if (_e.FrameDelayMs > 0) Thread.Sleep(_e.FrameDelayMs);
                    if (_e.FailAfterFrames >= 0 && _e.FrameHashes.Count >= _e.FailAfterFrames)
                    {
                        _e.Error = "Invalid data found when processing input";
                        _e._exit.TrySetResult(1);
                        throw new IOException("The pipe has been ended.");
                    }
                }
            }

            public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

            protected override void Dispose(bool disposing)
            {
                if (disposing && !_e.Exited.IsCompleted)
                {
                    File.AppendAllText(_e.Args[^1], "moov+mdat");
                    _e._exit.TrySetResult(0);
                }
                _hash.Dispose();
                base.Dispose(disposing);
            }

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => 0; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
        }
    }

    private sealed class Recorder : IProgress<int>
    {
        public readonly List<int> Values = new();
        public void Report(int value) { lock (Values) Values.Add(value); }
    }

    private (RecapVideo Video, List<FakeEncoder> Started) FakeVideo(Action<FakeEncoder>? setup = null, Func<string, bool>? readable = null)
    {
        var started = new List<FakeEncoder>();
        var video = new RecapVideo((_, args) =>
        {
            var e = new FakeEncoder(args);
            setup?.Invoke(e);
            started.Add(e);
            return e;
        }, (_, path, _, _) => Task.FromResult(readable?.Invoke(path) ?? true));
        return (video, started);
    }

    private RecapStory TinyStory(RecapClip? a = null, RecapClip? b = null) => ShortStory(
        (RecapSlideKind.Opening, 1, a), (RecapSlideKind.Songs, 1, b), (RecapSlideKind.End, 1, null));

    // ── Frames: the same story gives the same bytes ──

    [Fact]
    public async Task SameStory_GivesByteIdenticalFirstMiddleLastFrames_InTwoRuns()
    {
        var hashes = new List<List<byte[]>>();
        for (var run = 0; run < 2; run++)
        {
            var assets = AssetsOf(TinyStory());
            try
            {
                var (video, started) = FakeVideo();
                var result = await video.ExportAsync(assets, "ffmpeg", Path.Combine(_dir, $"run{run}.mp4"), false, null, CancellationToken.None);
                Assert.Equal(RecapVideoOutcome.Saved, result.Outcome);
                Assert.Equal(90, started[0].FrameHashes.Count);
                hashes.Add(started[0].FrameHashes);
            }
            finally { assets.Release(); }
        }
        foreach (var k in new[] { 0, 45, 89 })
            Assert.Equal(hashes[0][k], hashes[1][k]);
        Assert.NotEqual(hashes[0][0], hashes[0][45]);
        Assert.NotEqual(hashes[0][45], hashes[0][89]);
    }

    // ── ffmpeg's arguments ──

    private static List<string> VideoHead() => new()
    {
        "-hide_banner", "-loglevel", "error", "-y",
        "-f", "rawvideo", "-pix_fmt", "rgba", "-video_size", "1080x1920", "-framerate", "30", "-i", "pipe:0",
    };

    private static readonly string[] VideoCodec =
    {
        "-c:v", "libx264", "-crf", "20", "-rc-lookahead", "10", "-pix_fmt", "yuv420p",
        "-colorspace", "bt709", "-color_primaries", "bt709", "-color_trc", "bt709", "-color_range", "tv",
    };

    private const string VideoChain = "[0:v]scale=out_color_matrix=bt709:out_range=tv,format=yuv420p[v]";

    private static string Part(int input, string fadeIn, string fadeOutAt, string fadeOut, string delay) =>
        $"[{input}:a]aformat=sample_fmts=fltp:sample_rates=48000:channel_layouts=stereo,afade=t=in:st=0:d={fadeIn},"
        + $"afade=t=out:st={fadeOutAt}:d={fadeOut},adelay={delay}|{delay}[a{input}]";

    [Fact]
    public void Args_WithoutMusic_AreASilentVideoWithNoAudioTrack()
    {
        var story = ShortStory((RecapSlideKind.Opening, 4, Clip("A", @"C:\m\a.flac", 54)), (RecapSlideKind.End, 6, null));
        var s = new RecapVideoSchedule(story.Slides.Select(x => x.Duration).ToList());
        var args = RecapVideo.BuildArgs(@"C:\out\x.part", s, RecapVideo.AudioParts(story, _ => true), withMusic: false);
        var expected = VideoHead();
        expected.AddRange(new[] { "-filter_complex", VideoChain, "-map", "[v]", "-an" });
        expected.AddRange(VideoCodec);
        expected.AddRange(new[] { "-t", "10", "-movflags", "+faststart", "-f", "mp4", @"C:\out\x.part" });
        Assert.Equal(expected, args);
    }

    [Fact]
    public void Args_WithMusic_TwoClips_CrossFadeAtTheChange_SilenceUnderTheEndCard()
    {
        var a = Clip("A", @"C:\m\a.flac", 54);
        var story = ShortStory(
            (RecapSlideKind.Opening, 4, a), (RecapSlideKind.Minutes, 7, a),
            (RecapSlideKind.Genres, 6, Clip("B", @"C:\m\b.mp3", 30)), (RecapSlideKind.End, 6, null));
        var s = new RecapVideoSchedule(story.Slides.Select(x => x.Duration).ToList());
        var parts = RecapVideo.AudioParts(story, _ => true);
        Assert.Equal(2, parts.Count);
        var args = RecapVideo.BuildArgs(@"C:\out\x.part", s, parts, withMusic: true);

        var graph = string.Join(";", VideoChain, "anullsrc=r=48000:cl=stereo,atrim=end=23[bed]",
            Part(1, "0.6", "11", "0.6", "0"),
            Part(2, "0.6", "6", "0.6", "11000"),
            "[bed][a1][a2]amix=inputs=3:duration=first:dropout_transition=0:normalize=0[aout]");
        var expected = VideoHead();
        expected.AddRange(new[] { "-ss", "54", "-t", "11.6", "-i", @"C:\m\a.flac" });
        expected.AddRange(new[] { "-ss", "30", "-t", "6.6", "-i", @"C:\m\b.mp3" });
        expected.AddRange(new[] { "-filter_complex", graph, "-map", "[v]", "-map", "[aout]" });
        expected.AddRange(VideoCodec);
        expected.AddRange(new[] { "-c:a", "aac", "-b:a", "192k", "-ar", "48000", "-ac", "2" });
        expected.AddRange(new[] { "-t", "23", "-movflags", "+faststart", "-f", "mp4", @"C:\out\x.part" });
        Assert.Equal(expected, args);
    }

    /// <summary>Five songs (12-20b: the live story's timeline): A carries on over two slides, B's
    /// file is missing (silence; A fades out over B's first 600 ms as it does live), each song starts
    /// at its offset the moment its slide comes (never before), E fades out over the last 3 s of its
    /// slide, the end card is silent.</summary>
    [Fact]
    public void FilterGraph_FiveClips_CarryOver_MissingFile_NoLead_FadeOut()
    {
        var a = Clip("A", @"C:\m\a.flac", 54);
        var story = ShortStory(
            (RecapSlideKind.Opening, 4, a), (RecapSlideKind.Minutes, 7, a),
            (RecapSlideKind.When, 7, Clip("B", @"C:\m\missing.flac", 40)),
            (RecapSlideKind.Genres, 6, Clip("C", @"C:\m\c.mp3", 20)),
            (RecapSlideKind.Artists, 6, Clip("D", @"C:\m\d.m4a", 0.1)),
            (RecapSlideKind.Compare, 8, Clip("E", @"C:\m\e.flac", 45, fadeOut: true)),
            (RecapSlideKind.End, 6, null));
        var parts = RecapVideo.AudioParts(story, c => !c.FilePath!.Contains("missing"));
        Assert.Equal(new[] { @"C:\m\a.flac", @"C:\m\c.mp3", @"C:\m\d.m4a", @"C:\m\e.flac" }, parts.Select(p => p.FilePath));
        Assert.Equal(new RecapAudioPart(@"C:\m\a.flac", 54000, 0, 11600, 600, 11000, 600), parts[0]);
        Assert.Equal(new RecapAudioPart(@"C:\m\c.mp3", 20000, 18000, 6600, 600, 6000, 600), parts[1]);
        Assert.Equal(new RecapAudioPart(@"C:\m\d.m4a", 100, 24000, 6600, 600, 6000, 600), parts[2]);
        Assert.Equal(new RecapAudioPart(@"C:\m\e.flac", 45000, 30000, 8000, 600, 5000, 3000), parts[3]);

        var graph = RecapVideo.FilterGraph(parts, 44000, withMusic: true);
        Assert.Equal(string.Join(";", VideoChain, "anullsrc=r=48000:cl=stereo,atrim=end=44[bed]",
            Part(1, "0.6", "11", "0.6", "0"),
            Part(2, "0.6", "6", "0.6", "18000"),
            Part(3, "0.6", "6", "0.6", "24000"),
            Part(4, "0.6", "5", "3", "30000"),
            "[bed][a1][a2][a3][a4]amix=inputs=5:duration=first:dropout_transition=0:normalize=0[aout]"), graph);

        // Every clip missing: still an audio track (silence the story's length).
        Assert.Equal(VideoChain + ";anullsrc=r=48000:cl=stereo,atrim=end=44[aout]",
            RecapVideo.FilterGraph(RecapVideo.AudioParts(story, _ => false), 44000, withMusic: true));
    }

    [Fact]
    public async Task Export_MissingOrUnreadableFile_IsSilence_AndTheExportStillSucceeds()
    {
        var good = Path.Combine(_dir, "good.flac");
        var bad = Path.Combine(_dir, "bad.flac");
        File.WriteAllBytes(good, new byte[16]);
        File.WriteAllBytes(bad, new byte[16]);
        var story = ShortStory(
            (RecapSlideKind.Opening, 1, Clip("G", good, 10)),
            (RecapSlideKind.Minutes, 1, Clip("M", Path.Combine(_dir, "gone.flac"), 10)),
            (RecapSlideKind.When, 1, Clip("B", bad, 10)),
            (RecapSlideKind.End, 1, null));
        var assets = AssetsOf(story);
        try
        {
            var (video, started) = FakeVideo(readable: p => !p.EndsWith("bad.flac"));
            var output = Path.Combine(_dir, "music.mp4");
            var result = await video.ExportAsync(assets, "ffmpeg", output, true, null, CancellationToken.None);
            Assert.Equal(RecapVideoOutcome.Saved, result.Outcome);
            Assert.True(File.Exists(output));
            var args = started[0].Args;
            Assert.Contains(good, args);
            Assert.DoesNotContain(bad, args);
            Assert.DoesNotContain(Path.Combine(_dir, "gone.flac"), args);
            Assert.Contains("[aout]", args);
        }
        finally { assets.Release(); }
    }

    // ── Cancel, failure, progress ──

    [Fact]
    public async Task Cancel_StopsTheExport_AndDeletesTheHalfWrittenFile()
    {
        var assets = AssetsOf(TinyStory());
        try
        {
            using var cts = new CancellationTokenSource();
            var (video, started) = FakeVideo(e => e.FrameDelayMs = 20);
            var progress = new Recorder();
            var output = Path.Combine(_dir, "cancel.mp4");
            var run = video.ExportAsync(assets, "ffmpeg", output, false, new Progress<int>(p =>
            {
                progress.Report(p);
                if (p >= 10) cts.Cancel();
            }), cts.Token);
            var result = await run;
            Assert.Equal(RecapVideoOutcome.Cancelled, result.Outcome);
            Assert.True(started[0].Killed);
            Assert.True(started[0].FrameHashes.Count < 90);
            Assert.Empty(Directory.GetFiles(_dir, "cancel*"));
        }
        finally { assets.Release(); }
    }

    [Fact]
    public async Task FailingFfmpeg_ReportsItsError_DeletesItsFile_AndLeavesAnOldFileAlone()
    {
        var assets = AssetsOf(TinyStory());
        try
        {
            var output = Path.Combine(_dir, "failed.mp4");
            File.WriteAllText(output, "an earlier video");
            var (video, started) = FakeVideo(e => e.FailAfterFrames = 10);
            var result = await video.ExportAsync(assets, "ffmpeg", output, false, null, CancellationToken.None);
            Assert.Equal(RecapVideoOutcome.Failed, result.Outcome);
            Assert.Equal("Invalid data found when processing input", result.Error);
            Assert.Equal(10, started[0].FrameHashes.Count);
            Assert.Equal(new[] { output }, Directory.GetFiles(_dir, "failed*"));
            Assert.Equal("an earlier video", File.ReadAllText(output));

            // A starter that throws (ffmpeg could not run at all) is a failure too.
            var broken = new RecapVideo((_, _) => throw new System.ComponentModel.Win32Exception("The system cannot find the file specified"),
                (_, _, _, _) => Task.FromResult(true));
            var r2 = await broken.ExportAsync(assets, "ffmpeg", Path.Combine(_dir, "never.mp4"), false, null, CancellationToken.None);
            Assert.Equal(RecapVideoOutcome.Failed, r2.Outcome);
            Assert.Empty(Directory.GetFiles(_dir, "never*"));
        }
        finally { assets.Release(); }
    }

    [Fact]
    public async Task Progress_RisesTo100_AndTheFileIsInPlace()
    {
        var assets = AssetsOf(TinyStory());
        try
        {
            var (video, started) = FakeVideo();
            var progress = new Recorder();
            var output = Path.Combine(_dir, "done.mp4");
            var result = await video.ExportAsync(assets, "ffmpeg", output, false, progress, CancellationToken.None);
            Assert.Equal(RecapVideoOutcome.Saved, result.Outcome);
            Assert.Equal(0, progress.Values[0]);
            Assert.Equal(100, progress.Values[^1]);
            Assert.Equal(99, progress.Values[^2]);
            for (var i = 1; i < progress.Values.Count; i++) Assert.True(progress.Values[i] > progress.Values[i - 1]);
            Assert.True(progress.Values.Count > 20);
            Assert.Equal(new[] { output }, Directory.GetFiles(_dir, "done*"));
            Assert.EndsWith("moov+mdat", File.ReadAllText(output));
        }
        finally { assets.Release(); }
    }

    // ── The view-model ──

    private async Task<RecapViewModel> OpenAsync()
    {
        var tracks = Tracks();
        var library = new FakeLibraryService();
        library.TrackList.AddRange(tracks);
        var vm = new RecapViewModel(new History(Log(tracks)), library, new WrapArchiveService(Path.Combine(_dir, "wrap_archive.json")),
            Year2026, _ => null, new NullRecapAudio(), Now.Date, SKColors.Red);
        await vm.Loading;
        Assert.NotNull(vm.Assets);
        var ffmpeg = Path.Combine(_dir, "ffmpeg.exe");
        File.WriteAllText(ffmpeg, "");
        vm.FindFfmpeg = () => ffmpeg;
        vm.CheckFfmpeg = _ => Task.FromResult(RecapFfmpegState.Ready);
        return vm;
    }

    [Fact]
    public async Task ViewModel_SavesTheVideo_WithTheChosenMusic_ThenSaysSavedWithOpenFolder()
    {
        var vm = await OpenAsync();
        try
        {
            Assert.True(vm.WithMusic);
            Assert.False(vm.WithoutMusic);
            Assert.True(vm.Chrome(0).CanSaveVideo);
            Assert.Equal(Loc.T("Recap.LabelFormat", Loc.T("Recap.Name"), Year2026.Label(Loc.Instance.Culture)) + ".mp4", vm.VideoFileName);

            var (video, started) = FakeVideo(e => e.FrameDelayMs = 0);
            vm.VideoExporter = video;
            vm.WithoutMusic = true;
            Assert.False(vm.WithMusic);
            var output = Path.Combine(_dir, vm.VideoFileName);
            var saving = vm.SaveVideoAsync(output);
            Assert.True(vm.IsSavingVideo);
            Assert.False(vm.IsVideoIdle);
            Assert.False(vm.Chrome(0).CanSaveVideo);
            await saving;

            Assert.Contains("-an", started[0].Args);
            Assert.Equal((int)vm.Story!.TotalDuration.TotalSeconds * 30, started[0].FrameHashes.Count);
            Assert.False(vm.IsSavingVideo);
            Assert.Equal(100, vm.VideoPercent);
            Assert.Equal(Loc.T("ShareLyrics.Saved"), vm.VideoStatus);
            Assert.Equal(output, vm.SavedVideoPath);
            Assert.True(vm.CanOpenVideoFolder);
            Assert.True(File.Exists(output));
        }
        finally { vm.Dispose(); }
    }

    [Fact]
    public async Task ViewModel_NoFfmpeg_ExplainsWhereToSetIt_TooOldToo()
    {
        var vm = await OpenAsync();
        try
        {
            var (video, started) = FakeVideo();
            vm.VideoExporter = video;
            vm.FindFfmpeg = () => null;
            vm.CheckFfmpeg = p => RecapVideo.CheckFfmpegAsync(p);
            Assert.Equal(Loc.T("Recap.NoFfmpeg"), await vm.CheckVideoToolAsync());
            await vm.SaveVideoAsync(Path.Combine(_dir, "x.mp4"));
            Assert.Empty(started);
            Assert.Equal(Loc.T("Recap.NoFfmpeg"), vm.VideoStatus);
            Assert.Contains("ffmpeg", vm.VideoStatus);
            Assert.False(vm.CanOpenVideoFolder);

            vm.FindFfmpeg = () => Path.Combine(_dir, "ffmpeg.exe");
            vm.CheckFfmpeg = _ => Task.FromResult(RecapFfmpegState.TooOld);
            await vm.SaveVideoAsync(Path.Combine(_dir, "x.mp4"));
            Assert.Empty(started);
            Assert.Equal(Loc.T("Recap.FfmpegTooOld"), vm.VideoStatus);
            Assert.False(File.Exists(Path.Combine(_dir, "x.mp4")));
        }
        finally { vm.Dispose(); }
    }

    [Fact]
    public async Task ViewModel_ClosingThePopUp_CancelsTheExport_AndLeavesNoFile()
    {
        var vm = await OpenAsync();
        var (video, started) = FakeVideo(e => e.FrameDelayMs = 5);
        vm.VideoExporter = video;
        var output = Path.Combine(_dir, "closed.mp4");
        var saving = vm.SaveVideoAsync(output);
        var sw = Stopwatch.StartNew();
        while ((started.Count == 0 || started[0].FrameHashes.Count < 5) && sw.ElapsedMilliseconds < 20000) await Task.Delay(10);
        vm.Dispose();
        await saving;
        Assert.True(started[0].Killed);
        Assert.Equal(Loc.T("ShareLyrics.Cancelled"), vm.VideoStatus);
        Assert.Empty(Directory.GetFiles(_dir, "closed*"));

        // Cancel (the button) does the same.
        var vm2 = await OpenAsync();
        try
        {
            var (video2, started2) = FakeVideo(e => e.FrameDelayMs = 5);
            vm2.VideoExporter = video2;
            var s2 = vm2.SaveVideoAsync(Path.Combine(_dir, "cancelled.mp4"));
            sw.Restart();
            while ((started2.Count == 0 || started2[0].FrameHashes.Count < 5) && sw.ElapsedMilliseconds < 20000) await Task.Delay(10);
            vm2.CancelVideoCommand.Execute(null);
            await s2;
            Assert.Equal(Loc.T("ShareLyrics.Cancelled"), vm2.VideoStatus);
            Assert.Empty(Directory.GetFiles(_dir, "cancelled*"));
            Assert.True(vm2.IsVideoIdle);
        }
        finally { vm2.Dispose(); }
    }

    // ── The side panel: every label whole, in every language, at 100% and 125% ──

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

    /// <summary>A tenth of a pixel: the layout rounds a label's box to whole device pixels
    /// (71.2 at 125% for a 71.15 label); anything more is a cut glyph.</summary>
    private const double Slack = 0.1;

    /// <summary>The label's own width, unrounded (a TextBlock measured outside the window rounds
    /// to whole pixels at 100%, which is not what the window at 125% draws).</summary>
    private static double TextWidth(TextBlock tb) =>
        new Avalonia.Media.TextFormatting.TextLayout(tb.Text, new Typeface(tb.FontFamily, tb.FontStyle, tb.FontWeight), tb.FontSize, null).Width;

    /// <summary>The labels of the panel's buttons that are cut: a label's own width beyond the
    /// room its button gives it, or a button reaching past the panel.</summary>
    private static List<string> CutLabels(Window win)
    {
        var panel = win.FindControl<ScrollViewer>("SidePanel")!;
        var cut = new List<string>();
        foreach (var button in panel.GetVisualDescendants().OfType<Button>().Cast<Control>()
                     .Concat(panel.GetVisualDescendants().OfType<RadioButton>())
                     .Where(b => b.IsEffectivelyVisible && !b.Classes.Contains("rc-chap") && b.FindAncestorOfType<Avalonia.Controls.Primitives.ScrollBar>() == null))
        {
            var box = button.TranslatePoint(default, panel)!.Value;
            if (box.X < -0.5 || box.X + button.Bounds.Width > panel.Viewport.Width + 0.5)
                cut.Add($"{button.Name}: the button reaches past the panel ({box.X:0.0} + {button.Bounds.Width:0.0} > {panel.Viewport.Width:0.0})");
            foreach (var tb in button.GetVisualDescendants().OfType<TextBlock>().Where(t => !string.IsNullOrEmpty(t.Text)))
            {
                var needs = TextWidth(tb);
                var at = tb.TranslatePoint(default, button)!.Value;
                if (needs > tb.Bounds.Width + Slack || at.X < -Slack || at.X + tb.Bounds.Width > button.Bounds.Width + Slack)
                    cut.Add($"{button.Name} \"{tb.Text}\": needs {needs:0.00}, has {tb.Bounds.Width:0.00} at {at.X:0.0} in {button.Bounds.Width:0.0}");
            }
        }
        foreach (var name in new[] { "VideoProgressLine" })
        {
            var tb = win.FindControl<TextBlock>(name)!;
            if (!tb.IsEffectivelyVisible) continue;
            var needs = TextWidth(tb);
            if (needs > tb.Bounds.Width + Slack) cut.Add($"{name} \"{tb.Text}\": needs {needs:0.00}, has {tb.Bounds.Width:0.00}");
        }
        return cut;
    }

    [AvaloniaTheory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    public void SidePanel_EveryButtonShowsItsWholeLabel_InEveryLanguage(double scaling)
    {
        // The headless stubs give every glyph the same made-up width: only real text says anything.
        Assert.SkipUnless(HeadlessTestApp.RealRendering, "needs real text (NOCTIS_TEST_SKIA=1)");
        AddToPlaylistDialogTests.EnsureAppStyles();
        try { FontManager.Current.AddFontCollection(new Avalonia.Fonts.Inter.InterFontCollection()); } catch { /* added already */ }
        var tracks = Tracks();
        var library = new FakeLibraryService();
        library.TrackList.AddRange(tracks);
        var vm = new RecapViewModel(new History(Log(tracks)), library, new WrapArchiveService(Path.Combine(_dir, "wrap_archive.json")),
            Year2026, _ => null, new NullRecapAudio(), Now.Date, SKColors.Red);
        var win = new Views.RecapDialog(vm)
        {
            RequestedThemeVariant = ThemeVariant.Dark, Width = 1400, Height = 1000, FontFamily = new FontFamily("fonts:Inter#Inter"),
        };
        if (Math.Abs(scaling - 1) > 1e-9) win.SetRenderScaling(scaling);
        var report = new List<string>();
        try
        {
            win.Show();
            Assert.True(PumpUntil(() => vm.HasStory && !vm.IsLoading));
            var stacked = new List<string>();
            foreach (var culture in new[] { "en" }.Concat(Loc.KnownCultures))
            {
                Loc.Instance.SetCulture(culture);
                for (var state = 0; state < 2; state++)
                {
                    // 0: idle, "Saved" with Open folder; 1: a video being made (progress and Cancel).
                    vm.IsSavingVideo = state == 1;
                    vm.VideoPercent = state == 1 ? 100 : 0;
                    vm.VideoStatus = Loc.T("ShareLyrics.Saved");
                    vm.SavedVideoPath = state == 0 ? Path.Combine(_dir, "x.mp4") : null;
                    PumpUntil(() => false, 60);
                    win.UpdateLayout();
                    report.AddRange(CutLabels(win).Select(c => $"{culture} {scaling:0.00} state {state}: {c}"));
                    foreach (var pair in new[] { "SavePair", "CopyReplayPair" })
                        if (win.FindControl<Controls.RecapPairPanel>(pair)!.IsStacked) stacked.Add($"{culture} {pair} (state {state})");
                }
            }
            _out.WriteLine($"real text: {HeadlessTestApp.RealRendering}; pairs stacked (labels too wide for a half): "
                + (stacked.Count == 0 ? "none" : string.Join(", ", stacked)));
            Assert.True(report.Count == 0, string.Join("\n", report));
        }
        finally
        {
            Loc.Instance.SetCulture("en");
            vm.IsSavingVideo = false;
            win.Close();
            vm.Dispose();
        }
    }

    // ── Real ffmpeg (NOCTIS_RECAP_VIDEO_TEST=1 and ffmpeg on this machine) ──

    private static string? FindTool(string name)
    {
        var exe = OperatingSystem.IsWindows() ? name + ".exe" : name;
        if (name == "ffmpeg" && Environment.GetEnvironmentVariable("NOCTIS_FFMPEG") is { Length: > 0 } set && File.Exists(set)) return set;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var p = Path.Combine(dir.Trim(), exe);
                if (File.Exists(p)) return p;
            }
            catch { /* a bad PATH entry */ }
        }
        return null;
    }

    private static (string Ffmpeg, string Ffprobe) RealTools()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("NOCTIS_RECAP_VIDEO_TEST") == "1", "set NOCTIS_RECAP_VIDEO_TEST=1 to export real videos");
        var ffmpeg = FindTool("ffmpeg");
        Assert.SkipWhen(ffmpeg == null, "no ffmpeg on this machine");
        var probe = Path.Combine(Path.GetDirectoryName(ffmpeg)!, OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe");
        if (!File.Exists(probe)) probe = FindTool("ffprobe")!;
        Assert.SkipWhen(probe == null, "no ffprobe on this machine");
        return (ffmpeg!, probe);
    }

    /// <summary>A 16-bit PCM WAV: a sine on every channel.</summary>
    private static void Wav(string path, int rate, int channels, double seconds, double freq)
    {
        var frames = (int)(rate * seconds);
        using var w = new BinaryWriter(File.Create(path));
        var data = frames * channels * 2;
        w.Write("RIFF"u8); w.Write(36 + data); w.Write("WAVE"u8);
        w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)channels); w.Write(rate);
        w.Write(rate * channels * 2); w.Write((short)(channels * 2)); w.Write((short)16);
        w.Write("data"u8); w.Write(data);
        for (var i = 0; i < frames; i++)
        {
            var v = (short)(0.3 * short.MaxValue * Math.Sin(2 * Math.PI * freq * i / rate));
            for (var c = 0; c < channels; c++) w.Write(v);
        }
    }

    private static (int Code, byte[] Out, string Err) Run(string exe, params string[] args)
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEndAsync();
        using var ms = new MemoryStream();
        p.StandardOutput.BaseStream.CopyTo(ms);
        p.WaitForExit();
        return (p.ExitCode, ms.ToArray(), err.Result);
    }

    /// <summary>The top-level MP4 boxes in file order.</summary>
    private static List<string> TopBoxes(string path)
    {
        var boxes = new List<string>();
        using var f = File.OpenRead(path);
        var head = new byte[16];
        while (f.Position + 8 <= f.Length)
        {
            f.ReadExactly(head, 0, 8);
            long size = (uint)(head[0] << 24 | head[1] << 16 | head[2] << 8 | head[3]);
            var type = System.Text.Encoding.ASCII.GetString(head, 4, 4);
            var headerLen = 8;
            if (size == 1) { f.ReadExactly(head, 8, 8); size = (long)System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(head.AsSpan(8)); headerLen = 16; }
            else if (size == 0) size = f.Length - f.Position + 8;
            boxes.Add(type);
            f.Position += size - headerLen;
        }
        return boxes;
    }

    /// <summary>RMS of each stereo channel of the file's audio between two times (s16, 48 kHz).</summary>
    private static (double L, double R) Rms(byte[] pcm, double from, double to)
    {
        int a = (int)(from * 48000), b = (int)(to * 48000);
        double l = 0, r = 0;
        for (var i = a; i < b; i++)
        {
            double x = BitConverter.ToInt16(pcm, i * 4) / 32768.0, y = BitConverter.ToInt16(pcm, i * 4 + 2) / 32768.0;
            l += x * x; r += y * y;
        }
        var n = Math.Max(1, b - a);
        return (Math.Sqrt(l / n), Math.Sqrt(r / n));
    }

    [Fact]
    public async Task RealFfmpeg_ShortStory_WithAndWithoutMusic_ReadBackWithFfprobe()
    {
        var (ffmpeg, ffprobe) = RealTools();
        _out.WriteLine($"ffmpeg: {ffmpeg} ({System.Text.Encoding.UTF8.GetString(Run(ffmpeg, "-version").Out).Split('\n')[0].Trim()})");
        Assert.Equal(RecapFfmpegState.Ready, await RecapVideo.CheckFfmpegAsync(ffmpeg));

        // Song A: mono 22,050 Hz; song B: six channels at 44,100 Hz.
        var a = Path.Combine(_dir, "a mono.wav");
        var b = Path.Combine(_dir, "b 5.1.wav");
        Wav(a, 22050, 1, 8, 440);
        Wav(b, 44100, 6, 8, 660);
        var story = ShortStory(
            (RecapSlideKind.Opening, 2, Clip("A", a, 1)),
            (RecapSlideKind.Minutes, 2, Clip("B", b, 1, fadeOut: true)),
            (RecapSlideKind.End, 2, null));

        foreach (var withMusic in new[] { true, false })
        {
            var assets = AssetsOf(story);
            var output = Path.Combine(_dir, withMusic ? "with music.mp4" : "without music.mp4");
            var progress = new Recorder();
            var sw = Stopwatch.StartNew();
            RecapVideoResult result;
            try { result = await new RecapVideo().ExportAsync(assets, ffmpeg, output, withMusic, progress, CancellationToken.None); }
            finally { assets.Release(); }
            _out.WriteLine($"{Path.GetFileName(output)}: {result.Outcome} {result.Error} in {sw.ElapsedMilliseconds} ms, {new FileInfo(output).Length / 1024} KB");
            Assert.Equal(RecapVideoOutcome.Saved, result.Outcome);
            Assert.Equal(100, progress.Values[^1]);
            Assert.Empty(Directory.GetFiles(_dir, "*.part"));

            var json = Run(ffprobe, "-v", "error", "-show_streams", "-show_format", "-of", "json", output);
            Assert.Equal(0, json.Code);
            using var doc = JsonDocument.Parse(json.Out);
            var streams = doc.RootElement.GetProperty("streams").EnumerateArray().ToList();
            var v = streams.Single(s => s.GetProperty("codec_type").GetString() == "video");
            Assert.Equal("h264", v.GetProperty("codec_name").GetString());
            Assert.Equal(1080, v.GetProperty("width").GetInt32());
            Assert.Equal(1920, v.GetProperty("height").GetInt32());
            Assert.Equal("yuv420p", v.GetProperty("pix_fmt").GetString());
            Assert.Equal("30/1", v.GetProperty("r_frame_rate").GetString());
            Assert.Equal("30/1", v.GetProperty("avg_frame_rate").GetString());
            Assert.Equal("180", v.GetProperty("nb_frames").GetString());
            Assert.Equal("bt709", v.GetProperty("color_space").GetString());
            var duration = double.Parse(doc.RootElement.GetProperty("format").GetProperty("duration").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
            Assert.InRange(duration, 6 - 1.0 / 30, 6 + 1.0 / 30);
            var boxes = TopBoxes(output);
            _out.WriteLine($"  boxes: {string.Join(" ", boxes)}; duration {duration}; streams: {string.Join(", ", streams.Select(s => s.GetProperty("codec_name").GetString()))}");
            Assert.True(boxes.IndexOf("moov") >= 0 && boxes.IndexOf("moov") < boxes.IndexOf("mdat"), "faststart: moov before mdat");

            var audio = streams.Where(s => s.GetProperty("codec_type").GetString() == "audio").ToList();
            if (!withMusic)
            {
                Assert.Empty(audio);
                continue;
            }
            var au = Assert.Single(audio);
            Assert.Equal("aac", au.GetProperty("codec_name").GetString());
            Assert.Equal("48000", au.GetProperty("sample_rate").GetString());
            Assert.Equal(2, au.GetProperty("channels").GetInt32());
            var audioDuration = double.Parse(au.GetProperty("duration").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
            Assert.InRange(audioDuration, 6 - 1.0 / 30, 6 + 1.0 / 30);

            var pcm = Run(ffmpeg, "-v", "error", "-i", output, "-map", "0:a:0", "-f", "s16le", "-ac", "2", "-ar", "48000", "-").Out;
            var songA = Rms(pcm, 0.8, 1.6);
            var songB = Rms(pcm, 2.4, 3.0);
            var end = Rms(pcm, 4.2, 5.9);
            _out.WriteLine($"  rms A (mono) {songA.L:0.000}/{songA.R:0.000}, B (5.1) {songB.L:0.000}/{songB.R:0.000}, end card {end.L:0.0000}/{end.R:0.0000}");
            Assert.True(songA.L > 0.05 && songA.R > 0.05, "the mono song plays on both sides");
            Assert.True(songB.L > 0.05 && songB.R > 0.05, "the six-channel song plays on both sides");
            Assert.True(end.L < 0.001 && end.R < 0.001, "silence under the end card");
        }
    }

    /// <summary>Not pass / fail beyond "saved": the 75-second story with music timed on this PC,
    /// with the memory of this process and of ffmpeg, for the report.</summary>
    [Fact]
    public async Task RealFfmpeg_YearStory_IsTimed()
    {
        var (ffmpeg, ffprobe) = RealTools();
        var tracks = Tracks();
        foreach (var t in tracks)
        {
            // Real three-minute songs in the library's formats (FLAC, MP3, AAC in M4A).
            var r = Run(ffmpeg, "-v", "error", "-y", "-f", "lavfi", "-i", "sine=frequency=330:sample_rate=44100:duration=180", "-ac", "2", t.FilePath);
            Assert.Equal(0, r.Code);
        }
        var story = YearStory(tracks);
        Assert.Equal(75, story.TotalDuration.TotalSeconds);
        var assets = AssetsOf(story);
        var me = Process.GetCurrentProcess();
        me.Refresh();
        var baseline = me.WorkingSet64;
        long peakMe = baseline, peakFfmpeg = 0;
        Process? encoderProcess = null;
        var video = new RecapVideo((exe, args) =>
        {
            var e = RecapVideo.StartFfmpeg(exe, args);
            encoderProcess = RecapVideo.ProcessOf(e);
            _out.WriteLine("ffmpeg " + string.Join(" ", args.Select(x => x.Contains(' ') || x.Contains(';') ? $"\"{x}\"" : x)));
            return e;
        });
        using var stop = new CancellationTokenSource();
        var sampler = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                me.Refresh();
                peakMe = Math.Max(peakMe, me.WorkingSet64);
                try
                {
                    if (encoderProcess is { HasExited: false } p) { p.Refresh(); peakFfmpeg = Math.Max(peakFfmpeg, p.WorkingSet64); }
                }
                catch { /* exited */ }
                await Task.Delay(100);
            }
        });
        var output = Path.Combine(_dir, "year.mp4");
        var sw = Stopwatch.StartNew();
        RecapVideoResult result;
        try { result = await video.ExportAsync(assets, ffmpeg, output, true, null, CancellationToken.None); }
        finally { assets.Release(); }
        sw.Stop();
        stop.Cancel();
        await sampler;
        Assert.Equal(RecapVideoOutcome.Saved, result.Outcome);
        var frames = 75 * 30;
        _out.WriteLine($"RECAP VIDEO 75 s story: {sw.Elapsed.TotalSeconds:0.0} s total, {frames / sw.Elapsed.TotalSeconds:0.0} frames a second, "
            + $"{new FileInfo(output).Length / 1024.0 / 1024.0:0.0} MB; test process working set {baseline / 1048576} MB before, peak {peakMe / 1048576} MB "
            + $"(+{(peakMe - baseline) / 1048576} MB); ffmpeg peak working set {peakFfmpeg / 1048576} MB; cores {Environment.ProcessorCount}");
        var json = Run(ffprobe, "-v", "error", "-show_entries", "stream=codec_name,nb_frames,duration", "-of", "compact", output);
        _out.WriteLine(System.Text.Encoding.UTF8.GetString(json.Out).Trim());
    }
}
