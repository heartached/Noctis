using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using SkiaSharp;

namespace Noctis.Services;

/// <summary>
/// The story's timeline at the video's frame rate: which slide, how far into it and the change in
/// progress at frame k, worked out from k alone (k x 1000 / fps ms from the start). The same
/// positions <see cref="ViewModels.RecapPlayback"/> reaches by Advance(1000 / fps) per frame, but
/// with no running sum: a slide that starts on a whole frame starts on that frame in every export.
/// </summary>
public sealed class RecapVideoSchedule
{
    private readonly double[] _starts;
    private readonly double[] _durations;

    public RecapVideoSchedule(IReadOnlyList<TimeSpan> durations, int fps = RecapVideo.Fps)
    {
        Fps = fps;
        // As RecapPlayback: every slide at least 1 ms.
        _durations = durations.Select(d => Math.Max(1, d.TotalMilliseconds)).ToArray();
        if (_durations.Length == 0) _durations = new[] { 1.0 };
        _starts = new double[_durations.Length];
        for (var i = 1; i < _durations.Length; i++) _starts[i] = _starts[i - 1] + _durations[i - 1];
        TotalMs = _starts[^1] + _durations[^1];
    }

    public int Fps { get; }
    public double TotalMs { get; }
    public int SlideCount => _durations.Length;
    /// <summary>The story's length at <see cref="Fps"/>: duration x fps, rounded to whole frames.</summary>
    public int FrameCount => Math.Max(1, (int)Math.Round(TotalMs * Fps / 1000.0));

    public double TimeOf(int frame) => frame * 1000.0 / Fps;

    public double StartOf(int slide) => _starts[Math.Clamp(slide, 0, _starts.Length - 1)];

    /// <summary>The first frame that shows <paramref name="slide"/>.</summary>
    public int FirstFrameOf(int slide) => (int)Math.Ceiling(StartOf(slide) * Fps / 1000.0 - 1e-9);

    /// <summary>The moment frame <paramref name="frame"/> shows: always moving forward, the slide
    /// before it the one being left (at its end), as an auto-advance leaves it.</summary>
    public RecapFrame FrameAt(int frame)
    {
        var g = TimeOf(frame);
        var i = _starts.Length - 1;
        while (i > 0 && _starts[i] > g) i--;
        var t = Math.Clamp(g - _starts[i], 0, _durations[i]);
        return i == 0 ? new RecapFrame(0, t) : new RecapFrame(i, t, i - 1, _durations[i - 1], 1);
    }
}

/// <summary>A part of one song under the video: from <see cref="FileStartMs"/> into the file,
/// placed at <see cref="AtMs"/> on the story's timeline for <see cref="LengthMs"/>, faded in from
/// its start and out from <see cref="FadeOutAtMs"/> (both relative to the part's start).</summary>
public sealed record RecapAudioPart(string FilePath, double FileStartMs, double AtMs, double LengthMs,
    double FadeInMs, double FadeOutAtMs, double FadeOutMs);

/// <summary>How the export went.</summary>
public enum RecapVideoOutcome { Saved, Cancelled, Failed }

public readonly record struct RecapVideoResult(RecapVideoOutcome Outcome, string Error = "");

/// <summary>What the ffmpeg the app found can do for the video.</summary>
public enum RecapFfmpegState { Ready, Missing, TooOld }

/// <summary>A running encoder: raw frames go into <see cref="Input"/>; <see cref="Exited"/> gives
/// the exit code; <see cref="ErrorTail"/> its last error line. Tests fake it.</summary>
public interface IRecapEncoder : IDisposable
{
    Stream Input { get; }
    Task<int> Exited { get; }
    string ErrorTail { get; }
    void Kill();
}

/// <summary>
/// "Save video" for the recap story: every frame drawn by <see cref="RecapPainter.Draw"/>, the
/// screen's own drawing, at the story time the live story shows it (no controls, full motion,
/// the bands' sweep between slides), piped as raw RGBA into ffmpeg, which mixes the story's song
/// parts straight from the user's files and writes an H.264 / AAC MP4 (1920 x 1080, 30 fps,
/// faststart). One frame buffer, no temp images; the frames are drawn on a below-normal
/// thread and ffmpeg runs below normal priority. The file is written next to the one the user
/// picked and replaces it only once complete; a cancel or a failure deletes it.
/// </summary>
public sealed class RecapVideo
{
    public const int Fps = 30;
    public const int Width = RecapPainter.ExportWidth, Height = RecapPainter.ExportHeight;
    /// <summary>Cross-fade between two songs, centred on the slide change.</summary>
    public const double CrossFadeMs = 600;
    public const int SampleRate = 48000;

    private readonly Func<string, IReadOnlyList<string>, IRecapEncoder> _start;
    private readonly Func<string, string, double, CancellationToken, Task<bool>> _canRead;

    /// <param name="start">Starts ffmpeg with the arguments (tests: a fake).</param>
    /// <param name="canRead">Whether ffmpeg can read the audio of a file from a point (tests: a fake).</param>
    public RecapVideo(Func<string, IReadOnlyList<string>, IRecapEncoder>? start = null,
        Func<string, string, double, CancellationToken, Task<bool>>? canRead = null)
    {
        _start = start ?? FfmpegEncoder.Start;
        _canRead = canRead ?? CanReadAsync;
    }

    // ── The music: the story's clips as parts of songs on the timeline ──

    /// <summary>
    /// The song parts under the story, from its clips, on the live story's timeline
    /// (<see cref="RecapMusic"/>): slides in a row with the same song are one part (it carries on);
    /// a song starts at its start offset the moment its slide comes, never before, and fades in
    /// over <see cref="CrossFadeMs"/>; at the change to another song or to silence it fades out over
    /// the next <see cref="CrossFadeMs"/>; a clip marked FadeOut fades out over the last
    /// <see cref="RecapMusic.TailFadeMs"/> of its slide and ends with it; no clip (the end card) is
    /// silence. A clip <paramref name="usable"/> rejects (missing, unreadable) is silence too.
    /// </summary>
    public static IReadOnlyList<RecapAudioPart> AudioParts(RecapStory story, Func<RecapClip, bool> usable)
    {
        // Runs of slides naming the same song; FadeAt: where a FadeOut slide's tail starts.
        var runs = new List<(RecapClip? Clip, double Start, double End, double? FadeAt)>();
        double at = 0;
        foreach (var slide in story.Slides)
        {
            var dur = Math.Max(1, slide.Duration.TotalMilliseconds);
            var clip = slide.Clip;
            double? fadeAt = clip?.FadeOut == true ? at + dur - Math.Min(RecapMusic.TailFadeMs, dur) : null;
            if (runs.Count > 0 && runs[^1].Clip is { } open && clip != null && open.SameSong(clip))
            {
                var r = runs[^1];
                runs[^1] = (r.Clip, r.Start, at + dur, fadeAt);
            }
            else
            {
                runs.Add((clip, at, at + dur, fadeAt));
            }
            at += dur;
        }

        var total = at;
        var parts = new List<RecapAudioPart>();
        foreach (var (clip, start, end, fadeAt) in runs)
        {
            if (clip is not { FilePath: { Length: > 0 } } || !usable(clip)) continue;
            var offset = Math.Max(0, clip.StartOffset.TotalMilliseconds);
            double length, fadeOutAt, fadeOut;
            if (fadeAt is { } from)
            {
                length = end - start;
                fadeOutAt = from - start;
                fadeOut = end - from;
            }
            else
            {
                length = Math.Min(end + CrossFadeMs, total) - start;
                fadeOutAt = end - start;
                fadeOut = CrossFadeMs;
            }
            var fadeIn = Math.Min(CrossFadeMs, length);
            // A fade of 0 would be ffmpeg's default second: keep at least a millisecond.
            fadeOutAt = Math.Clamp(fadeOutAt, 0, Math.Max(0, length - 1));
            fadeOut = Math.Max(Math.Min(fadeOut, length - fadeOutAt), Math.Min(1, length));
            parts.Add(new RecapAudioPart(clip.FilePath!, offset, start, length, fadeIn, fadeOutAt, fadeOut));
        }
        return parts;
    }

    private static string Sec(double ms) => Math.Round(ms / 1000.0, 3).ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>
    /// The filter graph: the frames from RGB to BT.709 limited-range 4:2:0 (the matrix players
    /// assume for HD), and with music each part turned into 48 kHz stereo (any channel count or
    /// rate), faded and delayed to its place, summed over a silent bed as long as the story.
    /// </summary>
    public static string FilterGraph(IReadOnlyList<RecapAudioPart> parts, double totalMs, bool withMusic)
    {
        var graph = "[0:v]scale=out_color_matrix=bt709:out_range=tv,format=yuv420p[v]";
        if (!withMusic) return graph;
        var bed = $"anullsrc=r={SampleRate}:cl=stereo,atrim=end={Sec(totalMs)}";
        if (parts.Count == 0) return $"{graph};{bed}[aout]";
        var sb = new System.Text.StringBuilder(graph).Append(';').Append(bed).Append("[bed]");
        for (var i = 0; i < parts.Count; i++)
        {
            var p = parts[i];
            var delay = ((long)Math.Round(p.AtMs)).ToString(CultureInfo.InvariantCulture);
            sb.Append($";[{i + 1}:a]aformat=sample_fmts=fltp:sample_rates={SampleRate}:channel_layouts=stereo")
              .Append($",afade=t=in:st=0:d={Sec(p.FadeInMs)}")
              .Append($",afade=t=out:st={Sec(p.FadeOutAtMs)}:d={Sec(p.FadeOutMs)}")
              .Append($",adelay={delay}|{delay}[a{i + 1}]");
        }
        sb.Append(";[bed]");
        for (var i = 0; i < parts.Count; i++) sb.Append($"[a{i + 1}]");
        sb.Append($"amix=inputs={parts.Count + 1}:duration=first:dropout_transition=0:normalize=0[aout]");
        return sb.ToString();
    }

    /// <summary>The whole ffmpeg argument list (pure; unit-tested).</summary>
    public static List<string> BuildArgs(string outputPath, RecapVideoSchedule schedule, IReadOnlyList<RecapAudioPart> parts, bool withMusic)
    {
        var args = new List<string>
        {
            "-hide_banner", "-loglevel", "error", "-y",
            "-f", "rawvideo", "-pix_fmt", "rgba", "-video_size", $"{Width}x{Height}",
            "-framerate", schedule.Fps.ToString(CultureInfo.InvariantCulture), "-i", "pipe:0",
        };
        if (withMusic)
            foreach (var p in parts)
                args.AddRange(new[] { "-ss", Sec(p.FileStartMs), "-t", Sec(p.LengthMs), "-i", p.FilePath });
        args.AddRange(new[] { "-filter_complex", FilterGraph(withMusic ? parts : Array.Empty<RecapAudioPart>(), schedule.TotalMs, withMusic), "-map", "[v]" });
        if (withMusic) args.AddRange(new[] { "-map", "[aout]" });
        else args.Add("-an");
        args.AddRange(new[]
        {
            // CRF 20: the story is soft gradients and type; 18 (the lyric clip's) only made the file bigger.
            // A 10-frame lookahead (x264's default is 40): ffmpeg's peak memory 580 -> 369 MB
            // (measured 12-19 on a frame of the same size, then 1080 x 1920).
            "-c:v", "libx264", "-crf", "20", "-rc-lookahead", "10", "-pix_fmt", "yuv420p",
            "-colorspace", "bt709", "-color_primaries", "bt709", "-color_trc", "bt709", "-color_range", "tv",
        });
        if (withMusic)
            args.AddRange(new[] { "-c:a", "aac", "-b:a", "192k", "-ar", SampleRate.ToString(CultureInfo.InvariantCulture), "-ac", "2" });
        args.AddRange(new[] { "-t", Sec(schedule.TotalMs), "-movflags", "+faststart", "-f", "mp4", outputPath });
        return args;
    }

    /// <summary>The unfinished file, next to the one the user picked (a rename, not a copy, when done).</summary>
    public static string WorkPathFor(string outputPath)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(outputPath)) ?? ".";
        return Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(outputPath)}.{Guid.NewGuid():N}.part");
    }

    // ── The export ──

    /// <summary>
    /// Writes the story of <paramref name="assets"/> (the caller holds a retain on them) as an MP4
    /// to <paramref name="outputPath"/>. Progress goes 0-99 over the frames and 100 when the file
    /// is in place. Never throws.
    /// </summary>
    public async Task<RecapVideoResult> ExportAsync(RecapAssets assets, string ffmpeg, string outputPath, bool withMusic,
        IProgress<int>? progress, CancellationToken ct)
    {
        var story = assets.Story;
        var schedule = new RecapVideoSchedule(story.Slides.Select(s => s.Duration).ToList());
        var work = WorkPathFor(outputPath);
        IRecapEncoder? encoder = null;
        var ok = false;
        try
        {
            progress?.Report(0);
            var parts = withMusic ? await UsablePartsAsync(story, ffmpeg, ct).ConfigureAwait(false) : Array.Empty<RecapAudioPart>();
            ct.ThrowIfCancellationRequested();
            encoder = _start(ffmpeg, BuildArgs(work, schedule, parts, withMusic));
            bool written;
            using (ct.Register(static e => ((IRecapEncoder)e!).Kill(), encoder))
            {
                var enc = encoder;
                written = await RunBelowNormal(() => WriteFrames(assets, schedule, enc, progress, ct)).ConfigureAwait(false);
                var code = await encoder.Exited.ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (code != 0 || !written)
                    return new RecapVideoResult(RecapVideoOutcome.Failed,
                        string.IsNullOrWhiteSpace(encoder.ErrorTail) ? $"exit {code}" : encoder.ErrorTail);
            }
            if (!File.Exists(work)) return new RecapVideoResult(RecapVideoOutcome.Failed, "no file written");
            File.Move(work, outputPath, overwrite: true);
            ok = true;
            progress?.Report(100);
            return new RecapVideoResult(RecapVideoOutcome.Saved);
        }
        catch (OperationCanceledException)
        {
            return new RecapVideoResult(RecapVideoOutcome.Cancelled);
        }
        catch (Exception ex)
        {
            DebugLogger.Log(DebugLogger.Category.UI, DebugLogger.Level.Error, "Recap video failed", ex.Message);
            return new RecapVideoResult(RecapVideoOutcome.Failed, ex.Message);
        }
        finally
        {
            if (encoder != null)
            {
                if (!ok)
                {
                    encoder.Kill();
                    // Let it let go of the file before it is deleted.
                    await Task.WhenAny(encoder.Exited, Task.Delay(5000)).ConfigureAwait(false);
                }
                encoder.Dispose();
            }
            if (!ok) await DeletePartialAsync(work).ConfigureAwait(false);
        }
    }

    /// <summary>Draws every frame into one reused buffer and writes it to ffmpeg; false when
    /// ffmpeg stopped reading (it failed: its exit code says why).</summary>
    private static bool WriteFrames(RecapAssets assets, RecapVideoSchedule schedule, IRecapEncoder encoder,
        IProgress<int>? progress, CancellationToken ct)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(Width, Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(bitmap);
        // Its own pictures at the video's size: the window's (at the screen's size) stay as they are.
        using var pictures = assets.NewPictures();
        var input = encoder.Input;
        var n = schedule.FrameCount;
        var reported = 0;
        for (var k = 0; k < n; k++)
        {
            ct.ThrowIfCancellationRequested();
            canvas.Clear(SKColors.Black);
            // Reduced motion never applies here: the video has the story's full motion.
            RecapPainter.Draw(canvas, assets, schedule.FrameAt(k), Width, Height, pictures: pictures);
            canvas.Flush();
            try { input.Write(bitmap.GetPixelSpan()); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                ct.ThrowIfCancellationRequested();
                return false;
            }
            var pct = (int)(99L * (k + 1) / n);
            if (pct != reported) progress?.Report(reported = pct);
        }
        try { input.Close(); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            ct.ThrowIfCancellationRequested();
            return false;
        }
        return true;
    }

    private static Task<T> RunBelowNormal<T>(Func<T> work)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { done.SetResult(work()); }
            catch (Exception ex) { done.SetException(ex); }
        })
        { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "Recap video frames" };
        thread.Start();
        return done.Task;
    }

    /// <summary>The story's parts whose files are there and readable from their start.</summary>
    private async Task<IReadOnlyList<RecapAudioPart>> UsablePartsAsync(RecapStory story, string ffmpeg, CancellationToken ct)
    {
        var verdict = new Dictionary<(string, double), bool>();
        foreach (var slide in story.Slides)
        {
            if (slide.Clip is not { FilePath: { Length: > 0 } path } clip) continue;
            var key = (path, clip.StartOffset.TotalMilliseconds);
            if (verdict.ContainsKey(key)) continue;
            verdict[key] = File.Exists(path) && await _canRead(ffmpeg, path, key.Item2, ct).ConfigureAwait(false);
        }
        return AudioParts(story, c => verdict.TryGetValue((c.FilePath!, c.StartOffset.TotalMilliseconds), out var v) && v);
    }

    /// <summary>Half a second of the file's first audio stream decodes from the clip's start.</summary>
    private static async Task<bool> CanReadAsync(string ffmpeg, string path, double fromMs, CancellationToken ct)
    {
        var (code, _) = await RunAsync(ffmpeg, new[]
        {
            "-hide_banner", "-loglevel", "error", "-ss", Sec(fromMs), "-t", "0.5", "-i", path, "-map", "0:a:0", "-f", "null", "-",
        }, ct).ConfigureAwait(false);
        return code == 0;
    }

    // ── ffmpeg: found, and able (libx264, amix with normalize) ──

    private static readonly ConcurrentDictionary<string, RecapFfmpegState> States = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether <paramref name="ffmpeg"/> can make the video: it needs the libx264 encoder
    /// and amix's "normalize" option (asked from ffmpeg itself, not guessed from a version number).
    /// Remembered per path.</summary>
    public static async Task<RecapFfmpegState> CheckFfmpegAsync(string? ffmpeg, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(ffmpeg) || !File.Exists(ffmpeg)) return RecapFfmpegState.Missing;
        if (States.TryGetValue(ffmpeg, out var known)) return known;
        var (c1, encoders) = await RunAsync(ffmpeg, new[] { "-hide_banner", "-encoders" }, ct).ConfigureAwait(false);
        var (c2, amix) = await RunAsync(ffmpeg, new[] { "-hide_banner", "-h", "filter=amix" }, ct).ConfigureAwait(false);
        RecapFfmpegState state;
        if (c1 < 0 && c2 < 0) state = RecapFfmpegState.Missing;
        else state = encoders.Contains(" libx264 ", StringComparison.Ordinal) && amix.Contains("normalize", StringComparison.Ordinal)
            ? RecapFfmpegState.Ready : RecapFfmpegState.TooOld;
        States[ffmpeg] = state;
        return state;
    }

    /// <summary>Runs ffmpeg below normal priority to the end: (exit code, stdout); -1 when it could not start.</summary>
    private static async Task<(int Code, string Out)> RunAsync(string ffmpeg, IEnumerable<string> args, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = ffmpeg,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p == null) return (-1, string.Empty);
            FfmpegEncoder.Lower(p);
            var stdout = p.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var stderr = p.StandardError.ReadToEndAsync(CancellationToken.None);
            try
            {
                using (ct.Register(() => { try { if (!p.HasExited) p.Kill(true); } catch { } }))
                    await p.WaitForExitAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                try { await Task.WhenAll(stdout, stderr).ConfigureAwait(false); } catch { }
            }
            return (p.ExitCode, stdout.IsCompletedSuccessfully ? stdout.Result : string.Empty);
        }
        catch (OperationCanceledException) { throw; }
        catch { return (-1, string.Empty); }
    }

    /// <summary>Removes the unfinished file. ffmpeg is gone by then, but Windows can hold the
    /// handle a moment after it exits, so a few short retries (as the lyric clip export).</summary>
    private static async Task DeletePartialAsync(string path)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                if (!File.Exists(path)) return;
                File.Delete(path);
                return;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            await Task.Delay(50).ConfigureAwait(false);
        }
    }

    /// <summary>ffmpeg as a child process reading the frames from its standard input.</summary>
    private sealed class FfmpegEncoder : IRecapEncoder
    {
        private readonly Process _process;
        private readonly Queue<string> _errors = new();

        private FfmpegEncoder(Process process)
        {
            _process = process;
            _process.ErrorDataReceived += (_, e) =>
            {
                if (string.IsNullOrWhiteSpace(e.Data)) return;
                lock (_errors)
                {
                    _errors.Enqueue(e.Data.Trim());
                    while (_errors.Count > 4) _errors.Dequeue();
                }
            };
            _process.OutputDataReceived += (_, _) => { };
            _process.BeginErrorReadLine();
            _process.BeginOutputReadLine();
            Exited = WaitAsync();
        }

        public static IRecapEncoder Start(string ffmpeg, IReadOnlyList<string> args)
        {
            var psi = new ProcessStartInfo
            {
                FileName = ffmpeg,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            var p = Process.Start(psi) ?? throw new InvalidOperationException("ffmpeg did not start");
            Lower(p);
            return new FfmpegEncoder(p);
        }

        /// <summary>Below normal priority: the owner may be gaming while it encodes.</summary>
        internal static void Lower(Process p)
        {
            // Never raised: a child of an app started at Idle priority stays there.
            try
            {
                if (p.PriorityClass is not (ProcessPriorityClass.BelowNormal or ProcessPriorityClass.Idle))
                    p.PriorityClass = ProcessPriorityClass.BelowNormal;
            }
            catch { /* exited already, or not allowed */ }
        }

        public Process Process => _process;
        public Stream Input => _process.StandardInput.BaseStream;
        public Task<int> Exited { get; }

        public string ErrorTail
        {
            get { lock (_errors) return _errors.LastOrDefault() ?? string.Empty; }
        }

        private async Task<int> WaitAsync()
        {
            await _process.WaitForExitAsync().ConfigureAwait(false);
            return _process.ExitCode;
        }

        public void Kill()
        {
            try { if (!_process.HasExited) _process.Kill(true); } catch { /* gone */ }
        }

        public void Dispose()
        {
            try { _process.StandardInput.Dispose(); } catch { }
            _process.Dispose();
        }
    }

    /// <summary>The real encoder's process (the export's measurements in the tests read its memory).</summary>
    internal static Process? ProcessOf(IRecapEncoder encoder) => (encoder as FfmpegEncoder)?.Process;

    /// <summary>Starts the real ffmpeg (tests wrap it to measure).</summary>
    internal static IRecapEncoder StartFfmpeg(string ffmpeg, IReadOnlyList<string> args) => FfmpegEncoder.Start(ffmpeg, args);
}
