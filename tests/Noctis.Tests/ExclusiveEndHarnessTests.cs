using System.Diagnostics;
using System.Reflection;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Exclusive Mode seams on a REAL exclusive sink (lead review R1, 11-29). Explicit only: runs
/// when NOCTIS_EXCL_DEVICE names a render endpoint id, which must be active, muted and not the
/// Windows default; the player volume is 0 as well (an HDMI endpoint can ignore its mute in
/// exclusive mode), so the device renders digital silence. The sink's queue is sampled
/// continuously (bytes written by LibVLC, bytes queued): a seam is seamless when the next
/// track's first bytes arrive before the queue runs dry, and audio is lost when the queue is
/// cleared (a stop/flush) or the input stops before it has delivered the whole file.
/// NOCTIS_EXCL_RULE: "early" = the view model's advance before 061aeabd (Play(next) once
/// 0.5 s remain, after the 2 s start guard, whether or not anything is staged), "natural" =
/// after it (no early advance when nothing is staged). Both keep the view model's
/// natural-end fallback (armed 0.75 s before the end, fires 1.4 s later) and TrackEnded.
/// </summary>
public class ExclusiveEndHarnessTests : IDisposable
{
    private readonly ITestOutputHelper _o;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "noctis-excl-" + Guid.NewGuid().ToString("N"));
    private readonly string? _out = Environment.GetEnvironmentVariable("NOCTIS_EOT_OUT");

    public ExclusiveEndHarnessTests(ITestOutputHelper o)
    {
        _o = o;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* temp folder */ }
    }

    private void W(string line)
    {
        _o.WriteLine(line);
        if (!string.IsNullOrEmpty(_out)) lock (typeof(ExclusiveEndHarnessTests)) File.AppendAllText(_out, line + Environment.NewLine);
    }

    private static string? Ffmpeg() => new AudioConverterService(() => string.Empty, new MetadataService()).GetFfmpegPath();

    /// <summary>A sine of its own frequency per track (never silent, so no trim can shorten it).</summary>
    private string Track(string name, double seconds, int rate, string ext, double hz)
    {
        var wav = Path.Combine(_dir, name + ".wav");
        var frames = (int)(seconds * rate);
        using (var w = new WaveFileWriter(wav, new WaveFormat(rate, 16, 2)))
        {
            var buf = new byte[frames * 4];
            for (var i = 0; i < frames; i++)
            {
                var v = (short)(Math.Sin(2 * Math.PI * hz * i / rate) * 8000);
                BitConverter.TryWriteBytes(buf.AsSpan(i * 4), v);
                BitConverter.TryWriteBytes(buf.AsSpan(i * 4 + 2), v);
            }
            w.Write(buf, 0, buf.Length);
        }
        if (ext == "wav") return wav;
        var dst = Path.Combine(_dir, name + "." + ext);
        var psi = new ProcessStartInfo(Ffmpeg()!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        var codec = ext == "flac" ? new[] { "-c:a", "flac" } : new[] { "-c:a", "libmp3lame", "-b:a", "192k" };
        foreach (var a in new[] { "-y", "-v", "error", "-i", wav }.Concat(codec).Append(dst)) psi.ArgumentList.Add(a);
        using (var p = Process.Start(psi)!) { p.StandardError.ReadToEnd(); p.WaitForExit(); }
        Assert.True(File.Exists(dst), "ffmpeg failed for " + dst);
        return dst;
    }

    private sealed record Sample(long Us, long Written, int Buffered, int Track, bool HasSink);

    [Theory]
    [InlineData("flac", 44100)]
    [InlineData("flac", 48000)]
    [InlineData("mp3", 44100)]
    public void ExclusiveSeams(string ext, int rate)
    {
        var deviceId = Environment.GetEnvironmentVariable("NOCTIS_EXCL_DEVICE");
        Assert.SkipWhen(string.IsNullOrEmpty(deviceId), "set NOCTIS_EXCL_DEVICE (a muted spare endpoint)");
        Assert.SkipWhen(NullWavePlayer.SilentMode, "needs a real device (not NOCTIS_AOUT=dummy)");
        Assert.SkipWhen(ext == "mp3" && Ffmpeg() == null, "no ffmpeg");
        var rule = Environment.GetEnvironmentVariable("NOCTIS_EXCL_RULE") ?? "natural";

        // Safety: the endpoint must be a muted spare, never the owner's default device.
        using (var en = new MMDeviceEnumerator())
        {
            var dev = en.GetDevice(deviceId);
            var def = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            Assert.True(dev.State == DeviceState.Active, "endpoint not active");
            Assert.True(dev.ID != def.ID, "the endpoint is the Windows default device: refusing");
            Assert.True(dev.AudioEndpointVolume.Mute, "the endpoint is not muted: refusing");
            W($"== exclusive {ext} {rate} Hz, rule={rule}, endpoint={dev.FriendlyName}");
        }

        var secs = new[] { 6.0, 2.0, 6.0 };
        var files = new[] { Track("a", secs[0], rate, ext, 440), Track("b", secs[1], rate, ext, 660), Track("c", secs[2], rate, ext, 880) };
        var bytesPerSec = rate * 4; // the sink's rate, once known (LibVLC converts to it)

        using var player = new VlcAudioPlayer();
        player.Volume = 0;
        player.IsMuted = false;
        player.SetGapless(true);
        player.SetOutputDevice(deviceId);
        player.SetExclusiveMode(true);
        var t = typeof(VlcAudioPlayer);
        var sinkField = t.GetField("_exclusiveOut", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var builtField = t.GetField("_outputModeExclusiveBuilt", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var sw0 = Stopwatch.StartNew();
        while (!(bool)builtField.GetValue(player)! && sw0.ElapsedMilliseconds < 5000) Thread.Sleep(20);
        Assert.True((bool)builtField.GetValue(player)!, "exclusive players never built");

        var clock = Stopwatch.StartNew();
        long Us() => clock.ElapsedTicks * 1_000_000 / Stopwatch.Frequency;
        var events = new List<(long Us, string Line)>();
        void Note(string s) { lock (events) events.Add((Us(), s)); }
        var current = 0; var ended = 0; var advancing = 0; long trackStartUs = 0;
        System.Threading.Timer? fallback = null; var fallbackArmedFor = -1; TimeSpan armedPos = default;
        TimeSpan lastPos = default;

        void Advance(int to, string why)
        {
            Note($"advance -> {to} ({why})");
            Volatile.Write(ref current, to);
            Interlocked.Exchange(ref trackStartUs, Us());
            ThreadPool.QueueUserWorkItem(_ => { player.Play(files[to]); Thread.Sleep(300); Volatile.Write(ref advancing, 0); });
        }
        void TryAdvance(string why)
        {
            var cur = Volatile.Read(ref current);
            if (cur < files.Length - 1 && Interlocked.CompareExchange(ref advancing, 1, 0) == 0) Advance(cur + 1, why);
        }
        var lastEnded = 0;
        player.TrackEnded += (_, _) =>
        {
            Interlocked.Increment(ref ended);
            if (Volatile.Read(ref current) == files.Length - 1) Volatile.Write(ref lastEnded, 1);
            Note($"TrackEnded (current={Volatile.Read(ref current)})");
            TryAdvance("TrackEnded");
        };
        DebugLogger.IsEnabled = true;
        Action<DebugLogger.LogEntry> hook = en =>
        {
            if (en.Category == DebugLogger.Category.Playback &&
                (en.Action.StartsWith("Exclusive", StringComparison.Ordinal) || en.Action.StartsWith("VLC.", StringComparison.Ordinal) ||
                 en.Action.StartsWith("GaplessEngine.EndWatchdog", StringComparison.Ordinal) || en.Action.StartsWith("Gapless.", StringComparison.Ordinal)))
                Note($"{en.Action} | {en.Metadata}");
        };
        DebugLogger.EntryAdded += hook;
        player.PlaybackError += (_, e) => Note("PlaybackError " + e);
        player.PositionChanged += (_, pos) =>
        {
            lastPos = pos;
            var cur = Volatile.Read(ref current);
            if (Volatile.Read(ref advancing) != 0) return;
            var dur = player.Duration;
            if (dur <= TimeSpan.Zero) return;
            var sinceStartMs = (Us() - Interlocked.Read(ref trackStartUs)) / 1000;
            // Before 061aeabd: the early advance, unstaged, once out of the 2 s start guard.
            if (rule == "early" && cur < files.Length - 1 && sinceStartMs > 2000 && dur - pos <= TimeSpan.FromSeconds(0.5))
            {
                TryAdvance($"early, remaining {(dur - pos).TotalMilliseconds:F0} ms");
                return;
            }
            // The view model's natural-end fallback.
            if (pos >= dur - TimeSpan.FromSeconds(0.75) && fallbackArmedFor != cur && sinceStartMs > 300)
            {
                fallbackArmedFor = cur; armedPos = pos;
                fallback?.Dispose();
                fallback = new System.Threading.Timer(_ =>
                {
                    if (Volatile.Read(ref current) != cur) return;
                    if (lastPos > armedPos + TimeSpan.FromSeconds(0.75)) return;
                    if (cur == files.Length - 1) Volatile.Write(ref lastEnded, 1);
                    Note($"fallback fires (current={cur})");
                    TryAdvance("fallback");
                }, null, 1400, Timeout.Infinite);
            }
        };

        // Sampler: the sink's queue, every ~0.5 ms.
        var samples = new List<Sample>(200_000);
        var stop = false;
        var sampler = new Thread(() =>
        {
            while (!Volatile.Read(ref stop))
            {
                var sink = sinkField.GetValue(player);
                if (sink != null)
                {
                    var st = sink.GetType();
                    var buffer = (BufferedWaveProvider)st.GetField("_buffer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(sink)!;
                    var written = (long)st.GetField("_bytesWritten", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(sink)!;
                    samples.Add(new Sample(Us(), written, buffer.BufferedBytes, Volatile.Read(ref current), true));
                }
                var until = Us() + 500;
                while (Us() < until) Thread.SpinWait(50);
            }
        }) { IsBackground = true, Priority = ThreadPriority.AboveNormal };
        sampler.Start();

        Note("play a");
        Interlocked.Exchange(ref trackStartUs, Us());
        player.Play(files[0]);
        // Pin check while the first track opens (volume 0, endpoint muted).
        var sw = Stopwatch.StartNew();
        object? firstSink = null;
        while (firstSink == null && sw.ElapsedMilliseconds < 5000) { Thread.Sleep(5); firstSink = sinkField.GetValue(player); }
        Assert.NotNull(firstSink);
        var sinkType = firstSink!.GetType();
        var pinned = (string?)sinkType.GetProperty("DeviceId")!.GetValue(firstSink);
        var exclusive = (bool)sinkType.GetProperty("IsExclusive")!.GetValue(firstSink)!;
        var sinkRate = (int)sinkType.GetProperty("SampleRate")!.GetValue(firstSink)!;
        bytesPerSec = sinkRate * 4;
        W($"sink device={pinned}, exclusive={exclusive}, rate={sinkRate}");
        if (!string.Equals(pinned, deviceId, StringComparison.OrdinalIgnoreCase))
        {
            player.Stop();
            Assert.Fail("sink not on the pinned endpoint: stopped");
        }

        while (Volatile.Read(ref lastEnded) == 0 && sw.ElapsedMilliseconds < 40000)
            Thread.Sleep(20);
        Thread.Sleep(2500);
        player.Stop();
        Thread.Sleep(300);
        Volatile.Write(ref stop, true);
        sampler.Join();
        DebugLogger.EntryAdded -= hook;

        // ── analysis ──
        lock (events) foreach (var (us, line) in events) W($"  {us / 1000,7} ms  {line}");
        // Per track: bytes LibVLC delivered (written while that track was current, until the next advance).
        var perTrack = new long[files.Length];
        var flushLoss = new long[files.Length];
        for (var i = 1; i < samples.Count; i++)
        {
            var a = samples[i - 1]; var b = samples[i];
            var dw = b.Written - a.Written;
            var trackOfBytes = a.Track;
            perTrack[trackOfBytes] += dw;
            // Queue shrank by more than what a render pull takes (one 100 ms device buffer):
            // the rest was cleared (stop/flush).
            var consumed = a.Buffered + dw - b.Buffered;
            var maxPull = bytesPerSec / 10 + 4096;
            if (consumed > maxPull) flushLoss[trackOfBytes] += consumed - maxPull;
        }
        // Seam gaps: per advance, how long the queue sat empty before the next track's first bytes.
        var dryRuns = new List<(long FromUs, long ToUs)>();
        long? dryFrom = null;
        foreach (var s in samples)
        {
            if (s.Buffered == 0 && dryFrom == null) dryFrom = s.Us;
            else if (s.Buffered > 0 && dryFrom != null) { dryRuns.Add((dryFrom.Value, s.Us)); dryFrom = null; }
        }
        var playedSpan = (samples.First(s => s.Written > 0).Us, samples.Last(s => s.Buffered > 0).Us);
        foreach (var d in dryRuns.Where(d => d.FromUs > playedSpan.Item1 && d.ToUs < playedSpan.Item2))
            W($"  queue empty {d.FromUs / 1000}..{d.ToUs / 1000} ms = {(d.ToUs - d.FromUs) / 1000.0:F1} ms (audible gap: this minus up to the 100 ms device buffer)");
        for (var i = 0; i < files.Length; i++)
        {
            var want = (long)(secs[i] * sinkRate) * 4;
            W($"track {i}: delivered {perTrack[i] * 1000.0 / bytesPerSec:F1} ms of {secs[i] * 1000:F0} ms (undelivered {(want - perTrack[i]) * 1000.0 / bytesPerSec:F1} ms), cleared from the queue {flushLoss[i] * 1000.0 / bytesPerSec:F1} ms");
        }
        W($"TrackEnded x{ended}");
    }
}
