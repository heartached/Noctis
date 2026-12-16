using System.Net.NetworkInformation;
using System.Threading;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Noctis.Models;
using Noctis.Services;
using Noctis.Services.YouTube;

namespace Noctis.ViewModels;

/// <summary>
/// Music videos streamed from YouTube (Discord #feedback 11-25): when the song has no clip of
/// its own, the user's chosen video — or, with "Find music videos automatically" on, the best
/// search match — plays muted behind the lyrics, through the same synced layer as a local
/// music video (position, pause, speed, track change). A local clip next to the song always
/// wins; an automatic search also stays away from a song or album that has its own lyrics
/// background video. Everything runs off the UI thread and is dropped on a track change.
/// </summary>
public partial class PlayerViewModel
{
    private MusicVideoStreamService? _musicVideoStreams;
    private CancellationTokenSource? _streamCts;
    private int _streamGeneration;
    private MusicVideoStream? _stream;
    // What the decoder was given for _stream (its URL, or the loopback relay's address for it).
    private string? _streamSource;
    private bool _streamRefreshing;
    private int _streamFailures;

    /// <summary>Set once at start-up (MainWindowViewModel); null keeps the feature inert.</summary>
    public MusicVideoStreamService? MusicVideoStreams
    {
        get => _musicVideoStreams;
        set
        {
            if (ReferenceEquals(_musicVideoStreams, value)) return;
            if (_musicVideoStreams != null) _musicVideoStreams.ChoiceChanged -= OnMusicVideoChoiceChanged;
            _musicVideoStreams = value;
            if (value != null)
            {
                value.ChoiceChanged += OnMusicVideoChoiceChanged;
                value.MaxHeight = MusicVideoQualities.MaxHeight(MusicVideoQuality);
            }
            Controls.MusicVideoTrace.Watch(this, name => name switch
            {
                nameof(CurrentMusicVideoPath) => Controls.MusicVideoTrace.Describe(CurrentMusicVideoPath),
                nameof(CurrentTrack) => CurrentTrack?.Title,
                _ => GetType().GetProperty(name)?.GetValue(this)?.ToString(),
            });
            OnPropertyChanged(nameof(CanPickMusicVideo));
            ResolveMusicVideoStream();
        }
    }

    /// <summary>Settings › Lyrics › Music videos › Video quality (12-01): the tallest stream asked
    /// for, and the size every music video is decoded at behind the lyrics and full size.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MusicVideoDecodeSide), nameof(MusicVideoDecoderThreads))]
    private string _musicVideoQuality = MusicVideoQualities.Default;

    /// <summary>Long side a music video is decoded at (the quality's; the control keeps it within the screen).</summary>
    public int MusicVideoDecodeSide => MusicVideoQualities.DecodeSide(MusicVideoQuality);

    /// <summary>Decoder threads for the quality (frame threading holds pictures per thread).</summary>
    public int MusicVideoDecoderThreads => MusicVideoQualities.DecoderThreads(MusicVideoQuality);

    /// <summary>Settings › Music videos › Only play saved videos (12-01): no stream lookups at all;
    /// a song plays its saved video (its own clip), or none.</summary>
    [ObservableProperty] private bool _musicVideoOnlySaved;

    partial void OnMusicVideoOnlySavedChanged(bool value) => ResolveMusicVideoStream();

    /// <summary>The page's "Save this video": the dialog for the current song, saving at once (set by the app).</summary>
    public static Func<Track, Task>? OpenMusicVideoSave { get; set; }

    [RelayCommand]
    private async Task SaveMusicVideo()
    {
        if (CurrentTrack is { IsRemoteStream: false } track && OpenMusicVideoSave is { } open)
        {
            try { await open(track); }
            catch (Exception ex) { DebugLogger.Warn(DebugLogger.Category.UI, "MusicVideo.SaveFailed", ex.Message); }
        }
    }

    /// <summary>Settings: the video holds while Noctis is not the active window (off by default).</summary>
    [ObservableProperty] private bool _musicVideoPauseInBackground;

    partial void OnMusicVideoQualityChanged(string value)
    {
        if (_musicVideoStreams is { } streams) streams.MaxHeight = MusicVideoQualities.MaxHeight(value);
        // A stream on screen comes again at the new height and takes over from the one playing
        // (the video layer keeps the old one until the new one's first frame: review 12-01, the
        // page had no video for 3-10 s); a local clip restarts at the new size the same way.
        if (IsStreamingMusicVideo && _stream is { } current && _musicVideoStreams is { } service && CurrentTrack is { } track)
        {
            var generation = _streamGeneration;
            var ct = _streamCts?.Token ?? CancellationToken.None;
            MusicVideoStreamTask = ReplaceStreamAsync(service, track, current, generation, ct);
        }
    }

    /// <summary>Settings › Lyrics › Music videos › Find music videos automatically (off by default).</summary>
    [ObservableProperty] private bool _musicVideoAutoFindEnabled;

    /// <summary>The music video on screen is a YouTube stream (it plays behind the lyrics,
    /// and the page offers "Wrong video?").</summary>
    [ObservableProperty] private bool _isStreamingMusicVideo;

    /// <summary>The page's round "Wrong video?" button shows: a YouTube stream plays, or the song's
    /// saved copy of its YouTube video (lead 12-01 b: the copy can be the wrong video too, and the
    /// dialog is where "Remove saved video" is). A clip the user chose themselves gets none.</summary>
    public bool ShowsWrongMusicVideo => IsStreamingMusicVideo || IsSavedMusicVideoPlaying;

    /// <summary>The video on screen is the song's saved copy of its YouTube video.</summary>
    private bool IsSavedMusicVideoPlaying =>
        CurrentTrack is { } track && CurrentMusicVideoPath is { Length: > 0 } path
        && _musicVideoStreams?.GetChoice(track)?.SavedFile is { Length: > 0 } saved
        && string.Equals(saved, path, StringComparison.OrdinalIgnoreCase);

    // ── Video offset (12-13): an official video with an intro (video 4:04, song 3:45) ran that
    // intro over the song's start. The ⋯ menu's Video offset shifts the video against the song,
    // in the lyrics offset's half-second steps (plus 5 s ones for a long intro). It is kept on
    // the song's music video choice, so it belongs to that YouTube video (its stream and its
    // saved copy): another video for the song starts at 0. The lengths alone cannot tell an intro
    // from an outro; since 12-16 the video is lined up by its sound instead (PlayerViewModel.
    // MusicVideoAlign.cs), and the user's own offset always wins. A local clip (beside the song, or the
    // song's own lyrics background clip in step) has one too, kept per song for that clip in
    // Settings (AppSettings.LocalMusicVideoOffsets).

    internal const int MusicVideoOffsetStepMs = LyricsViewModel.LyricsOffsetStepMs;
    internal const int MusicVideoOffsetLargeStepMs = 5_000;
    /// <summary>As much as the matcher lets an official video run longer than the song.</summary>
    internal const int MaxMusicVideoOffsetMs = (int)(MusicVideoMatcher.OfficialExtraSeconds * 1000);

    private int _musicVideoOffsetMs;

    /// <summary>The video on screen's offset in ms (0 when it has none or cannot have one).</summary>
    public int MusicVideoOffsetMs => _musicVideoOffsetMs;

    /// <summary>The ⋯ menu's Video offset shows: the video on screen is the song's YouTube video
    /// (a stream, or its saved copy), or a local clip of the song's (see LocalMusicVideoOffsetClip).</summary>
    public bool CanAdjustMusicVideoOffset => MusicVideoOffsetVideoId() != null || LocalMusicVideoOffsetClip() != null;

    private Dictionary<string, LocalMusicVideoOffset> _localVideoOffsets = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Settings hands over the stored offsets of the songs' local clips.</summary>
    public void SetLocalMusicVideoOffsets(IReadOnlyDictionary<string, LocalMusicVideoOffset>? offsets)
    {
        _localVideoOffsets = offsets == null
            ? new Dictionary<string, LocalMusicVideoOffset>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, LocalMusicVideoOffset>(offsets, StringComparer.OrdinalIgnoreCase);
        RefreshMusicVideoOffset();
    }

    /// <summary>A local clip's offset was changed in the menu, for Settings to keep: the song's key,
    /// the clip, and the offset in ms (0: no entry).</summary>
    public event Action<string, string, int>? LocalMusicVideoOffsetChanged;

    /// <summary>The local clip on screen the offset belongs to: the clip beside the song, or the
    /// song's own lyrics background clip in step. Null for a YouTube stream or saved copy (their
    /// offset is on the choice) and with no video.</summary>
    private string? LocalMusicVideoOffsetClip()
    {
        if (!HasMusicVideo || IsStreamingMusicVideo || IsSavedMusicVideoPlaying || CurrentTrack == null) return null;
        var path = CurrentMusicVideoPath;
        return string.Equals(path, _resolvedMusicVideoPath, StringComparison.Ordinal)
               || string.Equals(path, _ownLyricsVideoInStep, StringComparison.Ordinal)
            ? path
            : null;
    }

    /// <summary>The current value, the first (disabled) row of the Video offset menu.</summary>
    public string MusicVideoOffsetText => _musicVideoOffsetMs switch
    {
        0 => Localization.Loc.T("MusicVideo.OffsetInSync"),
        > 0 => Localization.Loc.T("MusicVideo.OffsetAhead", _musicVideoOffsetMs / 1000.0),
        _ => Localization.Loc.T("MusicVideo.OffsetBehind", -_musicVideoOffsetMs / 1000.0),
    };

    /// <summary>The YouTube video id the offset on screen belongs to, or null (no video, a clip of
    /// the user's own, a saved copy of an earlier pick).</summary>
    private string? MusicVideoOffsetVideoId()
    {
        if (!HasMusicVideo) return null;
        if (IsStreamingMusicVideo && _stream is { } stream) return stream.VideoId;
        if (IsSavedMusicVideoPlaying && CurrentTrack is { } track && _musicVideoStreams?.GetChoice(track) is { } choice
            && string.Equals(choice.SavedVideoId ?? choice.VideoId, choice.VideoId, StringComparison.Ordinal))
            return choice.VideoId;
        return null;
    }

    /// <summary>Reads the offset of the video now on screen (a new video, a new choice, a save).</summary>
    private void RefreshMusicVideoOffset()
    {
        var videoId = MusicVideoOffsetVideoId();
        var offset = 0;
        if (videoId != null && CurrentTrack is { } track && _musicVideoStreams?.GetChoice(track) is { Kind: MusicVideoChoiceKind.Video } choice
            && string.Equals(choice.VideoId, videoId, StringComparison.Ordinal))
            offset = choice.VideoOffsetMs;
        else if (videoId == null && LocalMusicVideoOffsetClip() is { } clip
                 && _localVideoOffsets.TryGetValue(Helpers.LyricsBackgroundOverrides.KeyForTrack(CurrentTrack!), out var local)
                 && string.Equals(local.Clip, clip, StringComparison.OrdinalIgnoreCase))
            offset = Math.Clamp(local.OffsetMs, -MaxMusicVideoOffsetMs, MaxMusicVideoOffsetMs);
        ApplyMusicVideoOffset(offset);
        OnPropertyChanged(nameof(CanAdjustMusicVideoOffset));
        MaybeAlignMusicVideo(videoId); // 12-16: lined up with the song by its sound, once
    }

    private void ApplyMusicVideoOffset(int offset)
    {
        if (offset == _musicVideoOffsetMs) return;
        _musicVideoOffsetMs = offset;
        OnPropertyChanged(nameof(MusicVideoOffsetMs));
        OnPropertyChanged(nameof(MusicVideoOffsetText));
        OnPropertyChanged(nameof(MusicVideoSyncPosition));
        UpdateMusicVideoBeforeStart();
    }

    /// <summary>⋯ › Video offset › Forward / Back: <paramref name="stepMs"/> ms more (or, negative,
    /// less) ahead, within ±<see cref="MaxMusicVideoOffsetMs"/>; written to the choice at once.</summary>
    [RelayCommand]
    private void NudgeMusicVideoOffset(string? stepMs)
    {
        if (!int.TryParse(stepMs, System.Globalization.NumberStyles.AllowLeadingSign,
                System.Globalization.CultureInfo.InvariantCulture, out var step))
            return;
        SetMusicVideoOffset(Math.Clamp(_musicVideoOffsetMs + step, -MaxMusicVideoOffsetMs, MaxMusicVideoOffsetMs));
    }

    /// <summary>⋯ › Video offset › Reset offset.</summary>
    [RelayCommand]
    private void ResetMusicVideoOffset() => SetMusicVideoOffset(0);

    private void SetMusicVideoOffset(int offset)
    {
        if (CurrentTrack is not { } track) return;
        if (MusicVideoOffsetVideoId() is { } videoId)
        {
            if (_musicVideoStreams is { } service && service.Store.SetVideoOffset(track.Id, videoId, offset))
                ApplyMusicVideoOffset(offset);
            return;
        }
        if (LocalMusicVideoOffsetClip() is not { } clip) return;
        var key = Helpers.LyricsBackgroundOverrides.KeyForTrack(track);
        if (offset == 0) _localVideoOffsets.Remove(key);
        else _localVideoOffsets[key] = new LocalMusicVideoOffset { Clip = clip, OffsetMs = offset };
        ApplyMusicVideoOffset(offset);
        LocalMusicVideoOffsetChanged?.Invoke(key, clip, offset);
    }

    private MusicVideoSaver? _musicVideoSaver;

    /// <summary>Set once at start-up. A save switches the song to its copy before the choice
    /// records it (MusicVideoSaver.SaveAsync keeps the file, then writes SavedFile), and the
    /// choice store tells no one: the saver's Changed (raised after the write, on a save and a
    /// remove) is when "is the saved copy playing" can change without the path changing.</summary>
    public void AttachMusicVideoSaver(MusicVideoSaver? saver)
    {
        if (ReferenceEquals(_musicVideoSaver, saver)) return;
        if (_musicVideoSaver != null) _musicVideoSaver.Changed -= OnSavedMusicVideoChanged;
        _musicVideoSaver = saver;
        if (saver != null) saver.Changed += OnSavedMusicVideoChanged;
        OnPropertyChanged(nameof(ShowsWrongMusicVideo));
    }

    private void OnSavedMusicVideoChanged(object? sender, Guid trackId)
    {
        void Apply()
        {
            OnPropertyChanged(nameof(ShowsWrongMusicVideo));
            RefreshMusicVideoOffset();
        }
        if (Dispatcher.UIThread.CheckAccess()) Apply();
        else Dispatcher.UIThread.Post(Apply);
    }

    /// <summary>The song can be given a YouTube music video (a local song, the feature wired).</summary>
    public bool CanPickMusicVideo => _musicVideoStreams != null && CurrentTrack is { IsRemoteStream: false };

    /// <summary>The last stream lookup (tests await it).</summary>
    internal Task MusicVideoStreamTask { get; private set; } = Task.CompletedTask;

    /// <summary>Clock for the stream URL's expiry (tests move it).</summary>
    internal Func<DateTime> StreamClock { get; set; } = () => DateTime.UtcNow;

    /// <summary>Waits between attempts to bring back a stream that broke mid-song: the first
    /// try 2 s after the failure, then 5 s, then 15 s; after that the song keeps its artwork.</summary>
    internal static readonly TimeSpan[] StreamRetryDelays =
        { TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15) };

    /// <summary>The wait between attempts (tests skip it).</summary>
    internal Func<TimeSpan, CancellationToken, Task> StreamRetryDelay { get; set; } = Task.Delay;

    /// <summary>Whether any network is up (tests switch it): offline, an attempt does not run yt-dlp.</summary>
    internal Func<bool> IsNetworkUp { get; set; } = NetworkInterface.GetIsNetworkAvailable;

    /// <summary>Opens the "Music Video from YouTube" dialog for a song (set by the app).</summary>
    public static Func<Track, Task>? OpenMusicVideoPicker { get; set; }

    partial void OnMusicVideoAutoFindEnabledChanged(bool value) => ResolveMusicVideoStream();

    partial void OnIsStreamingMusicVideoChanged(bool value)
    {
        RaiseMusicVideoPlacement();
        OnPropertyChanged(nameof(ShowsWrongMusicVideo));
        RefreshMusicVideoOffset();
    }

    /// <summary>The island ⋯ menu's / the page's "Wrong video?": the dialog for the current song.</summary>
    [RelayCommand]
    private async Task PickMusicVideo()
    {
        if (CurrentTrack is { IsRemoteStream: false } track && OpenMusicVideoPicker is { } open)
        {
            try { await open(track); }
            catch (Exception ex) { DebugLogger.Warn(DebugLogger.Category.UI, "MusicVideo.PickerFailed", ex.Message); }
        }
    }

    private void OnMusicVideoChoiceChanged(object? sender, Guid trackId)
    {
        void Apply()
        {
            if (CurrentTrack?.Id != trackId) return;
            ResolveMusicVideoStream();
            OnPropertyChanged(nameof(ShowsWrongMusicVideo));
            RefreshMusicVideoOffset();
        }
        if (Dispatcher.UIThread.CheckAccess()) Apply();
        else Dispatcher.UIThread.Post(Apply);
    }

    /// <summary>Looks the current song's stream up again (Settings: the YouTube sign-in changed).</summary>
    public void RetryMusicVideoStream() => ResolveMusicVideoStream();

    /// <summary>A song with no local clip and no lyrics background of its own (song or album).</summary>
    private bool HasOwnLyricsBackground(Track track)
    {
        foreach (var key in new[] { Helpers.LyricsBackgroundOverrides.KeyForTrack(track), Helpers.LyricsBackgroundOverrides.KeyForAlbumId(track.AlbumId) })
            if (_lyricsBackgroundOverrides.TryGetValue(key, out var p) && !string.IsNullOrEmpty(p) && File.Exists(p))
                return true;
        return false;
    }

    /// <summary>
    /// Re-decides the stream for the current song (track change, setting, a choice in the
    /// dialog). Called after <see cref="ResolveMusicVideo"/> has set the local clip, if any.
    /// </summary>
    private void ResolveMusicVideoStream()
    {
        _streamCts?.Cancel();
        _streamCts?.Dispose();
        _streamCts = null;
        var generation = ++_streamGeneration;
        var wasStreaming = IsStreamingMusicVideo;
        _stream = null;
        _streamSource = null;
        _streamRefreshing = false;
        _streamFailures = 0;
        // The stream's address goes before the flag: the other way round the stream sat in the
        // cover slot for an instant, and that slot's decoder started on it (see ShowStream).
        if (wasStreaming && !HasLocalMusicVideo) CurrentMusicVideoPath = null; // mvui 12-01: a local clip may have taken over
        IsStreamingMusicVideo = false;
        OnPropertyChanged(nameof(CanPickMusicVideo));

        var track = CurrentTrack;
        var service = _musicVideoStreams;
        if (track == null || track.IsRemoteStream || service == null || HasLocalMusicVideo // mvui 12-01: also the song's own video in step
            || MusicVideoOnlySaved) // 12-01: only saved videos, no lookups at all
        {
            MusicVideoStreamTask = Task.CompletedTask;
            return;
        }
        var autoFind = MusicVideoAutoFindEnabled && !HasOwnLyricsBackground(track);
        var cts = new CancellationTokenSource();
        _streamCts = cts;
        MusicVideoStreamTask = LoadMusicVideoStreamAsync(service, track, autoFind, generation, cts.Token);
    }

    private async Task LoadMusicVideoStreamAsync(MusicVideoStreamService service, Track track, bool autoFind, int generation, CancellationToken ct)
    {
        MusicVideoLookup lookup = MusicVideoLookup.Nothing;
        for (var attempt = 0; ; attempt++)
        {
            // Offline, a retry does not run yt-dlp; the next one when it is due.
            if (attempt == 0 || IsNetworkUp())
            {
                try
                {
                    lookup = await Task.Run(() => service.LookUpForTrackAsync(track, autoFind, ct), ct);
                }
                catch (OperationCanceledException) { return; }
                catch (Exception ex)
                {
                    DebugLogger.Warn(DebugLogger.Category.State, "MusicVideo.StreamFailed", ex.Message);
                    return;
                }
                if (ct.IsCancellationRequested || generation != _streamGeneration) return;
            }
            // 12-16: a lookup that failed on its way (a timeout, a dropped connection) left the song
            // without its video until it played again; it is tried again, as a broken stream is.
            if (lookup.Stream != null || lookup.Failure != MusicVideoLookupFailure.Transient
                || attempt >= StreamRetryDelays.Length || service.IsCoolingDown)
                break;
            DebugLogger.Info(DebugLogger.Category.State, "MusicVideo.RetryLookup", $"attempt {attempt + 1}: {lookup.Message}");
            try { await StreamRetryDelay(StreamRetryDelays[attempt], ct); }
            catch (OperationCanceledException) { return; }
            if (ct.IsCancellationRequested || generation != _streamGeneration) return;
        }
        if (lookup.Stream is { } stream)
        {
            ShowStream(stream);
            return;
        }
        // The user's own pick cannot play: the pill above the island says why (12-16, "sometimes it
        // doesn't work at all": nothing showed and nothing was said). An automatic match stays quiet.
        if (lookup.Failure != MusicVideoLookupFailure.None && service.GetChoice(track)?.Source == MusicVideoChoiceSource.User)
        {
            DebugLogger.Info(DebugLogger.Category.Playback, "MusicVideo.CantPlay", $"{lookup.Failure}: {lookup.Message}");
            ShowToast(Localization.Loc.T("MusicVideo.CantPlayToast"), lookup.Failure == MusicVideoLookupFailure.Transient
                ? Localization.Loc.T("MusicVideo.LastLookupFailed", lookup.Message ?? "?")
                : lookup.Message ?? string.Empty);
        }
    }

    /// <summary>The same song's video at the current quality; the one playing stays meanwhile and
    /// stays for good when the lookup fails.</summary>
    private async Task ReplaceStreamAsync(MusicVideoStreamService service, Track track, MusicVideoStream current, int generation, CancellationToken ct)
    {
        MusicVideoStream? fresh;
        try
        {
            fresh = await Task.Run(() => service.FindForTrackAsync(track, MusicVideoAutoFindEnabled && !HasOwnLyricsBackground(track), ct), ct);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            DebugLogger.Warn(DebugLogger.Category.State, "MusicVideo.ReplaceFailed", ex.Message);
            return;
        }
        if (fresh == null || ct.IsCancellationRequested || generation != _streamGeneration || !ReferenceEquals(_stream, current)) return;
        ShowStream(fresh);
    }

    private void ShowStream(MusicVideoStream stream)
    {
        _stream = stream;
        // What the decoder opens: the loopback relay's address, or the stream's own when the
        // relay cannot be used (review 12-01 b: it threw here with the flag below already set).
        // A playlist (an HLS or DASH manifest, when a video has no plain file under the cap) is
        // never relayed (12-13): the relay serves one file in byte ranges, and behind its address
        // the decoder no longer saw a playlist and was forced onto libavformat's file reader
        // (VideoBackdrop.MediaOptions).
        string source;
        try
        {
            source = Noctis.Controls.VideoBackdrop.IsPlaylistSource(stream.Url)
                ? stream.Url
                : _musicVideoStreams?.Relay?.Invoke(stream.Url) ?? stream.Url;
        }
        catch (Exception ex)
        {
            DebugLogger.Warn(DebugLogger.Category.Playback, "MusicVideo.RelayFailed", ex.Message);
            source = stream.Url;
        }
        // Flag first, then the address: a stream plays behind the lyrics, and with the address
        // first the placement read "cover slot" for an instant (12-01 trace: the cover slot's
        // decoder opened the stream, probed it over the network and was shut down again).
        IsStreamingMusicVideo = true;
        _streamSource = source;
        CurrentMusicVideoPath = _streamSource;
        DebugLogger.Info(DebugLogger.Category.Playback, "MusicVideo.Stream",
            $"{stream.VideoId} user={stream.IsUserChoice} expires={stream.ExpiresUtc:HH:mm}Z {YtDlpParsing.DescribeStream(stream.Url)}");
    }

    /// <summary>
    /// Called with each position tick while a stream plays: shortly before its URL expires
    /// (a long pause, a song on repeat), it is resolved again and swapped in; the layer then
    /// lines the new stream up with the song.
    /// </summary>
    private void CheckMusicVideoStreamExpiry()
    {
        var stream = _stream;
        var service = _musicVideoStreams;
        if (stream == null || service == null || _streamRefreshing || !stream.NeedsRefresh(StreamClock())) return;
        _streamRefreshing = true;
        var generation = _streamGeneration;
        var ct = _streamCts?.Token ?? CancellationToken.None;
        MusicVideoStreamTask = RefreshMusicVideoStreamAsync(service, stream, generation, ct);
    }

    private async Task RefreshMusicVideoStreamAsync(MusicVideoStreamService service, MusicVideoStream stream, int generation, CancellationToken ct)
    {
        MusicVideoStream? fresh = null;
        try
        {
            fresh = await Task.Run(() => service.RefreshAsync(stream, ct), ct);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            DebugLogger.Warn(DebugLogger.Category.State, "MusicVideo.RefreshFailed", ex.Message);
        }
        if (generation != _streamGeneration) return;
        if (fresh == null)
        {
            // Retried on a later tick, not on every one: wait a minute before the next try.
            _stream = stream with { ExpiresUtc = StreamClock() + MusicVideoStream.RefreshMargin + TimeSpan.FromMinutes(1) };
            _streamRefreshing = false;
            return;
        }
        _streamRefreshing = false;
        ShowStream(fresh);
    }

    /// <summary>
    /// The video layer reports that the stream broke mid-song (network drop, 403/410 from
    /// googlevideo, decoder error, the stream ending long before the video does, no frames).
    /// The artwork shows meanwhile; a fresh URL is resolved after <see cref="StreamRetryDelays"/>
    /// and the layer starts it at the song's position as it is then. A few tries per song, then
    /// the song keeps its artwork; a track change cancels and starts over.
    /// </summary>
    [RelayCommand]
    private void MusicVideoStreamFailed(string? url)
    {
        var stream = _stream;
        var service = _musicVideoStreams;
        // A late report from a stream already replaced (refresh, track change) changes nothing.
        if (stream == null || service == null || _streamRefreshing || !string.Equals(url, _streamSource, StringComparison.Ordinal))
            return;
        _streamRefreshing = true; // the expiry refresh waits while this runs
        // Address first, then the flag (see ShowStream): the broken stream never lands in the cover slot.
        if (_resolvedMusicVideoPath == null) CurrentMusicVideoPath = null;
        IsStreamingMusicVideo = false;
        var generation = _streamGeneration;
        var ct = _streamCts?.Token ?? CancellationToken.None;
        MusicVideoStreamTask = RecoverMusicVideoStreamAsync(service, stream, generation, ct);
    }

    private async Task RecoverMusicVideoStreamAsync(MusicVideoStreamService service, MusicVideoStream stream, int generation, CancellationToken ct)
    {
        try
        {
            while (_streamFailures < StreamRetryDelays.Length)
            {
                // YouTube asked to confirm "not a bot": asking again per attempt only digs
                // deeper. The song keeps its artwork; the next song tries after the cool-down.
                if (service.IsCoolingDown) break;
                var delay = StreamRetryDelays[_streamFailures++];
                await StreamRetryDelay(delay, ct);
                if (ct.IsCancellationRequested || generation != _streamGeneration) return;
                if (service.IsCoolingDown) break;
                if (!IsNetworkUp())
                {
                    DebugLogger.Info(DebugLogger.Category.State, "MusicVideo.RetryOffline", $"attempt {_streamFailures}");
                    continue; // offline: no yt-dlp call, the next attempt when it is due
                }
                MusicVideoStream? fresh = null;
                try
                {
                    fresh = await Task.Run(() => service.RefreshAsync(stream, ct), ct);
                }
                catch (OperationCanceledException) { return; }
                catch (Exception ex)
                {
                    DebugLogger.Warn(DebugLogger.Category.State, "MusicVideo.RetryFailed", ex.Message);
                }
                if (ct.IsCancellationRequested || generation != _streamGeneration) return;
                if (fresh != null)
                {
                    DebugLogger.Info(DebugLogger.Category.Playback, "MusicVideo.StreamRecovered", $"attempt {_streamFailures}");
                    _streamRefreshing = false;
                    ShowStream(fresh);
                    return;
                }
            }
        }
        catch (OperationCanceledException) { return; }
        if (generation != _streamGeneration) return;
        // Given up for this song: the artwork stays, and nothing more is tried until the next one.
        DebugLogger.Info(DebugLogger.Category.Playback, "MusicVideo.StreamGaveUp",
            service.IsCoolingDown ? stream.VideoId + " (bot check, cooling down)" : stream.VideoId);
        _stream = null;
        _streamSource = null;
        _streamRefreshing = false;
        // 12-16: the video went away without a word; on the page where it played, the pill says so.
        if (IsLyricsPageActive)
            ShowToast(Localization.Loc.T("MusicVideo.CantPlayToast"),
                service.IsCoolingDown ? service.LastProblem?.Message ?? Localization.Loc.T("MusicVideo.StreamLost") : Localization.Loc.T("MusicVideo.StreamLost"));
    }
}
