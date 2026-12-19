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
    private readonly string? _deviceId;
    private MediaPlayer? _player;
    private Media? _media;
    private object? _sink; // RecapWasapiSink on Windows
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
    {
        _libVlc = libVlc;
        _deviceId = deviceId;
        Interlocked.Increment(ref _live);
        Queue(() => Open(path, start));
    }

    public bool Failed => _failed;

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
        if (OperatingSystem.IsWindows())
        {
            var sink = RecapWasapiSink.TryCreate(_deviceId);
            if (sink == null)
            {
                _failed = true;
                return;
            }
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
            if (_disposed || _sink is not RecapWasapiSink sink || _channels <= 0) return;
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
        if (_sink is RecapWasapiSink sink)
        {
            sink.SetGain(gain);
            return;
        }
        if (!OperatingSystem.IsWindows() && VlcVolumeFor(gain) != Volatile.Read(ref _vlcVolume))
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
        if (_sink is RecapWasapiSink sink)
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
        if (_sink is RecapWasapiSink sink) sink.SetGain(0);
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
            if (_sink is RecapWasapiSink sink) sink.Dispose();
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

/// <summary>
/// A shared-mode WASAPI stream for one recap clip, on the endpoint the main player uses (the
/// Settings › Output Device pin while it is connected, else the Windows default): LibVLC's S16N PCM
/// in, the level applied per sample (WasapiGainOutput's gain stage: click-free fades, park for
/// pause). Unlike the main player's sinks it feeds no meters (the lyrics beat, the spectrum) and
/// touches no session volume. Null when the device cannot be opened, e.g. held in Exclusive Mode.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class RecapWasapiSink : IDisposable
{
    private readonly BufferedWaveProvider _buffer;
    private readonly WasapiGainOutput.GainSampleProvider _gain;
    private readonly WasapiOut _out;
    private readonly MMDevice _device;
    private volatile bool _disposed;

    public int SampleRate { get; }
    public int Channels => 2;

    private RecapWasapiSink(MMDevice device)
    {
        _device = device;
        var rate = 48000;
        try { rate = AmemRate.Fit(device.AudioClient.MixFormat.SampleRate); }
        catch { /* the default rate; shared mode converts */ }
        SampleRate = rate;
        _buffer = new BufferedWaveProvider(new WaveFormat(rate, 16, 2))
        {
            BufferDuration = TimeSpan.FromMilliseconds(1000),
            DiscardOnBufferOverflow = true,
            ReadFully = false,
        };
        _gain = new WasapiGainOutput.GainSampleProvider(_buffer.ToSampleProvider(), 2, rate);
        _gain.SetTarget(0);
        _out = new WasapiOut(device, AudioClientShareMode.Shared, useEventSync: true, latency: 80);
        try
        {
            _out.Init(_gain);
            _out.Play();
        }
        catch
        {
            try { _out.Dispose(); } catch { }
            throw;
        }
    }

    public static RecapWasapiSink? TryCreate(string? deviceId)
    {
        MMDevice? device = null;
        try
        {
            using (var enumerator = new MMDeviceEnumerator())
                device = AudioOutputDeviceCatalog.TryGetActive(enumerator, deviceId)
                         ?? enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            return new RecapWasapiSink(device);
        }
        catch
        {
            // AUDCLNT_E_DEVICE_IN_USE (held exclusively), no endpoint at all, a driver fault.
            try { device?.Dispose(); } catch { }
            return null;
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
        _disposed = true;
        try { _out.Stop(); } catch { }
        try { _out.Dispose(); } catch { }
        try { _device.Dispose(); } catch { }
    }
}
