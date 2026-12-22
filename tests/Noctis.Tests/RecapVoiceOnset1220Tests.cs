using System.Diagnostics;
using System.Runtime.InteropServices;
using LibVLCSharp.Shared;
using NAudio.Wave;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-20b "a noise at the start" of the story's music: the real clip path, end to end, without an
/// audio device. A real LibVLC MediaPlayer (the app's LibVLC options) decodes a steady sine from a
/// file at the clip's offset through the same audio callbacks VlcRecapVoice uses, into the real
/// <see cref="RecapPcmSink"/> (buffer, gain stage), pulled in real time by a recording output the
/// way WASAPI pulls; <see cref="RecapMusic"/> drives it on a real clock with a 25 ms pump as in the
/// app. Measured: what the decoder hands over (a burst, garbage, pre-seek audio), the first samples
/// that reach the device (level, jumps), the cue-to-first-sample time cold and opened ahead,
/// pause / resume / mute, and what the device still holds when the output stops.
/// </summary>
public class RecapVoiceOnset1220Tests : IDisposable
{
    private readonly ITestOutputHelper _o;
    private readonly string _dir;

    public RecapVoiceOnset1220Tests(ITestOutputHelper o)
    {
        _o = o;
        _dir = Path.Combine(AppContext.BaseDirectory, "recap-onset-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private const int Rate = 48000;

    /// <summary>A device-free output: pulls its provider every 10 ms in real time (WASAPI's shared
    /// period) and keeps every sample with the moment it was pulled.</summary>
    private sealed class RecordingOutput : IWavePlayer
    {
        private readonly Stopwatch _clock;
        private IWaveProvider? _src;
        private Thread? _thread;
        private volatile bool _stop;
        private volatile PlaybackState _state = PlaybackState.Stopped;
        public readonly List<float> Samples = new(); // interleaved stereo
        public readonly List<(double Ms, int Index)> Blocks = new();
        public int StoppedAt = -1;
        public readonly object Gate = new();

        public RecordingOutput(Stopwatch clock) => _clock = clock;
        public event EventHandler<StoppedEventArgs>? PlaybackStopped;
        public float Volume { get; set; } = 1f;
        public PlaybackState PlaybackState => _state;
        public WaveFormat OutputWaveFormat => _src!.WaveFormat;
        public void Init(IWaveProvider waveProvider) => _src = waveProvider;

        public void Play()
        {
            _state = PlaybackState.Playing;
            var src = _src!;
            _thread = new Thread(() =>
            {
                var buf = new byte[Rate / 100 * src.WaveFormat.BlockAlign];
                var started = _clock.Elapsed.TotalMilliseconds;
                long frames = 0;
                while (!_stop)
                {
                    var due = (long)((_clock.Elapsed.TotalMilliseconds - started) * Rate / 1000) - frames;
                    while (due >= Rate / 100 && !_stop)
                    {
                        var read = src.Read(buf, 0, buf.Length);
                        var f = MemoryMarshal.Cast<byte, float>(buf.AsSpan(0, read));
                        lock (Gate)
                        {
                            Blocks.Add((_clock.Elapsed.TotalMilliseconds, Samples.Count));
                            foreach (var x in f) Samples.Add(x);
                        }
                        frames += Rate / 100;
                        due -= Rate / 100;
                    }
                    Thread.Sleep(2);
                }
            }) { IsBackground = true };
            _thread.Start();
        }

        public void Stop()
        {
            _stop = true;
            _thread?.Join();
            lock (Gate) if (StoppedAt < 0) StoppedAt = Samples.Count;
            _state = PlaybackState.Stopped;
            PlaybackStopped?.Invoke(this, new StoppedEventArgs());
        }

        public void Pause() => _state = PlaybackState.Paused;
        public void Dispose() => Stop();

        /// <summary>The moment the sample at <paramref name="index"/> (interleaved) was pulled.</summary>
        public double TimeOf(int index)
        {
            lock (Gate)
            {
                var b = Blocks.FindLastIndex(x => x.Index <= index);
                return b < 0 ? double.NaN : Blocks[b].Ms + (index - Blocks[b].Index) / 2.0 * 1000 / Rate;
            }
        }
    }

    /// <summary>The real sink, and a copy of what the decoder writes into it (before the gain).</summary>
    private sealed class TappedSink : IRecapSink
    {
        private readonly RecapPcmSink _inner;
        public readonly List<short> Raw = new();
        public TappedSink(RecapPcmSink inner) => _inner = inner;
        public int SampleRate => _inner.SampleRate;
        public int Channels => _inner.Channels;
        public bool Sounding => _inner.Sounding;
        public void SetGain(float gain) => _inner.SetGain(gain);
        public void Write(byte[] data, int count)
        {
            var s = MemoryMarshal.Cast<byte, short>(data.AsSpan(0, count));
            lock (Raw) foreach (var x in s) Raw.Add(x);
            _inner.Write(data, count);
        }
        public void Pause() => _inner.Pause();
        public void Resume() => _inner.Resume();
        public void Flush() => _inner.Flush();
        public void Dispose() => _inner.Dispose();
    }

    private sealed class Entry
    {
        public required RecordingOutput Out;
        public TappedSink? Sink;
        public VlcRecapVoice? Voice;
    }

    private sealed class AtExit(Action action) : IDisposable
    {
        public void Dispose() => action();
    }

    private sealed class Factory : IRecapVoiceFactory
    {
        private readonly LibVLC _lib;
        private readonly Stopwatch _clock;
        public readonly List<Entry> Made = new();
        public Factory(LibVLC lib, Stopwatch clock) { _lib = lib; _clock = clock; }

        public IRecapVoice? Start(string path, TimeSpan start)
        {
            var entry = new Entry { Out = new RecordingOutput(_clock) };
            lock (Made) Made.Add(entry);
            entry.Voice = new VlcRecapVoice(_lib, () =>
                entry.Sink = new TappedSink(new RecapPcmSink(entry.Out, Rate, RecapWasapiSink.LatencyMs)), path, start);
            return entry.Voice;
        }
    }

    private string? Encode(string name, params string[] codec)
    {
        var ffmpeg = Mp3DamageCrunchHarnessTests.FindFfmpeg();
        if (ffmpeg == null) return null;
        var file = Path.Combine(_dir, name);
        var psi = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        var rate = codec.Contains("96000") ? "96000" : codec.Contains("opus") ? "48000" : "44100";
        foreach (var a in new[] { "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", $"sine=frequency=440:sample_rate={rate}:duration=60",
                     "-af", "volume=4" }.Concat(codec).Append(file))
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.StandardError.ReadToEnd();
        p.WaitForExit();
        return p.ExitCode == 0 && File.Exists(file) ? file : null;
    }

    private static LibVLC AppLibVlc() => new(
        "--no-video", "--no-osd", "--no-spu", "--input-repeat=0", "--no-audio-time-stretch",
        $"--file-caching={VlcAudioPlayer.DefaultCachingMs}", $"--disc-caching={VlcAudioPlayer.DefaultCachingMs}",
        $"--live-caching={VlcAudioPlayer.DefaultCachingMs}", $"--network-caching={VlcAudioPlayer.DefaultCachingMs}",
        "--demux=avformat", "--audio-resampler=speex", "--speex-resampler-quality=10", "--aout=dummy");

    private static int FirstSound(List<float> s, int from = 0)
    {
        for (var i = from; i < s.Count; i++) if (Math.Abs(s[i]) > 1e-6f) return i - i % 2;
        return -1;
    }

    private static float Peak(List<float> s, int from, int count)
    {
        var p = 0f;
        for (var i = Math.Max(0, from); i < Math.Min(s.Count, from + count); i++) p = Math.Max(p, Math.Abs(s[i]));
        return p;
    }

    /// <summary>The largest step between neighbouring frames (left channel) in a range.</summary>
    private static (float Jump, int At) MaxJump(IReadOnlyList<float> s, int from, int to)
    {
        var best = 0f; var at = -1;
        for (var i = Math.Max(2, from); i < Math.Min(s.Count, to); i += 2)
        {
            var d = Math.Abs(s[i] - s[i - 2]);
            if (d > best) { best = d; at = i; }
        }
        return (best, at);
    }

    [Theory]
    [InlineData("flac 44.1k.flac", "-ar", "44100", "-ac", "2", "-c:a", "flac")]
    [InlineData("flac 96k.flac", "-ar", "96000", "-ac", "2", "-c:a", "flac")]
    [InlineData("flac mono.flac", "-ar", "44100", "-ac", "1", "-c:a", "flac")]
    [InlineData("mp3.mp3", "-ar", "44100", "-ac", "2", "-c:a", "libmp3lame", "-b:a", "192k")]
    [InlineData("alac.m4a", "-ar", "44100", "-ac", "2", "-c:a", "alac")]
    [InlineData("aac.m4a", "-ar", "44100", "-ac", "2", "-c:a", "aac", "-b:a", "192k")]
    [InlineData("opus.opus", "-ar", "48000", "-ac", "2", "-c:a", "libopus", "-b:a", "128k")]
    public void RealClip_StartsFromSilence_NoBurst_NoClick_PauseMuteClose(string name, params string[] codec)
    {
        var file = Encode(name, codec);
        Assert.SkipWhen(file == null, "ffmpeg missing or cannot encode " + name);
        var lib = AppLibVlc();
        var clock = Stopwatch.StartNew();
        var factory = new Factory(lib, clock);
        var music = new RecapMusic(factory, null, () => clock.Elapsed.TotalMilliseconds);
        var pumping = true;
        // LibVLC goes only once every clip has let go of it, also when an assertion below fails:
        // disposed under a clip still opening or closing on the thread pool, the clip's next call
        // lands in a freed LibVLC and the whole test process dies (macOS 12-21, a segfault in
        // libvlc_retain right after "released" failed under load). A clip that never lets go
        // leaves the instance alive instead.
        using var teardown = new AtExit(() =>
        {
            try { music.Dispose(); } catch { }
            Volatile.Write(ref pumping, false);
            List<Entry> made;
            lock (factory.Made) made = factory.Made.ToList();
            if (made.All(m => m.Voice == null || m.Voice.WaitReleased(TimeSpan.FromSeconds(60)))) lib.Dispose();
        });
        var pump = new Thread(() => { while (Volatile.Read(ref pumping)) { music.Pump(); Thread.Sleep(25); } }) { IsBackground = true };
        pump.Start();

        var a = new RecapClip(Guid.NewGuid(), "A", "X", file, TimeSpan.FromSeconds(18));
        var b = new RecapClip(Guid.NewGuid(), "B", "X", file, TimeSpan.FromSeconds(30.0123));
        var cueA = clock.Elapsed.TotalMilliseconds;
        music.Cue(a, TimeSpan.FromSeconds(7), b);   // B opened ahead (paused, silent)
        Thread.Sleep(2600);
        var cueB = clock.Elapsed.TotalMilliseconds;
        music.Cue(b, TimeSpan.FromSeconds(7), null);
        Thread.Sleep(1800);
        music.SetPaused(true);
        Thread.Sleep(300);
        music.SetPaused(false);
        Thread.Sleep(800);
        music.SetMuted(true);
        Thread.Sleep(400);
        var unmute = clock.Elapsed.TotalMilliseconds;
        music.SetMuted(false);                       // B opened again, cold, where it would be
        Thread.Sleep(2600);
        music.Dispose();                             // the story closes mid-song
        Volatile.Write(ref pumping, false);
        pump.Join();
        foreach (var m in factory.Made) Assert.True(m.Voice!.WaitReleased(TimeSpan.FromSeconds(5)), "released");

        Assert.Equal(3, factory.Made.Count);
        var cues = new[] { cueA, cueB, unmute };
        var labels = new[] { "A cold", "B opened ahead", "B after unmute (cold)" };
        float amp;
        lock (factory.Made[0].Sink!.Raw)
        {
            var raw = factory.Made[0].Sink!.Raw;
            amp = raw.Skip(raw.Count / 2).Take(Rate).Max(x => Math.Abs((int)x)) / 32768f;
        }
        var natural = (float)(2 * Math.PI * 440 / Rate) * amp;
        _o.WriteLine($"{name}: sine amplitude {amp:0.000}, natural step {natural:0.0000}");
        var failures = new List<string>();
        for (var k = 0; k < 3; k++)
        {
            var o = factory.Made[k].Out;
            var sink = factory.Made[k].Sink;
            List<float> s;
            lock (o.Gate) s = o.Samples.ToList();
            var first = FirstSound(s);
            if (first < 0) { failures.Add($"{labels[k]}: never sounded"); continue; }
            var latency = o.TimeOf(first) - cues[k];
            var onset10 = Peak(s, first, Rate / 100 * 2) / amp;
            var (jump, jumpAt) = MaxJump(s, 0, o.StoppedAt < 0 ? s.Count : o.StoppedAt);
            var tail = o.StoppedAt > 0 ? Peak(s, o.StoppedAt - Rate / 1000 * RecapWasapiSink.LatencyMs * 2, Rate / 1000 * RecapWasapiSink.LatencyMs * 2) : 0f;
            short[] raw;
            lock (sink!.Raw) raw = sink.Raw.ToArray();
            var rawFloat = raw.Select(x => x / 32768f).ToList();
            var rawPeak100 = rawFloat.Take(Rate / 10 * 2).DefaultIfEmpty(0).Max(Math.Abs) / amp;
            var (rawJump, rawJumpAt) = MaxJump(rawFloat, 0, Math.Min(rawFloat.Count, Rate / 2 * 2));
            _o.WriteLine($"  {labels[k]}: cue to first sample {latency:0} ms; first 10 ms peak {onset10:0.000} x amplitude; " +
                         $"largest step {jump / natural:0.00} x natural (at {o.TimeOf(Math.Max(0, jumpAt)) - cues[k]:0} ms after the cue); " +
                         $"last {2 * RecapWasapiSink.LatencyMs} ms before the output stopped: peak {tail:0.0000}; " +
                         $"decoded: first 100 ms peak {rawPeak100:0.00} x amplitude, largest step in the first 500 ms {rawJump / natural:0.00} x natural (frame {rawJumpAt / 2})");
            if (onset10 > 0.1) failures.Add($"{labels[k]}: the first 10 ms reach {onset10:0.00} of full level (not from silence)");
            if (jump > natural * 1.5f) failures.Add($"{labels[k]}: a step of {jump / natural:0.0} x a sine's own (a click) {o.TimeOf(jumpAt) - cues[k]:0} ms after the cue");
            if (tail > 1e-4f) failures.Add($"{labels[k]}: the output stopped while the device still held sound ({tail:0.000})");
            // What LibVLC hands over starts mid-waveform at the seek point (FLAC / ALAC: a step at
            // frame ~130, the resampler's filter delay, with up to 11% overshoot): not garbage, and
            // harmless once the level is 0 there. More than that would be a burst of other audio.
            if (rawPeak100 > 1.15) failures.Add($"{labels[k]}: the decoder's first 100 ms peak at {rawPeak100:0.00} x (a burst)");
        }
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }
}
