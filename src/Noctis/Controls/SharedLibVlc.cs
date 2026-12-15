using LibVLCSharp.Shared;

namespace Noctis.Controls;

/// <summary>
/// The single process-wide <see cref="LibVLC"/> instance for all animated-cover
/// surfaces. Multiple LibVLC instances fight over global VLC subsystem state
/// (notably the audio device, which breaks the main audio player), so every
/// animated-cover control must share this one. Never disposed.
/// </summary>
internal static class SharedLibVlc
{
    // volatile: the lock-free fast path below needs acquire semantics so a
    // half-constructed LibVLC is never observed on weakly-ordered CPUs (ARM).
    private static volatile LibVLC? _instance;
    private static readonly object _lock = new();

    public static LibVLC Instance
    {
        get
        {
            if (_instance != null) return _instance;
            lock (_lock)
            {
                if (_instance == null)
                {
                    Core.Initialize();
                    // --aout=none guarantees this LibVLC never opens an audio device.
                    _instance = MusicVideoTrace.IsOn
                        ? new LibVLC("--verbose=2", "--no-video-title-show", "--aout=none")
                        : new LibVLC("--quiet", "--no-video-title-show", "--aout=none");
                    if (MusicVideoTrace.IsOn)
                        _instance.Log += (_, e) =>
                        {
                            if (e.Level >= LogLevel.Warning || e.Module is "http" or "adaptive" or "mp4"
                                || e.Message.Contains("thread", StringComparison.OrdinalIgnoreCase))
                                MusicVideoTrace.Write($"VLC {e.Level} {e.Module}: {MusicVideoTrace.Scrub(e.Message)}");
                        };
                }
                return _instance;
            }
        }
    }
}
