using Noctis.ViewModels;
#if WINDOWS
using System.ComponentModel;
using System.Runtime.InteropServices;
using Avalonia.Threading;
using Noctis.Models;
using Windows.Media;
using Windows.Storage.Streams;
#endif

namespace Noctis.Services;

/// <summary>
/// Windows System Media Transport Controls (SMTC) integration: shows the current
/// track in the Windows media overlay / quick-settings flyout and accepts
/// play/pause/next/previous from it (hardware media keys included), so playback
/// stays controllable while the window sits in the tray. Compiles to a no-op on
/// non-Windows builds (plain net8.0 TFM has no WinRT projections).
/// </summary>
public sealed class SmtcService : IDisposable
{
#if WINDOWS
    /// <summary>
    /// COM interop factory for HWND-scoped SMTC. Desktop (non-UWP) processes must
    /// use this — GetForCurrentView is UWP-only, and a dummy MediaPlayer's SMTC
    /// never registers a system media session for unpackaged apps (verified via
    /// GlobalSystemMediaTransportControlsSessionManager: no session appeared).
    /// </summary>
    [ComImport]
    [Guid("DDB0472D-C911-4A1F-86D9-DC3D71A95F5A")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISystemMediaTransportControlsInterop
    {
        // The real interface derives from IInspectable, but built-in COM interop
        // only marshals IUnknown-style vtables — pad the three IInspectable slots
        // so GetForWindow lands on the correct vtable entry.
        void GetIids(out uint iidCount, out IntPtr iids);
        void GetRuntimeClassName(out IntPtr className);
        void GetTrustLevel(out int trustLevel);
        IntPtr GetForWindow(IntPtr appWindow, ref Guid riid);
    }

    /// <summary>IID of Windows.Media.ISystemMediaTransportControls.</summary>
    private static readonly Guid SmtcIid = new("99FA3FF4-1742-42A6-902E-087D41F965EC");

    private readonly PlayerViewModel _player;
    private SystemMediaTransportControls? _smtc;
    private int _thumbnailGeneration;

    public SmtcService(PlayerViewModel player, IntPtr windowHandle)
    {
        _player = player;
        try
        {
            if (windowHandle == IntPtr.Zero)
                throw new InvalidOperationException("No platform window handle available for SMTC.");

            // CsWinRT exposes the runtime class's activation factory via As<T>();
            // GetForWindow hands back an SMTC instance scoped to our window.
            var interop = SystemMediaTransportControls.As<ISystemMediaTransportControlsInterop>();
            var iid = SmtcIid;
            var abi = interop.GetForWindow(windowHandle, ref iid);
            try { _smtc = SystemMediaTransportControls.FromAbi(abi); }
            finally { Marshal.Release(abi); }

            _smtc.IsPlayEnabled = true;
            _smtc.IsPauseEnabled = true;
            _smtc.IsNextEnabled = true;
            _smtc.IsPreviousEnabled = true;
            _smtc.IsEnabled = true;
            _smtc.ButtonPressed += OnButtonPressed;
            _smtc.PlaybackPositionChangeRequested += OnPositionChangeRequested;
            // The Windows 11 media flyout always draws Shuffle/Repeat buttons; without
            // these handlers a press did nothing and the buttons never lit (Discord report).
            _smtc.ShuffleEnabledChangeRequested += OnShuffleChangeRequested;
            _smtc.AutoRepeatModeChangeRequested += OnRepeatChangeRequested;
            _player.PropertyChanged += OnPlayerPropertyChanged;
            _player.Seeked += OnPlayerSeeked;

            // Reflect whatever is already loaded (e.g. the restored queue).
            UpdatePlaybackStatus();
            UpdateMetadata();
            UpdateTimeline(force: true);
            UpdateShuffleRepeat();
        }
        catch (Exception ex)
        {
            // WinRT media stack unavailable (e.g. Windows N without the Media
            // Feature Pack) — run without the overlay rather than failing launch.
            System.Diagnostics.Debug.WriteLine($"[Smtc] Init failed: {ex.Message}");
            DebugLogger.Error(DebugLogger.Category.Playback, "Smtc.Init", ex.Message);
            Cleanup();
        }
    }

    private void OnPlayerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(PlayerViewModel.State):
                UpdatePlaybackStatus();
                break;
            case nameof(PlayerViewModel.CurrentTrack):
                UpdatePlaybackStatus();
                UpdateMetadata();
                UpdateTimeline(force: true);
                break;
            case nameof(PlayerViewModel.CurrentArtPath):
                UpdateMetadata();
                break;
            case nameof(PlayerViewModel.Position):
            case nameof(PlayerViewModel.Duration):
                UpdateTimeline();
                break;
            case nameof(PlayerViewModel.IsShuffleEnabled):
            case nameof(PlayerViewModel.RepeatMode):
                UpdateShuffleRepeat();
                break;
        }
    }

    private void OnPlayerSeeked(object? sender, TimeSpan newPosition) => UpdateTimeline(force: true);

    /// <summary>SMTC button presses arrive on a WinRT thread — hop to the UI
    /// thread before touching player commands.</summary>
    private void OnButtonPressed(SystemMediaTransportControls sender, SystemMediaTransportControlsButtonPressedEventArgs args)
    {
        var button = args.Button;
        Dispatcher.UIThread.Post(() =>
        {
            DebugLogger.Info(DebugLogger.Category.Playback, "Smtc.Button", $"{button} vmState={_player.State}");
            switch (button)
            {
                case SystemMediaTransportControlsButton.Play:
                    if (!_player.IsPlaying) _player.PlayPauseCommand.Execute(null);
                    break;
                case SystemMediaTransportControlsButton.Pause:
                    if (_player.IsPlaying) _player.PlayPauseCommand.Execute(null);
                    break;
                case SystemMediaTransportControlsButton.Next:
                    _player.NextCommand.Execute(null);
                    break;
                case SystemMediaTransportControlsButton.Previous:
                    _player.PreviousCommand.Execute(null);
                    break;
            }
        });
    }

    // Feeds the media flyout's progress bar/scrubber. Position updates arrive
    // ~4x/sec; a 1s throttle keeps the WinRT chatter down (seeks and track
    // changes push immediately via force).
    private DateTime _lastTimelinePushUtc;

    private void UpdateTimeline(bool force = false)
    {
        var smtc = _smtc;
        if (smtc == null) return;

        var now = DateTime.UtcNow;
        if (!force && now - _lastTimelinePushUtc < TimeSpan.FromSeconds(1)) return;
        _lastTimelinePushUtc = now;

        try
        {
            var duration = _player.Duration;
            smtc.UpdateTimelineProperties(new SystemMediaTransportControlsTimelineProperties
            {
                StartTime = TimeSpan.Zero,
                MinSeekTime = TimeSpan.Zero,
                Position = _player.Position,
                MaxSeekTime = duration,
                EndTime = duration
            });
        }
        catch (Exception ex)
        {
            DebugLogger.Error(DebugLogger.Category.Playback, "Smtc.Timeline", ex.Message);
        }
    }

    /// <summary>Scrubber drag in the media flyout — hop to the UI thread and
    /// route through the same seek command the in-app slider uses.</summary>
    private void OnPositionChangeRequested(SystemMediaTransportControls sender, PlaybackPositionChangeRequestedEventArgs args)
    {
        var requested = args.RequestedPlaybackPosition;
        Dispatcher.UIThread.Post(() =>
        {
            DebugLogger.Info(DebugLogger.Category.Playback, "Smtc.Button",
                $"PlaybackPosition requestedMs={requested.TotalMilliseconds:0} vmState={_player.State}");
            var duration = _player.Duration;
            if (duration <= TimeSpan.Zero) return;
            var fraction = Math.Clamp(requested.Ticks / (double)duration.Ticks, 0.0, 1.0);
            _player.SeekToPositionCommand.Execute(fraction);
        });
    }

    /// <summary>Flyout Shuffle press. Goes through the same helper MPRIS uses
    /// (the click command), so Up Next is reshuffled / restored like an in-app click.</summary>
    private void OnShuffleChangeRequested(SystemMediaTransportControls sender, ShuffleEnabledChangeRequestedEventArgs args)
    {
        var requested = args.RequestedShuffleEnabled;
        Dispatcher.UIThread.Post(() =>
        {
            DebugLogger.Info(DebugLogger.Category.Playback, "Smtc.Button", $"Shuffle requested={requested}");
            MprisService.ApplyShuffle(_player, requested);
            // A refused change (e.g. empty queue) must still snap the flyout back.
            UpdateShuffleRepeat();
        });
    }

    /// <summary>Flyout Repeat press: None / List / Track map onto Off / All / One.</summary>
    private void OnRepeatChangeRequested(SystemMediaTransportControls sender, AutoRepeatModeChangeRequestedEventArgs args)
    {
        var requested = args.RequestedAutoRepeatMode;
        Dispatcher.UIThread.Post(() =>
        {
            DebugLogger.Info(DebugLogger.Category.Playback, "Smtc.Button", $"Repeat requested={requested}");
            MprisService.ApplyLoopStatus(_player, requested switch
            {
                MediaPlaybackAutoRepeatMode.Track => "Track",
                MediaPlaybackAutoRepeatMode.List => "Playlist",
                _ => "None",
            });
            UpdateShuffleRepeat();
        });
    }

    private void UpdateShuffleRepeat()
    {
        var smtc = _smtc;
        if (smtc == null) return;
        try
        {
            smtc.ShuffleEnabled = _player.IsShuffleEnabled;
            smtc.AutoRepeatMode = _player.RepeatMode switch
            {
                RepeatMode.One => MediaPlaybackAutoRepeatMode.Track,
                RepeatMode.All => MediaPlaybackAutoRepeatMode.List,
                _ => MediaPlaybackAutoRepeatMode.None,
            };
        }
        catch (Exception ex)
        {
            DebugLogger.Error(DebugLogger.Category.Playback, "Smtc.ShuffleRepeat", ex.Message);
        }
    }

    private void UpdatePlaybackStatus()
    {
        var smtc = _smtc;
        if (smtc == null) return;
        try
        {
            smtc.PlaybackStatus = _player.CurrentTrack == null
                ? MediaPlaybackStatus.Closed
                : _player.State switch
                {
                    PlaybackState.Playing => MediaPlaybackStatus.Playing,
                    PlaybackState.Paused => MediaPlaybackStatus.Paused,
                    _ => MediaPlaybackStatus.Stopped,
                };
        }
        catch (Exception ex)
        {
            DebugLogger.Error(DebugLogger.Category.Playback, "Smtc.Status", ex.Message);
        }
    }

    private void UpdateMetadata()
    {
        var smtc = _smtc;
        if (smtc == null) return;
        try
        {
            var du = smtc.DisplayUpdater;
            var track = _player.CurrentTrack;
            if (track == null)
            {
                du.ClearAll();
                du.Update();
                return;
            }

            du.Type = MediaPlaybackType.Music;
            du.MusicProperties.Title = track.TitleDisplay;
            du.MusicProperties.Artist = track.ArtistDisplay;
            du.MusicProperties.AlbumTitle = track.Album;
            du.Update();

            // Art follows in a second Update: the file copy runs off the UI thread.
            QueueThumbnailUpdate(du);
        }
        catch (Exception ex)
        {
            DebugLogger.Error(DebugLogger.Category.Playback, "Smtc.Metadata", ex.Message);
        }
    }

    private void QueueThumbnailUpdate(SystemMediaTransportControlsDisplayUpdater du)
    {
        var path = _player.CurrentArtPath;
        var generation = Interlocked.Increment(ref _thumbnailGeneration);
        _ = Task.Run(() =>
        {
            try
            {
                RandomAccessStreamReference? thumbnail = null;
                InMemoryRandomAccessStream? copy = null;
                if (!string.IsNullOrEmpty(path))
                {
                    // Copy into a WinRT in-memory stream: the overlay clones the
                    // stream when it renders, and the .NET FileStream adapter does
                    // not support cloning (art silently fails to show). The native
                    // reference keeps the memory stream alive after we return.
                    var memory = new InMemoryRandomAccessStream();
                    var writer = memory.AsStreamForWrite(); // do not dispose: closes `memory`
                    if (WriteThumbnail(path, writer))
                    {
                        writer.Flush();
                        memory.Seek(0);
                        thumbnail = RandomAccessStreamReference.CreateFromStream(memory);
                        copy = memory;
                    }
                    else
                    {
                        memory.Dispose();
                    }
                }

                // A newer track/art superseded this load — drop it, and its copy of the cover now:
                // never handed to Windows, it held up to a megabyte of native memory until its
                // finalizer ran (12-14; a song change queues this twice, for the track and its art).
                if (generation != _thumbnailGeneration)
                {
                    copy?.Dispose();
                    return;
                }

                du.Thumbnail = thumbnail;
                du.Update();
            }
            catch (Exception ex)
            {
                DebugLogger.Error(DebugLogger.Category.Playback, "Smtc.Thumbnail", ex.Message);
            }
        });
    }

    public void Dispose() => Cleanup();

    private void Cleanup()
    {
        // Invalidate any in-flight thumbnail load so it can't touch a dead SMTC.
        Interlocked.Increment(ref _thumbnailGeneration);
        _player.PropertyChanged -= OnPlayerPropertyChanged;
        _player.Seeked -= OnPlayerSeeked;
        if (_smtc != null)
        {
            try
            {
                _smtc.ButtonPressed -= OnButtonPressed;
                _smtc.PlaybackPositionChangeRequested -= OnPositionChangeRequested;
                _smtc.ShuffleEnabledChangeRequested -= OnShuffleChangeRequested;
                _smtc.AutoRepeatModeChangeRequested -= OnRepeatChangeRequested;
                _smtc.IsEnabled = false;
            }
            catch { /* best effort on shutdown */ }
            _smtc = null;
        }
    }
#else
    public SmtcService(PlayerViewModel player, IntPtr windowHandle) { }
    public void Dispose() { }
#endif

    /// <summary>Cover files up to this size go to Windows as they are.</summary>
    internal const long ThumbnailPassThroughBytes = 1024 * 1024;

    /// <summary>Width of the copy sent for a bigger file: more than the media flyout or lock screen draws.</summary>
    internal const int ThumbnailWidth = 768;

    /// <summary>
    /// The cover bytes handed to the Windows media overlay. The whole file used to be copied into
    /// native memory on every song change, and the profiles' cover files average 7.7 MB (1,124 of
    /// 1,340 over 2 MB, up to 55 MB: mostly 3000 px PNGs, 11-14), for a picture Windows draws a few
    /// hundred pixels wide. A file over <see cref="ThumbnailPassThroughBytes"/> is sent as a
    /// lossless PNG of the <see cref="ThumbnailWidth"/> px decode instead (from the thumbnail disk
    /// cache when it has one); a smaller file, or one that does not decode, goes as it is.
    /// </summary>
    internal static byte[]? ThumbnailBytes(string path)
    {
        using var ms = new MemoryStream();
        return WriteThumbnail(path, ms) ? ms.ToArray() : null;
    }

    /// <summary>Below the large object heap's 85,000-byte threshold: each copy chunk is plain gen0 garbage.</summary>
    internal const int ThumbnailCopyChunkBytes = 64 * 1024;

    /// <summary>
    /// <see cref="ThumbnailBytes"/> written to <paramref name="destination"/> in
    /// <see cref="ThumbnailCopyChunkBytes"/> chunks, straight from Skia's encoded data or the file.
    /// The managed copy (SKData.ToArray, File.ReadAllBytes) and the stream adapter's
    /// whole-write rental were 1-2 MB large objects per song change, about 55 MB in a 5-minute
    /// skip session (11-29 trace). False when there is nothing to send.
    /// </summary>
    internal static bool WriteThumbnail(string path, Stream destination)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return false;
            if (info.Length > ThumbnailPassThroughBytes)
            {
                using var bitmap = ArtworkThumbnailCache.DecodeToWidth(path, ThumbnailWidth);
                if (bitmap is { Width: > 0 })
                {
                    using var data = bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
                    if (data is { Size: > 0 })
                    {
                        using var png = data.AsStream();
                        png.CopyTo(destination, ThumbnailCopyChunkBytes);
                        return true;
                    }
                }
            }
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 1, FileOptions.SequentialScan);
            file.CopyTo(destination, ThumbnailCopyChunkBytes);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
