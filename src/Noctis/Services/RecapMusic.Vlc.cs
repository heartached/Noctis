using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using LibVLCSharp.Shared;
using Microsoft.Extensions.DependencyInjection;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Noctis.Models;
using Noctis.ViewModels;

namespace Noctis.Services;

/// <summary>
/// The recap story's music in the app: <see cref="RecapMusic"/> on clip players made from the main
/// player's LibVLC (<see cref="VlcRecapVoice"/>), the main player behind <see cref="RecapMainPlayer"/>,
/// a 25 ms timer for the fades, and the file-holder hook a tag edit uses. Created per story; the
/// story disposes it when it closes.
/// </summary>
public static class RecapMusicApp
{
    private static bool? _remembered;

    /// <summary>The story's music for the running app (silent where there is no player: tests).</summary>
    public static IRecapAudio Create()
    {
        try
        {
            var services = App.Services;
            var audio = services?.GetService<IAudioPlayer>() as VlcAudioPlayer;
            var player = services?.GetService<MainWindowViewModel>()?.Player;
            if (audio == null || player == null) return new NullRecapAudio();
            return new RecapMusicDriver(new VlcRecapVoiceFactory(audio), new RecapMainPlayer(player, audio), RecapViewModel.SessionMuted);
        }
        catch (Exception ex)
        {
            DebugLogger.Warn(DebugLogger.Category.Playback, "Recap.Music", $"no music: {ex.GetType().Name}: {ex.Message}");
            return new NullRecapAudio();
        }
    }

    /// <summary>Reads the remembered mute (settings.json, RecapMusicMuted) once per app run.</summary>
    public static async Task LoadMutedAsync()
    {
        if (_remembered != null) return;
        if (App.Services?.GetService<IPersistenceService>() is not { } persistence) return;
        try
        {
            var settings = await persistence.LoadSettingsAsync();
            _remembered = settings.RecapMusicMuted;
            RecapViewModel.SessionMuted = settings.RecapMusicMuted;
        }
        catch (Exception ex)
        {
            DebugLogger.Warn(DebugLogger.Category.Playback, "Recap.Music", $"mute not read: {ex.Message}");
        }
    }

    /// <summary>Saves the mute choice (the next story and the next app run open with it).</summary>
    public static void RememberMuted(bool muted)
    {
        if (_remembered == muted) return;
        _remembered = muted;
        if (App.Services?.GetService<IPersistenceService>() is not { } persistence) return;
        _ = Task.Run(async () =>
        {
            try { await persistence.UpdateSettingsAsync(s => s.RecapMusicMuted = muted); }
            catch (Exception ex)
            {
                DebugLogger.Warn(DebugLogger.Category.Playback, "Recap.Music", $"mute not saved: {ex.Message}");
            }
        });
    }
}

/// <summary><see cref="RecapMusic"/> with a real clock, a timer for its fades, the app's exit and
/// the open-file registry (a tag edit on a playing clip silences that slide instead of failing).</summary>
internal sealed class RecapMusicDriver : IRecapAudio, IOpenFileHolder
{
    private const int PumpMs = 25;
    private readonly RecapMusic _music;
    private readonly RecapMainPlayer? _main;
    private readonly Timer _timer;
    private int _disposed;

    public RecapMusicDriver(IRecapVoiceFactory voices, RecapMainPlayer main, bool muted)
    {
        var clock = Stopwatch.StartNew();
        _main = main;
        _music = new RecapMusic(voices, main, () => clock.Elapsed.TotalMilliseconds, muted,
            line => DebugLogger.Info(DebugLogger.Category.Playback, "Recap.Music", line));
        main.Exiting += OnExiting;
        OpenFileHolders.Register(this);
        _timer = new Timer(_ => _music.Pump(), null, PumpMs, PumpMs);
    }

    internal RecapMusic Music => _music;

    private void OnExiting(object? sender, EventArgs e) => _music.OnAppExiting();

    public void Cue(RecapClip? clip, TimeSpan slideDuration) => _music.Cue(clip, slideDuration);
    public void Cue(RecapClip? clip, TimeSpan slideDuration, RecapClip? next) => _music.Cue(clip, slideDuration, next);
    public void SetPaused(bool paused) => _music.SetPaused(paused);
    public void SetMuted(bool muted) => _music.SetMuted(muted);
    public void Stop() => _music.Stop();
    public void SetSpeed(double speed) => _music.SetSpeed(speed);
    public RecapMusicState State => _music.State;

    public Action? Release(string path)
    {
        foreach (var voice in _music.Release(path))
            voice.WaitReleased(TimeSpan.FromSeconds(3));
        return null; // the slide stays silent; nothing to reopen
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _timer.Dispose();
        OpenFileHolders.Unregister(this);
        if (_main != null) _main.Exiting -= OnExiting;
        _music.Dispose();
    }
}

/// <summary>The main player as the story sees it: pause / resume through the transport (the app's
/// own fade, the state everyone shows), the volume as an output level, Exclusive Mode, the exit.</summary>
public sealed class RecapMainPlayer : IRecapMainPlayer
{
    private readonly PlayerViewModel _player;
    private readonly IAudioPlayer _audio;

    public RecapMainPlayer(PlayerViewModel player, IAudioPlayer audio)
    {
        _player = player;
        _audio = audio;
        _player.ExitStarted += OnExitStarted;
    }

    public event EventHandler? Exiting;

    private void OnExitStarted(object? sender, EventArgs e)
    {
        _player.ExitStarted -= OnExitStarted;
        Exiting?.Invoke(this, EventArgs.Empty);
    }

    public bool IsPlaying => _player.State == Noctis.Models.PlaybackState.Playing;
    public bool IsPaused => _player.State == Noctis.Models.PlaybackState.Paused;
    public object? Current => _player.CurrentTrack;
    public float Level => VlcAudioPlayer.LevelForVolume(_audio.Volume);
    public bool ExclusiveHoldsDevice => _audio.ExclusiveModeActive;
    public bool IsExiting => _player.IsExiting;

    public void Pause()
    {
        if (_player.State == Noctis.Models.PlaybackState.Playing) _player.PlayPauseCommand.Execute(null);
    }

    public void Resume()
    {
        if (_player.State == Noctis.Models.PlaybackState.Paused) _player.PlayPauseCommand.Execute(null);
    }
}

/// <summary>Clip players on the main player's LibVLC (one LibVLC per process: a second instance
/// fights over the audio device, see <see cref="Noctis.Controls.SharedLibVlc"/>, whose own instance
/// is --aout=none and cannot sound).</summary>
internal sealed class VlcRecapVoiceFactory : IRecapVoiceFactory
{
    private readonly VlcAudioPlayer _main;

    public VlcRecapVoiceFactory(VlcAudioPlayer main) => _main = main;

    public IRecapVoice? Start(string path, TimeSpan start)
    {
        // The silent test mode (NOCTIS_AOUT=dummy) opens no device.
        if (NullWavePlayer.SilentMode) return null;
        var libVlc = _main.SideLibVlc;
        return libVlc == null ? null : new VlcRecapVoice(libVlc, _main.OutputDeviceId, path, start);
    }
}

/// <summary>
/// One clip: a LibVLC media player of its own (never the main player's two), opened at the clip's
/// offset. On Windows it renders through LibVLC's audio callbacks into a shared-mode WASAPI stream
/// on the device the main player uses (<see cref="RecapWasapiSink"/>): a player's own volume on
/// VLC's mmdevice output is the Windows session volume, which every VLC output of the process
/// shares (see VlcAudioPlayer's "one shared session" notes), so two clips could not cross-fade and
/// the main player's level would move. Elsewhere the player keeps LibVLC's own output and its
/// volume. Every LibVLC call runs on the thread pool under one lock per clip (the main player's
/// _playbackLock pattern); the VLC event handlers only set flags.
/// </summary>
internal sealed class VlcRecapVoice : IRecapVoice
{
    private static int _live;
    /// <summary>Clips holding a player now (diagnostics and tests).</summary>
    internal static int Live => Volatile.Read(ref _live);

    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly ManualResetEventSlim _released = new(false);
    private readonly LibVLC _libVlc;
    private readonly Func<IRecapSink?>? _makeSink;
    private MediaPlayer? _player;
    private Media? _media;
    private volatile IRecapSink? _sink; // the PCM path to the device (Windows: WASAPI shared)
    private volatile bool _vlcPlaying;
    private volatile bool _failed;
    private volatile bool _disposed;
    private volatile bool _paused;
    private volatile float _gain;
    private int _channels;
    private int _vlcVolume = -1;

    // Rooted for the player's lifetime: libvlc holds the function pointers.
    private MediaPlayer.LibVLCAudioPlayCb? _playCb;
    private MediaPlayer.LibVLCAudioPauseCb? _pauseCb;
    private MediaPlayer.LibVLCAudioResumeCb? _resumeCb;
    private MediaPlayer.LibVLCAudioFlushCb? _flushCb;
    private MediaPlayer.LibVLCAudioDrainCb? _drainCb;

    public VlcRecapVoice(LibVLC libVlc, string? deviceId, string path, TimeSpan start)
        : this(libVlc, OperatingSystem.IsWindows() ? () => RecapWasapiSink.TryCreate(deviceId) : null, path, start)
    {
    }

    /// <param name="makeSink">The PCM output the clip renders into through LibVLC's audio callbacks
    /// (tests: a device-free one); null: LibVLC's own output and volume.</param>
    internal VlcRecapVoice(LibVLC libVlc, Func<IRecapSink?>? makeSink, string path, TimeSpan start)
    {
        _libVlc = libVlc;
        _makeSink = makeSink;
        Interlocked.Increment(ref _live);
        Queue(() => Open(path, start));
    }

    public bool Failed => _failed;

    /// <summary>The first real samples reached the output (LibVLC's own output: it started playing).</summary>
    public bool Sounding => _sink is { } sink ? sink.Sounding : _makeSink == null && _vlcPlaying;

    private void Queue(Action work) => ThreadPool.QueueUserWorkItem(_ =>
    {
        _lock.Wait();
        try { work(); }
        catch { _failed = true; }
        finally { _lock.Release(); }
    });

    private void Open(string path, TimeSpan start)
    {
        if (_disposed) return;
        // A missing file or a drive that went away: this clip is silent (no dialog, no retry).
        if (!File.Exists(path))
        {
            _failed = true;
            return;
        }
        var native = NativeFilePath.For(path);
        if (NativeFilePath.NeedsStream(path, native))
        {
            _failed = true; // a path LibVLC cannot open by name; the main player streams those
            return;
        }

        var player = new MediaPlayer(_libVlc);
        _player = player;
        if (_makeSink != null)
        {
            var sink = _makeSink();
            if (sink == null)
            {
                _failed = true;
                return;
            }
            if (_paused) sink.Pause();
            _sink = sink;
            _channels = sink.Channels;
            _playCb = OnPlay;
            _pauseCb = (_, _) => sink.Pause();
            _resumeCb = (_, _) => sink.Resume();
            _flushCb = (_, _) => sink.Flush();
            _drainCb = _ => { };
            player.SetAudioCallbacks(_playCb, _pauseCb, _resumeCb, _flushCb, _drainCb);
            player.SetAudioFormat("S16N", (uint)sink.SampleRate, (uint)sink.Channels);
            player.Volume = 100;
            sink.SetGain(_gain);
        }
        else
        {
            ApplyVlcVolume();
        }
        player.Playing += (_, _) => _vlcPlaying = true;
        player.EncounteredError += (_, _) => _failed = true;
        player.EndReached += (_, _) => _failed = true;

        var media = new Media(_libVlc, native, FromType.FromPath);
        media.AddOption(":no-video");
        if (start > TimeSpan.Zero)
            media.AddOption(FormattableString.Invariant($":start-time={start.TotalSeconds:0.###}"));
        if (_paused) media.AddOption(":start-paused");
        _media = media;
        if (!player.Play(media)) _failed = true;
    }

    // libvlc's audio thread: never throw, never call into libvlc.
    private void OnPlay(IntPtr data, IntPtr samples, uint count, long pts)
    {
        byte[]? buf = null;
        try
        {
            if (_disposed || _sink is not { } sink || _channels <= 0) return;
            var bytes = checked((int)count * _channels * 2); // S16N: 2 bytes a sample
            buf = System.Buffers.ArrayPool<byte>.Shared.Rent(bytes);
            Marshal.Copy(samples, buf, 0, bytes);
            sink.Write(buf, bytes);
        }
        catch { /* an exception into native code kills the process */ }
        finally
        {
            if (buf != null) System.Buffers.ArrayPool<byte>.Shared.Return(buf);
        }
    }

    public void SetGain(float gain)
    {
        gain = Math.Clamp(gain, 0f, 1f);
        _gain = gain;
        if (_sink is { } sink)
        {
            sink.SetGain(gain);
            return;
        }
        if (_makeSink == null && VlcVolumeFor(gain) != Volatile.Read(ref _vlcVolume))
            Queue(ApplyVlcVolume);
    }

    /// <summary>LibVLC's own output takes the volume the main player would give it (the cube root
    /// undoes the cubic taper <see cref="VlcAudioPlayer.LevelForVolume"/> applied).</summary>
    private static int VlcVolumeFor(float gain) => (int)Math.Round(Math.Cbrt(Math.Clamp(gain, 0f, 1f)) * 100);

    private void ApplyVlcVolume()
    {
        if (_disposed || _player == null) return;
        var volume = VlcVolumeFor(_gain);
        if (volume == _vlcVolume) return;
        _vlcVolume = volume;
        try { _player.Volume = volume; }
        catch { }
    }

    public void SetPaused(bool paused)
    {
        _paused = paused;
        // The sink parks at once (a ~15 ms fade); LibVLC stops decoding behind it.
        if (_sink is { } sink)
        {
            if (paused) sink.Pause();
            else sink.Resume();
        }
        Queue(() =>
        {
            if (_disposed || _player == null) return;
            _player.SetPause(_paused);
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _sink?.SetGain(0);
        ThreadPool.QueueUserWorkItem(_ =>
        {
            _lock.Wait();
            try { ReleaseNow(); }
            finally { _lock.Release(); }
        });
    }

    private void ReleaseNow()
    {
        var player = _player;
        _player = null;
        try
        {
            if (player != null)
            {
                // Stop joins the input and audio threads: the file is closed when it returns.
                try { player.Stop(); } catch { }
                try { player.Media = null; } catch { }
                try { player.Dispose(); } catch { }
            }
            try { _media?.Dispose(); } catch { }
            _media = null;
            // Waits until its output has been silent for a device buffer: no cut-off click.
            _sink?.Dispose();
            _sink = null;
        }
        finally
        {
            Interlocked.Decrement(ref _live);
            _released.Set();
        }
    }

    public bool WaitReleased(TimeSpan timeout) => _released.Wait(timeout);
}

/// <summary>A recap clip's PCM path to a device: LibVLC's S16N blocks in, the level applied at the
/// output. <see cref="RecapPcmSink"/> on a WASAPI stream in the app, on a device-free output in tests.</summary>
internal interface IRecapSink : IDisposable
{
    int SampleRate { get; }
    int Channels { get; }
    /// <summary>Real (non-zero) samples of the song have been rendered.</summary>
    bool Sounding { get; }
    void SetGain(float gain);
    /// <summary>LibVLC's decode thread.</summary>
    void Write(byte[] data, int count);
    void Pause();
    void Resume();
    void Flush();
}

/// <summary>
/// A shared-mode WASAPI stream for one recap clip, on the endpoint the main player uses (the
/// Settings › Output Device pin while it is connected, else the Windows default). Null when the
/// device cannot be opened, e.g. held in Exclusive Mode.
/// </summary>
internal static class RecapWasapiSink
{
    public const int LatencyMs = 80;

    public static IRecapSink? TryCreate(string? deviceId)
    {
        if (!OperatingSystem.IsWindows()) return null;
        MMDevice? device = null;
        try
        {
            using (var enumerator = new MMDeviceEnumerator())
                device = AudioOutputDeviceCatalog.TryGetActive(enumerator, deviceId)
                         ?? enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var rate = 48000;
            try { rate = AmemRate.Fit(device.AudioClient.MixFormat.SampleRate); }
            catch { /* the default rate; shared mode converts */ }
            var output = new WasapiOut(device, AudioClientShareMode.Shared, useEventSync: true, latency: LatencyMs);
            var owned = device;
            return new RecapPcmSink(output, rate, LatencyMs, () => owned.Dispose());
        }
        catch
        {
            // AUDCLNT_E_DEVICE_IN_USE (held exclusively), no endpoint at all, a driver fault.
            try { device?.Dispose(); } catch { }
            return null;
        }
    }
}

/// <summary>
/// One recap clip's PCM in front of an output: LibVLC's S16N into a buffer, the level applied per
/// sample (WasapiGainOutput's gain stage: click-free level changes, park for pause, declicked
/// underruns). Unlike the main player's sinks it feeds no meters and touches no session volume.
/// <para>Two edges the gain stage alone gets wrong for a clip that starts mid-song: the stage's
/// applied gain starts at 1, so the first samples would come at full level whatever the target
/// (a burst louder than the user's volume, 12-20); a few milliseconds of silence are queued first
/// so it settles at the target before the song. And stopping the output drops what the device
/// still holds: <see cref="Dispose"/> waits until a device buffer of silence went out.</para>
/// </summary>
internal sealed class RecapPcmSink : IRecapSink
{
    private const int PrimeMs = 20;

    private readonly BufferedWaveProvider _buffer;
    private readonly WasapiGainOutput.GainSampleProvider _gain;
    private readonly IWavePlayer _out;
    private readonly int _latencyMs;
    private readonly Action? _release;
    private volatile bool _disposed;
    private volatile bool _sounding;
    private long _silentFrames; // consecutive silent frames rendered (render thread writes)

    public int SampleRate { get; }
    public int Channels => 2;
    public bool Sounding => _sounding;

    /// <summary>Frames rendered so far that were silent in a row (tests).</summary>
    internal long SilentFrames => Interlocked.Read(ref _silentFrames);

    public RecapPcmSink(IWavePlayer output, int rate, int latencyMs, Action? release = null)
    {
        _out = output;
        _latencyMs = latencyMs;
        _release = release;
        SampleRate = rate;
        _buffer = new BufferedWaveProvider(new WaveFormat(rate, 16, 2))
        {
            BufferDuration = TimeSpan.FromMilliseconds(1000),
            DiscardOnBufferOverflow = true,
            ReadFully = false,
        };
        // Silence first: the gain stage reaches the target (0) on it, not on the song.
        var prime = new byte[rate * PrimeMs / 1000 * 4];
        _buffer.AddSamples(prime, 0, prime.Length);
        _gain = new WasapiGainOutput.GainSampleProvider(new SongTap(this, _buffer.ToSampleProvider()), 2, rate, initialGain: 0f);
        _gain.SetTarget(0);
        try
        {
            _out.Init(new SilenceWatch(this, _gain));
            _out.Play();
        }
        catch
        {
            try { _out.Dispose(); } catch { }
            throw;
        }
    }

    public void SetGain(float gain)
    {
        if (!_disposed) _gain.SetTarget(gain);
    }

    /// <summary>LibVLC's decode thread: waits briefly for room (paces the decoder), then drops.</summary>
    public void Write(byte[] data, int count)
    {
        var deadline = Environment.TickCount64 + 500;
        while (!_disposed && _buffer.BufferLength - _buffer.BufferedBytes < count && Environment.TickCount64 < deadline)
            Thread.Sleep(2);
        if (_disposed) return;
        try { _buffer.AddSamples(data, 0, count); }
        catch { /* full after the wait: this block is lost */ }
    }

    public void Pause()
    {
        if (!_disposed) _gain.Park();
    }

    public void Resume()
    {
        if (!_disposed) _gain.Unpark();
    }

    public void Flush()
    {
        if (_disposed) return;
        try { _gain.Cut(_buffer.ClearBuffer); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _gain.SetTarget(0);
        // The device still plays what was rendered: stop only once a device buffer of silence went
        // out (at most a moment: the level is at 0 within ~15 ms).
        var need = (long)SampleRate * (_latencyMs + 20) / 1000;
        var deadline = Environment.TickCount64 + _latencyMs + 400;
        while (Interlocked.Read(ref _silentFrames) < need && Environment.TickCount64 < deadline
               && _out.PlaybackState == NAudio.Wave.PlaybackState.Playing)
            Thread.Sleep(5);
        _disposed = true;
        try { _out.Stop(); } catch { }
        try { _out.Dispose(); } catch { }
        try { _release?.Invoke(); } catch { }
    }

    /// <summary>Sees the song's samples as the gain stage takes them.</summary>
    private sealed class SongTap : ISampleProvider
    {
        private readonly RecapPcmSink _sink;
        private readonly ISampleProvider _src;
        public SongTap(RecapPcmSink sink, ISampleProvider src) { _sink = sink; _src = src; }
        public WaveFormat WaveFormat => _src.WaveFormat;

        public int Read(float[] buffer, int offset, int count)
        {
            var read = _src.Read(buffer, offset, count);
            if (!_sink._sounding)
                for (var i = 0; i < read; i++)
                    if (buffer[offset + i] != 0f) { _sink._sounding = true; break; }
            return read;
        }
    }

    /// <summary>Counts the silent frames rendered in a row (for a click-free stop).</summary>
    private sealed class SilenceWatch : ISampleProvider
    {
        private readonly RecapPcmSink _sink;
        private readonly ISampleProvider _src;
        public SilenceWatch(RecapPcmSink sink, ISampleProvider src) { _sink = sink; _src = src; }
        public WaveFormat WaveFormat => _src.WaveFormat;

        public int Read(float[] buffer, int offset, int count)
        {
            var read = _src.Read(buffer, offset, count);
            var run = Interlocked.Read(ref _sink._silentFrames);
            for (var i = 0; i + 1 < read; i += 2)
                run = buffer[offset + i] == 0f && buffer[offset + i + 1] == 0f ? run + 1 : 0;
            Interlocked.Exchange(ref _sink._silentFrames, run);
            return read;
        }
    }
}
