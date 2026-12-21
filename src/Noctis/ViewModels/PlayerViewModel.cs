using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Threading;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Microsoft.Extensions.DependencyInjection;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services;

namespace Noctis.ViewModels;

/// <summary>
/// Controls audio playback and exposes state for the persistent bottom playback bar.
/// Owns the relationship between the queue and the audio player service.
/// </summary>
public partial class PlayerViewModel : ViewModelBase, IDiscScratchTarget
{
    private readonly IAudioPlayer _audioPlayer;

    /// <summary>Lead of <see cref="Position"/> over the speaker (output buffer depth);
    /// the lyrics clock subtracts it. See <see cref="IAudioPlayer.OutputLatency"/>.</summary>
    public TimeSpan OutputLatency => _audioPlayer.OutputLatency;
    private readonly ILibraryService _library;
    private readonly IPersistenceService _persistence;
    private readonly IAnimatedCoverService _animatedCovers;
    // Re-reads queued non-library files on restore (GitHub #86). Null: they are dropped.
    private readonly IMetadataService? _metadata;

    // ── Recently-played memory (feeds shuffle recency deprioritization) ──
    private readonly LinkedList<Guid> _recentlyPlayedOrder = new();
    private readonly HashSet<Guid> _recentlyPlayed = new();
    private const int RecentlyPlayedCapacity = 50;

    // Insertion-order tracking, not true LRU: re-playing an already-tracked id intentionally
    // does not refresh its position. Acceptable for a shuffle deprioritization heuristic.
    private void MarkRecentlyPlayed(Track t)
    {
        if (_recentlyPlayed.Add(t.Id)) _recentlyPlayedOrder.AddLast(t.Id);
        while (_recentlyPlayedOrder.Count > RecentlyPlayedCapacity)
        {
            var oldest = _recentlyPlayedOrder.First!.Value;
            _recentlyPlayedOrder.RemoveFirst();
            _recentlyPlayed.Remove(oldest);
        }
    }

    // ── Observable properties bound to the playback bar ──

    [ObservableProperty] private Track? _currentTrack;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlayPauseTooltip))]
    [NotifyPropertyChangedFor(nameof(IsPlaying))]
    [NotifyPropertyChangedFor(nameof(LyricsBackgroundHoldsWhilePaused))]
    [NotifyPropertyChangedFor(nameof(MusicVideoHeld))]
    private PlaybackState _state = PlaybackState.Stopped;
    [ObservableProperty] private TimeSpan _position;
    [ObservableProperty] private TimeSpan _duration;
    [ObservableProperty] private double _positionFraction; // 0.0 – 1.0 for slider
    [ObservableProperty] private int _volume = 75;
    [ObservableProperty] private bool _isMuted;
    [ObservableProperty] private Bitmap? _albumArt;

    /// <summary>
    /// The cover is a shared <see cref="ArtworkCache"/> bitmap. Registering this
    /// holder is what keeps the cache from disposing it under the lyrics backdrops
    /// while it is the current track, and releasing the old one lets an evicted
    /// cover actually go away on the next track change.
    /// </summary>
    partial void OnAlbumArtChanged(Bitmap? oldValue, Bitmap? newValue)
    {
        ArtworkCache.Acquire(newValue);
        // The song before's cover is not coming back to the player: out of the cache once no
        // other surface shows it, not resident until the byte budget evicts it (GitHub #270).
        ArtworkCache.ReleaseAndForget(oldValue);
    }
    [ObservableProperty] private string? _currentAnimatedCoverPath;

    // ── Music video (Discord, aaron 09-15): a clip next to the song replaces the cover
    // on the lyrics page and follows playback. Video only — the song's own audio plays.
    [ObservableProperty] private string? _currentMusicVideoPath;
    [ObservableProperty] private bool _musicVideosEnabled;
    /// <summary>0 = flat, otherwise the rounded corner radius of the video frame.</summary>
    [ObservableProperty] private double _musicVideoCornerRadius = 18;
    public bool HasMusicVideo => !string.IsNullOrEmpty(CurrentMusicVideoPath);
    /// <summary>Whether a clip exists for the current song regardless of the toggle: the
    /// player menu's "Music video" item shows only then (Discord, aaron 2026-09-21: it
    /// showed for songs with no video), and stays while the feature is off so it can be
    /// switched back on.</summary>
    [ObservableProperty] private bool _currentTrackHasMusicVideoFile;
    partial void OnCurrentMusicVideoPathChanged(string? value)
    {
        OnPropertyChanged(nameof(HasMusicVideo));
        OnPropertyChanged(nameof(MusicVideoSyncPosition));
        OnPropertyChanged(nameof(ShowsWrongMusicVideo));
        RaiseMusicVideoPlacement();
        RefreshMusicVideoOffset();
    }

    // ── Where the clip shows (Discord, Cosmo 11-02: "music videos in the back that pause with
    // the music, or being able to switch from audio and video"). One place at a time, so one
    // decoder runs: the cover slot (default), behind the lyrics (Settings), or full size
    // (the page's Audio / Video switch). Every placement is muted and follows the song.

    /// <summary>Settings → Lyrics Studio → Music videos → Behind lyrics: the clip fills the
    /// page behind the lyrics instead of the cover slot.</summary>
    [ObservableProperty] private bool _musicVideoAsBackground;

    /// <summary>The lyrics page's Audio / Video switch is on Video: the clip plays full size
    /// over the page. Session-only, and kept across songs: a song with no clip shows the
    /// normal page, the next one with a clip goes back to the video.</summary>
    [ObservableProperty] private bool _isWatchingMusicVideo;

    /// <summary>The clip plays in the cover slot.</summary>
    public bool ShowsMusicVideoInCover => HasMusicVideo && !PlacesMusicVideoBehindLyrics && !IsWatchingMusicVideo;

    /// <summary>The clip fills the page behind the lyrics.</summary>
    public bool ShowsMusicVideoBackdrop => HasMusicVideo && PlacesMusicVideoBehindLyrics && !IsWatchingMusicVideo;

    /// <summary>Behind the lyrics: the setting, a video streamed from YouTube (always behind
    /// the lyrics, as asked on Discord 11-25: the cover stays the song's own artwork), or the
    /// song's own lyrics background video playing in step (it was chosen as a background).</summary>
    private bool PlacesMusicVideoBehindLyrics => MusicVideoAsBackground || IsStreamingMusicVideo || IsOwnLyricsVideoPlaying;

    /// <summary>The clip plays full size over the page (Video side of the switch).</summary>
    public bool ShowsMusicVideoFullSize => HasMusicVideo && IsWatchingMusicVideo;

    /// <summary>The user's lyrics background video shows: it gives way to a music video that
    /// fills the page, so the two never decode at once.</summary>
    public bool ShowsLyricsBackgroundMedia =>
        !string.IsNullOrEmpty(LyricsBackgroundMediaPath) && !ShowsMusicVideoBackdrop && !ShowsMusicVideoFullSize;

    /// <summary>A video covers the lyrics page's background colour: the background video, or a
    /// music video (a song's own lyrics video in step is one) behind the lyrics.</summary>
    public bool HasVideoBehindLyrics => ShowsLyricsBackgroundMedia || ShowsMusicVideoBackdrop;

    partial void OnMusicVideoAsBackgroundChanged(bool value) => RaiseMusicVideoPlacement();
    partial void OnIsWatchingMusicVideoChanged(bool value) => RaiseMusicVideoPlacement();
    partial void OnLyricsBackgroundMediaPathChanged(string value)
    {
        OnPropertyChanged(nameof(ShowsLyricsBackgroundMedia));
        OnPropertyChanged(nameof(HasVideoBehindLyrics));
    }

    private void RaiseMusicVideoPlacement()
    {
        OnPropertyChanged(nameof(ShowsMusicVideoInCover));
        OnPropertyChanged(nameof(ShowsMusicVideoBackdrop));
        OnPropertyChanged(nameof(ShowsMusicVideoFullSize));
        OnPropertyChanged(nameof(ShowsLyricsBackgroundMedia));
        OnPropertyChanged(nameof(HasVideoBehindLyrics));
        OnPropertyChanged(nameof(IsOwnLyricsVideoPlaying));
    }

    [RelayCommand]
    private void ShowMusicVideoAudio() => IsWatchingMusicVideo = false;

    [RelayCommand]
    private void ShowMusicVideoFullSize() => IsWatchingMusicVideo = true;

    /// <summary>The island menu's "Watch music video": back to Audio while the video plays on
    /// the lyrics page, otherwise Video, opening the lyrics page when elsewhere.</summary>
    [RelayCommand]
    private void ToggleWatchMusicVideo()
    {
        var watch = !(IsWatchingMusicVideo && IsLyricsPageActive);
        IsWatchingMusicVideo = watch;
        if (watch && !IsLyricsPageActive) _navigateAction?.Invoke("lyrics");
    }

    partial void OnMusicVideosEnabledChanged(bool value)
    {
        ResolveMusicVideo();
        if (MusicVideoAudioEnabled) ForgetPreparedMusicVideoAudio();
    }

    // The clip ResolveMusicVideo found for CurrentTrack, whatever the toggle: a song start
    // reuses it for music video audio instead of probing the disk again.
    private string? _resolvedMusicVideoPath;

    private void ResolveMusicVideo()
    {
        var track = CurrentTrack;
        var found = track != null && !track.IsRemoteStream
            ? (TakeNextClipProbe(track, out var probed) ? probed : Helpers.MusicVideoLocator.Find(track.FilePath))
            : null;
        _resolvedMusicVideoPath = found;
        CurrentTrackHasMusicVideoFile = found != null;
        // The clip next to the song wins; else the song's own lyrics background video when it
        // plays in step (Discord 11-29); else a stream may be looked up below.
        CurrentMusicVideoPath = (MusicVideosEnabled ? found : null) ?? _ownLyricsVideoInStep;
        RaiseMusicVideoPlacement();
        ResolveMusicVideoStream();
    }

    /// <summary>A clip from disk plays (or is being decided) for this song: no stream is looked up.</summary>
    private bool HasLocalMusicVideo =>
        _resolvedMusicVideoPath != null || _ownLyricsVideoInStep != null || _ownLyricsVideoProbe != null;

    /// <summary>What the music video follows: the song's position minus the engine's output
    /// latency (the gapless engine reports what it has fed, ~100 ms ahead of the speaker),
    /// so the picture shows what is being heard, plus the video's own offset (⋯ › Video
    /// offset: a positive one skips an intro that long). Never before the video's start; past
    /// its end the layer holds the last frame (VideoBackdrop.PlanSync).</summary>
    public TimeSpan MusicVideoSyncPosition
    {
        get
        {
            var position = Position - OutputLatency + TimeSpan.FromMilliseconds(MusicVideoOffsetMs);
            return position > TimeSpan.Zero ? position : TimeSpan.Zero;
        }
    }

    /// <summary>The music video stands still: the song is paused, or a negative video offset
    /// has the song still before the video's first frame (that frame shows meanwhile).</summary>
    public bool MusicVideoHeld => !IsPlaying || _musicVideoBeforeStart;
    private bool _musicVideoBeforeStart;

    private void UpdateMusicVideoBeforeStart()
    {
        var before = MusicVideoOffsetMs < 0
                     && Position - OutputLatency + TimeSpan.FromMilliseconds(MusicVideoOffsetMs) < TimeSpan.Zero;
        if (before == _musicVideoBeforeStart) return;
        _musicVideoBeforeStart = before;
        OnPropertyChanged(nameof(MusicVideoHeld));
    }

    partial void OnPositionChanged(TimeSpan value)
    {
        if (HasMusicVideo)
        {
            OnPropertyChanged(nameof(MusicVideoSyncPosition));
            UpdateMusicVideoBeforeStart();
        }
        if (IsStreamingMusicVideo) CheckMusicVideoStreamExpiry();
    }

    // ── Chapters (.m4b audiobooks, Discord Luwi): the current file's chapter marks, listed
    // under the bar's "…" → Chapters. Read off the UI thread per track; MP4 files only.

    /// <summary>The current file's chapters sorted by start; empty when it has none.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasChapters))]
    [NotifyPropertyChangedFor(nameof(IslandChaptersButtonVisible))]
    private IReadOnlyList<TrackChapter> _chapters = Array.Empty<TrackChapter>();

    /// <summary>Two or more chapters: something to jump between (a lone chapter is the whole file).</summary>
    public bool HasChapters => Chapters.Count > 1;

    private int _chaptersGeneration;

    /// <summary>The current track's chapter read (tests await it).</summary>
    internal Task ChaptersLoaded { get; private set; } = Task.CompletedTask;

    private void ResolveChapters()
    {
        var generation = ++_chaptersGeneration;
        Chapters = Array.Empty<TrackChapter>();
        var track = CurrentTrack;
        ChaptersLoaded = track != null && !track.IsRemoteStream && Mp4ChapterReader.IsMp4Family(track.FilePath)
            ? LoadChaptersAsync(generation, track.FilePath)
            : Task.CompletedTask;
    }

    // A later track change drops this read's result.
    private async Task LoadChaptersAsync(int generation, string path)
    {
        var chapters = await Task.Run(() => Mp4ChapterReader.Read(path));
        if (generation == _chaptersGeneration)
            Chapters = chapters;
    }

    [RelayCommand]
    private void SeekToChapter(TrackChapter? chapter)
    {
        if (chapter != null) SeekTo(chapter.Start);
    }

    // ── Music video audio (Discord, aaron): with the setting on, a song whose clip was found
    // plays the clip's own audio, the song file being the engine's fallback for a clip that
    // won't open or has no audio. Decided at song start only (PlayTrack): toggling, the
    // lyrics page, seeks and Previous never switch the source mid-song.

    /// <summary>Settings → Lyrics Studio → Music videos (off by default).</summary>
    [ObservableProperty] private bool _musicVideoAudioEnabled;

    /// <summary>True while the engine plays the current song's music video audio (false
    /// again once it fell back to the song file). Refreshed at song start and on engine ticks.</summary>
    [ObservableProperty] private bool _isPlayingMusicVideoAudio;

    /// <summary>The playing clip's length is more than <see cref="MusicVideoLengthToleranceSeconds"/>
    /// off the song's: synced lyrics (timed to the song file) open on Plain, and Discord/MPRIS
    /// re-read the length. Only ever raised mid-song; reset at song start.</summary>
    [ObservableProperty] private bool _musicVideoAudioLengthDiffers;

    public const double MusicVideoLengthToleranceSeconds = 2.0;

    // The clip handed to the engine at this song's start; null when the song file plays.
    private string? _musicVideoAudioPath;
    // A lyric-authoring surface asked for the song file (see RequestOriginalAudio).
    private Guid _originalAudioTrackId;
    // UpNext[0]'s clip, looked for once and off the UI thread (a slow or sleeping disk must
    // not stall AutoMix/gapless ticks), then handed to ResolveMusicVideo when it plays.
    private Guid _nextClipProbeTrackId;
    private Task<string?>? _nextClipProbe;

    /// <summary>
    /// Whether a start of <paramref name="track"/> plays <paramref name="clip"/>'s audio: music
    /// videos and video audio on, a local file whose clip is not the file itself, no start/stop
    /// trim, no remembered position, and no lyric-authoring surface asking for the song file.
    /// </summary>
    /// <remarks>Internal for tests (InternalsVisibleTo Noctis.Tests).</remarks>
    internal static bool UsesMusicVideoAudio(Track track, string? clip, bool videosOn, bool audioOn, bool originalAudioRequested)
    {
        if (!videosOn || !audioOn || originalAudioRequested || string.IsNullOrEmpty(clip))
            return false;
        if (track.IsRemoteStream || string.IsNullOrWhiteSpace(track.FilePath) || VlcAudioPlayer.IsPathlessMedia(track.FilePath))
            return false;
        if (track.StartTimeMs > 0 || track.StopTimeMs > 0 || track.RememberPlaybackPosition)
            return false;
        try
        {
            return !string.Equals(Path.GetFullPath(clip), Path.GetFullPath(track.FilePath), PathComparison.Comparison);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>The exact path a start of <paramref name="track"/> hands the engine.</summary>
    private string ResolvePlayPath(Track track, string? clip) =>
        UsesMusicVideoAudio(track, clip, MusicVideosEnabled, MusicVideoAudioEnabled, track.Id == _originalAudioTrackId)
            ? clip!
            : track.FilePath;

    /// <summary><see cref="ResolvePlayPath"/> for the next queued song, or null while its clip
    /// is still being looked for: probed once per song on the thread pool, and not at all
    /// while the feature is off.</summary>
    private string? ResolveNextPlayPath(Track next)
    {
        if (!MusicVideosEnabled || !MusicVideoAudioEnabled)
            return next.FilePath;
        if (_nextClipProbeTrackId != next.Id || _nextClipProbe == null)
        {
            var file = next.FilePath;
            _nextClipProbe = next.IsRemoteStream
                ? Task.FromResult<string?>(null)
                : Task.Run(() => Helpers.MusicVideoLocator.Find(file));
            _nextClipProbeTrackId = next.Id;
        }
        if (!_nextClipProbe.IsCompleted)
            return null;
        return ResolvePlayPath(next, _nextClipProbe.IsCompletedSuccessfully ? _nextClipProbe.Result : null);
    }

    /// <summary>The next-song probe's answer for <paramref name="track"/>, taken once when it
    /// becomes current, so its clip is not looked for twice.</summary>
    private bool TakeNextClipProbe(Track track, out string? clip)
    {
        clip = null;
        if (_nextClipProbeTrackId != track.Id || _nextClipProbe is not { IsCompletedSuccessfully: true } probe)
            return false;
        clip = probe.Result;
        _nextClipProbe = null;
        _nextClipProbeTrackId = Guid.Empty;
        return true;
    }

    /// <summary>Lyric-authoring surfaces time lines against the song file: starts of
    /// <paramref name="track"/> play its own audio until another song plays.</summary>
    public void RequestOriginalAudio(Track track) => _originalAudioTrackId = track.Id;

    partial void OnMusicVideoAudioEnabledChanged(bool value) => ForgetPreparedMusicVideoAudio();

    /// <summary>The setting moved: a next song already staged with the old choice is dropped
    /// so it re-prepares with the new one ("takes effect from the next song"). The playing
    /// song keeps its source.</summary>
    private void ForgetPreparedMusicVideoAudio()
    {
        _nextClipProbe = null;
        _nextClipProbeTrackId = Guid.Empty;
        if (_autoMixPreparedSnapshot != null && !_autoMixAdvanceQueued)
            CancelAutoMixTransition("settings changed");
    }

    /// <summary>Re-reads which file the engine actually plays (a broken clip falls back to the
    /// song file on the engine's worker) and, given the engine's length, whether the clip's
    /// length differs from the song's.</summary>
    private void RefreshMusicVideoAudio(TimeSpan engineDuration = default)
    {
        var clip = _musicVideoAudioPath;
        IsPlayingMusicVideoAudio = clip != null &&
            string.Equals(_audioPlayer.CurrentMediaPath, clip, StringComparison.Ordinal);
        if (!IsPlayingMusicVideoAudio)
            MusicVideoAudioLengthDiffers = false;
        else if (engineDuration > TimeSpan.Zero && CurrentTrack is { } track && track.Duration > TimeSpan.Zero &&
                 Math.Abs((engineDuration - track.Duration).TotalSeconds) > MusicVideoLengthToleranceSeconds)
            MusicVideoAudioLengthDiffers = true;
    }

    partial void OnIsPlayingMusicVideoAudioChanged(bool value)
    {
        RefreshSignalPath();
        UpdateWaveformForMusicVideoAudio();
    }
    [ObservableProperty] private string _positionText = "0:00";
    [ObservableProperty] private string _durationText = "0:00";
    [ObservableProperty] private string _remainingTimeText = "0:00";
    [ObservableProperty] private bool _isShuffleEnabled;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RepeatModeTip))]
    private RepeatMode _repeatMode = RepeatMode.Off;

    /// <summary>GitHub #144: the Repeat buttons' tooltip names the mode and what it does (it
    /// read just "Repeat" in all three states, so Repeat One / All were easy to miss).</summary>
    public string RepeatModeTip => Localization.Loc.T(RepeatMode switch
    {
        RepeatMode.All => "Repeat.AllTip",
        RepeatMode.One => "Repeat.OneTip",
        _ => "Repeat.OffTip",
    });
    [ObservableProperty] private bool _isQueuePopupOpen;
    [ObservableProperty] private bool _autoMixEnabled;
    [ObservableProperty] private AutoMixTransitionMode _autoMixTransitionMode = AutoMixTransitionMode.Off;
    /// <summary>Gapless playback (Settings > Audio): natural track changes hand off to a
    /// pre-decoded standby player instead of the audible stop/parse/start path.</summary>
    [ObservableProperty] private bool _gaplessEnabled = true;
    /// <summary>Autoplay (Settings > Playback): when the queue is exhausted by a natural
    /// track end, keep playing similar tracks from the library (same genre, then same
    /// primary artist). Driven by Settings; read at each queue exhaustion, so flipping
    /// it mid-session arms or disarms the next one. Off by default.</summary>
    [ObservableProperty] private bool _autoplayEnabled;
    /// <summary>Keep played songs in the queue (Settings > Playback, GitHub #124): the Queue
    /// panel and the mini player list what played above Now Playing, and the last song stays
    /// loaded when the queue runs out, so Previous still has somewhere to go. Off by default.</summary>
    [ObservableProperty] private bool _keepPlayedInQueue;
    /// <summary>Keep Shuffle On (Settings > Playback, Discord 11-23): while Shuffle is on, starting
    /// an album, playlist or song list keeps it on and plays the new list shuffled (see
    /// <see cref="ReplaceQueueAndPlay(IList{Track}, int)"/> and <see cref="PlayAll"/>). Off by default:
    /// a new list starts in its own order and turns Shuffle off.</summary>
    [ObservableProperty] private bool _keepShuffleOn;

    /// <summary>Previous Restarts the Song (Settings > Playback, Discord 12-16; see
    /// <see cref="Previous"/>). On by default.</summary>
    [ObservableProperty] private bool _previousRestartsSong = true;

    /// <summary>Discord (Luwi): the Queue panel's History chip, a shortcut to Keep Played Songs
    /// so what just played shows above Now Playing without a trip to Settings. Goes through
    /// Settings when attached, which saves it and pushes it back here.</summary>
    [RelayCommand]
    private void ToggleShowPlayedInQueue()
    {
        var on = !KeepPlayedInQueue;
        if (_settings != null) _settings.KeepPlayedInQueue = on;
        else KeepPlayedInQueue = on;
    }

    partial void OnKeepPlayedInQueueChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowPlayedInQueue));
        RebuildQueueRows(); // GitHub #134: the panel's rows gain or lose the played songs
    }

    // ── Signal path / quality badge (Roon-style) ──
    /// <summary>Overall chain quality: "Bit-perfect", "Hi-Res Lossless", "Lossless", "Enhanced", "Lossy".</summary>
    [ObservableProperty] private string _signalPathQuality = "";
    /// <summary>Badge dot colour for the current quality tier (hex string).</summary>
    [ObservableProperty] private string _signalPathColor = "#9CA3AF";
    /// <summary>The audio chain, stage by stage, for the expanded badge flyout.</summary>
    [ObservableProperty] private IReadOnlyList<SignalPathStage> _signalPathStages = Array.Empty<SignalPathStage>();
    /// <summary>The device the sound comes out of, by the system's name for it ("Speakers
    /// (Realtek Audio)", a USB DAC); empty while it is not known. Shown under "Volume" on the
    /// island's volume button and in the lyrics page's quality tip (Discord 12-10).</summary>
    [ObservableProperty] private string _outputDeviceName = "";
    [ObservableProperty] private AutoMixStrength _autoMixStrength = AutoMixStrength.Balanced;
    [ObservableProperty] private bool _autoMixRemoveSilence = true;
    [ObservableProperty] private bool _autoMixAvoidAlbums = true;
    [ObservableProperty] private bool _autoMixBeatMatch = true;
    [ObservableProperty] private bool _trackTitleMarqueeEnabled = true;
    [ObservableProperty] private bool _artistMarqueeEnabled = true;

    // ── Player island extras (Settings → Appearance → Player Island Buttons) ──
    // Podcast/audiobook transport (Discord, Luwi, 08-26): skip back/forward,
    // playback speed and a sleep-timer button, each opt-in. Mirrored from
    // SettingsViewModel like the marquee flags — the bar's DataContext is this VM.
    [ObservableProperty] private bool _islandShowSkipButtons;
    [ObservableProperty] private bool _islandShowPlaybackSpeed;
    [ObservableProperty] private bool _islandShowSleepTimer;
    /// <summary>GitHub #59: shuffle on the island, after Repeat.</summary>
    [ObservableProperty] private bool _islandShowShuffle;
    /// <summary>GitHub #94: EQ on/off on the island, after Shuffle.</summary>
    [ObservableProperty] private bool _islandShowEqualizer;
    /// <summary>Repeat after Next, and the favorite heart on the right: opt-in since the
    /// track-box layout, so the stock bar is transport + box + lyrics/queue/volume.</summary>
    [ObservableProperty] private bool _islandShowRepeat;
    [ObservableProperty] private bool _islandShowFavorite;
    /// <summary>GitHub #80: the mini player button in the right cluster (Settings → Player).</summary>
    [ObservableProperty] private bool _islandShowMiniPlayer = true;
    /// <summary>GitHub #183: the lyrics button in the right cluster (Settings → Player).
    /// The lyrics page's own bar keeps it regardless — see <see cref="IslandLyricsButtonVisible"/>.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IslandLyricsButtonVisible))]
    private bool _islandShowLyricsButton = true;
    /// <summary>GitHub #183: what a click on the island's artwork opens ("MiniPlayer",
    /// "LyricsPage" or "FullScreenLyrics"; see <see cref="Models.IslandArtworkClicks"/>).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IslandArtworkClickAction))]
    [NotifyPropertyChangedFor(nameof(IslandArtworkTip))]
    private string _islandArtworkClick = Models.IslandArtworkClicks.DefaultSetting;

    public Models.IslandArtworkClick IslandArtworkClickAction => Models.IslandArtworkClicks.Parse(IslandArtworkClick);

    /// <summary>Tooltip and accessible name of the island artwork: what a click on it opens.</summary>
    public string IslandArtworkTip => Localization.Loc.T(IslandArtworkClickAction switch
    {
        Models.IslandArtworkClick.LyricsPage => "PlaybackBar.LyricsTip",
        Models.IslandArtworkClick.FullScreenLyrics => "PlaybackBar.FullScreenLyricsTip",
        _ => "PlaybackBar.MiniPlayerTip",
    });

    /// <summary>The island's lyrics button: shown unless Settings → Player hides it, and
    /// always on the lyrics page, where it is the button that closes the page (the artwork
    /// is hidden there with the track box).</summary>
    public bool IslandLyricsButtonVisible => IslandShowLyricsButton || IsLyricsPageActive;
    /// <summary>Elapsed / remaining time inside the island's track box (Settings → Player).</summary>
    [ObservableProperty] private bool _islandShowTime;
    /// <summary>The island time's lower line: the song's total length instead of the time left
    /// (Discord 11-23). Driven by Settings; <see cref="ToggleIslandTimeDisplay"/> flips it.</summary>
    [ObservableProperty] private bool _islandTimeShowsTotal;
    /// <summary>The island shows its volume slider inline beside the Volume button instead of
    /// the pop-up (Settings › Player Island, Discord 11-23); the button then mutes on click.</summary>
    [ObservableProperty] private bool _islandInlineVolume;
    /// <summary>The island's control groups spread across its width (Settings › Player Island).</summary>
    [ObservableProperty] private bool _islandSpreadControls;

    /// <summary>A click on the island's time swaps its lower line between time left and total
    /// length. Goes through Settings when attached, which saves it and pushes it back here.</summary>
    [RelayCommand]
    private void ToggleIslandTimeDisplay()
    {
        var total = !IslandTimeShowsTotal;
        if (_settings != null) _settings.PlaybackBarTimeShowsTotal = total;
        else IslandTimeShowsTotal = total;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IslandSkipLabel))]
    [NotifyPropertyChangedFor(nameof(SkipBackTooltip))]
    [NotifyPropertyChangedFor(nameof(SkipForwardTooltip))]
    private int _islandSkipSeconds = 15;

    public string IslandSkipLabel => IslandSkipSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
    public string SkipBackTooltip => $"Back {IslandSkipSeconds} seconds";
    public string SkipForwardTooltip => $"Forward {IslandSkipSeconds} seconds";

    /// <summary>Playback speed as a percent (75 … 200); 100 = normal. Session-only on
    /// purpose: a forgotten 1.5× would make every album sound wrong on the next launch.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlaybackRate))]
    [NotifyPropertyChangedFor(nameof(PlaybackRateText))]
    [NotifyPropertyChangedFor(nameof(IsPlaybackRateChanged))]
    [NotifyPropertyChangedFor(nameof(IsSpeedOrPitchChanged))]
    private int _playbackRatePercent = 100;

    public double PlaybackRate => PlaybackRatePercent / 100.0;
    public string PlaybackRateText => (PlaybackRatePercent / 100.0).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + "×";
    public bool IsPlaybackRateChanged => PlaybackRatePercent != 100;

    partial void OnPlaybackRatePercentChanged(int value)
    {
        _audioPlayer.SetPlaybackRate(value / 100.0);
        DebugLogger.Info(DebugLogger.Category.Playback, "PlaybackRate", $"percent={value}");
    }

    /// <summary>Pitch shift in semitones (−12 … +12), independent of speed. Session-only like the speed.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PitchText))]
    [NotifyPropertyChangedFor(nameof(IsPitchChanged))]
    [NotifyPropertyChangedFor(nameof(IsSpeedOrPitchChanged))]
    private int _pitchSemitones;

    public string PitchText => PitchSemitones == 0 ? "±0" : (PitchSemitones > 0 ? "+" : "") + PitchSemitones.ToString(System.Globalization.CultureInfo.InvariantCulture);
    public bool IsPitchChanged => PitchSemitones != 0;
    /// <summary>Shows the Pitch submenu only where the output path can shift pitch (not macOS).</summary>
    public bool IsPitchSupported => _audioPlayer.SupportsPitch;
    /// <summary>Lights the island speed button when either control is off its default.</summary>
    public bool IsSpeedOrPitchChanged => IsPlaybackRateChanged || IsPitchChanged;

    partial void OnPitchSemitonesChanged(int value)
    {
        _audioPlayer.SetPitchSemitones(value);
        DebugLogger.Info(DebugLogger.Category.Playback, "Pitch", $"semitones={value}");
    }

    /// <summary>Island pitch menu; parameter is a semitone offset ("-3" … "3") or "0" to reset.</summary>
    [RelayCommand]
    private void SetPitch(string? semitones)
    {
        if (int.TryParse(semitones, out var st) && st is >= -12 and <= 12)
            PitchSemitones = st;
    }
    /// <summary>Opacity of the playback bar's glass fill (0–1). Driven by Settings (Glass
    /// Opacity); default 0.4 matches the original #66 alpha. Background only — controls/text
    /// stay opaque. With Liquid Glass on the queue drawer and the island's menus tint their
    /// frost with it too (GitHub #104).</summary>
    [ObservableProperty] private double _islandBackgroundOpacity = 0.4;
    /// <summary>Opacity of the white track box (song-info card) inside the bar (0–1).
    /// Driven by Settings; 0 removes the card, leaving art/text straight on the pill.</summary>
    [ObservableProperty] private double _islandTrackBoxOpacity = 0.07;
    /// <summary>User-resized width of the persistent playback bar island. Hydrated from
    /// AppSettings.PlaybackBarWidth at startup and updated by the bar's edge-drag; the
    /// 626 default mirrors both the settings default and the XAML base width.</summary>
    [ObservableProperty] private double _playbackBarIslandWidth = 536;
    /// <summary>How wide the persistent island can be dragged: its host's width less the edge
    /// margins (PlaybackBarView.UpdateIslandMaxWidth); 0 until the bar is laid out. Settings ›
    /// Player sizes its width slider from it.</summary>
    [ObservableProperty] private double _islandAvailableWidth;
    /// <summary>Queue panel width (GitHub #147). Hydrated from AppSettings.QueuePanelWidth and
    /// set live by the panel's left-edge drag; the panel and its glass frost bind to it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(QueueTitleMaxWidth))]
    private double _queuePanelWidth = QueuePanelMetrics.Default;
    /// <summary>MaxWidth of a queue row's title: follows the panel width (165 at the stock 330).</summary>
    public double QueueTitleMaxWidth => QueuePanelMetrics.TitleMaxWidth(QueuePanelWidth);
    /// <summary>What the Queue panel rows show (GitHub #147); Settings swaps in a new instance.</summary>
    [ObservableProperty] private QueueRowLayout _queueRowLayout = QueueRowLayout.Default;
    /// <summary>Whether the lyrics page's flowing-light blobs are shown in artwork
    /// background mode (issue #22). Driven by Settings like the marquee flags.</summary>
    [ObservableProperty] private bool _lyricsFlowingLightEnabled;
    /// <summary>See <see cref="AppSettings.LyricsFlowingStyle"/>; the lyrics page picks the layer from it.</summary>
    [ObservableProperty] private string _lyricsFlowingStyle = FlowingStyles.Drift;
    [ObservableProperty] private double _lyricsKawarpWarp = 1.0;
    [ObservableProperty] private int _lyricsKawarpBlur = 6;
    /// <summary>Drift knobs in percent (GitHub #111); see <see cref="AppSettings.LyricsDriftMovement"/>.
    /// Every surface that draws the Drift layers reads them live.</summary>
    [ObservableProperty] private int _lyricsDriftMovement = AppSettings.LyricsDriftKnobDefault;
    [ObservableProperty] private int _lyricsDriftSaturation = AppSettings.LyricsDriftKnobDefault;
    [ObservableProperty] private int _lyricsDriftBlur = AppSettings.LyricsDriftKnobDefault;
    /// <summary>Live spectrum visualizer behind the lyrics page. Driven by Settings.</summary>
    [ObservableProperty] private bool _lyricsVisualizerEnabled;
    /// <summary>Visualizer look (a VisualizerStyle name). Driven by Settings.</summary>
    [ObservableProperty] private string _lyricsVisualizerStyle = VisualizerStyles.DefaultSetting;
    /// <summary>Visualizer paints with the artwork's colour (else white/accent). Driven by Settings.</summary>
    [ObservableProperty] private bool _lyricsVisualizerArtworkColor = true;
    /// <summary>GitHub #205: the visualizer reads the analyser-weighted spectrum. Driven by Settings.</summary>
    [ObservableProperty] private bool _lyricsVisualizerFullSpectrum;
    /// <summary>The current cover's vibrant colour (ShareCardRenderer's path-cached hue-bucket
    /// vote, computed off the UI thread when the track changes); null without artwork.
    /// The visualizer surfaces tint their bars with it.</summary>
    [ObservableProperty] private Color? _artworkAccentColor;
    /// <summary>Looping video/GIF the lyrics page paints behind the lyrics (empty = none).
    /// Driven by Settings like the flags above; the page's VideoBackdrop binds it.</summary>
    [ObservableProperty] private string _lyricsBackgroundMediaPath = string.Empty;
    private string _lyricsBackgroundDefaultPath = string.Empty;
    private IReadOnlyDictionary<string, string> _lyricsBackgroundOverrides = new Dictionary<string, string>();
    /// <summary>Settings: freeze the background video while playback is paused.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LyricsBackgroundHoldsWhilePaused))]
    private bool _lyricsBackgroundPausesWithPlayback;
    /// <summary>What the lyrics page's VideoBackdrop binds as IsPaused.</summary>
    public bool LyricsBackgroundHoldsWhilePaused => LyricsBackgroundPausesWithPlayback && !IsPlaying;
    /// <summary>Settings: a local video that follows the song is read into memory (VideoBackdrop.Preload).</summary>
    [ObservableProperty] private bool _lyricsBackgroundPreloadsVideo;

    /// <summary>Settings hands over the default clip, the per-song/per-album overrides and the
    /// per-song in step / loop choices; <see cref="LyricsBackgroundMediaPath"/> is re-resolved
    /// for the current track.</summary>
    public void SetLyricsBackgroundSources(string defaultPath, IReadOnlyDictionary<string, string> overrides,
        IReadOnlyDictionary<string, string>? syncModes = null)
    {
        _lyricsBackgroundDefaultPath = defaultPath ?? string.Empty;
        _lyricsBackgroundOverrides = overrides ?? new Dictionary<string, string>();
        _lyricsBackgroundSyncModes = syncModes ?? new Dictionary<string, string>();
        var before = _ownLyricsVideoInStep;
        var probing = _ownLyricsVideoProbe;
        ResolveLyricsBackground();
        if (!string.Equals(before, _ownLyricsVideoInStep, StringComparison.Ordinal) || probing != _ownLyricsVideoProbe)
            ResolveMusicVideo();
    }

    /// <summary>The song's own clip, else its album's, else the default; a recorded clip whose
    /// file is gone is skipped so the page never binds a dead path.</summary>
    public string ResolveLyricsBackgroundFor(Track? track)
    {
        if (track != null)
        {
            if (TryOverride(Helpers.LyricsBackgroundOverrides.KeyForTrack(track), out var own)) return own;
            if (TryOverride(Helpers.LyricsBackgroundOverrides.KeyForAlbumId(track.AlbumId), out var album)) return album;
        }
        return _lyricsBackgroundDefaultPath;

        bool TryOverride(string key, out string path)
        {
            if (_lyricsBackgroundOverrides.TryGetValue(key, out var p) && !string.IsNullOrEmpty(p) && File.Exists(p))
            {
                path = p;
                return true;
            }
            path = string.Empty;
            return false;
        }
    }

    // ── The song's own lyrics background video in step with the song (Discord 11-29, Halil:
    // "local videos are not synced with the music, they just play on an endless loop ... and do
    // not get the top controls"). A video chosen for one song that is about as long as the song
    // (Helpers.LyricsVideoSync) plays as that song's music video: behind the lyrics, following
    // position, pause, seek and speed, with the Audio / Video switch. A short clip keeps looping;
    // the user can switch either way per song. Album and default videos always loop.

    private IReadOnlyDictionary<string, string> _lyricsBackgroundSyncModes = new Dictionary<string, string>();
    /// <summary>The song's own clip while it plays in step, else null.</summary>
    private string? _ownLyricsVideoInStep;
    /// <summary>The length read deciding whether the song's own clip plays in step (null when none runs).</summary>
    private Task? _ownLyricsVideoProbe;
    private int _ownLyricsVideoGeneration;

    /// <summary>The length read for the current song's own clip (tests await it).</summary>
    internal Task OwnLyricsVideoProbe => _ownLyricsVideoProbe ?? Task.CompletedTask;

    /// <summary>The music video on screen is the song's own lyrics background video, in step.</summary>
    public bool IsOwnLyricsVideoPlaying =>
        _ownLyricsVideoInStep != null && string.Equals(CurrentMusicVideoPath, _ownLyricsVideoInStep, StringComparison.Ordinal);

    /// <summary>The song's own clip (not its album's or the default), when its file is there.</summary>
    private string? OwnLyricsVideoFor(Track track) =>
        _lyricsBackgroundOverrides.TryGetValue(Helpers.LyricsBackgroundOverrides.KeyForTrack(track), out var p)
        && !string.IsNullOrEmpty(p) && File.Exists(p) ? p : null;

    /// <summary>Whether <paramref name="track"/>'s own clip plays in step: the user's choice for the
    /// song, else by length (<paramref name="clipLength"/>, null while unknown).</summary>
    internal bool? OwnLyricsVideoPlaysInStep(Track track, TimeSpan? clipLength)
    {
        _lyricsBackgroundSyncModes.TryGetValue(Helpers.LyricsBackgroundOverrides.KeyForTrack(track), out var stored);
        if (Helpers.LyricsVideoSync.ParseMode(stored) is { } chosen) return chosen;
        return clipLength is { } length ? Helpers.LyricsVideoSync.PlaysInStepByLength(length, track.Duration) : null;
    }

    private void ResolveLyricsBackground()
    {
        var track = CurrentTrack;
        var path = ResolveLyricsBackgroundFor(track);
        var generation = ++_ownLyricsVideoGeneration;
        _ownLyricsVideoProbe = null;
        string? inStep = null;
        var own = track != null && !track.IsRemoteStream ? OwnLyricsVideoFor(track) : null;
        if (track != null && own != null && string.Equals(own, path, StringComparison.Ordinal))
        {
            TimeSpan? known = Helpers.LyricsVideoSync.TryGetKnownLength(own, out var length) ? length : null;
            switch (OwnLyricsVideoPlaysInStep(track, known))
            {
                case true:
                    inStep = own;
                    break;
                case null:
                    // First time this copy plays: its length is read off the UI thread, and
                    // nothing starts meanwhile, so the clip opens once in the right layer instead
                    // of looping first and restarting in step (12-01). A read slower than
                    // OwnLyricsVideoHoldLimit lets it loop meanwhile, as before.
                    path = string.Empty;
                    _ownLyricsVideoProbe = ProbeOwnLyricsVideoAsync(track, own, generation);
                    break;
            }
        }
        _ownLyricsVideoInStep = inStep;
        // In step it plays as the music video; the background video layer stays empty.
        LyricsBackgroundMediaPath = inStep != null ? string.Empty : path;
        OnPropertyChanged(nameof(IsOwnLyricsVideoPlaying));
    }

    /// <summary>The longest the page holds the song's own clip back while its length is read.</summary>
    internal static TimeSpan OwnLyricsVideoHoldLimit { get; set; } = TimeSpan.FromMilliseconds(500);

    private async Task ProbeOwnLyricsVideoAsync(Track track, string clip, int generation)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var read = Task.Run(() => Helpers.LyricsVideoSync.ReadLength(clip));
        if (await Task.WhenAny(read, Task.Delay(OwnLyricsVideoHoldLimit)) != read
            && generation == _ownLyricsVideoGeneration && ReferenceEquals(CurrentTrack, track))
        {
            // A slow or sleeping disk: loop meanwhile rather than show nothing.
            LyricsBackgroundMediaPath = clip;
        }
        var length = await read;
        var readMs = clock.ElapsedMilliseconds;
        if (generation != _ownLyricsVideoGeneration || !ReferenceEquals(CurrentTrack, track)) return;
        _ownLyricsVideoProbe = null;
        var inStep = OwnLyricsVideoPlaysInStep(track, length) == true;
        DebugLogger.Info(DebugLogger.Category.Playback, "LyricsVideo.Mode",
            $"{Path.GetFileName(clip)} length={length:m\\:ss} song={track.Duration:m\\:ss} read={readMs}ms →{(inStep ? "in step" : "loop")}");
        _ownLyricsVideoInStep = inStep ? clip : null;
        LyricsBackgroundMediaPath = inStep ? string.Empty : clip;
        ResolveMusicVideo();
        OnPropertyChanged(nameof(IsOwnLyricsVideoPlaying));
    }
    /// <summary>Opt-in fullscreen lyrics focus — dims all but the active line and its
    /// closest neighbors while the lyrics page is fullscreen. Driven by Settings.</summary>
    [ObservableProperty] private bool _lyricsFullScreenFocusEnabled;
    /// <summary>GitHub #211: the full-screen lyrics page hides the player island. Driven by Settings.</summary>
    [ObservableProperty] private bool _lyricsFullScreenHideIsland;
    /// <summary>Percent floor (0–60) under the dimmed lyric lines; above 0 every line
    /// stays faintly visible and clickable. Driven by Settings.</summary>
    [ObservableProperty] private int _lyricsMinLineOpacity;
    /// <summary>Whether TTML words split across several timed spans render unbroken
    /// (issue #32). Driven by Settings; the lyrics VM re-parses when it flips.</summary>
    [ObservableProperty] private bool _lyricsJoinSplitWords;
    /// <summary>Whether sung words float up and held notes swell and glow (Apple Music word
    /// motion). Driven by Settings; display-only, applied to the running lyrics at once.</summary>
    [ObservableProperty] private bool _lyricsGlowAndLift = true;
    /// <summary>Whether the lyrics page centres the player when the song has no lyrics.
    /// Driven by Settings; display-only.</summary>
    [ObservableProperty] private bool _lyricsCenterWhenNoLyrics = true;
    /// <summary>Discord (f7uh): the lyrics page hides its lyrics column and centres the player,
    /// lyrics or not. Driven by Settings (island ⋯ ▸ Lyrics Display ▸ Hide Lyrics); display-only.</summary>
    [ObservableProperty] private bool _lyricsPageHideLyrics;
    /// <summary>GitHub #184: the lyrics page's background reaches under the sidebar rail.
    /// Driven by Settings; display-only (LyricsView extends its backdrop layers).</summary>
    [ObservableProperty] private bool _lyricsBackgroundBehindSidebar;
    /// <summary>Album Page Colour + Tint Whole Window are on, so the window around the
    /// sidebar takes the lyrics page's look (#142): LyricsView then reaches its backdrop
    /// under the sidebar as #184 does, instead of a flat average of it (Discord 11-16).
    /// Driven by Settings; display-only.</summary>
    [ObservableProperty] private bool _lyricsPageTintsWindow;
    /// <summary>Whether the lyrics show TTML translations / romanization / background vocals
    /// under each line (issue #78). Driven by Settings; display-only, no re-parse.</summary>
    [ObservableProperty] private bool _lyricsShowTranslations = true;
    [ObservableProperty] private bool _lyricsShowRomanization = true;
    [ObservableProperty] private bool _lyricsShowBackgroundVocals = true;
    /// <summary>Where the lyrics page saves lyrics ("Sidecar" / "Embedded" / "Both", GitHub #135). Driven by Settings.</summary>
    [ObservableProperty] private string _lyricsSaveTarget = nameof(Models.LyricsSaveTarget.Sidecar);
    /// <summary>Search online when a lyrics view opens on a song with none (GitHub #135). Driven by Settings.</summary>
    [ObservableProperty] private bool _lyricsAutoDownload;
    /// <summary>What an automatic online pick keeps ("WordSynced" / "LineSynced" / "Plain", GitHub #135). Driven by Settings.</summary>
    [ObservableProperty] private string _lyricsPreferredType = nameof(Models.LyricsPreferredType.WordSynced);
    /// <summary>Look for synced lyrics when a lyrics view opens on plain ones (GitHub #194). Driven by Settings.</summary>
    [ObservableProperty] private bool _lyricsUpgradePlain;
    /// <summary>GitHub #326: with <see cref="LyricsUpgradePlain"/>, line-synced lyrics are looked up for word-synced ones too. Driven by Settings.</summary>
    [ObservableProperty] private bool _lyricsUpgradeLineSynced;

    // ── Lyrics page integration (flags + pass-through commands set up by MainWindowViewModel) ──

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanMarkNoLyrics))]
    [NotifyPropertyChangedFor(nameof(IslandLyricsButtonVisible))]
    [NotifyPropertyChangedFor(nameof(CanEditLyrics))]
    private bool _isLyricsPageActive;
    [ObservableProperty] private bool _isLyricsSyncedActive;
    [ObservableProperty] private bool _isLyricsPlainActive;
    [ObservableProperty] private bool _isLyricsSyncedAvailable;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EditLyricsHeader))]
    private bool _canShareLyrics;
    /// <summary>The lyrics page shows synced online lyrics of a local file (GitHub #115): Save Lyrics to File ▸ LRC.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSaveLyricsMenu), nameof(ShowSaveLyricsLrc))]
    private bool _canSaveLyricsToFile;
    /// <summary>The lyrics page shows time-synced lyrics a .ttml can be made of: Save Lyrics to File ▸ TTML.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSaveLyricsMenu), nameof(EnableSaveLyricsTtml))]
    private bool _canSaveLyricsAsTtml;
    /// <summary>Shows the Save Lyrics to File submenu: one of its formats can be saved.</summary>
    public bool HasSaveLyricsMenu => ShowSaveLyricsLrc || EnableSaveLyricsTtml;

    /// <summary>Where "Saved" plays after Save Lyrics to File: on the menu row that was clicked or,
    /// when the menu is gone by then (it asked before replacing a file), on the "…" button.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLrcSaveTicked), nameof(IsTtmlSaveTicked), nameof(IsSaveTickOnButton),
        nameof(ShowSaveLyricsLrc), nameof(EnableSaveLyricsTtml), nameof(HasSaveLyricsMenu))]
    private LyricsSaveTick _lyricsSaveTick;
    public bool IsLrcSaveTicked => LyricsSaveTick == LyricsSaveTick.Lrc;
    public bool IsTtmlSaveTicked => LyricsSaveTick == LyricsSaveTick.Ttml;
    public bool IsSaveTickOnButton => LyricsSaveTick == LyricsSaveTick.Button;
    /// <summary>The saved lyrics can't be saved again: both rows stay as they were while one says
    /// "Saved", or it would vanish under its own tick and the menu would jump.</summary>
    public bool ShowSaveLyricsLrc => IsLrcSaveTicked || IsTtmlSaveTicked ? _lrcOfferedAtSave : CanSaveLyricsToFile;
    public bool EnableSaveLyricsTtml => IsLrcSaveTicked || IsTtmlSaveTicked ? _ttmlOfferedAtSave : CanSaveLyricsAsTtml;
    private bool _lrcOfferedAtSave, _ttmlOfferedAtSave;

    /// <summary>Set by the player bar: its "…" menu is on screen.</summary>
    internal bool IsOptionsMenuOpen { get; set; }
    /// <summary>The save is over (or asks something): the "…" menu it kept open can close.</summary>
    internal event Action? CloseOptionsMenuRequested;
    /// <summary>How long "Saved" stays, its 0.4 s drawing included.</summary>
    internal TimeSpan LyricsSaveTickHold { get; set; } = TimeSpan.FromMilliseconds(1200);
    private int _lyricsSaveTickRun;

    internal async void OnLyricsSaveStep(LyricsSaveStep step, bool asTtml)
    {
        if (step != LyricsSaveStep.Saved)
        {
            // Ended also follows Saved; the tick closes the menu itself then.
            if (LyricsSaveTick == LyricsSaveTick.None) CloseOptionsMenuRequested?.Invoke();
            return;
        }
        var run = ++_lyricsSaveTickRun;
        (_lrcOfferedAtSave, _ttmlOfferedAtSave) = (ShowSaveLyricsLrc, EnableSaveLyricsTtml);
        LyricsSaveTick = !IsOptionsMenuOpen ? LyricsSaveTick.Button : asTtml ? LyricsSaveTick.Ttml : LyricsSaveTick.Lrc;
        await Task.Delay(LyricsSaveTickHold);
        if (run != _lyricsSaveTickRun) return;
        // On a row the tick stays until the menu has faded out (OnOptionsMenuClosed).
        if (IsOptionsMenuOpen && LyricsSaveTick != LyricsSaveTick.Button) CloseOptionsMenuRequested?.Invoke();
        else LyricsSaveTick = LyricsSaveTick.None;
    }

    internal void OnOptionsMenuClosed()
    {
        IsOptionsMenuOpen = false;
        if (LyricsSaveTick is LyricsSaveTick.Lrc or LyricsSaveTick.Ttml) LyricsSaveTick = LyricsSaveTick.None;
    }
    /// <summary>The lyrics page's song is marked as having no lyrics (GitHub #162): the menu offers to unmark it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanMarkNoLyrics))]
    private bool _isLyricsMarkedNoLyrics;
    /// <summary>Lyrics ▸ Mark as No Lyrics: on the lyrics page, for a song not marked yet.</summary>
    public bool CanMarkNoLyrics => IsLyricsPageActive && !IsLyricsMarkedNoLyrics;
    /// <summary>GitHub #212: Lyrics ▸ Add Lyrics / Edit Lyrics, on the lyrics page, for a song file.</summary>
    public bool CanEditLyrics => IsLyricsPageActive && CurrentTrack is { IsRemoteStream: false } track
                                 && !string.IsNullOrWhiteSpace(track.FilePath);
    /// <summary>"Add Lyrics" while the page shows none (nothing to share), else "Edit Lyrics".</summary>
    public string EditLyricsHeader => Localization.Loc.T(CanShareLyrics ? "Lyrics.EditLyrics" : "Lyrics.AddLyrics");

    /// <summary>
    /// Path to the current track's artwork file (or null if none).
    /// Used by surfaces that bind via <see cref="Controls.CachedImage"/> so the
    /// previous cover stays visible during async cache-miss decode — no flash on
    /// track switch. The Bitmap-based <see cref="AlbumArt"/> property is kept
    /// for legacy bindings (Lyrics) that haven't been migrated yet.
    /// </summary>
    [ObservableProperty] private string? _currentArtPath;

    /// <summary>True if there's any content loaded (current track or upcoming tracks in queue).</summary>
    public bool HasContent => CurrentTrack != null || UpNext.Count > 0;

    private Action? _selectLyricsSynced;
    private Action? _selectLyricsPlain;
    private Action? _openLyricsBackgroundColor;
    private Action? _removeLyrics;
    private Action? _shareLyrics;
    private Action? _saveLyrics;
    private Action? _saveLyricsTtml;
    private Action<bool>? _setNoLyrics;

    /// <summary>Also the play/pause button's accessible name (AccessibleNames), so localized.</summary>
    public string PlayPauseTooltip => Localization.Loc.T(State == PlaybackState.Playing ? "PlaybackBar.Pause" : "PlaybackBar.Play");

    /// <summary>True when playback is actively playing (not paused or stopped).</summary>
    public bool IsPlaying => State == PlaybackState.Playing;

    // ── Queue ──

    /// <summary>Upcoming tracks to play.</summary>
    public BulkObservableCollection<Track> UpNext { get; } = new();

    /// <summary>Previously played tracks (most recent first).</summary>
    public BulkObservableCollection<Track> History { get; } = new();

    /// <summary><see cref="History"/> oldest-first, the order the queue lists played songs in
    /// above Now Playing (GitHub #124). Index i is History[Count - 1 - i].</summary>
    public BulkObservableCollection<Track> PlayedTracks { get; } = new();

    /// <summary>Whether the queue lists played songs: the setting is on and something played.</summary>
    public bool ShowPlayedInQueue => KeepPlayedInQueue && History.Count > 0;

    /// <summary>Plays the played song at <paramref name="playedIndex"/> in
    /// <see cref="PlayedTracks"/> order, putting what played after it back in front of Up Next.</summary>
    public void PlayPlayedAt(int playedIndex)
    {
        if (playedIndex < 0 || playedIndex >= History.Count) return;
        PlayFromHistoryAt(History.Count - 1 - playedIndex);
    }

    private bool _deferPlayedSync;

    private void SyncPlayedTracks()
    {
        if (_deferPlayedSync) return;
        // At most 50 entries (TrimHistory): a full rebuild is cheaper than mirroring each edit.
        PlayedTracks.ReplaceAll(History.Reverse().ToList());
        OnPropertyChanged(nameof(ShowPlayedInQueue));
    }

    /// <summary>Fires when a new track starts playing.</summary>
    public event EventHandler<Track>? TrackStarted;

    /// <summary>Fires when Previous restarted the playing (or paused) song from its start: a new
    /// listen of the same song, as a Repeat One restart is (that one raises <see cref="TrackStarted"/>).
    /// <see cref="Seeked"/> fires too.</summary>
    public event EventHandler<Track>? TrackRestarted;

    /// <summary>Fires when a play is counted (play count, Last Played, play log): at the
    /// start, or once enough of the song was heard (GitHub #101).</summary>
    public event EventHandler<Track>? PlayCounted;

    /// <summary>Fires when the user seeks to a new position.</summary>
    public event EventHandler<TimeSpan>? Seeked;

    private bool _isSeeking; // prevents feedback loop during drag

    /// <summary>True while the user is dragging the timeline. Position is then a target
    /// being steered, not a clock that is running — the seek is only committed on release
    /// — so anything extrapolating Position forward must stand down.</summary>
    public bool IsSeeking => _isSeeking;

    private DateTime _lastSeekTime = DateTime.MinValue; // prevents stale position updates after seek
    private TimeSpan _pendingSeekTarget = TimeSpan.Zero; // latest seek target while dragging
    private bool _hasPendingSeekTarget; // whether a drag seek target is waiting to be committed
    private TimeSpan _lastCommittedSeekTarget; // the position we last seeked to (for anchoring)
    private const int SeekSettleWindowMs = 300; // must be less than VLC's file-caching (1000ms, see VlcAudioPlayer)
    private const int SeekDebounceMs = 60; // coalesces rapid clicks so VLC receives fewer seeks
    private const int TrackStartStalePositionGuardMs = 9000;
    private const int NaturalEndFallbackDelayMs = 1400;
    private const double NaturalEndToleranceSeconds = 0.75;
    private System.Threading.Timer? _seekDebounceTimer; // debounce timer for rapid seek clicks
    private System.Threading.Timer? _naturalEndFallbackTimer; // backup for missed VLC TrackEnded
    private volatile bool _positionUpdateQueued; // coalesces rapid VLC position dispatches
    private TimeSpan _latestVlcPosition; // latest position from VLC timer (written from timer thread)
    // The order Shuffle off returns to, stored when shuffle is enabled: the queue unshuffled,
    // the track playing at the time included so Shuffle off can continue after it (#110).
    private List<Track> _originalQueue = new();

    // The full set of tracks in the current playback cycle, in order, uncapped.
    //
    // Repeat All used to rebuild the queue from History, but TrimHistory caps History at
    // 50 entries — so cycling a 120-track playlist restarted at track 71 and permanently
    // dropped tracks 1-70, with no UI indication. History is a *display* list with a
    // display-sized cap; the repeat cycle needs the real queue. Queue adds/removes are
    // mirrored into it (AddNext … ClearQueue) so a wrap replays the queue as edited.
    private List<Track> _repeatCycleTracks = new();
    private Action<string>? _navigateAction; // injected navigation action
    private Action<Track>? _viewAlbumAction; // injected from MainWindowViewModel
    private Action<Track>? _searchLyricsAction; // injected for search lyrics navigation
    private SidebarViewModel? _sidebar; // injected for playlist access
    private bool _suppressHasContentNotify; // prevents layout thrashing during batch queue updates
    private bool _isAdvancingQueue; // re-entrancy guard for AdvanceQueue
    private bool _autoMixAdvanceQueued; // prevents repeated early-advance triggers
    private long _pendingAutoMixNextStartMs = -1;
    private DateTime _autoMixCommitGuardUntilUtc = DateTime.MinValue;
    // The player's session before the last song's Play: until it moves on, that Play has not run.
    private long _sessionBeforeLastPlay = -1;
    private DateTime _autoMixTransitionArmedUntilUtc = DateTime.MinValue;
    private string _lastAutoMixLogKey = string.Empty;
    private Guid _autoMixPreparedTrackId = Guid.Empty;
    // The next track, while Song Transitions is on and the planner leaves this pair alone
    // (the next song of the same album, a short track, classical or live recordings): the
    // pair the gapless advance then takes. Set by TryAdvanceForAutoMix for the tick it ran in.
    private Guid _autoMixLeftAloneNextId = Guid.Empty;
    private long _queueVersion;
    private AutoMixPreparedTransitionSnapshot? _autoMixPreparedSnapshot;
    private SettingsViewModel? _settings;
    private IPlayHistoryService? _playHistory; // injected for play/skip event logging

    // ── Track Radio ──
    private readonly IRadioService _radioService = new RadioService();
    [ObservableProperty] private bool _isRadioActive;
    private Track? _radioSeed;
    private bool _radioRefillInFlight;
    private const int RadioRefillThreshold = 5;
    private const int RadioBatchSize = 25;

    // ── Autoplay (tag-based queue continuation) ──
    private readonly IAutoplayService _autoplayService = new AutoplayService();
    // Everything autoplay picked this session, so it doesn't repeat itself until the
    // candidate pool is exhausted (then it's cleared and reuse is allowed).
    private readonly HashSet<Guid> _autoplayPickedIds = new();
    // Small visible batch (Apple Music-style): the first pick plays, the rest land in
    // Up Next so the queue popup shows where playback is heading.
    private const int AutoplayBatchSize = 5;

    public PlayerViewModel(IAudioPlayer audioPlayer, ILibraryService library, IPersistenceService persistence, IAnimatedCoverService animatedCovers,
        IMetadataService? metadata = null)
    {
        _audioPlayer = audioPlayer;
        _library = library;
        _persistence = persistence;
        _animatedCovers = animatedCovers;
        _metadata = metadata;

        // Subscribe to audio player events
        _audioPlayer.PositionChanged += OnPositionChanged;
        _audioPlayer.TrackEnded += OnTrackEnded;
        _audioPlayer.PlaybackError += OnPlaybackError;
        _audioPlayer.DurationResolved += OnDurationResolved;
        // Output path can change after playback starts (exclusive engaged /
        // fell back) — keep the signal-path badge in sync.
        _audioPlayer.OutputModeChanged += (_, _) =>
            Dispatcher.UIThread.Post(RefreshSignalPath);

        // Subscribe to library events
        _library.LibraryUpdated += OnLibraryUpdated;

        // Favorites are toggled on the library's Track instances (albums grid,
        // album detail, favorites page) while the queue may still hold pre-reload
        // instances of the same tracks — mirror the state by id so hearts stay
        // consistent everywhere.
        _library.FavoritesChanged += (_, _) => SyncQueueFavoritesFromLibrary();

        // Subscribe to queue changes to update HasContent (skipped during batch updates)
        UpNext.CollectionChanged += (_, _) => { if (!_suppressHasContentNotify) OnPropertyChanged(nameof(HasContent)); };
        History.CollectionChanged += (_, _) => { if (!_suppressHasContentNotify) OnPropertyChanged(nameof(HasContent)); };
        History.CollectionChanged += (_, _) => SyncPlayedTracks();
        InitQueueRows(); // GitHub #134: the Queue panel's rows
        // HasContent is raised after every queue/history change, batch ones included.
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(HasContent) or nameof(RepeatMode) or nameof(CurrentTrack))
                NextCommand.NotifyCanExecuteChanged();
            if (e.PropertyName is nameof(HasContent) or nameof(IsShuffleEnabled))
                ReshuffleCommand.NotifyCanExecuteChanged();
        };

        // Sync volume to audio player
        _audioPlayer.Volume = _volume;
    }

    // ── Commands ──────────────────────────────────────────────

    [RelayCommand]
    private void PlayPause()
    {
        DebugLogger.Info(DebugLogger.Category.Playback, "PlayPause", $"state={State}, track={CurrentTrack?.Title}");
        switch (State)
        {
            case PlaybackState.Playing:
                CancelAutoMixTransition("user paused");
                _audioPlayer.Pause();
                State = PlaybackState.Paused;
                // Pause is a natural resting point — capture the position so a
                // non-graceful exit restores "where you left off".
                SaveQueueStateInBackground();
                break;

            case PlaybackState.Paused:
                _audioPlayer.Resume();
                State = PlaybackState.Playing;
                break;

            case PlaybackState.Stopped:
                if (CurrentTrack != null)
                {
                    // Track loaded but stopped — replay it
                    PlayTrack(CurrentTrack);
                }
                else if (UpNext.Count > 0)
                {
                    // Nothing loaded but the queue was filled (GitHub #92: songs added to
                    // the queue opened on an empty player) — play it, don't replace it
                    // with a library shuffle.
                    AdvanceQueue(QueueAdvanceReason.UserSkip);
                }
                else if (_library.Tracks.Count > 0)
                {
                    // No track loaded — shuffle entire library, in the bar's Shuffle mode
                    // so every shuffle indicator reports On and Shuffle off can undo it.
                    WithSource(Models.PlaySource.Section(PlaySourceKind.Songs))
                        .PlayShuffled(_library.Tracks.ToList(), avoidRecentlyPlayed: true);
                }
                break;
        }
    }

    /// <summary>The app began to exit (<see cref="PauseForShutdown"/> ran): the recap story's music
    /// stops then, and nothing resumes the player afterwards.</summary>
    public bool IsExiting { get; private set; }

    /// <summary>Raised once, when <see cref="PauseForShutdown"/> first runs.</summary>
    public event EventHandler? ExitStarted;

    /// <summary>
    /// Pause-only, for app shutdown. The shutdown saves run for up to a few seconds
    /// after the window is gone, and the audio engine kept rendering through them —
    /// the track audibly played on after the app "closed". Not PlayPause(): that
    /// toggles, so an already-paused player would resume mid-shutdown. Pause (never
    /// Stop) so CurrentTrack and Position survive into the queue snapshot.
    /// </summary>
    public void PauseForShutdown()
    {
        if (!IsExiting)
        {
            IsExiting = true;
            ExitStarted?.Invoke(this, EventArgs.Empty);
        }
        if (State != PlaybackState.Playing) return;
        CancelAutoMixTransition("shutdown");
        _audioPlayer.Pause();
        State = PlaybackState.Paused;
    }

    /// <summary>
    /// Whether Next has anywhere to go. Also the command's CanExecute, so the bar and mini
    /// player Next buttons dim at the end of the queue: they stayed lit and silently did
    /// nothing (Discord, Andre 10-03: 33 presses of "Next | queueLen=0"). Execute() does not
    /// consult it, so hotkeys, media keys and the APIs still land in <see cref="Next"/>.
    /// </summary>
    private bool CanGoNext() =>
        // The repeat-all wrap lives inside AdvanceQueueCore, so returning on an empty
        // UpNext made it unreachable from a user skip: with Repeat All on and the last
        // track playing, Next / Ctrl+Right / the tray item / SMTC-MPRIS next were all
        // silent no-ops, and only a natural track end wrapped.
        UpNext.Count > 0 ||
        (RepeatMode == RepeatMode.All && (_repeatCycleTracks.Count > 0 || PlayedInThisQueue > 0)) ||
        // GitHub #175: a song Clear Queue took out of the queue restarts with Repeat on.
        (RepeatMode != RepeatMode.Off && _currentClearedFromQueue && CurrentTrack != null);

    [RelayCommand(CanExecute = nameof(CanGoNext))]
    private void Next()
    {
        DebugLogger.Info(DebugLogger.Category.Playback, "Next",
            $"queueLen={UpNext.Count}, shuffle={IsShuffleEnabled}, repeat={RepeatMode}");
        CancelAutoMixTransition("user skipped");

        if (!CanGoNext()) return;

        // A user skip before the halfway point counts as a skip in the play log. A play
        // not counted yet has no log event, and RecordSkip would mark an earlier play of
        // the same song instead (GitHub #101).
        if (CurrentTrack != null && PositionFraction < 0.5 && !_playCountPending)
            _playHistory?.RecordSkip(CurrentTrack);

        AdvanceQueue(QueueAdvanceReason.UserSkip);
    }

    [RelayCommand]
    private void Previous()
    {
        DebugLogger.Info(DebugLogger.Category.Playback, "Previous", $"pos={Position.TotalSeconds:F1}s, historyLen={History.Count}");
        // GitHub #175: after Clear Queue the playing song is all there is, so Previous
        // restarts it rather than reaching back past the clear. With Previous Restarts the
        // Song off, past 3 s it goes back too, and restarts only with no song to go back to.
        var hasSongBefore = PlayedInThisQueue > 0 || _precedingInQueue.Count > 0 || History.Count > 0;
        if ((Position.TotalSeconds > 3 && (PreviousRestartsSong || !hasSongBefore))
            || (_currentClearedFromQueue && CurrentTrack != null))
        {
            // Restart current track
            CancelAutoMixTransition("user skipped");
            if (!DeferSeekWhileStopped(TimeSpan.Zero))
                _audioPlayer.Seek(TimeSpan.Zero);
            _lastSeekTime = DateTime.UtcNow;
            _lastCommittedSeekTarget = TimeSpan.Zero;
            Position = TimeSpan.Zero;
            PositionFraction = 0;
            PositionText = "0:00";
            RemainingTimeText = FormatTime(Duration);
            Seeked?.Invoke(this, TimeSpan.Zero);
            // A new listen of the same song, as a Repeat One restart is: the one that ended here
            // was counted or not by now, this one counts on its own (two full listens were one
            // play and one scrobble). Not while stopped: nothing is playing to listen to.
            if (CurrentTrack is { } restarted && State != PlaybackState.Stopped)
            {
                _listenedTime = TimeSpan.Zero;
                _countedListenTrackId = null;
                _playCountPending = (_settings?.PlayCountThresholdPercent ?? 0) > 0 && restarted.Duration > TimeSpan.Zero;
                if (!_playCountPending)
                {
                    CountPlay(restarted);
                    ScheduleLibrarySave();
                }
                CurrentListenScrobbled = false;
                TrackRestarted?.Invoke(this, restarted);
            }
        }
        else if (PlayedInThisQueue > 0)
        {
            // Undo the Next / natural advances made inside this queue before touching the
            // pre-start tracks: started at 3, Next to 4, Previous must return to 3 — it went
            // to 2 because the pre-start branch below was consulted first (Discord, aaron
            // 2026-09-23). Entries deeper than _queueHistoryDepth predate this queue.
            CancelAutoMixTransition("user skipped");
            GoBackInQueue(QueueAdvanceReason.Previous);
        }
        else if (_precedingInQueue.Count > 0)
        {
            // Step back into the part of the queue that was started past (GitHub #74).
            CancelAutoMixTransition("user skipped");
            MarkQueueChanged();
            if (CurrentTrack != null) UpNext.Insert(0, CurrentTrack);
            var prev = _precedingInQueue[^1];
            _precedingInQueue.RemoveAt(_precedingInQueue.Count - 1);
            PlayTrack(prev, backward: true);
        }
        else if (History.Count > 0)
        {
            CancelAutoMixTransition("user skipped");
            GoBackInQueue(QueueAdvanceReason.Previous);
        }
    }

    /// <summary>Queue entries before the one the user started from, newest-first is the
    /// END of the list; consumed by <see cref="Previous"/> before <see cref="History"/>.</summary>
    private readonly List<Track> _precedingInQueue = new();

    /// <summary>How many leading <see cref="History"/> entries were pushed by advances inside
    /// the current queue (Next / natural end). <see cref="Previous"/> walks these back before
    /// it steps into <see cref="_precedingInQueue"/>; anything deeper played before the queue
    /// was started and is only reached once its first track is passed (GitHub #74).</summary>
    private int _queueHistoryDepth;

    /// <summary>The History entries this queue played (newest-first); deeper ones are older.</summary>
    private int PlayedInThisQueue => Math.Min(_queueHistoryDepth, History.Count);

    /// <summary>How many leading <see cref="History"/> entries this queue played (Cover Flow's
    /// Repeat All ring wraps from the last up-next track to the oldest of these).</summary>
    public int PlayedInThisQueueCount => PlayedInThisQueue;

    /// <summary>The song a queue started with and which copy of it in the list it was (a playlist
    /// can list a song twice): what <see cref="CurrentCopyInSource"/> says for a shuffled start.</summary>
    private Track? _startedTrack;
    private int _startedCopy;

    /// <summary>The copy a public start asked for, for the shuffled start it may become
    /// (<see cref="PlayShuffled"/> takes the song, not its place). Used only for that song.</summary>
    private (Track Track, int Copy)? _pendingStartCopy;

    /// <summary>
    /// Which copy of the playing song, in the list the queue was started from, is the one playing
    /// (0: its first; a playlist can list a song twice), or -1 when that cannot be told: Shuffle
    /// on past the first song, a queue edited so its place no longer lines up with the list. An
    /// in-order queue plays the list in its order, so the playing place is the songs started past
    /// plus the ones this queue played (each Repeat All pass starts the list again), or, counted
    /// from the end, the list less the songs still up next (History keeps only the last 50); a
    /// place is taken only when the list has the playing song there. The playlist page marks only
    /// that row as playing.
    /// </summary>
    public int CurrentCopyInSource
    {
        get
        {
            if (CurrentTrack is not { } current) return -1;
            var list = _repeatCycleTracks;
            if (!IsShuffleEnabled && list.Count > 0)
            {
                var place = (_precedingInQueue.Count + PlayedInThisQueue) % list.Count;
                if (ReferenceEquals(list[place], current)) return CopyAt(list, place);
                place = list.Count - 1 - UpNext.Count;
                if (place >= 0 && ReferenceEquals(list[place], current)) return CopyAt(list, place);
            }
            return PlayedInThisQueue == 0 && ReferenceEquals(_startedTrack, current) ? _startedCopy : -1;
        }
    }

    /// <summary>How many copies of the song at <paramref name="index"/> come before it in <paramref name="list"/>.</summary>
    private static int CopyAt(IList<Track> list, int index)
    {
        var copy = 0;
        for (var i = 0; i < index; i++)
            if (ReferenceEquals(list[i], list[index])) copy++;
        return copy;
    }

    /// <summary>Island speed menu; parameter is a percent ("75" … "200").</summary>
    [RelayCommand]
    private void SetPlaybackRate(string? percent)
    {
        if (int.TryParse(percent, out var p) && p is >= 50 and <= 200)
            PlaybackRatePercent = p;
    }

    [RelayCommand]
    private void SkipBack() => SeekBy(TimeSpan.FromSeconds(-IslandSkipSeconds));

    [RelayCommand]
    private void SkipForward() => SeekBy(TimeSpan.FromSeconds(IslandSkipSeconds));

    /// <summary>Relative seek, clamped to the track; rides the absolute seek so the
    /// AutoMix cancel, seek bookkeeping and Seeked event all stay in one place.</summary>
    internal void SeekBy(TimeSpan delta)
    {
        if (CurrentTrack == null || Duration <= TimeSpan.Zero) return;
        var target = Position + delta;
        if (target < TimeSpan.Zero) target = TimeSpan.Zero;
        if (target > Duration) target = Duration;
        SeekToPosition(target.Ticks / (double)Duration.Ticks);
    }

    /// <summary>Absolute seek, clamped to the track; rides the fraction seek so its bookkeeping stays in one place.</summary>
    internal void SeekTo(TimeSpan target)
    {
        if (CurrentTrack == null || Duration <= TimeSpan.Zero) return;
        if (target < TimeSpan.Zero) target = TimeSpan.Zero;
        if (target > Duration) target = Duration;
        SeekToPosition(target.Ticks / (double)Duration.Ticks);
    }

    [RelayCommand]
    private void SeekToPosition(double fraction)
    {
        if (CurrentTrack == null || Duration == TimeSpan.Zero) return;

        fraction = Math.Clamp(fraction, 0.0, 1.0);
        var target = TimeSpan.FromTicks((long)(Duration.Ticks * fraction));
        var remaining = Duration - target;
        if (remaining < TimeSpan.Zero) remaining = TimeSpan.Zero;

        Position = target;
        PositionText = FormatTime(target);
        PositionFraction = fraction;
        RemainingTimeText = FormatTime(remaining);
        CancelAutoMixTransition("user seeked");
        DebugLogger.Info(DebugLogger.Category.Playback, "SeekToPosition",
            $"targetMs={target.TotalMilliseconds:F0}, state={State}, track={CurrentTrack.Id}");
        if (!DeferSeekWhileStopped(target))
            _audioPlayer.Seek(target);
        _lastSeekTime = DateTime.UtcNow;
        _lastCommittedSeekTarget = target;
        _silenceSeekGeneration = _silencePlayGeneration; // Skip Silence: no late jump after a seek
        Seeked?.Invoke(this, target);
    }

    /// <summary>
    /// A seek on a Stopped track (restored session, or halted by stop-after-current) has
    /// no playing media to move: the player dropped it (nothing loaded yet, so Play then
    /// jumped back to the stale restored position) or restarted the ended media behind a
    /// Stopped UI. Keep it as the one-shot resume target PlayTrack applies on Play instead.
    /// </summary>
    private bool DeferSeekWhileStopped(TimeSpan target)
    {
        if (State != PlaybackState.Stopped || CurrentTrack == null) return false;
        _resumePositionMs = target > TimeSpan.Zero ? (long)target.TotalMilliseconds : -1;
        _resumeTrackId = CurrentTrack.Id;
        _resumeIsForPlay = true;
        DebugLogger.Info(DebugLogger.Category.Playback, "Seek.Deferred",
            $"reason=stopped, targetMs={target.TotalMilliseconds:F0}, track={CurrentTrack.Id}");
        return true;
    }

    [RelayCommand]
    private void ToggleMute()
    {
        IsMuted = !IsMuted;
        DebugLogger.Info(DebugLogger.Category.Playback, "Mute", $"muted={IsMuted}, source=toggle");
    }

    // ── Sleep timer ──────────────────────────────────────────

    private DispatcherTimer? _sleepTimer;
    private DateTime _sleepTimerEndsAtUtc;

    /// <summary>True while a timed sleep timer is counting down.</summary>
    [ObservableProperty] private bool _isSleepTimerActive;

    /// <summary>Remaining time label, e.g. "29:54". Empty when inactive.</summary>
    [ObservableProperty] private string _sleepTimerRemainingText = string.Empty;

    /// <summary>Active timed-sleep duration in minutes (15/30/45/60); 0 when no timed
    /// sleep timer is running. Drives the checkmark on the selected menu option.</summary>
    [ObservableProperty] private int _sleepTimerMinutes;

    /// <summary>When true, playback stops after the current track finishes (also the
    /// sleep timer's "end of track" mode). One-shot: clears itself once it fires.</summary>
    [ObservableProperty] private bool _stopAfterCurrentTrack;

    /// <summary>Starts a timed sleep timer; parameter is minutes ("15"/"30"/"45"/"60").</summary>
    [RelayCommand]
    private void StartSleepTimer(string? minutes)
    {
        if (!int.TryParse(minutes, out var mins) || mins <= 0) return;

        _sleepTimerEndsAtUtc = SleepClock().AddMinutes(mins);
        _sleepTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _sleepTimer.Tick -= OnSleepTimerTick;
        _sleepTimer.Tick += OnSleepTimerTick;
        _sleepTimer.Start();
        IsSleepTimerActive = true;
        SleepTimerMinutes = mins;
        UpdateSleepTimerRemaining();
        // A restart (15 then 60 min) mid-fade lifts the level straight back.
        EnsurePlaybackFadeTimer();
        UpdatePlaybackFade(ChannelMixProvider.RampMs);
        DebugLogger.Info(DebugLogger.Category.Playback, "SleepTimer.Start", $"minutes={mins}");
    }

    [RelayCommand]
    private void CancelSleepTimer()
    {
        _sleepTimer?.Stop();
        IsSleepTimerActive = false;
        SleepTimerMinutes = 0;
        SleepTimerRemainingText = string.Empty;
        // Cancelled mid-fade: the level comes straight back (one click-free ramp). When the
        // timer fired, the hold below keeps it silent until the pause has landed.
        EnsurePlaybackFadeTimer();
        UpdatePlaybackFade(ChannelMixProvider.RampMs);
        DebugLogger.Info(DebugLogger.Category.Playback, "SleepTimer.Cancel", null);
    }

    /// <summary>Toggles "stop after current track" (the sleep timer's end-of-track mode).</summary>
    [RelayCommand]
    private void ToggleStopAfterCurrent()
    {
        StopAfterCurrentTrack = !StopAfterCurrentTrack;
        DebugLogger.Info(DebugLogger.Category.Playback, "SleepTimer.StopAfterCurrent", $"enabled={StopAfterCurrentTrack}");
    }

    private void OnSleepTimerTick(object? sender, EventArgs e)
    {
        if (!IsSleepTimerActive) return;
        if (SleepClock() >= _sleepTimerEndsAtUtc)
        {
            var playing = State == PlaybackState.Playing;
            // The fade-out has taken the level to silence: hold it there until playback
            // starts again, or the cancel below would lift it for the moment the pause
            // takes to land (the player pauses on a worker).
            if (playing && SleepTimerFadeSeconds > 0)
                _playbackFadeHoldUntilPlay = true;
            CancelSleepTimer();
            if (playing)
                PlayPause();
            DebugLogger.Info(DebugLogger.Category.Playback, "SleepTimer.Fired",
                playing ? $"paused playback, fadeSeconds={SleepTimerFadeSeconds}" : "nothing playing");
            return;
        }
        UpdateSleepTimerRemaining();
    }

    // ── Sleep timer fade-out ──
    // Over the last SleepTimerFadeSeconds of the timer (and of the track, with "stop after
    // current track") the player's playback fade layer goes 1 to 0 along SleepFadeGain. It is
    // a gain of its own in the output stage (IAudioPlayer.SetPlaybackFadeGain), so Volume and
    // the saved volume never move and the next play is at the user's level. A 250 ms ticker
    // aims each step at where the curve will be when the step's ramp lands, so the output
    // follows the curve piecewise-linearly and reaches silence at the end.

    /// <summary>Fade ticker period, and the length of each fade step's ramp.</summary>
    internal const int PlaybackFadeTickMs = 250;

    /// <summary>Wall clock for the sleep timer; tests replace it.</summary>
    internal Func<DateTime> SleepClock { get; set; } = () => DateTime.UtcNow;

    /// <summary>Settings → Player → Fade Out: 0 (off), 10, 30 or 60 seconds.</summary>
    [ObservableProperty] private int _sleepTimerFadeSeconds = 30;

    private DispatcherTimer? _playbackFadeTimer;
    private double _appliedPlaybackFadeGain = 1.0;
    private bool _playbackFadeHoldUntilPlay;

    /// <summary>The playback fade gain last sent to the player (1 = none).</summary>
    internal double AppliedPlaybackFadeGain => _appliedPlaybackFadeGain;

    /// <summary>
    /// The fade curve: gain for <paramref name="remainingSeconds"/> left of a
    /// <paramref name="fadeSeconds"/> fade. Quadratic in amplitude (x² of the remaining
    /// fraction: -6 dB at 71 % left, -12 dB half way), which sounds like an even fade where
    /// a linear amplitude ramp hangs loud and then drops at the end. 1 before the fade
    /// window, 0 at the end; 1 throughout when the fade is off.
    /// </summary>
    internal static double SleepFadeGain(double remainingSeconds, int fadeSeconds)
    {
        if (fadeSeconds <= 0 || double.IsNaN(remainingSeconds)) return 1.0;
        var x = Math.Clamp(remainingSeconds / fadeSeconds, 0.0, 1.0);
        return x * x;
    }

    /// <summary>The fade gain the timer and stop-after state call for,
    /// <paramref name="lookaheadSeconds"/> after <paramref name="nowUtc"/>.</summary>
    internal double DesiredPlaybackFadeGain(DateTime nowUtc, double lookaheadSeconds = 0)
    {
        if (_playbackFadeHoldUntilPlay) return 0.0;
        var fade = SleepTimerFadeSeconds;
        if (fade <= 0) return 1.0;
        var gain = 1.0;
        if (IsSleepTimerActive)
            gain = Math.Min(gain, SleepFadeGain((_sleepTimerEndsAtUtc - nowUtc).TotalSeconds - lookaheadSeconds, fade));
        if (StopAfterCurrentTrack && CurrentTrack != null && Duration > TimeSpan.Zero)
        {
            // Media time runs at the playback speed.
            var left = (Duration - Position).TotalSeconds / Math.Max(0.25, PlaybackRate);
            gain = Math.Min(gain, SleepFadeGain(left - lookaheadSeconds, fade));
        }
        return gain;
    }

    /// <summary>Sends the current fade gain to the player when it moved, ramped over <paramref name="rampMs"/>.</summary>
    internal void UpdatePlaybackFade(int rampMs)
    {
        var gain = DesiredPlaybackFadeGain(SleepClock(), rampMs / 1000.0);
        var prev = _appliedPlaybackFadeGain;
        // Small moves are skipped, but the ends of the range are always sent exactly.
        if (gain == prev || (Math.Abs(gain - prev) < 0.0005 && gain is > 0.0 and < 1.0)) return;
        _appliedPlaybackFadeGain = gain;
        _audioPlayer.SetPlaybackFadeGain(gain, rampMs);
        if (prev == 1.0 || gain == 1.0 || gain == 0.0)
            DebugLogger.Info(DebugLogger.Category.Playback, "SleepTimer.Fade",
                $"gain={gain:0.###}, from={prev:0.###}, rampMs={rampMs}, hold={_playbackFadeHoldUntilPlay}");
    }

    /// <summary>One fade step (the ticker's body; tests call it directly).</summary>
    internal void PlaybackFadeTick()
    {
        // Fire on the fade clock, not up to a second late on the label tick.
        if (IsSleepTimerActive && SleepClock() >= _sleepTimerEndsAtUtc)
        {
            OnSleepTimerTick(null, EventArgs.Empty);
            return;
        }
        UpdatePlaybackFade(PlaybackFadeTickMs);
    }

    // The ticker runs only while a fade can be due: a timer or stop-after armed, fade on.
    private void EnsurePlaybackFadeTimer()
    {
        var needed = SleepTimerFadeSeconds > 0 && (IsSleepTimerActive || StopAfterCurrentTrack);
        if (!needed)
        {
            _playbackFadeTimer?.Stop();
            return;
        }
        if (_playbackFadeTimer == null)
        {
            _playbackFadeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(PlaybackFadeTickMs) };
            _playbackFadeTimer.Tick += (_, _) => PlaybackFadeTick();
        }
        if (!_playbackFadeTimer.IsEnabled) _playbackFadeTimer.Start();
    }

    partial void OnSleepTimerFadeSecondsChanged(int value)
    {
        EnsurePlaybackFadeTimer();
        UpdatePlaybackFade(ChannelMixProvider.RampMs);
    }

    private void UpdateSleepTimerRemaining()
    {
        var remaining = _sleepTimerEndsAtUtc - SleepClock();
        if (remaining < TimeSpan.Zero) remaining = TimeSpan.Zero;
        SleepTimerRemainingText = remaining.TotalHours >= 1
            ? $"{(int)remaining.TotalHours}:{remaining.Minutes:00}:{remaining.Seconds:00}"
            : $"{remaining.Minutes}:{remaining.Seconds:00}";
    }

    [RelayCommand]
    private void ToggleShuffle()
    {
        CancelAutoMixTransition("shuffle changed");
        IsShuffleEnabled = !IsShuffleEnabled;
        MarkQueueChanged();
        DebugLogger.Info(DebugLogger.Category.Queue, "ToggleShuffle", $"enabled={IsShuffleEnabled}, queueLen={UpNext.Count}");

        // Suppress HasContent notifications during batch queue update to prevent
        // rapid layout invalidation that causes visual shifts in the lyrics view.
        _suppressHasContentNotify = true;
        try
        {
            if (IsShuffleEnabled)
            {
                // Save original queue order, from the playing track so Shuffle off can
                // continue after it. A playing track the shuffle itself holds out is left
                // out: Shuffle off brings held-out tracks back, and it has already played.
                _originalQueue = UpNext.ToList();
                if (CurrentTrack is { SkipWhenShuffling: false, IsSnoozed: false } playing)
                    _originalQueue.Insert(0, playing);
                // Shuffle the queue, respecting SkipWhenShuffling and
                // down-weighting "not liked" + recently-played tracks.
                // Explicit tracks are NOT filtered here: with the filter off they are parked
                // out of the new order by PruneBlockedExplicit below, so turning the filter
                // back on can return them (WeightedShuffle dropping them would lose them).
                var shuffled = Helpers.ShuffleHelper.WeightedShuffle(
                    UpNext.Where(t => !t.SkipWhenShuffling), recentlyPlayed: _recentlyPlayed);
                UpNext.ReplaceAll(shuffled);
                PruneBlockedExplicit(wholeQueue: true);
            }
            else if (_originalQueue.Count > 0)
            {
                UpNext.ReplaceAll(BuildUnshuffledQueue());
                _originalQueue.Clear();
            }
        }
        finally
        {
            _suppressHasContentNotify = false;
            OnPropertyChanged(nameof(HasContent));
        }
    }

    /// <summary>
    /// The queue Shuffle off leaves, in <see cref="_originalQueue"/>'s order. GitHub #110: it
    /// continues after the playing track (Shuffle off on Song 31 plays 32, 33 …); it started
    /// over at the first song not yet played (Song 12). Pending songs from before the playing
    /// one follow at the end, as if the list wrapped round, so none is lost. When the order
    /// does not hold the playing track (the queue changed since) it starts from the top.
    /// </summary>
    private List<Track> BuildUnshuffledQueue()
    {
        // Only tracks still pending come back, one per queued copy. Tracks that played (or
        // were removed) while shuffled are gone from UpNext; re-injecting the full snapshot
        // would replay them.
        var pending = new Dictionary<Guid, int>();
        foreach (var t in UpNext)
            pending[t.Id] = pending.GetValueOrDefault(t.Id) + 1;

        // The playing track's place: only a copy that is not still queued can be it (playing
        // the first of a song queued twice, the later copy is the pending one).
        var order = _originalQueue;
        var anchor = -1;
        if (CurrentTrack is { } current)
        {
            var at = order.FindIndex(t => t.Id == current.Id);
            if (at >= 0 && order.Count(t => t.Id == current.Id) > pending.GetValueOrDefault(current.Id))
                anchor = at;
        }

        var restored = new List<Track>(UpNext.Count);
        var count = anchor < 0 ? order.Count : order.Count - 1;
        for (var k = 0; k < count; k++)
        {
            var t = order[(anchor + 1 + k) % order.Count];
            var queued = pending.TryGetValue(t.Id, out var n) && n > 0;
            if (queued) pending[t.Id] = n - 1;
            // Tracks the shuffle FILTERED OUT (rather than consumed) must always
            // come back: they were never played, they're just absent from UpNext.
            // SkipWhenShuffling was handled; snoozed tracks were not — WeightedShuffle
            // drops those too, so they satisfied neither branch and a shuffle
            // on/off round trip silently deleted them from the queue. Blocked
            // explicit tracks are NOT restored here: they sit in _parkedExplicit
            // and only the Explicit Content switch brings them back.
            if (queued || (!IsBlockedExplicit(t) && (t.SkipWhenShuffling || t.IsSnoozed)))
                restored.Add(t);
        }

        // Anything queued that the order does not hold (added while shuffled, or a track
        // Previous stepped back over) stays queued, after the rest; it used to be dropped.
        foreach (var t in UpNext)
        {
            if (pending.TryGetValue(t.Id, out var n) && n > 0)
            {
                pending[t.Id] = n - 1;
                restored.Add(t);
            }
        }
        return restored;
    }

    /// <summary>Reshuffle needs Shuffle on and two songs up next to trade places.</summary>
    private bool CanReshuffle() => IsShuffleEnabled && UpNext.Count > 1;

    /// <summary>
    /// Queue ▸ Reshuffle (Discord, vari): deals Up Next out again in a new random order while
    /// Shuffle is on. Only Up Next moves — the playing song, the played songs (History) and
    /// the Shuffle-off order stay as they are, so Shuffle off still continues after the playing
    /// song (<see cref="BuildUnshuffledQueue"/> reads Up Next as a set). The order is drawn the
    /// way <see cref="ToggleShuffle"/> draws it (WeightedShuffle: not-liked and recently played
    /// songs tend to land later), and like it every queued song takes part, "Play Next" ones
    /// included. A song the shuffle holds out (Skip When Shuffling, snoozed) that was queued
    /// while shuffled keeps its slot instead of being dropped.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanReshuffle))]
    private void Reshuffle()
    {
        if (!CanReshuffle()) return;

        var slots = new List<int>(UpNext.Count);
        var dealt = new List<Track>(UpNext.Count);
        for (var i = 0; i < UpNext.Count; i++)
        {
            if (UpNext[i] is { SkipWhenShuffling: false, IsSnoozed: false } t)
            {
                slots.Add(i);
                dealt.Add(t);
            }
        }
        if (dealt.Count < 2) return;

        // A two-song queue comes back unchanged half the time; a press should always move something.
        List<Track> shuffled = dealt;
        for (var attempt = 0; attempt < 8; attempt++)
        {
            shuffled = Helpers.ShuffleHelper.WeightedShuffle(dealt, recentlyPlayed: _recentlyPlayed);
            if (shuffled.Count != dealt.Count) return; // a snooze lapsed mid-call: leave the queue be
            if (!shuffled.SequenceEqual(dealt)) break;
        }
        if (shuffled.SequenceEqual(dealt))
            shuffled = dealt.Skip(1).Append(dealt[0]).ToList();

        var order = UpNext.ToList();
        for (var k = 0; k < slots.Count; k++)
            order[slots[k]] = shuffled[k];

        DebugLogger.Info(DebugLogger.Category.Queue, "Reshuffle", $"queueLen={UpNext.Count}, dealt={dealt.Count}");
        CancelAutoMixTransition("queue reshuffled");
        MarkQueueChanged();
        _suppressHasContentNotify = true;
        try { UpNext.ReplaceAll(order); }
        finally
        {
            _suppressHasContentNotify = false;
            OnPropertyChanged(nameof(HasContent));
        }
    }

    [RelayCommand]
    private void CycleRepeat()
    {
        DebugLogger.Info(DebugLogger.Category.Queue, "CycleRepeat", $"from={RepeatMode}");
        CancelAutoMixTransition("repeat changed");
        RepeatMode = RepeatMode switch
        {
            RepeatMode.Off => RepeatMode.All,
            RepeatMode.All => RepeatMode.One,
            RepeatMode.One => RepeatMode.Off,
            _ => RepeatMode.Off
        };
    }

    /// <summary>Sets the SettingsViewModel for per-track EQ and audio overrides.</summary>
    public void SetSettingsViewModel(SettingsViewModel settings)
    {
        _settings = settings;
        settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SettingsViewModel.EqualizerEnabled))
                OnPropertyChanged(nameof(IsEqualizerEnabled));
        };
        OnPropertyChanged(nameof(IsEqualizerEnabled));
    }

    /// <summary>GitHub #94: the EQ master switch (Settings → Audio), for the island's EQ button.</summary>
    public bool IsEqualizerEnabled => _settings?.EqualizerEnabled ?? false;

    [RelayCommand]
    private void ToggleEqualizer()
    {
        if (_settings != null) _settings.EqualizerEnabled = !_settings.EqualizerEnabled;
    }

    /// <summary>Commits a finished playback-bar resize (drag release or grip
    /// double-click reset): updates the live width and persists it through the
    /// settings pipeline. No-ops the persistence when no settings VM is wired
    /// (headless tests), leaving the property itself fully usable.</summary>
    public void CommitPlaybackBarWidth(double width)
    {
        PlaybackBarIslandWidth = width;
        _settings?.SetPlaybackBarWidth(width);
    }

    /// <summary>Commits a finished queue panel resize (GitHub #147: drag release or edge
    /// double-click reset) and persists it through Settings; headless tests have none.</summary>
    public void CommitQueuePanelWidth(double width)
    {
        QueuePanelWidth = QueuePanelMetrics.Clamp(width);
        _settings?.SetQueuePanelWidth(QueuePanelWidth);
    }

    /// <summary>Sets the play history log used for play/skip event recording.</summary>
    public void SetPlayHistory(IPlayHistoryService playHistory) => _playHistory = playHistory;

    /// <summary>Sets the navigation action for the lyrics view.</summary>
    public void SetNavigateAction(Action<string> navigateAction)
    {
        _navigateAction = navigateAction;
    }

    [RelayCommand]
    private void ShowLyrics()
    {
        _navigateAction?.Invoke("lyrics");
    }

    [RelayCommand]
    private void ShowQueue()
    {
        IsQueuePopupOpen = !IsQueuePopupOpen;
    }

    /// <summary>Sets the view album action (injected from MainWindowViewModel).</summary>
    public void SetViewAlbumAction(Action<Track> viewAlbumAction)
    {
        _viewAlbumAction = viewAlbumAction;
    }

    /// <summary>Sets the action to search lyrics for a track.</summary>
    public void SetSearchLyricsAction(Action<Track> action) => _searchLyricsAction = action;

    private Action? _editLyricsAction;
    /// <summary>GitHub #212: the lyrics page's Add Lyrics / Edit Lyrics; set by MainWindowViewModel.</summary>
    public void SetEditLyricsAction(Action action) => _editLyricsAction = action;

    [RelayCommand]
    private void EditCurrentTrackLyrics()
    {
        if (CanEditLyrics) _editLyricsAction?.Invoke();
    }

    [RelayCommand]
    private void SearchCurrentTrackLyrics()
    {
        if (CurrentTrack != null)
            _searchLyricsAction?.Invoke(CurrentTrack);
    }

    private Action<string>? _viewArtistAction;
    public void SetViewArtistAction(Action<string> action) => _viewArtistAction = action;

    [RelayCommand]
    private void ViewArtist(Track? track)
    {
        var artist = track?.Artist;
        if (!string.IsNullOrWhiteSpace(artist))
            _viewArtistAction?.Invoke(artist);
    }

    /// <summary>One name out of a multi-artist credit — the island resolves the name under
    /// the pointer (see <see cref="Helpers.ArtistCreditSpans"/>); <see cref="ViewArtist"/> with
    /// the whole credit opens the primary artist only.</summary>
    [RelayCommand]
    private void ViewArtistNamed(string? artistName)
    {
        if (!string.IsNullOrWhiteSpace(artistName))
            _viewArtistAction?.Invoke(artistName);
    }

    [RelayCommand]
    private void SetLyricsSynced() => _selectLyricsSynced?.Invoke();

    [RelayCommand]
    private void SetLyricsPlain() => _selectLyricsPlain?.Invoke();

    [RelayCommand]
    private void OpenLyricsBackgroundColor() => _openLyricsBackgroundColor?.Invoke();

    [RelayCommand]
    private void RemoveCurrentTrackLyrics() => _removeLyrics?.Invoke();

    [RelayCommand]
    private void ShareCurrentTrackLyrics() => _shareLyrics?.Invoke();

    [RelayCommand]
    private void SaveCurrentTrackLyrics() => _saveLyrics?.Invoke();

    [RelayCommand]
    private void SaveCurrentTrackLyricsAsTtml() => _saveLyricsTtml?.Invoke();

    [RelayCommand]
    private void MarkCurrentTrackNoLyrics() => _setNoLyrics?.Invoke(true);

    [RelayCommand]
    private void UnmarkCurrentTrackNoLyrics() => _setNoLyrics?.Invoke(false);

    /// <summary>
    /// Called by MainWindowViewModel when the lyrics view becomes the current view.
    /// Wires the three pass-through commands and seeds the active-state flags.
    /// </summary>
    public void SetLyricsPageActions(
        Action selectSynced,
        Action selectPlain,
        Action openBackgroundColor,
        Action removeLyrics,
        Action shareLyrics,
        bool isSyncedActive,
        bool isPlainActive,
        bool isSyncedAvailable,
        bool canShare,
        Action? saveLyrics = null,
        bool canSaveLyrics = false,
        Action? saveLyricsTtml = null,
        bool canSaveLyricsTtml = false,
        Action<bool>? setNoLyrics = null,
        bool isMarkedNoLyrics = false)
    {
        _setNoLyrics = setNoLyrics;
        IsLyricsMarkedNoLyrics = isMarkedNoLyrics;
        _selectLyricsSynced = selectSynced;
        _selectLyricsPlain = selectPlain;
        _openLyricsBackgroundColor = openBackgroundColor;
        _removeLyrics = removeLyrics;
        _shareLyrics = shareLyrics;
        _saveLyrics = saveLyrics;
        _saveLyricsTtml = saveLyricsTtml;
        IsLyricsSyncedActive = isSyncedActive;
        IsLyricsPlainActive = isPlainActive;
        IsLyricsSyncedAvailable = isSyncedAvailable;
        CanShareLyrics = canShare;
        CanSaveLyricsToFile = canSaveLyrics;
        CanSaveLyricsAsTtml = canSaveLyricsTtml;
        IsLyricsPageActive = true;
    }

    /// <summary>
    /// Called by MainWindowViewModel when navigating away from the lyrics view.
    /// </summary>
    public void ClearLyricsPageActions()
    {
        _selectLyricsSynced = null;
        _selectLyricsPlain = null;
        _openLyricsBackgroundColor = null;
        _removeLyrics = null;
        _shareLyrics = null;
        _saveLyrics = null;
        _saveLyricsTtml = null;
        _setNoLyrics = null;
        LyricsSaveTick = LyricsSaveTick.None;
        IsLyricsMarkedNoLyrics = false;
        IsLyricsPageActive = false;
        IsLyricsSyncedActive = false;
        IsLyricsPlainActive = false;
        IsLyricsSyncedAvailable = false;
        CanShareLyrics = false;
        CanSaveLyricsToFile = false;
        CanSaveLyricsAsTtml = false;
    }

    /// <summary>
    /// Called by MainWindowViewModel whenever the lyrics view's Synced/Plain selection
    /// or synced-availability changes, to keep the menu's checkmarks accurate.
    /// </summary>
    public void UpdateLyricsPageState(bool isSyncedActive, bool isPlainActive, bool isSyncedAvailable, bool canShare, bool canSaveLyrics = false,
        bool canSaveLyricsTtml = false, bool isMarkedNoLyrics = false)
    {
        IsLyricsMarkedNoLyrics = isMarkedNoLyrics;
        IsLyricsSyncedActive = isSyncedActive;
        IsLyricsPlainActive = isPlainActive;
        IsLyricsSyncedAvailable = isSyncedAvailable;
        CanShareLyrics = canShare;
        CanSaveLyricsToFile = canSaveLyrics;
        CanSaveLyricsAsTtml = canSaveLyricsTtml;
    }

    /// <summary>Sets the sidebar ViewModel for playlist access.</summary>
    public void SetSidebar(SidebarViewModel sidebar)
    {
        _sidebar = sidebar;
    }

    /// <summary>Exposes playlists for the Add to Playlist submenu.</summary>
    public ObservableCollection<Playlist>? Playlists => _sidebar?.Playlists;

    [RelayCommand]
    private void PlayNextCurrentTrack()
    {
        if (CurrentTrack == null) return;
        AddNext(CurrentTrack);
    }

    [RelayCommand]
    private void AddCurrentTrackToQueue()
    {
        if (CurrentTrack == null) return;
        AddToQueue(CurrentTrack);
    }

    [RelayCommand]
    private void ShuffleCurrentAlbum()
    {
        if (CurrentTrack == null) return;
        var album = _library.GetAlbumById(CurrentTrack.AlbumId);
        if (album?.Tracks == null || album.Tracks.Count == 0) return;
        // No recency weighting here: the user explicitly chose to shuffle this one album,
        // so every track on it should stay equally likely even if just played.
        WithSource(Models.PlaySource.ForAlbum(album)).PlayShuffled(album.Tracks);
    }

    /// <summary>
    /// Starts an endless "Track Radio" seeded from <paramref name="seed"/>: builds a
    /// queue of similar tracks from the user's own library and keeps refilling it as
    /// it drains (see the radio refill in <see cref="AdvanceQueueCore"/>).
    /// </summary>
    [RelayCommand]
    private void StartRadio(Track? seed)
    {
        if (seed == null) return;
        var exclude = new HashSet<Guid> { seed.Id };
        var batch = _radioService.BuildSimilar(seed, PlayableLibraryTracks(), RadioBatchSize, exclude);
        var queue = new List<Track> { seed };
        queue.AddRange(batch);
        // ReplaceQueueAndPlay clears IsRadioActive/_radioSeed; re-arm radio afterward.
        // Radio plays its own order, Keep Shuffle On or not.
        ReplaceQueueAndPlay(queue, 0, unshuffled: null);
        _radioSeed = seed;
        IsRadioActive = true;
        IsShuffleEnabled = false;
    }

    /// <summary>
    /// Hides a track from shuffle and radio for 30 days (Apple Music-style "suggest less"
    /// but temporary). Reversible from Settings. App-only state — no file tag is written.
    /// </summary>
    internal const int SnoozeDurationDays = 30;

    [RelayCommand]
    private async Task SnoozeForMonth(Track? track)
    {
        if (track == null) return;
        await _library.SetTracksSnoozedAsync(new[] { track }, DateTime.UtcNow.AddDays(SnoozeDurationDays));
    }

    /// <summary>Album menus: snoozes every track of the album for a month (same path as one track).</summary>
    [RelayCommand]
    private async Task SnoozeAlbumForMonth(Album? album)
    {
        if (album?.ActionTracks is not { Count: > 0 } tracks) return;
        await _library.SetTracksSnoozedAsync(tracks.ToList(), DateTime.UtcNow.AddDays(SnoozeDurationDays));
    }

    /// <summary>Menus acting on a Ctrl-selection (owner 10-10): one snooze write for the whole
    /// batch, each track once (an album and one of its songs can be selected together).</summary>
    internal Task SnoozeTracksForMonthAsync(IEnumerable<Track> tracks)
    {
        var seen = new HashSet<Guid>();
        var batch = tracks.Where(t => t != null && seen.Add(t.Id)).ToList();
        return batch.Count == 0
            ? Task.CompletedTask
            : _library.SetTracksSnoozedAsync(batch, DateTime.UtcNow.AddDays(SnoozeDurationDays));
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ToggleCurrentTrackFavorite()
    {
        if (CurrentTrack == null) return;
        var newState = !CurrentTrack.IsFavorite;
        CurrentTrack.IsFavorite = newState;
        // The queue can hold pre-reload Track instances; write through to the
        // library's instance so the change actually persists (SaveAsync saves
        // library tracks only) and every library-bound view agrees.
        var libraryTrack = _library.GetTrackById(CurrentTrack.Id);
        if (libraryTrack != null && !ReferenceEquals(libraryTrack, CurrentTrack))
            libraryTrack.IsFavorite = newState;
        await _library.SaveTrackUserStateAsync(new[] { libraryTrack ?? CurrentTrack });
        _library.NotifyFavoritesChanged(new[] { CurrentTrack });
    }

    /// <summary>Mirrors library favorite state onto queue/history Track instances
    /// that are no longer the library's objects (left behind by a library reload),
    /// so queue-driven UI (Cover Flow/Collage, player bar) matches the library.</summary>
    private void SyncQueueFavoritesFromLibrary()
    {
        void Sync(Track? track)
        {
            if (track == null) return;
            var libraryTrack = _library.GetTrackById(track.Id);
            if (libraryTrack != null && !ReferenceEquals(libraryTrack, track) &&
                track.IsFavorite != libraryTrack.IsFavorite)
                track.IsFavorite = libraryTrack.IsFavorite;
        }

        Sync(CurrentTrack);
        foreach (var track in UpNext) Sync(track);
        foreach (var track in History) Sync(track);
    }

    // GitHub #82: a dropped file played from outside the library has no album page, so
    // the island title (and the "…" menu item) must not offer one.
    private bool CanViewCurrentTrackAlbum() =>
        CurrentTrack is { } t && _library.GetAlbumById(t.AlbumId) != null;

    [RelayCommand(CanExecute = nameof(CanViewCurrentTrackAlbum))]
    private void ViewCurrentTrackAlbum()
    {
        var track = CurrentTrack;
        if (track == null) return;

        Dispatcher.UIThread.Post(
            () => _viewAlbumAction?.Invoke(track),
            DispatcherPriority.Background);
    }

    [RelayCommand]
    private async Task OpenCurrentTrackMetadata()
    {
        if (CurrentTrack == null) return;
        await MetadataHelper.OpenMetadataWindow(CurrentTrack);
    }

    /// <summary>GitHub #239: the playing song → Move to Album (it keeps playing; the tag save
    /// is the one Edit Info does on the playing file).</summary>
    [RelayCommand]
    private async Task MoveCurrentTrackToAlbum()
    {
        if (CurrentTrack is not { } track) return;
        await MetadataHelper.OpenMoveToAlbumDialog(new[] { track });
    }

    [RelayCommand]
    private async Task AddCurrentTrackToNewPlaylist()
    {
        if (CurrentTrack == null || _sidebar == null) return;
        await _sidebar.CreatePlaylistWithTrackAsync(CurrentTrack);
    }

    [RelayCommand]
    private async Task AddCurrentTrackToExistingPlaylist(Playlist playlist)
    {
        if (CurrentTrack == null || _sidebar == null || playlist == null) return;
        await _sidebar.AddTracksToPlaylist(playlist.Id, new[] { CurrentTrack });
    }

    [RelayCommand]
    private void ShowCurrentTrackInExplorer()
    {
        if (CurrentTrack == null || !File.Exists(CurrentTrack.FilePath)) return;
        Helpers.PlatformHelper.ShowInFileManager(CurrentTrack.FilePath);
    }

    [RelayCommand]
    private async Task RemoveCurrentTrackFromLibrary()
    {
        if (CurrentTrack == null) return;
        var trackToRemove = CurrentTrack;

        var choice = await Views.RemoveFromLibraryDialog.ShowAsync(1);
        if (choice == Views.RemoveFromLibraryChoice.Cancel)
            return;

        ReleaseCurrentTrackForRemoval();

        if (choice == Views.RemoveFromLibraryChoice.Trash)
            await Helpers.LibraryRemovalHelper.TrashLocalFilesAsync(new[] { trackToRemove });
        await _library.RemoveTrackAsync(trackToRemove.Id);
    }

    /// <summary>Moves off the playing song before its file is trashed or moved (Remove from
    /// Library, the island's Move to Trash, GitHub #186): the next song plays, or playback
    /// stops when nothing is queued. The engine lets go of the old file asynchronously, so
    /// the file operation after this retries while it is still held.</summary>
    private void ReleaseCurrentTrackForRemoval()
    {
        if (UpNext.Count > 0)
            AdvanceQueue(QueueAdvanceReason.UserSkip);
        else
        {
            CancelAutoMixTransition("track removed");
            _audioPlayer.Stop();
            State = PlaybackState.Stopped;
            CurrentTrack = null;
            AlbumArt = null;
            CurrentAnimatedCoverPath = null;
        }
    }

    // ── Public methods for queue management ───────────────────

    /// <summary>
    /// Replaces the entire queue and starts playing from the given index.
    /// Called when the user double-clicks a track in any library view.
    /// </summary>
    /// <remarks>With Keep Shuffle On and Shuffle on, the picked song plays first and the rest of
    /// <paramref name="tracks"/> follows shuffled, Shuffle staying on (as <see cref="PlayFromRow"/>).</remarks>
    public void ReplaceQueueAndPlay(IList<Track> tracks, int startIndex)
    {
        if (KeepsShuffle(tracks))
        {
            if (startIndex < 0 || startIndex >= tracks.Count) startIndex = 0;
            _pendingStartCopy = (tracks[startIndex], CopyAt(tracks, startIndex));
            PlayShuffled(tracks, first: tracks[startIndex], avoidRecentlyPlayed: true);
            return;
        }
        ReplaceQueueAndPlay(tracks, startIndex, unshuffled: null);
    }

    /// <summary>
    /// A Play button for a whole list (album, playlist, folder, genre, artist): plays it from its
    /// first song in order. With Keep Shuffle On and Shuffle on, the Shuffle toggle says shuffle,
    /// so it plays the list shuffled from a random song instead and Shuffle stays on.
    /// </summary>
    public void PlayAll(IList<Track> tracks)
    {
        if (KeepsShuffle(tracks))
            PlayShuffled(tracks, avoidRecentlyPlayed: true);
        else
            ReplaceQueueAndPlay(tracks, 0, unshuffled: null);
    }

    // A list Shuffle skips entirely (every song "Skip when Shuffling") plays in its own order:
    // PlayShuffled would find nothing to start and play nothing at all.
    private bool KeepsShuffle(IList<Track> tracks) =>
        KeepShuffleOn && IsShuffleEnabled && tracks.Any(t => !t.SkipWhenShuffling);

    /// <summary>
    /// A song row double-clicked in a list. With Shuffle on it plays that song, then the rest of
    /// the list shuffled, and Shuffle stays on. ReplaceQueueAndPlay queued only the rows below and
    /// turned Shuffle off, so the last row left Next with nothing to play (Discord, Andre 10-07:
    /// last song in Songs, "but it's on Shuffle"). With Shuffle off it plays the list in order.
    /// </summary>
    public void PlayFromRow(IList<Track> tracks, int index)
    {
        if (IsShuffleEnabled && index >= 0 && index < tracks.Count)
        {
            _pendingStartCopy = (tracks[index], CopyAt(tracks, index));
            PlayShuffled(tracks, first: tracks[index], avoidRecentlyPlayed: true);
        }
        else
            ReplaceQueueAndPlay(tracks, index);
    }

    /// <summary>
    /// Plays <paramref name="track"/> as the whole queue, opened at <paramref name="start"/>: the
    /// engine opens the file there (the one-shot start a restored session resumes with) instead
    /// of being seeked once playing. A <see cref="SeekTo"/> sent right after a start reaches
    /// VlcAudioPlayer while it is still opening the song, where it is dropped or lands on the
    /// song before. A start past the tag's length (or a song without one) plays from the top.
    /// </summary>
    public void PlayFrom(Track track, TimeSpan start)
    {
        _resumePositionMs = start > TimeSpan.Zero ? (long)start.TotalMilliseconds : -1;
        _resumeTrackId = track.Id;
        _resumeIsForPlay = false;
        ReplaceQueueAndPlay(new[] { track }, 0);
    }

    /// <summary>
    /// Song menu ▸ Other Versions (Discord, Cosmo 11-08). Picked for the playing song, the playing
    /// song becomes <paramref name="version"/> in place — same spot in the queue, nothing added
    /// to the played list — at the same position when the two are about as long
    /// (<see cref="Helpers.SongVersions.SwitchStartPosition"/>), else from the top. Picked from any
    /// other row it plays now the way Play Next + Next would, the queue kept.
    /// </summary>
    public void SwitchToVersion(Track from, Track version)
    {
        if (ReferenceEquals(from, version)) return;
        var current = CurrentTrack;
        if (current == null || !(ReferenceEquals(current, from) || current.Id == from.Id))
        {
            AddNext(version, announce: false);
            PlayFromUpNextAt(0);
            return;
        }

        // A missing file would make PlayTrack walk on to the next song in the queue and the
        // playing one would be gone: keep playing instead (the row shows as missing).
        if (CheckMissing(version)) return;

        var start = Helpers.SongVersions.SwitchStartPosition(Position, Duration, version.Duration);
        DebugLogger.Info(DebugLogger.Category.Playback, "SwitchToVersion",
            $"from={current.Id}, to={version.Id}, positionMs={Position.TotalMilliseconds:F0}, startMs={start.TotalMilliseconds:F0}");
        CancelAutoMixTransition("version switch");
        MarkQueueChanged();
        // The queue's other copies of the playing song (Repeat All's cycle, Shuffle's
        // original order, what preceded it) now mean the new version.
        ReplaceReferences(_repeatCycleTracks, current, version);
        ReplaceReferences(_originalQueue, current, version);
        ReplaceReferences(_precedingInQueue, current, version);
        _resumePositionMs = start > TimeSpan.Zero ? (long)start.TotalMilliseconds : -1;
        _resumeTrackId = version.Id;
        _resumeIsForPlay = false;
        // Choosing another recording of the song is not skipping it (no skip in its history).
        _switchingVersion = true;
        try { PlayTrack(version); }
        finally { _switchingVersion = false; }
        SaveQueueStateInBackground();

        static void ReplaceReferences(List<Track> list, Track old, Track replacement)
        {
            for (var i = 0; i < list.Count; i++)
                if (ReferenceEquals(list[i], old)) list[i] = replacement;
        }
    }

    /// <summary>
    /// GitHub #110: plays <paramref name="tracks"/> shuffled, in the mode the bar's Shuffle
    /// toggle turns on — it lights up, and turning it off continues <paramref name="tracks"/>'
    /// own order (album, playlist, folder order) after the playing song. Every Shuffle button
    /// starts here. They pre-shuffled the list into ReplaceQueueAndPlay, which starts a queue
    /// unshuffled: the toggle stayed off and could never restore the order. Leaves out what
    /// the toggle does (Skip when Shuffling and snoozed tracks; explicit ones are parked while
    /// Explicit Content is off). <paramref name="first"/> starts on that track (a song row's
    /// Shuffle); <paramref name="avoidRecentlyPlayed"/> down-weights recent plays.
    /// </summary>
    public void PlayShuffled(IList<Track> tracks, Track? first = null, bool avoidRecentlyPlayed = false)
    {
        // Explicit tracks are NOT filtered here: as in ToggleShuffle, PruneBlockedExplicit
        // parks them out of the order so turning the filter back on can return them.
        var shuffled = Helpers.ShuffleHelper.WeightedShuffle(
            tracks.Where(t => !t.SkipWhenShuffling),
            recentlyPlayed: avoidRecentlyPlayed ? _recentlyPlayed : null);
        // The first to play: the picked track, else the first one the explicit filter allows.
        var start = first == null
            ? shuffled.FindIndex(t => !IsBlockedExplicit(t))
            : shuffled.FindIndex(t => t.Id == first.Id);
        if (first != null && start < 0)
        {
            shuffled.Insert(0, first);
            start = 0;
        }
        if (start < 0) { DropPendingPlaySource(); return; } // nothing on the list may play (e.g. all blocked explicit)
        if (start > 0)
        {
            var lead = shuffled[start];
            shuffled.RemoveAt(start);
            shuffled.Insert(0, lead);
        }
        DebugLogger.Info(DebugLogger.Category.Queue, "PlayShuffled", $"tracks={tracks.Count}, shuffled={shuffled.Count}, first={first?.Title}");
        ReplaceQueueAndPlay(shuffled, 0, unshuffled: tracks);
    }

    /// <param name="unshuffled">From <see cref="PlayShuffled"/>: <paramref name="tracks"/> is a
    /// shuffle of this list, which becomes the Shuffle-off order and the Repeat All cycle.</param>
    private void ReplaceQueueAndPlay(IList<Track> tracks, int startIndex, IList<Track>? unshuffled)
    {
        DebugLogger.Info(DebugLogger.Category.Queue, "ReplaceQueueAndPlay", $"tracks={tracks.Count}, startIdx={startIndex}");
        var pendingCopy = _pendingStartCopy;
        _pendingStartCopy = null;
        if (tracks.Count == 0) { DropPendingPlaySource(); return; }
        if (startIndex < 0 || startIndex >= tracks.Count) startIndex = 0;
        _startedTrack = tracks[startIndex];
        _startedCopy = pendingCopy is { } asked && ReferenceEquals(asked.Track, _startedTrack) ? asked.Copy : CopyAt(tracks, startIndex);
        if (_resumeIsForPlay)
        {
            _resumePositionMs = -1;
            _resumeIsForPlay = false;
        }
        // Any non-radio queue replacement (album/playlist/shuffle/etc.) ends radio so
        // it stops refilling. StartRadio re-enables IsRadioActive after calling this.
        IsRadioActive = false;
        _radioSeed = null;
        CancelAutoMixTransition("queue changed");
        MarkQueueChanged();
        // The started song is the new queue's, even when it is the one Clear Queue took out
        // (the same Track, so the CurrentTrack change that would bring it back never fires).
        var currentWasCleared = _currentClearedFromQueue;
        SetCurrentClearedFromQueue(false);

        // Move current to history if playing; not a song Clear Queue took out (GitHub #256:
        // it came back as a played row of the new queue).
        if (CurrentTrack != null && !currentWasCleared)
        {
            History.Insert(0, CurrentTrack);
            TrimHistory();
        }
        _queueHistoryDepth = 0; // that entry belongs to what played before this queue
        // "Playing from …" (Discord 11-24, sina): the page that started this queue, if it said.
        ApplyPendingPlaySource(unshuffled ?? tracks);

        // Clear stale shuffle state — a new queue replaces whatever was shuffled. A shuffled
        // start is in Shuffle mode from the outset, before its first track starts.
        _originalQueue = unshuffled?.ToList() ?? new List<Track>();
        _parkedExplicit.Clear(); // parked explicit tracks belonged to the old queue
        IsShuffleEnabled = unshuffled != null;

        // Record the full cycle for Repeat All in the list's own order, so a playlist started
        // mid-way wraps to its first track. It was rotated to start at the picked track: the
        // first wrap went back to that track and only later passes reached the songs above it
        // (Discord 10-25). A shuffled start records the unshuffled list: the wrap reshuffles it
        // while Shuffle is on and plays it in order once Shuffle is off.
        _repeatCycleTracks = (unshuffled ?? tracks).ToList();

        // GitHub #74: the tracks BEFORE the start point are what Previous should step back
        // through (playlist started at track 5 → Previous plays track 4), not the last
        // thing that happened to play before this queue. Kept apart from History, which
        // the Queue panel and Cover Flow show as songs actually played.
        _precedingInQueue.Clear();
        for (int i = 0; i < startIndex; i++)
            _precedingInQueue.Add(tracks[i]);

        // Clear and rebuild the queue
        var upNextTracks = new List<Track>(tracks.Count - startIndex - 1);
        for (int i = startIndex + 1; i < tracks.Count; i++)
            upNextTracks.Add(tracks[i]);
        UpNext.ReplaceAll(upNextTracks);
        if (unshuffled != null)
            PruneBlockedExplicit(wholeQueue: true); // a fresh shuffle order parks them (ToggleShuffle)

        // Play the selected track
        PlayTrack(tracks[startIndex]);
    }

    /// <summary>
    /// Raised once per user "Add to Queue" / "Play Next" (one track or a whole batch), so the
    /// main window can confirm it (<see cref="QueueToastViewModel"/>). Restore, shuffle,
    /// reorder and autoplay edit <see cref="UpNext"/> directly and never raise it; callers
    /// that are not a user's own add in this window pass <c>announce: false</c>.
    /// </summary>
    public event EventHandler<QueueAddedEventArgs>? TracksQueued;

    private void AnnounceQueued(IList<Track> tracks, string? sourceName, bool playNext)
    {
        if (tracks.Count == 0) return;
        TracksQueued?.Invoke(this, new QueueAddedEventArgs(tracks.Count, tracks[0], sourceName, playNext));
    }

    /// <summary>Inserts a track at the front of the UpNext queue ("Play Next").</summary>
    public void AddNext(Track track, bool announce = true)
    {
        AddNextCore(track);
        if (announce) AnnounceQueued(new[] { track }, null, playNext: true);
    }

    /// <summary>"Play Next" for a batch: inserts <paramref name="tracks"/> at the front of
    /// UpNext keeping their order, with ONE <see cref="TracksQueued"/> for the lot.</summary>
    /// <param name="sourceName">Album / playlist / folder name the confirmation shows.</param>
    public void AddNextRange(IList<Track> tracks, string? sourceName = null, bool announce = true)
    {
        if (tracks.Count == 0) return;
        // Each insert lands at the front: go backwards so the batch keeps its order.
        for (var i = tracks.Count - 1; i >= 0; i--) AddNextCore(tracks[i]);
        if (announce) AnnounceQueued(tracks, sourceName, playNext: true);
    }

    private void AddNextCore(Track track)
    {
        DebugLogger.Info(DebugLogger.Category.Queue, "AddNext", $"track={track.Title}");
        CancelAutoMixTransition("queue changed");
        MarkQueueChanged();
        MirrorIntoRepeatCycle(-1, new[] { track });
        UpNext.Insert(0, track);
    }

    /// <summary>Appends a track to the end of the UpNext queue ("Add to Queue").</summary>
    public void AddToQueue(Track track, bool announce = true)
    {
        DebugLogger.Info(DebugLogger.Category.Queue, "AddToQueue", $"track={track.Title}, newLen={UpNext.Count + 1}");
        CancelAutoMixTransition("queue changed");
        MarkQueueChanged();
        MirrorIntoRepeatCycle(UpNext.Count, new[] { track });
        UpNext.Add(track);
        if (announce) AnnounceQueued(new[] { track }, null, playNext: false);
    }

    /// <summary>Appends multiple tracks to the end of the UpNext queue in a single batch,
    /// with ONE <see cref="TracksQueued"/> for the lot.</summary>
    /// <param name="sourceName">Album / playlist / folder name the confirmation shows.</param>
    public void AddRangeToQueue(IList<Track> tracks, string? sourceName = null, bool announce = true)
    {
        if (tracks.Count == 0) return;
        DebugLogger.Info(DebugLogger.Category.Queue, "AddRangeToQueue", $"count={tracks.Count}, newLen={UpNext.Count + tracks.Count}");
        CancelAutoMixTransition("queue changed");
        MarkQueueChanged();
        MirrorIntoRepeatCycle(UpNext.Count, tracks.ToList());
        _suppressHasContentNotify = true;
        try { UpNext.AddRange(tracks); }
        finally
        {
            _suppressHasContentNotify = false;
            OnPropertyChanged(nameof(HasContent));
        }
        if (announce) AnnounceQueued(tracks, sourceName, playNext: false);
    }

    /// <summary>
    /// GitHub #189: inserts <paramref name="tracks"/> into Up Next at <paramref name="index"/>,
    /// keeping their order, with ONE <see cref="TracksQueued"/> for the lot: where files dropped
    /// onto the queue list land. 0 (or less) is Play Next, <see cref="UpNext"/>.Count (or more)
    /// the end; the Repeat All cycle takes them at the same place.
    /// </summary>
    public void InsertIntoQueue(int index, IList<Track> tracks, string? sourceName = null, bool announce = true)
    {
        if (tracks.Count == 0) return;
        if (index <= 0)
        {
            AddNextRange(tracks, sourceName, announce);
            return;
        }
        if (index >= UpNext.Count)
        {
            AddRangeToQueue(tracks, sourceName, announce);
            return;
        }
        DebugLogger.Info(DebugLogger.Category.Queue, "InsertIntoQueue", $"count={tracks.Count}, at={index}, newLen={UpNext.Count + tracks.Count}");
        CancelAutoMixTransition("queue changed");
        MarkQueueChanged();
        MirrorIntoRepeatCycle(index, tracks.ToList());
        _suppressHasContentNotify = true;
        try { UpNext.InsertRange(index, tracks); }
        finally
        {
            _suppressHasContentNotify = false;
            OnPropertyChanged(nameof(HasContent));
        }
        if (announce) AnnounceQueued(tracks, sourceName, playNext: false);
    }

    /// <summary>
    /// Mirrors <paramref name="tracks"/>, about to go into Up Next at <paramref name="upNextIndex"/>,
    /// into the Repeat All cycle at the same place, so a wrap replays the queue as edited:
    /// -1 is Play Next (after the playing song), <see cref="UpNext"/>.Count the end, anything
    /// between right after the song they follow. No cycle, nothing to mirror (the wrap falls
    /// back to what played). GitHub #188: while Clear Queue keeps the playing song off the
    /// queue (#175), the cycle is what was queued since: the first song queued replaces the
    /// cleared song in it, and Play Next lands at its front.
    /// </summary>
    private void MirrorIntoRepeatCycle(int upNextIndex, IReadOnlyList<Track> tracks)
    {
        if (tracks.Count == 0) return;
        if (_currentClearedFromQueue && UpNext.Count == 0)
            _repeatCycleTracks = new List<Track>();
        else if (_repeatCycleTracks.Count == 0 && !_currentClearedFromQueue)
            return;

        int at;
        if (upNextIndex < 0 || (upNextIndex == 0 && UpNext.Count > 0))
        {
            // In the cycle it follows the playing track, as it does in this pass.
            var current = _currentClearedFromQueue ? null : CurrentTrack;
            var i = current == null ? -1 : _repeatCycleTracks.FindIndex(t => t.Id == current.Id);
            at = _currentClearedFromQueue ? 0 : i < 0 ? _repeatCycleTracks.Count : i + 1;
        }
        else if (upNextIndex >= UpNext.Count)
        {
            at = _repeatCycleTracks.Count;
        }
        else
        {
            // The last copy: a pending song sits after any copy of it that already played.
            var before = UpNext[upNextIndex - 1];
            var i = _repeatCycleTracks.FindLastIndex(t => t.Id == before.Id);
            at = i < 0 ? _repeatCycleTracks.Count : i + 1;
        }
        _repeatCycleTracks.InsertRange(at, tracks);
    }

    /// <summary>Removes a track from the UpNext queue by index.</summary>
    public void RemoveFromQueue(int index)
    {
        if (index >= 0 && index < UpNext.Count)
        {
            DebugLogger.Info(DebugLogger.Category.Queue, "RemoveFromQueue", $"idx={index}, track={UpNext[index].Title}");
            CancelAutoMixTransition("queue changed");
            MarkQueueChanged();
            RemoveFromRepeatCycle(new[] { UpNext[index] });
            UpNext.RemoveAt(index);
        }
    }

    /// <summary>
    /// Clears the queue: every upcoming track, and the playing song's place in it (GitHub
    /// #175). The song plays on uninterrupted but the panel shows the queue empty. Unless
    /// something is queued after it, it is then the whole queue: Repeat replays it, Next with
    /// Repeat on and Previous restart it, and with Repeat off the queue ends after it. Songs
    /// queued while it plays do not bring it back (GitHub #188): it stays off the panel, the
    /// first of them follows it, and Repeat All cycles only them. Played songs (Keep Played
    /// Songs) stay; they have their own Clear Played.
    /// </summary>
    public void ClearQueue()
    {
        DebugLogger.Info(DebugLogger.Category.Queue, "ClearQueue", $"cleared={UpNext.Count} tracks, current={CurrentTrack?.Id}");
        CancelAutoMixTransition("queue changed");
        MarkQueueChanged();
        // The Repeat All cycle is the playing song alone: removing only the upcoming tracks
        // kept the ones played before it, so a queue cleared mid-album wrapped back to the
        // album's first song instead of replaying the song left playing.
        _repeatCycleTracks = CurrentTrack is { } playing ? new List<Track> { playing } : new List<Track>();
        // What played and what was started past belong to the cleared queue.
        _queueHistoryDepth = 0;
        _precedingInQueue.Clear();
        // The Shuffle-off order: Shuffle off re-adds the tracks shuffling leaves out
        // (Skip When Shuffling, snoozed) from it, which brought cleared tracks back.
        _originalQueue.Clear();
        UpNext.Clear();
        _parkedExplicit.Clear();
        SetCurrentClearedFromQueue(CurrentTrack != null);
    }

    /// <summary>
    /// Plugin API 1.5 (IPlaybackControl.SetUpNext): Up Next becomes <paramref name="tracks"/>, in
    /// that order, while the current song plays on. The order is the caller's, so Shuffle goes off
    /// and its Shuffle-off snapshot is dropped (turning Shuffle on again shuffles this list), Track
    /// Radio ends (it would refill behind it), and the Repeat All cycle is the playing song and this
    /// list. Explicit songs are parked while Settings hides them, as for a fresh shuffle.
    /// </summary>
    public void ReplaceUpNext(IList<Track> tracks)
    {
        DebugLogger.Info(DebugLogger.Category.Queue, "ReplaceUpNext", $"tracks={tracks.Count}, was={UpNext.Count}");
        CancelAutoMixTransition("queue replaced");
        MarkQueueChanged();
        IsRadioActive = false;
        _radioSeed = null;
        _originalQueue.Clear();
        _parkedExplicit.Clear();
        IsShuffleEnabled = false;
        _repeatCycleTracks = new List<Track>(tracks.Count + 1);
        // Not a song Clear Queue took out of the queue (GitHub #188).
        if (CurrentTrack is { } playing && !_currentClearedFromQueue) _repeatCycleTracks.Add(playing);
        _repeatCycleTracks.AddRange(tracks);
        _suppressHasContentNotify = true;
        try
        {
            UpNext.ReplaceAll(tracks);
            PruneBlockedExplicit(wholeQueue: true);
        }
        finally
        {
            _suppressHasContentNotify = false;
            OnPropertyChanged(nameof(HasContent));
        }
    }

    /// <summary>The queue ran out with Keep played songs on: stop, keep the last song loaded
    /// at its start and keep the queue's History and Repeat All cycle.</summary>
    private void StopAtQueueEnd()
    {
        _hasPendingSeekTarget = false;
        CancelAutoMixTransition("queue ended");
        CancelNaturalEndFallback();
        MarkQueueChanged();
        _audioPlayer.Stop();
        State = PlaybackState.Stopped;
        Position = TimeSpan.Zero;
        PositionFraction = 0;
        PositionText = "0:00";
        RemainingTimeText = FormatTime(Duration);
    }

    /// <summary>Stops playback and clears all queue data.</summary>
    /// <param name="reason">Why the queue is being wiped; recorded in the log.</param>
    /// <param name="keepHistory">Keep the played songs (the queue ran out) so Previous can
    /// go back to them; they no longer count as this queue's.</param>
    public void StopAndClear(string reason = "unspecified", bool keepHistory = false)
    {
        DebugLogger.Info(DebugLogger.Category.Playback, "StopAndClear",
            $"reason={reason}, track={CurrentTrack?.Id}, upNext={UpNext.Count}, history={History.Count}");
        if (CurrentTrack?.RememberPlaybackPosition == true)
        {
            CurrentTrack.SavedPositionMs = (long)Position.TotalMilliseconds;
            MarkPlayStateDirty(CurrentTrack);
        }
        _hasPendingSeekTarget = false;
        CancelAutoMixTransition("player stopped");
        CancelNaturalEndFallback();
        MarkQueueChanged();
        _audioPlayer.Stop();
        State = PlaybackState.Stopped;
        CurrentTrack = null;
        UpNext.Clear();
        if (!keepHistory) History.Clear();
        _queueHistoryDepth = 0;
        _precedingInQueue.Clear();
        _originalQueue.Clear();
        _parkedExplicit.Clear();
        _repeatCycleTracks.Clear(); // a queue started on the emptied player is not this cycle
        ClearPlaySource();
        Position = TimeSpan.Zero;
        Duration = TimeSpan.Zero;
        PositionFraction = 0;
        PositionText = "0:00";
        DurationText = "0:00";
        RemainingTimeText = "0:00";
        // AlbumArt bitmaps are owned by the shared ArtworkCache — drop the reference,
        // don't dispose (other UI surfaces and the cache may still hold it).
        AlbumArt = null;
        // The island draws the path, not the bitmap: songs queued onto the emptied player
        // (GitHub #92) showed the last song's cover over a blank title (09-24).
        CurrentArtPath = null;
        // Stop the animated cover with playback — otherwise the loop keeps
        // playing over the "No track playing" state after the queue drains.
        CurrentAnimatedCoverPath = null;
    }

    /// <summary>Reorders a track in the UpNext queue via drag & drop.</summary>
    public void MoveInQueue(int fromIndex, int toIndex)
    {
        if (fromIndex < 0 || fromIndex >= UpNext.Count) return;
        if (toIndex < 0 || toIndex >= UpNext.Count) return;

        CancelAutoMixTransition("queue changed");
        MarkQueueChanged();
        var track = UpNext[fromIndex];
        UpNext.RemoveAt(fromIndex);
        UpNext.Insert(toIndex, track);
    }

    /// <summary>
    /// GitHub #85: removes the UpNext rows at <paramref name="indices"/> (any order). Rows,
    /// not tracks: the same track queued twice is two rows, removed only where selected.
    /// </summary>
    public void RemoveManyFromQueue(IEnumerable<int> indices)
    {
        var rows = indices.Where(i => i >= 0 && i < UpNext.Count).Distinct().OrderByDescending(i => i).ToList();
        if (rows.Count == 0) return;

        DebugLogger.Info(DebugLogger.Category.Queue, "RemoveManyFromQueue", $"count={rows.Count}");
        CancelAutoMixTransition("queue changed");
        MarkQueueChanged();
        RemoveFromRepeatCycle(rows.Select(i => UpNext[i]).ToList());
        // High → low so the lower indices stay valid.
        foreach (var i in rows)
            UpNext.RemoveAt(i);
    }

    /// <summary>
    /// Drops tracks removed from UpNext out of the Repeat All cycle too, or the next
    /// wrap brought them back. One entry per track given, last occurrence first: a
    /// pending track sits after any copy of it that already played this pass.
    /// </summary>
    private void RemoveFromRepeatCycle(IEnumerable<Track> removed)
    {
        if (_repeatCycleTracks.Count == 0) return;
        var pending = new Dictionary<Guid, int>();
        foreach (var t in removed)
            pending[t.Id] = pending.GetValueOrDefault(t.Id) + 1;
        var drop = new HashSet<int>();
        for (var i = _repeatCycleTracks.Count - 1; i >= 0; i--)
        {
            var id = _repeatCycleTracks[i].Id;
            if (pending.TryGetValue(id, out var n) && n > 0)
            {
                pending[id] = n - 1;
                drop.Add(i);
            }
        }
        if (drop.Count > 0)
            _repeatCycleTracks = _repeatCycleTracks.Where((_, i) => !drop.Contains(i)).ToList();
    }

    /// <summary>
    /// GitHub #85: moves the UpNext rows at <paramref name="indices"/> as one block to
    /// <paramref name="insertIndex"/>, an insertion index in the CURRENT queue (before the
    /// block is lifted out) — the same contract as PlaylistViewModel.ReorderBlock, but by
    /// row so a duplicated track moves only where it is selected. The block keeps its queue
    /// order. Returns the block's first row after the move, or -1 when nothing moved.
    /// </summary>
    public int MoveBlockInQueue(IReadOnlyCollection<int> indices, int insertIndex)
    {
        var rows = indices.Where(i => i >= 0 && i < UpNext.Count).Distinct().Order().ToList();
        if (rows.Count == 0) return -1;
        insertIndex = Math.Clamp(insertIndex, 0, UpNext.Count);

        // Where the block lands once lifted out: the non-block rows before insertIndex.
        var landAt = insertIndex - rows.Count(i => i < insertIndex);
        var contiguous = rows[^1] - rows[0] == rows.Count - 1;
        if (contiguous && landAt == rows[0]) return -1;

        CancelAutoMixTransition("queue changed");
        MarkQueueChanged();
        // Remove + Insert per block row (as MoveInQueue does) rather than ReplaceAll, so the
        // virtualized list keeps its realized rows, and the notification count scales with
        // the block, not with the queue.
        var block = rows.Select(i => UpNext[i]).ToList();
        for (var k = rows.Count - 1; k >= 0; k--)
            UpNext.RemoveAt(rows[k]);
        for (var k = 0; k < block.Count; k++)
            UpNext.Insert(landAt + k, block[k]);
        return landAt;
    }

    /// <summary>
    /// Plays the track at <paramref name="index"/> in UpNext, the way that many Next presses
    /// would: the playing song becomes the newest played one and the songs jumped over leave
    /// Up Next (with Keep Played Songs on they stay in the list, above the new song, as
    /// played). Shuffle, Repeat All's cycle and radio carry on — this used to restart the
    /// queue from the clicked row through ReplaceQueueAndPlay, which switched Shuffle off,
    /// cut Repeat All down to the rows from there on and ended radio (GitHub #134).
    /// </summary>
    public void PlayFromUpNextAt(int index)
    {
        if (index < 0 || index >= UpNext.Count) return;
        DebugLogger.Info(DebugLogger.Category.Playback, "PlayFromUpNextAt", $"index={index}, queueLen={UpNext.Count}");
        CancelAutoMixTransition("user skipped");
        MarkQueueChanged();

        var target = UpNext[index];
        _deferPlayedSync = true;
        try
        {
            // Not a song Clear Queue took out (GitHub #256: it came back as a played row).
            if (CurrentTrack != null && !_currentClearedFromQueue)
            {
                History.Insert(0, CurrentTrack);
                _queueHistoryDepth++;
            }
            if (KeepPlayedInQueue)
            {
                for (var i = 0; i < index; i++)
                {
                    History.Insert(0, UpNext[0]);
                    UpNext.RemoveAt(0);
                    _queueHistoryDepth++;
                }
                UpNext.RemoveAt(0);
            }
            else if (index == 0)
            {
                UpNext.RemoveAt(0);
            }
            else
            {
                UpNext.ReplaceAll(UpNext.Skip(index + 1).ToList());
            }
            TrimHistory();
        }
        finally { _deferPlayedSync = false; }
        SyncPlayedTracks();
        PlayTrack(target);
        RefillRadioIfNeeded();
    }

    /// <summary>
    /// Plays the track <paramref name="index"/> steps back in History (0 = most recent).
    /// The current track and every history entry skipped over go to the FRONT of UpNext
    /// in their original order, so after the jump the queue replays them in sequence —
    /// the same bookkeeping as <see cref="GoBackInQueue"/>, applied N deep at once
    /// (Cover Flow: clicking the −2 card).
    /// </summary>
    public void PlayFromHistoryAt(int index)
    {
        if (index < 0 || index >= History.Count) return;
        DebugLogger.Info(DebugLogger.Category.Playback, "PlayFromHistoryAt", $"index={index}, historyLen={History.Count}");
        CancelAutoMixTransition("user skipped");
        MarkQueueChanged();

        // Not a song Clear Queue took out (GitHub #256: it came back into the cleared queue).
        if (CurrentTrack != null && !_currentClearedFromQueue)
            UpNext.Insert(0, CurrentTrack);
        // What played after the target replays in the order it played: History[0] is the
        // most recent, so it goes back last, right before the current track. Each entry is
        // inserted at the front → [h(index-1), …, h1, h0, current, rest], as that many
        // Previous presses leave it. (Inserting h0 first at 0 put the newest song FIRST once
        // two or more were skipped.)
        for (var i = 0; i < index; i++)
            UpNext.Insert(0, History[i]);

        var target = History[index];
        // One PlayedTracks rebuild for the whole jump, not one per removed entry (each
        // rebuild re-creates the Queue panel's played rows).
        _deferPlayedSync = true;
        try
        {
            for (var i = index; i >= 0; i--)
                History.RemoveAt(i);
        }
        finally { _deferPlayedSync = false; }
        SyncPlayedTracks();
        _queueHistoryDepth = Math.Max(0, _queueHistoryDepth - (index + 1));
        PlayTrack(target);
    }

    /// <summary>
    /// Saves the current queue (now playing + up next) as a playlist via the
    /// unified Add to Playlist dialog.
    /// </summary>
    [RelayCommand]
    private async Task SaveQueueAsPlaylist()
    {
        if (_sidebar == null) return;
        var tracks = new List<Track>();
        if (CurrentTrack != null) tracks.Add(CurrentTrack);
        tracks.AddRange(UpNext);
        if (tracks.Count == 0) return;
        await _sidebar.OpenAddToPlaylistAsync(tracks);
    }

    // ── Queue state persistence ──────────────────────────────

    // One-shot resume target restored from the previous session: pressing Play
    // on the restored (stopped) track resumes where the user left off.
    private long _resumePositionMs = -1;
    private Guid _resumeTrackId;
    // The target above is the stopped song's, for Play (a restored session, a seek while
    // stopped, a stop after errors): a new queue drops it, even one that starts on that same
    // song (12-09: Play on its album started it mid-song). PlayFrom / a version switch set
    // their own start for the queue they begin, and keep it.
    private bool _resumeIsForPlay;

    /// <summary>
    /// The current song's listen was already scrobbled: set by the shell when the app closes
    /// past the scrobble point, saved in queue.json, and kept only when Play resumes that song
    /// where it was left (the same listen going on). Any other start, and a restart, clears it:
    /// a quit past half a long song and its last minutes the next day were two scrobbles.
    /// </summary>
    public bool CurrentListenScrobbled { get; set; }

    /// <summary>
    /// The song whose current listen was already counted as a play (CountPlay), saved in
    /// queue.json as <see cref="QueueState.CurrentPlayCounted"/>. Like the scrobble mark it is
    /// kept only when Play resumes the restored song where it was left: quit after the play
    /// counted and resumed the next day, the same listen was counted twice. Any other start of
    /// a song, and a restart, is a new listen. Held as the song's id so a current-song change
    /// that skips PlayTrackCore can't hand the mark to another song.
    /// </summary>
    private Guid? _countedListenTrackId;

    private bool CurrentListenCounted => _countedListenTrackId is { } id && CurrentTrack?.Id == id;

    // Serializes background queue snapshots so rapid track changes can't race
    // the temp-file rename in PersistenceService (latest snapshot wins).
    private readonly object _queueSaveLock = new();
    private Task _queueSaveChain = Task.CompletedTask;

    /// <summary>What a newer Noctis saved in queue.json that this build does not know, written
    /// back with every queue save (GitHub #230).</summary>
    private Dictionary<string, System.Text.Json.JsonElement>? _queueExtensionData;

    /// <summary>Saves the current queue state so it can be restored on next launch.</summary>
    public async Task SaveQueueStateAsync()
    {
        var state = new QueueState
        {
            CurrentTrackId = CurrentTrack?.Id,
            PositionSeconds = Position.TotalSeconds,
            UpNextIds = UpNext.Select(t => t.Id).ToList(),
            HistoryIds = History.Select(t => t.Id).ToList(),
            RepeatMode = RepeatMode,
            IsShuffleEnabled = IsShuffleEnabled,
            ExtensionData = _queueExtensionData,
            IsMuted = IsMuted,
            RepeatCycleIds = _repeatCycleTracks.Select(t => t.Id).ToList(),
            OriginalOrderIds = _originalQueue.Select(t => t.Id).ToList(),
            ExternalTrackPaths = BuildExternalTrackPaths(),
            CurrentClearedFromQueue = _currentClearedFromQueue && CurrentTrack != null,
            PlaySource = PlaySource,
            CurrentScrobbled = CurrentListenScrobbled && CurrentTrack != null,
            CurrentPlayCounted = CurrentListenCounted
        };
        // After the background snapshots already queued (SaveQueueStateInBackground): written
        // straight away, the shutdown's save could land first and the song start's snapshot after
        // it, so the next start resumed the song at 0:00 (seen in ScrobbleSettingsTests under load).
        Task save;
        lock (_queueSaveLock)
        {
            save = _queueSaveChain.ContinueWith(_ => _persistence.SaveQueueStateAsync(state), TaskScheduler.Default).Unwrap();
            _queueSaveChain = save.ContinueWith(_ => { }, TaskScheduler.Default);
        }
        await save;
    }

    /// <summary>
    /// GitHub #86: Id → file of every non-library track the snapshot references, so the
    /// next launch can re-read them (their Ids exist only in this session). Null when none.
    /// </summary>
    private Dictionary<Guid, string>? BuildExternalTrackPaths()
    {
        Dictionary<Guid, string>? map = null;
        void Add(Track? t)
        {
            if (t is not { IsExternal: true } || string.IsNullOrEmpty(t.FilePath)) return;
            (map ??= new Dictionary<Guid, string>())[t.Id] = t.FilePath;
        }
        Add(CurrentTrack);
        foreach (var t in UpNext) Add(t);
        foreach (var t in History) Add(t);
        foreach (var t in _repeatCycleTracks) Add(t);
        return map;
    }

    /// <summary>
    /// Fire-and-forget queue snapshot. The queue used to persist only during a
    /// graceful shutdown, so tray + OS-shutdown / task-kill exits lost it and
    /// the next launch had an empty playbar. Called on track change, pause and
    /// close-to-tray so a snapshot always exists.
    /// </summary>
    /// <summary>Flushes the debounced per-play library save immediately (call on shutdown).</summary>
    public async Task FlushPendingLibrarySaveAsync()
    {
        _librarySaveDebounce?.Dispose();
        _librarySaveDebounce = null;
        // Journal first: the journal wins over library.json on load, so it must be
        // at least as new as the full save below.
        await FlushPendingPlayStateAsync();
        // Shutdown still writes one full library.json so the JSON stays a complete,
        // downgrade-safe snapshot (an older app version reads it as before).
        await _library.SaveAsync();
    }

    public void SaveQueueStateInBackground()
    {
        QueueState state;
        try
        {
            state = new QueueState
            {
                CurrentTrackId = CurrentTrack?.Id,
                PositionSeconds = Position.TotalSeconds,
                UpNextIds = UpNext.Select(t => t.Id).ToList(),
                HistoryIds = History.Select(t => t.Id).ToList(),
                RepeatMode = RepeatMode,
                IsShuffleEnabled = IsShuffleEnabled,
                ExtensionData = _queueExtensionData,
                IsMuted = IsMuted,
                RepeatCycleIds = _repeatCycleTracks.Select(t => t.Id).ToList(),
                OriginalOrderIds = _originalQueue.Select(t => t.Id).ToList(),
                ExternalTrackPaths = BuildExternalTrackPaths(),
                CurrentClearedFromQueue = _currentClearedFromQueue && CurrentTrack != null,
                PlaySource = PlaySource,
                CurrentScrobbled = CurrentListenScrobbled && CurrentTrack != null,
                CurrentPlayCounted = CurrentListenCounted
            };
        }
        catch
        {
            // Queue mutated mid-snapshot (off-thread caller) — the next event
            // will snapshot again.
            return;
        }

        lock (_queueSaveLock)
        {
            _queueSaveChain = _queueSaveChain
                .ContinueWith(_ => _persistence.SaveQueueStateAsync(state), TaskScheduler.Default)
                .Unwrap()
                .ContinueWith(t =>
                {
                    if (t.IsFaulted && t.Exception?.GetBaseException() is { } ex)
                        DebugLog.Write("Queue", $"Queue snapshot failed: {ex.GetType().Name}: {ex.Message}");
                }, TaskScheduler.Default);
        }
    }

    /// <summary>Restores queue state from persistence. Called during app startup.</summary>
    public async Task RestoreQueueStateAsync()
    {
        var state = await _persistence.LoadQueueStateAsync();
        if (state == null) return;
        _queueExtensionData = state.ExtensionData;

        // GitHub #86: non-library tracks (dropped with "Import dropped files" off) are
        // unknown to the library, so they are re-read from their saved files.
        var external = await ResolveSavedExternalTracksAsync(state);
        ApplyQueueState(state, id => _library.GetTrackById(id) ?? external.GetValueOrDefault(id));
        _ = RefreshMissingMarksAsync(); // GitHub #154: songs whose file went while the app was closed
    }

    /// <summary>
    /// "Pick Up on Computer": makes the queue a phone sent this one, paused at its place (never
    /// started). False, and nothing touched, when the song it was playing is not in the library.
    /// Repeat, Shuffle and mute stay as they are here.
    /// </summary>
    public bool LoadPhoneHandoff(PhoneHandoff handoff)
    {
        var index = handoff.TrackIds.IndexOf(handoff.CurrentId);
        if (index < 0 || _library.GetTrackById(handoff.CurrentId) == null) return false;
        StopAndClear("phone handoff");
        ApplyQueueState(new QueueState
        {
            CurrentTrackId = handoff.CurrentId,
            PositionSeconds = handoff.PositionMs / 1000.0,
            HistoryIds = handoff.TrackIds.Take(index).Reverse().ToList(),
            UpNextIds = handoff.TrackIds.Skip(index + 1).ToList(),
            RepeatMode = RepeatMode,
            IsShuffleEnabled = IsShuffleEnabled,
            IsMuted = IsMuted,
        }, _library.GetTrackById);
        SaveQueueStateInBackground();
        return true;
    }

    /// <summary>Puts a saved queue in place: history, up next, the transport modes and the current
    /// track, loaded paused. <paramref name="resolve"/> finds a track by id (null: gone, skipped).</summary>
    private void ApplyQueueState(QueueState state, Func<Guid, Track?> resolve)
    {
        Track? Resolve(Guid id) => resolve(id);

        // Restore history
        var restoredHistory = new List<Track>();
        foreach (var id in state.HistoryIds)
        {
            var track = Resolve(id);
            if (track != null) restoredHistory.Add(track);
        }
        History.AddRange(restoredHistory);
        // Unknown which queue each entry came from: count them all as this queue's, so the
        // Repeat All fallback (no restored cycle) still replays them as it always did.
        _queueHistoryDepth = restoredHistory.Count;

        // Restore up-next
        var restoredUpNext = new List<Track>();
        foreach (var id in state.UpNextIds)
        {
            var track = Resolve(id);
            if (track != null) restoredUpNext.Add(track);
        }
        UpNext.AddRange(restoredUpNext);

        // Restore the transport modes. These were never persisted, so repeat and shuffle
        // silently reset to Off and the app un-muted on every restart.
        RepeatMode = state.RepeatMode;
        IsShuffleEnabled = state.IsShuffleEnabled;
        if (IsMuted != state.IsMuted)
            DebugLogger.Info(DebugLogger.Category.Playback, "Mute", $"muted={state.IsMuted}, source=restore");
        IsMuted = state.IsMuted;

        var restoredCycle = new List<Track>(state.RepeatCycleIds.Count);
        foreach (var id in state.RepeatCycleIds)
        {
            var track = Resolve(id);
            if (track != null) restoredCycle.Add(track);
        }
        _repeatCycleTracks = restoredCycle;

        // The Shuffle-off order (GitHub #110): without it, Shuffle off after a restart left
        // the queue scrambled.
        _originalQueue = state.IsShuffleEnabled
            ? state.OriginalOrderIds.Select(Resolve).OfType<Track>().ToList()
            : new List<Track>();

        // "Playing from …" (Discord 11-24): which songs it started is not saved, so every
        // restored song counts as from it.
        _playSourceTrackIds = null;
        PlaySource = state.PlaySource;

        // Restore current track (paused, not auto-playing)
        var usedUpNextFallback = false;
        if (state.CurrentTrackId.HasValue)
        {
            var track = Resolve(state.CurrentTrackId.Value);
            var positionSeconds = state.PositionSeconds;
            if (track == null && UpNext.Count > 0)
            {
                // Its file was moved or deleted since (GitHub #91): load the next queued
                // track from its start instead of leaving the island without a track.
                usedUpNextFallback = true;
                track = UpNext[0];
                UpNext.RemoveAt(0);
                positionSeconds = 0;
            }
            if (track != null)
            {
                CurrentTrack = track;
                LoadAlbumArt(track);
                Duration = track.Duration;
                DurationText = FormatTime(track.Duration);
                Position = TimeSpan.FromSeconds(positionSeconds);
                PositionFraction = Duration.TotalSeconds > 0
                    ? positionSeconds / Duration.TotalSeconds
                    : 0;
                PositionText = FormatTime(Position);
                RemainingTimeText = FormatTime(Duration > Position ? Duration - Position : TimeSpan.Zero);
                State = PlaybackState.Stopped; // user must press play

                // Pressing Play on this restored track resumes where the user
                // left off (consumed one-shot inside PlayTrack's seek chain).
                _resumePositionMs = (long)(positionSeconds * 1000);
                _resumeTrackId = track.Id;
                _resumeIsForPlay = true;
                CurrentListenScrobbled = state.CurrentScrobbled && !usedUpNextFallback;
                _countedListenTrackId = state.CurrentPlayCounted && !usedUpNextFallback ? track.Id : null;

                // Still off the queue after Clear Queue (GitHub #188): set after CurrentTrack,
                // whose change resets it. Not for the Up Next song that stood in for a lost one.
                if (state.CurrentClearedFromQueue && !usedUpNextFallback)
                    SetCurrentClearedFromQueue(true);

                // Ensure UI updates on UI thread
                Dispatcher.UIThread.Post(() =>
                {
                    OnPropertyChanged(nameof(CurrentTrack));
                    OnPropertyChanged(nameof(HasContent));
                }, DispatcherPriority.Render);
            }
        }

        DebugLogger.Info(DebugLogger.Category.Playback, "Queue.Restored",
            $"current={CurrentTrack?.Id.ToString() ?? (state.CurrentTrackId.HasValue ? "unresolved" : "none")}, " +
            $"savedPosSec={state.PositionSeconds:F1}, resumeMs={Interlocked.Read(ref _resumePositionMs)}, " +
            $"upNext={restoredUpNext.Count}/{state.UpNextIds.Count}, history={restoredHistory.Count}/{state.HistoryIds.Count}, " +
            $"cycle={restoredCycle.Count}/{state.RepeatCycleIds.Count}, upNextFallback={usedUpNextFallback}, " +
            $"shuffle={IsShuffleEnabled}, repeat={RepeatMode}, muted={IsMuted}");
    }

    /// <summary>
    /// Saved non-library tracks by their saved Id. A file that has since joined the library
    /// resolves to the library entry; otherwise it is re-read off the UI thread, keeping the
    /// saved Id so the Id lists (and Home's play log) still point at it. Missing files drop.
    /// </summary>
    private async Task<Dictionary<Guid, Track>> ResolveSavedExternalTracksAsync(QueueState state)
    {
        var result = new Dictionary<Guid, Track>();
        if (state.ExternalTrackPaths is not { Count: > 0 } saved) return result;

        var wanted = saved
            .Where(p => !string.IsNullOrWhiteSpace(p.Value) && _library.GetTrackById(p.Key) == null)
            .ToList();
        if (wanted.Count == 0) return result;

        // Path index snapshot here — _library.Tracks is mutated on the UI thread.
        var wantedPaths = new HashSet<string>(wanted.Select(p => p.Value), StringComparer.OrdinalIgnoreCase);
        var byPath = new Dictionary<string, Track>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in _library.Tracks)
            if (wantedPaths.Contains(t.FilePath))
                byPath[t.FilePath] = t;

        var metadata = _metadata;
        var persistence = _persistence;
        var resolved = await Task.Run(() =>
        {
            var list = new List<KeyValuePair<Guid, Track>>(wanted.Count);
            foreach (var (id, path) in wanted)
            {
                if (byPath.TryGetValue(path, out var libraryTrack))
                {
                    list.Add(new(id, libraryTrack));
                    continue;
                }
                if (metadata == null) continue;
                try
                {
                    var track = ExternalTrackReader.Read(metadata, persistence, path);
                    if (track == null) continue;
                    track.Id = id;
                    list.Add(new(id, track));
                }
                catch (Exception ex)
                {
                    // Type only: IO/tag exception messages carry the full path.
                    DebugLog.Write("Queue", $"External track restore failed for {Path.GetFileName(path)}: {ex.GetType().Name}");
                }
            }
            return list;
        });

        foreach (var (id, track) in resolved)
            result[id] = track;
        return result;
    }

    /// <summary>
    /// The non-library tracks the player currently holds (current, Up Next, History, repeat
    /// cycle) by Id. Lets Home's Last Played resolve dropped files the library cannot
    /// (GitHub #86) without touching the disk.
    /// </summary>
    public Dictionary<Guid, Track> GetExternalTracksById()
    {
        var map = new Dictionary<Guid, Track>();
        void Add(Track? t)
        {
            if (t is { IsExternal: true }) map.TryAdd(t.Id, t);
        }
        Add(CurrentTrack);
        foreach (var t in UpNext) Add(t);
        foreach (var t in History) Add(t);
        foreach (var t in _repeatCycleTracks) Add(t);
        return map;
    }

    // ── Volume property change handler ───────────────────────

    partial void OnVolumeChanged(int value)
    {
        // Fired on every drag pixel. VlcAudioPlayer feeds the value to its volume
        // ramp engine, which slews the applied gain in small paced steps —
        // real-time yet click-free (raw per-pixel session writes crackle).
        _audioPlayer.Volume = value;
        RefreshSignalPath();
    }

    partial void OnIsMutedChanged(bool value)
    {
        // Every writer (toggle, adjust, queue restore) reaches the audio player here; the
        // restore used to set only this property, so a saved mute showed Muted but played.
        _audioPlayer.IsMuted = value;
        RefreshSignalPath();
    }

    /// <summary>
    /// Flush the final volume to VLC immediately — call on slider drag-end
    /// so the exact value is applied without waiting for the trailing timer.
    /// </summary>
    public void CommitVolume() => _audioPlayer.CommitVolume();

    /// <summary>
    /// Unmute when the user actively adjusts volume (slider drag or wheel) —
    /// adjusting while muted means they want to hear the result.
    /// </summary>
    public void UnmuteForAdjust()
    {
        if (!IsMuted) return;
        IsMuted = false;
        DebugLogger.Info(DebugLogger.Category.Playback, "Mute", "muted=False, source=adjust");
    }

    /// <summary>
    /// The island's artist line: the playing track's credit as every artist line shows it
    /// (<see cref="Track.ArtistCreditDisplay"/>). A property of its own rather than a path through
    /// CurrentTrack, which broke mid-chain while nothing played and logged a warning at every
    /// startup; raised on a track change and when the display form flips (GitHub #187).
    /// </summary>
    public string CurrentArtistLine => CurrentTrack?.ArtistCreditDisplay ?? string.Empty;

    /// <summary>Re-reads <see cref="CurrentArtistLine"/> after "Show artists as written in the
    /// tags" flips (GitHub #187).</summary>
    public void NotifyArtistLineChanged() => OnPropertyChanged(nameof(CurrentArtistLine));

    partial void OnCurrentTrackChanged(Track? value)
    {
        OnPropertyChanged(nameof(HasContent));
        OnPropertyChanged(nameof(CurrentArtistLine));
        OnPropertyChanged(nameof(CanEditLyrics));
        ViewCurrentTrackAlbumCommand.NotifyCanExecuteChanged();
        RaisePlaySourceState();
        OnCurrentTrackChangedForBarActions();
        ResolveLyricsBackground();
        ResolveMusicVideo();
        ResolveChapters();
        // Re-apply ReplayGain so the new track's RG tags take effect. The
        // player already reads tags at Play() time, but settings or playback
        // path changes can leave us here without a Play() call.
        if (_settings != null)
            _audioPlayer.ApplyReplayGain(_settings.ReplayGainMode, _settings.ReplayGainPreampDb);
        // Nothing playing any more (stop / cleared queue): drop the last track's per-track
        // EQ preset, or switching the EQ back on would re-push it (GitHub #94).
        if (value == null)
            _settings?.ClearTrackEqPresetOverride();
        // Nothing playing: no music video audio either (the next PlayTrack re-decides).
        if (value == null && _musicVideoAudioPath != null)
        {
            _musicVideoAudioPath = null;
            RefreshMusicVideoAudio();
        }

        RefreshSignalPath();
        // The player applies ReplayGain / opens the output on a worker shortly
        // after Play(); refresh once more so applied-gain and output format are
        // accurate for the new track.
        DispatcherTimer.RunOnce(RefreshSignalPath, TimeSpan.FromMilliseconds(800));
    }

    // Keep the shared Track instances' now-playing flag in sync so flat track
    // lists (Folders/Songs) can highlight the current row via a style class.
    partial void OnCurrentTrackChanged(Track? oldValue, Track? newValue)
    {
        if (oldValue != null)
        {
            oldValue.IsNowPlaying = false;
            oldValue.IsCurrentlyPlaying = false;
        }
        if (newValue != null) newValue.IsNowPlaying = true;
        // A song change (hotkey, media key, API) while a disc is held ends the scratch
        // without its seek: the new song keeps its own start.
        if (_scratchActive && newValue?.Id != _scratchTrackId) AbortScratch("track changed");
        SyncNowPlayingFlags();
        OnCurrentTrackChangedForRows(oldValue, newValue);
        DebugLogger.Info(DebugLogger.Category.Playback, "CurrentTrack.Changed",
            $"old={oldValue?.Title ?? "<null>"} new={newValue?.Title ?? "<null>"}");
    }

    partial void OnStateChanged(PlaybackState value)
    {
        SyncNowPlayingFlags();
        // Playback starting again after the sleep fade ended it: back to the user's level.
        if (value == PlaybackState.Playing && (_playbackFadeHoldUntilPlay || _appliedPlaybackFadeGain != 1.0))
        {
            _playbackFadeHoldUntilPlay = false;
            UpdatePlaybackFade(ChannelMixProvider.RampMs);
        }
    }

    private Album? _flaggedAlbum;

    /// <summary>
    /// Album/single tiles (Albums grid, Home, Favorites, Artist page) show Pause on the
    /// item that is audibly playing and Play otherwise. The flags live on the shared
    /// model instances: Track.IsCurrentlyPlaying and the loaded track's Album
    /// (IsCurrent = loaded, IsNowPlaying = loaded and playing).
    /// </summary>
    private void SyncNowPlayingFlags()
    {
        var current = CurrentTrack;
        var playing = State == PlaybackState.Playing;
        if (current != null) current.IsCurrentlyPlaying = playing;

        var album = current != null && current.AlbumId != Guid.Empty ? _library.GetAlbumById(current.AlbumId) : null;
        if (_flaggedAlbum != null && !ReferenceEquals(_flaggedAlbum, album))
        {
            _flaggedAlbum.IsCurrent = false;
            _flaggedAlbum.IsNowPlaying = false;
        }
        if (album != null)
        {
            album.IsCurrent = true;
            album.IsNowPlaying = playing;
        }
        _flaggedAlbum = album;
    }

    /// <summary>
    /// Rebuild the quality badge + expanded chain (source → ReplayGain → EQ →
    /// crossfade → output). Called on track changes, output-mode changes and by
    /// Settings whenever an audio toggle is applied.
    /// </summary>
    public void RefreshSignalPath()
    {
        var track = CurrentTrack;
        if (track == null)
        {
            SignalPathStages = Array.Empty<SignalPathStage>();
            SignalPathQuality = "";
            return;
        }

        RefreshOutputDeviceName();

        var rgDb = _audioPlayer.ReplayGainAppliedDb;
        var rgMode = _settings?.ReplayGainMode ?? "Off";
        var rgOn = !string.Equals(rgMode, "Off", StringComparison.OrdinalIgnoreCase);
        // Enabled-but-flat is a true bypass in the player, so the master toggle alone
        // can't drive this: it made the stock "EQ on / Flat preset" install permanently
        // "Enhanced", hiding Lossless and Bit-perfect. Mirrors how rgOn below only
        // counts ReplayGain when it actually applies gain.
        var eqEnabled = _settings?.EqualizerEnabled ?? false;
        var eqOn = _audioPlayer.EqualizerActive;
        var soundCheckOn = _settings?.SoundCheckEnabled ?? false;
        var crossfadeOn = _settings?.CrossfadeEnabled ?? false;
        var exclusive = _audioPlayer.ExclusiveModeActive;
        var volumeUnity = Volume >= 100 && (track.VolumeAdjust == 0) && !IsMuted;

        var codec = !string.IsNullOrEmpty(track.CodecShortName)
            ? track.CodecShortName
            : Path.GetExtension(track.FilePath).TrimStart('.').ToUpperInvariant();
        var sourceDetail = codec;
        if (track.DsdRateLabel is { } dsd)
            sourceDetail += $" {dsd} (decoded to PCM)"; // DsdPcmInput: no native DSD output
        else if (track.BitsPerSample > 0 && track.SampleRate > 0)
            sourceDetail += $" {track.BitsPerSample}-bit / {track.SampleRate / 1000.0:0.#} kHz";
        else if (track.SampleRate > 0)
            sourceDetail += $" {track.SampleRate / 1000.0:0.#} kHz";
        if (!track.IsLossless && track.Bitrate > 0)
            sourceDetail += $" ({track.Bitrate} kbps)";
        // Music video audio: the source is the clip, not the song file these tags describe.
        var clip = IsPlayingMusicVideoAudio ? _musicVideoAudioPath : null;
        if (clip != null)
            sourceDetail = $"Music video audio ({Path.GetExtension(clip).TrimStart('.').ToUpperInvariant()})";
        var lossless = track.IsLossless && clip == null;

        var rgDetail = !rgOn
            ? "Off"
            : Math.Abs(rgDb) > 0.01
                ? $"{rgMode} — {rgDb:+0.0;-0.0} dB"
                : $"{rgMode} — no tags (bypass)";

        // Index 0 is the Custom curve; a user preset rides it under its own name (GitHub #95).
        var eqName = _settings?.SelectedEqPresetName;
        var eqDetail = !eqEnabled
            ? "Off"
            : eqOn
                ? (_settings?.SelectedEqPresetIndex == 0 && (string.IsNullOrEmpty(eqName) || eqName == SettingsViewModel.EqPresetNames[0])
                    ? "Parametric (custom)"
                    : eqName ?? "On")
                : "Flat — bypass";

        var crossfadeDetail = crossfadeOn
            ? $"{_settings?.CrossfadeDuration ?? 6:0.#} s"
            : GaplessEnabled ? "Off (gapless)" : "Off";

        SignalPathStages = new[]
        {
            new SignalPathStage("Source", sourceDetail, true),
            new SignalPathStage("ReplayGain", rgDetail, rgOn),
            new SignalPathStage("Equalizer", eqDetail, eqOn),
            new SignalPathStage("Sound Check", soundCheckOn ? "On (loudness normalization)" : "Off", soundCheckOn),
            new SignalPathStage("Crossfade", crossfadeDetail, crossfadeOn),
            new SignalPathStage("Volume", volumeUnity ? "100% (unity)" : IsMuted ? "Muted" : $"{Volume}%", !volumeUnity),
            new SignalPathStage("Output", _audioPlayer.OutputDescription, true),
        };

        var dspActive = (rgOn && Math.Abs(rgDb) > 0.01) || eqOn || soundCheckOn || crossfadeOn;
        if (exclusive && !_audioPlayer.ExclusiveRateConverted && !dspActive && volumeUnity)
        {
            SignalPathQuality = "Bit-perfect";
            SignalPathColor = "#B197FC"; // violet — untouched samples reach the DAC
        }
        else if (lossless && !dspActive)
        {
            SignalPathQuality = track.IsHiResLossless ? "Hi-Res Lossless" : "Lossless";
            SignalPathColor = "#4ADE80"; // green
        }
        else if (lossless)
        {
            SignalPathQuality = "Enhanced";
            SignalPathColor = "#60A5FA"; // blue — lossless source with DSP applied
        }
        else
        {
            SignalPathQuality = dspActive ? "Lossy · Enhanced" : "Lossy";
            SignalPathColor = "#9CA3AF"; // gray
        }
    }

    private int _outputDeviceNameStamp;

    /// <summary>
    /// Reads the output device's name again (a song started, the device was changed in Settings,
    /// or the pointer came to rest on the volume button: Windows' default device can change at
    /// any time). The system query runs off the UI thread; the newest answer wins.
    /// </summary>
    public void RefreshOutputDeviceName()
    {
        var stamp = ++_outputDeviceNameStamp;
        _ = Task.Run(() =>
        {
            string? name = null;
            try { name = _audioPlayer.OutputDeviceName; }
            catch (Exception ex) { Debug.WriteLine($"[Player] output device name failed: {ex.Message}"); }
            Dispatcher.UIThread.Post(() =>
            {
                if (stamp == _outputDeviceNameStamp) OutputDeviceName = name ?? "";
            });
        });
    }

    partial void OnPositionFractionChanged(double value)
    {
        if (!_isSeeking || CurrentTrack == null || Duration <= TimeSpan.Zero)
            return;

        value = Math.Clamp(value, 0.0, 1.0);
        var target = TimeSpan.FromTicks((long)(Duration.Ticks * value));
        var remaining = Duration - target;
        if (remaining < TimeSpan.Zero) remaining = TimeSpan.Zero;

        // During dragging we only update UI. The actual seek is committed once on release.
        Position = target;
        PositionText = FormatTime(target);
        RemainingTimeText = FormatTime(remaining);
        _pendingSeekTarget = target;
        _hasPendingSeekTarget = true;
    }

    /// <summary>Call when the user starts dragging the seek slider.</summary>
    public void BeginSeek()
    {
        // Cancel any pending debounce seek from the previous EndSeek so it cannot
        // fire mid-drag and send a stale position to VLC while the user is still dragging.
        _seekDebounceTimer?.Dispose();
        _seekDebounceTimer = null;
        _isSeeking = true;
        _hasPendingSeekTarget = false;
        _pendingSeekTarget = TimeSpan.Zero;
    }

    /// <summary>Call when the user releases the seek slider.  Idempotent — safe to call multiple times.</summary>
    public void EndSeek()
    {
        if (!_isSeeking) return; // already ended — prevent duplicate seeks
        _isSeeking = false;
        RearmPrepareAfterSeek();

        if (CurrentTrack == null || Duration <= TimeSpan.Zero)
            return;

        // A seek gesture that never moved the slider value is not a real seek — the
        // user pressed and released on the slider's empty hit-area (the band above or
        // below the thin track) without landing on it. Committing here would seek to
        // the current position and audibly restart playback from there, so ignore it.
        if (!_hasPendingSeekTarget)
            return;

        var target = _pendingSeekTarget;
        _hasPendingSeekTarget = false;

        // Update UI immediately so the slider stays where the user clicked
        _lastSeekTime = DateTime.UtcNow;
        _lastCommittedSeekTarget = target;

        // Debounce: if the user clicks again within SeekDebounceMs, cancel
        // the previous seek and only send the latest position to VLC.
        // This prevents hammering VLC with rapid seeks that cause audio crackling.
        DebugLogger.Info(DebugLogger.Category.Playback, "EndSeek", $"targetMs={target.TotalMilliseconds:F0}, debounce={SeekDebounceMs}ms");
        _seekDebounceTimer?.Dispose();
        _seekDebounceTimer = null;
        if (DeferSeekWhileStopped(target))
        {
            Seeked?.Invoke(this, target);
            return;
        }
        _seekDebounceTimer = new System.Threading.Timer(_ =>
        {
            DebugLogger.Info(DebugLogger.Category.Playback, "SeekDebounce.Fire", $"targetMs={target.TotalMilliseconds:F0}");
            _audioPlayer.Seek(target);
            Dispatcher.UIThread.Post(() => Seeked?.Invoke(this, target));
        }, null, SeekDebounceMs, Timeout.Infinite);
    }

    /// <summary>
    /// A committed seek cancels the player's prepared/staged next track
    /// (Seek → CancelPreparedNext), but the drag paths never re-armed the prepare
    /// latch — so a seek inside the prepare window left the transition with
    /// "no prepared standby" and an audible cold fallback. Re-arm: the next
    /// position tick re-prepares (a no-op duplicate if the standby survived).
    /// </summary>
    private void RearmPrepareAfterSeek()
    {
        if (_autoMixAdvanceQueued) return;
        _autoMixPreparedTrackId = Guid.Empty;
        _autoMixPreparedSnapshot = null;
    }

    // ── Disc scratching (Settings → Player → Disc Scratching) ──
    // The disc on the lyrics page / Sleeve mini player is grabbed and turned by hand. It rides
    // the timeline-drag protocol (IsSeeking: Position, the time labels and the lyrics follow the
    // hand, position ticks from the engine are ignored) with two differences. The engine is
    // paused underneath while a PLAYING track is held — a held record is silent, and a paused
    // engine can never reach the track end mid-scratch — while the UI stays "playing", so the
    // play button, Discord and the media overlay do not flicker. And the release seeks at once
    // (no debounce), then resumes, so nothing of the old position is heard.

    private bool _scratchActive;
    private bool _scratchHeldEngine;
    private Guid _scratchTrackId;
    private long _scratchSessionId;
    private TimeSpan _scratchOrigin;

    /// <summary>True while a disc is held (between <see cref="BeginScratch"/> and <see cref="EndScratch"/>).</summary>
    public bool IsScratching => _scratchActive;

    public bool BeginScratch()
    {
        if (_scratchActive) return true;
        if (CurrentTrack == null || Duration <= TimeSpan.Zero) return false;

        BeginSeek();
        _scratchActive = true;
        _scratchTrackId = CurrentTrack.Id;
        _scratchSessionId = _audioPlayer.CurrentSessionId;
        _scratchOrigin = Position;
        if (State == PlaybackState.Playing)
        {
            CancelAutoMixTransition("disc scratch");
            _audioPlayer.Pause();
            _scratchHeldEngine = true;
        }
        DebugLogger.Info(DebugLogger.Category.Playback, "Scratch.Begin",
            $"originMs={_scratchOrigin.TotalMilliseconds:F0}, state={State}, track={CurrentTrack.Id}");
        return true;
    }

    public double ScratchTo(double degrees)
    {
        if (!_scratchActive || CurrentTrack == null || Duration <= TimeSpan.Zero || !double.IsFinite(degrees))
            return 0;
        var target = DiscScratch.TargetFor(_scratchOrigin, degrees, Duration);
        // The timeline drag's setter: Position, the labels and the pending target follow.
        PositionFraction = Math.Clamp(target.Ticks / (double)Duration.Ticks, 0.0, 1.0);
        return DiscScratch.DegreesFor(target - _scratchOrigin);
    }

    public void EndScratch()
    {
        if (!_scratchActive) return;
        var resume = _scratchHeldEngine;
        var moved = _hasPendingSeekTarget;
        var target = _pendingSeekTarget;
        var sameSession = _audioPlayer.CurrentSessionId == _scratchSessionId && CurrentTrack?.Id == _scratchTrackId;
        _scratchActive = false;
        _scratchHeldEngine = false;
        _isSeeking = false;
        _hasPendingSeekTarget = false;
        RearmPrepareAfterSeek();

        DebugLogger.Info(DebugLogger.Category.Playback, "Scratch.End",
            $"targetMs={target.TotalMilliseconds:F0}, moved={moved}, resume={resume}, sameSession={sameSession}, state={State}");
        if (!sameSession) return;
        if (moved) SeekTo(target);
        // Resume only what the scratch paused, and only if nobody paused it meanwhile.
        if (resume && State == PlaybackState.Playing) _audioPlayer.Resume();
    }

    /// <summary>Drops a scratch without its seek or resume (the song changed under it).</summary>
    private void AbortScratch(string reason)
    {
        _scratchActive = false;
        _scratchHeldEngine = false;
        _isSeeking = false;
        _hasPendingSeekTarget = false;
        DebugLogger.Info(DebugLogger.Category.Playback, "Scratch.Abort", reason);
    }

    // ── Private helpers ──────────────────────────────────────

    /// <summary>Debounces the per-play library save (play count / LastPlayed persistence).</summary>
    private System.Threading.Timer? _librarySaveDebounce;
    private const int LibrarySaveDebounceMs = 5000;

    // Tracks whose play state (play count / LastPlayed / saved position) changed
    // since the last save. The debounce timer flushes them as journal rows in
    // library.db instead of re-serializing the whole library.json per play.
    private readonly HashSet<Track> _pendingPlayStateSaves = new();

    private void MarkPlayStateDirty(Track? track)
    {
        // A non-library track has no library row: journaling it only left orphan
        // user-state rows in library.db under its per-session Id (GitHub #86).
        if (track == null || track.IsExternal) return;
        lock (_pendingPlayStateSaves)
            _pendingPlayStateSaves.Add(track);
    }

    /// <summary>Writes the accumulated play-state changes as user-state journal rows
    /// (shutdown calls it before its slow steps; see MainWindowViewModel.ShutdownAsync).</summary>
    public async Task FlushPendingPlayStateAsync()
    {
        List<Track> pending;
        lock (_pendingPlayStateSaves)
        {
            if (_pendingPlayStateSaves.Count == 0) return;
            pending = _pendingPlayStateSaves.ToList();
            _pendingPlayStateSaves.Clear();
        }
        await _library.SaveTrackUserStateAsync(pending);
    }

    // Persist play count/LastPlayed with a debounce: rapid skips coalesce
    // into a single write. Only the changed tracks' journal rows are written
    // (library.db) — not the whole library.json.
    private void ScheduleLibrarySave()
    {
        _librarySaveDebounce?.Dispose();
        _librarySaveDebounce = new System.Threading.Timer(
            _ => _ = FlushPendingPlayStateAsync(), null, LibrarySaveDebounceMs, System.Threading.Timeout.Infinite);
    }

    // ── Counting a play (GitHub #101) ──
    // With Settings → Playback → "Count a play after" above Immediately, PlayTrack leaves the
    // play uncounted and the position ticks add up what is actually heard; the play counts
    // once that reaches the chosen share of the song. UI thread only.
    private bool _playCountPending;
    private TimeSpan _listenedTime;
    private TimeSpan _listenAnchor;
    private DateTime _listenAnchorSeekTime;
    // A bigger forward step between two ticks is a jump (a seek, a stall), not listening.
    private const double MaxListenStepSeconds = 2;

    private void CountPlay(Track track)
    {
        _countedListenTrackId = track.Id;
        track.PlayCount++;
        track.LastPlayed = DateTime.UtcNow;
        // The queue can hold a pre-reload copy (a rescan of a changed file builds a new Track,
        // LibraryService.CopyMutableTrackState). Count on the library's own too: the journal
        // writes the library instance, so the play was lost, and library views never saw it.
        var libraryTrack = track.IsExternal ? null : _library.GetTrackById(track.Id);
        if (libraryTrack != null && !ReferenceEquals(libraryTrack, track))
        {
            libraryTrack.PlayCount++;
            libraryTrack.LastPlayed = track.LastPlayed;
            track = libraryTrack;
        }
        MarkPlayStateDirty(track);
        // Statistics › Top Playlists: a song of the playlist the queue was started from.
        if (PlaylistSourceOf(track) is { } playlist)
            _playHistory?.RecordPlay(track, playlist.Id, playlist.Name);
        else
            _playHistory?.RecordPlay(track);
        PlayCounted?.Invoke(this, track);
    }

    /// <summary>
    /// Adds what was heard since the previous tick and counts a pending play once that
    /// reaches the threshold. The song start and every seek set _lastSeekTime and
    /// _lastCommittedSeekTarget, so the first tick after either re-anchors at that target:
    /// a seek is never listening, and a mid-song start counts only from where it began.
    /// </summary>
    private void AccumulateListenedTime(TimeSpan position, TimeSpan duration)
    {
        if (!_playCountPending || CurrentTrack == null) return;
        if (_listenAnchorSeekTime != _lastSeekTime)
        {
            _listenAnchorSeekTime = _lastSeekTime;
            _listenAnchor = _lastCommittedSeekTarget;
        }
        var step = position - _listenAnchor;
        _listenAnchor = position;
        if (State == PlaybackState.Playing && step > TimeSpan.Zero
            && step.TotalSeconds <= MaxListenStepSeconds * Math.Max(1.0, PlaybackRate))
            _listenedTime += step;

        // Read per tick: a change of the setting applies to the rest of this play.
        var percent = _settings?.PlayCountThresholdPercent ?? 0;
        if (duration > TimeSpan.Zero && _listenedTime.TotalSeconds < duration.TotalSeconds * percent / 100.0)
            return;
        _playCountPending = false;
        CountPlay(CurrentTrack);
        ScheduleLibrarySave();
    }

    /// <summary>Starts <paramref name="track"/>; its file was found just now (see <see cref="PlayTrack"/>).</summary>
    private void PlayTrackCore(Track track)
    {
        var playTrackStart = Stopwatch.GetTimestamp();
        var listenScrobbled = CurrentListenScrobbled;
        var listenCounted = CurrentListenCounted;
        _seekDebounceTimer?.Dispose();
        _seekDebounceTimer = null;
        CancelNaturalEndFallback();
        _hasPendingSeekTarget = false;
        _autoMixAdvanceQueued = false;
        _autoMixPreparedTrackId = Guid.Empty;
        _autoMixCommitGuardUntilUtc = DateTime.UtcNow.AddSeconds(2);
        // A staged next song must start on exactly the path it was staged with (below).
        var prepared = _autoMixPreparedSnapshot;
        _autoMixPreparedSnapshot = null;

        RecordSkipOnReplace();

        // Save playback position for the outgoing track if it has RememberPlaybackPosition
        if (CurrentTrack?.RememberPlaybackPosition == true)
        {
            CurrentTrack.SavedPositionMs = (long)Position.TotalMilliseconds;
            MarkPlayStateDirty(CurrentTrack);
        }

        CurrentTrack = track;
        LoadAlbumArt(track);
        Duration = track.Duration;
        DurationText = FormatTime(track.Duration);
        RemainingTimeText = FormatTime(track.Duration);
        Position = TimeSpan.Zero;
        PositionFraction = 0;
        PositionText = "0:00";

        // Arm the seek-settle guard so stale VLC position callbacks from the
        // previous track are rejected (same mechanism used after user seeks).
        _lastSeekTime = DateTime.UtcNow;
        _lastCommittedSeekTarget = TimeSpan.Zero;

        State = PlaybackState.Playing;
        MarkRecentlyPlayed(track);

        // Apply per-track volume adjustment
        _audioPlayer.VolumeAdjust = track.VolumeAdjust;

        // Music video audio: decided here, once per song start. A staged next song keeps the
        // choice it was staged with (a clip: that exact path); a lyric-authoring request only
        // covers its own song. Before the start position: Skip Silence measured the song file.
        if (_originalAudioTrackId != track.Id) _originalAudioTrackId = Guid.Empty;
        var playPath = prepared != null && prepared.TrackId == track.Id && prepared.PlayPath != null
            ? (string.Equals(prepared.PlayPath, prepared.FilePath, StringComparison.Ordinal) ? track.FilePath : prepared.PlayPath)
            : ResolvePlayPath(track, _resolvedMusicVideoPath);
        var silenceStartMs = string.Equals(playPath, track.FilePath, StringComparison.Ordinal) ? SilenceStartMs(track) : 0;

        // Set pending seek position BEFORE Play() so VlcAudioPlayer applies it
        // inside PlayInternal after the media is loaded (avoids race condition).
        long seekMs = -1;
        var seekSource = "none";
        var autoMixStartMs = Interlocked.Exchange(ref _pendingAutoMixNextStartMs, -1);
        // One-shot: any track change consumes the restored-session resume target.
        var resumeMs = Interlocked.Exchange(ref _resumePositionMs, -1);
        if (autoMixStartMs > 0 && TimeSpan.FromMilliseconds(autoMixStartMs) < track.Duration)
        {
            seekMs = autoMixStartMs;
            seekSource = "automix";
        }
        else if (resumeMs > 0 && track.Id == _resumeTrackId
                 && TimeSpan.FromMilliseconds(resumeMs) < track.Duration)
        {
            seekMs = resumeMs;
            seekSource = "restore";
        }
        else if (track.StartTimeMs > 0 && TimeSpan.FromMilliseconds(track.StartTimeMs) < track.Duration)
        {
            seekMs = track.StartTimeMs;
            seekSource = "startTime";
        }
        else if (silenceStartMs > 0 && TimeSpan.FromMilliseconds(silenceStartMs) < track.Duration)
        {
            seekMs = silenceStartMs;
            seekSource = "silence";
        }
        else if (track.RememberPlaybackPosition && track.SavedPositionMs > 0
                 && TimeSpan.FromMilliseconds(track.SavedPositionMs) < track.Duration)
        {
            seekMs = track.SavedPositionMs;
            seekSource = "savedPosition";
        }
        _audioPlayer.PendingSeekMs = seekMs;
        // Logged here rather than on entry so it can say which start position won.
        DebugLogger.Info(DebugLogger.Category.Playback, "PlayTrack",
            $"title={track.Title}, id={track.Id}, duration={track.Duration}, seekMs={seekMs}, seekSource={seekSource}");

        if (seekMs > 0)
        {
            var seekPos = TimeSpan.FromMilliseconds(seekMs);
            Position = seekPos;
            PositionText = FormatTime(seekPos);
            _lastCommittedSeekTarget = seekPos;
            PositionFraction = track.Duration.TotalSeconds > 0
                ? seekPos.TotalSeconds / track.Duration.TotalSeconds
                : 0;
        }

        _musicVideoAudioPath = string.Equals(playPath, track.FilePath, StringComparison.Ordinal) ? null : playPath;
        MusicVideoAudioLengthDiffers = false;

        // Only the restored song resumed where it was left goes on with its listen.
        CurrentListenScrobbled = listenScrobbled && seekSource == "restore";

        // Update play count and last played time — now, or once enough of the song has
        // been heard (GitHub #101, AccumulateListenedTime). A song with no known length
        // can't be measured against, so it counts now as before. A listen already counted
        // before the last quit, resumed where it was left, is not counted again.
        var resumesCountedListen = listenCounted && seekSource == "restore";
        _countedListenTrackId = resumesCountedListen ? track.Id : null;
        _listenedTime = TimeSpan.Zero;
        _playCountPending = !resumesCountedListen
            && (_settings?.PlayCountThresholdPercent ?? 0) > 0 && track.Duration > TimeSpan.Zero;
        if (!_playCountPending && !resumesCountedListen)
            CountPlay(track);

        _sessionBeforeLastPlay = _audioPlayer.CurrentSessionId;
        if (_musicVideoAudioPath == null)
            _audioPlayer.Play(track.FilePath);
        else
            _audioPlayer.Play(_musicVideoAudioPath, track.FilePath);
        RefreshMusicVideoAudio();
        OnSilenceTrackStarted(track, seekSource);

        // Apply per-track EQ preset (or restore global)
        _settings?.ApplyEqPresetByName(
            string.IsNullOrEmpty(track.EqPreset) ? null : track.EqPreset);

        // Ensure UI updates happen on UI thread and force property re-evaluation
        Dispatcher.UIThread.Post(() =>
        {
            OnPropertyChanged(nameof(CurrentTrack));
            OnPropertyChanged(nameof(HasContent));
        }, DispatcherPriority.Render);

        // Fire event to notify that a new track started
        TrackStarted?.Invoke(this, track);

        ScheduleLibrarySave();

        // Keep the on-disk queue snapshot current so a non-graceful exit
        // (tray + OS shutdown, task kill) still restores this session.
        SaveQueueStateInBackground();
        UiStallWatchdog.ReportIfSlow("PlayTrack", playTrackStart);
    }

    private enum QueueAdvanceReason
    {
        Natural,
        AutoMix,
        UserSkip,
        Previous,
        Error
    }

    private void AdvanceQueue(QueueAdvanceReason reason = QueueAdvanceReason.Natural)
    {
        // Re-entrancy guard — if TrackEnded fires twice (VLC race), ignore the second.
        if (_isAdvancingQueue)
        {
            DebugLogger.Warn(DebugLogger.Category.Playback, "AdvanceQueue.Reentrant", $"reason={reason}");
            return;
        }
        _isAdvancingQueue = true;
        _endingByPlayback = reason is QueueAdvanceReason.Natural or QueueAdvanceReason.AutoMix or QueueAdvanceReason.Error;
        try
        {
            AdvanceQueueCore(reason);
        }
        finally
        {
            _isAdvancingQueue = false;
            _endingByPlayback = false;
        }
    }

    /// <summary>True while the queue moves on by itself (the song ended, AutoMix, a playback
    /// error): the song being left was not skipped. See <see cref="RecordSkipOnReplace"/>.</summary>
    private bool _endingByPlayback;

    /// <summary>
    /// A song the user leaves in its first half is a skip in the play log, however they left
    /// it: Next (which marks it itself), Previous, or picking another song. Only Next marked it
    /// before, so with "Count a play after: Immediately" a double-click on another song left the
    /// first one a full play: on the owner's main profile 2,655 of 4,800 logged plays were cut
    /// off within 30 s (10-09). Not when the song ended by itself, failed, or was stopped, and
    /// not for a play that isn't counted yet (it has no log event, GitHub #101).
    /// </summary>
    /// <summary>Set while <see cref="SwitchToVersion"/> replaces the playing song.</summary>
    private bool _switchingVersion;

    private void RecordSkipOnReplace()
    {
        if (_endingByPlayback || _switchingVersion || CurrentTrack is not { } leaving || _playCountPending) return;
        if (State is not (PlaybackState.Playing or PlaybackState.Paused)) return;
        if (PositionFraction >= 0.5) return;
        _playHistory?.RecordSkip(leaving);
    }

    private bool _allowExplicitContent = true;

    /// <summary>
    /// Explicit tracks taken OUT of UpNext while the filter is off, each with the track
    /// that followed it at the time, so turning the filter back on can put them back where
    /// they were (or at the end if that neighbour has since played). Removing without
    /// parking made the toggle one-way: off pruned the queue, on brought nothing back.
    /// Cleared whenever the queue is replaced or cleared — parked tracks belong to the
    /// queue they were parked from.
    /// </summary>
    private readonly List<(Track Track, Track? Successor)> _parkedExplicit = new();

    /// <summary>
    /// Settings → Explicit Content. On (default): no effect. Off: explicit tracks are a
    /// PLAYBACK filter — parked out of the queue the moment the switch flips (and restored
    /// when it flips back), skipped on queue advance, left out of shuffle / Autoplay /
    /// Radio, never pre-rolled for a gapless or AutoMix handoff. Not a library filter: a
    /// track the user plays directly (click, Play Now) still plays, since that is a
    /// deliberate act.
    /// </summary>
    public bool AllowExplicitContent
    {
        get => _allowExplicitContent;
        set
        {
            if (_allowExplicitContent == value) return;
            _allowExplicitContent = value;
            if (value) RestoreParkedExplicit();
            else PruneBlockedExplicit(wholeQueue: true);
        }
    }

    /// <summary>True when the filter is on and this track must not start on its own.</summary>
    private bool IsBlockedExplicit(Track track) => track.IsExplicit && !_allowExplicitContent;

    /// <summary>Library tracks eligible for automatic selection (Autoplay, Radio, library shuffle).</summary>
    private IEnumerable<Track> PlayableLibraryTracks()
        => _allowExplicitContent ? _library.Tracks : _library.Tracks.Where(t => !t.IsExplicit);

    /// <summary>
    /// Takes blocked explicit tracks out of UpNext. <paramref name="wholeQueue"/> (the
    /// switch flipping off, or a fresh shuffle order) PARKS every explicit track with its
    /// following non-explicit neighbour so <see cref="RestoreParkedExplicit"/> can undo it.
    /// The head-only form (an advance or pre-roll about to pick UpNext[0]) drops the
    /// leading run outright: those are tracks the queue is moving past, exactly like a
    /// played track, so they do not come back. Nothing removed here plays or enters History.
    /// </summary>
    private void PruneBlockedExplicit(bool wholeQueue = false)
    {
        if (_allowExplicitContent || UpNext.Count == 0) return;

        int removed = 0;
        if (wholeQueue)
        {
            var kept = new List<Track>(UpNext.Count);
            var pendingParked = new List<Track>();
            foreach (var t in UpNext)
            {
                if (t.IsExplicit)
                {
                    pendingParked.Add(t);
                    continue;
                }
                // The first clean track after a run of explicit ones is the anchor for all of them.
                foreach (var p in pendingParked) _parkedExplicit.Add((p, t));
                pendingParked.Clear();
                kept.Add(t);
            }
            foreach (var p in pendingParked) _parkedExplicit.Add((p, null)); // trailing: restore at the end
            removed = UpNext.Count - kept.Count;
            if (removed > 0) UpNext.ReplaceAll(kept);
        }
        else
        {
            while (UpNext.Count > 0 && UpNext[0].IsExplicit)
            {
                UpNext.RemoveAt(0);
                removed++;
            }
        }

        if (removed > 0)
        {
            MarkQueueChanged();
            DebugLogger.Info(DebugLogger.Category.Queue, "ExplicitFilter.Pruned",
                $"removed={removed}, wholeQueue={wholeQueue}, parked={_parkedExplicit.Count}, queueCount={UpNext.Count}");
        }
    }

    /// <summary>
    /// Puts parked explicit tracks back: in front of their remembered neighbour when it is
    /// still queued, otherwise at the end (the neighbour has played, so the slot is gone).
    /// A parked track the user has meanwhile re-queued by hand is not added twice.
    /// </summary>
    private void RestoreParkedExplicit()
    {
        if (_parkedExplicit.Count == 0) return;

        int restored = 0;
        foreach (var (track, successor) in _parkedExplicit)
        {
            if (UpNext.Any(t => t.Id == track.Id)) continue;
            var index = successor == null ? -1 : IndexOfTrack(successor);
            if (index < 0) UpNext.Add(track);
            else UpNext.Insert(index, track);
            restored++;
        }
        _parkedExplicit.Clear();

        if (restored > 0)
        {
            MarkQueueChanged();
            DebugLogger.Info(DebugLogger.Category.Queue, "ExplicitFilter.Restored",
                $"restored={restored}, queueCount={UpNext.Count}");
        }

        int IndexOfTrack(Track t)
        {
            for (int i = 0; i < UpNext.Count; i++)
                if (UpNext[i].Id == t.Id) return i;
            return -1;
        }
    }

    private void AdvanceQueueCore(QueueAdvanceReason reason)
    {
        if (reason is QueueAdvanceReason.UserSkip or QueueAdvanceReason.Previous or QueueAdvanceReason.Error)
            CancelAutoMixTransition(reason == QueueAdvanceReason.Error ? "playback error" : "user skipped");

        // "Stop after current track": when the track ends naturally, halt here
        // instead of advancing. Queue and current track stay intact so PlayPause
        // resumes from a sensible state. User skips bypass and clear the flag.
        if (StopAfterCurrentTrack && reason is QueueAdvanceReason.Natural or QueueAdvanceReason.AutoMix)
        {
            // TryAdvanceForAutoMix has already armed the crossfade and stashed the *next*
            // track's planned entry offset in _pendingAutoMixNextStartMs. Returning without
            // clearing it left that offset for the next PlayTrack to consume — pressing
            // Play afterwards restarted the current track at the following track's entry
            // point instead of from where it stopped.
            CancelAutoMixTransition("stop after current track");
            // The end-of-track fade reached silence: keep it until playback starts again
            // (clearing the flag below would otherwise lift it over the stopped output).
            if (SleepTimerFadeSeconds > 0)
                _playbackFadeHoldUntilPlay = true;
            StopAfterCurrentTrack = false;
            // Stop the engine too, as the end of the queue does: without it the output
            // stayed open, and in Exclusive Mode the device stayed locked all night.
            _audioPlayer.Stop();
            State = PlaybackState.Stopped;
            DebugLogger.Info(DebugLogger.Category.Playback, "SleepTimer.StoppedAfterTrack",
                $"track={CurrentTrack?.Title}");
            return;
        }
        if (StopAfterCurrentTrack && reason is QueueAdvanceReason.UserSkip or QueueAdvanceReason.Previous)
            StopAfterCurrentTrack = false;

        // Handle repeat one mode — replay via PlayTrack() so PlayCount is
        // incremented, TrackStarted fires, and all state updates properly.
        // Only on natural end: an explicit Next/Previous must still advance,
        // otherwise the user is stuck on the repeating track. Except when there is nothing
        // to advance to because Clear Queue left only this song (GitHub #175).
        if (RepeatMode == RepeatMode.One && CurrentTrack != null &&
            (reason is QueueAdvanceReason.Natural or QueueAdvanceReason.AutoMix ||
             (reason == QueueAdvanceReason.UserSkip && _currentClearedFromQueue && UpNext.Count == 0)))
        {
            PlayTrack(CurrentTrack);
            return;
        }

        // GitHub #175: Repeat All with only the song Clear Queue took out left (nothing queued
        // since) replays it. #188: once songs are queued after it they are the queue, and the
        // advance below moves on to them; the cycle never held the cleared song by then. Like
        // Repeat One this is a replay, not a new History entry: each pass pushed the song onto
        // History, so with Keep Played Songs on the "empty" queue filled with played copies.
        if (RepeatMode == RepeatMode.All && _currentClearedFromQueue && CurrentTrack != null &&
            UpNext.Count == 0 && !IsBlockedExplicit(CurrentTrack) &&
            reason is QueueAdvanceReason.Natural or QueueAdvanceReason.AutoMix or QueueAdvanceReason.UserSkip)
        {
            PlayTrack(CurrentTrack);
            return;
        }

        // GitHub #256: a song Clear Queue took out is not the queue's: it does not become a
        // played row either, or it came back into the cleared queue like a ghost.
        var pushedCurrent = false;
        if (CurrentTrack != null)
        {
            if (CurrentTrack.RememberPlaybackPosition == true)
            {
                CurrentTrack.SavedPositionMs = 0;
                MarkPlayStateDirty(CurrentTrack);
            }
            if (!_currentClearedFromQueue)
            {
                History.Insert(0, CurrentTrack);
                _queueHistoryDepth++;
                TrimHistory();
                pushedCurrent = true;
            }
        }

        // Explicit Content off: whatever explicit tracks sit at the head of the queue are
        // dropped here, so the advance below lands on the first playable one (or falls
        // through to repeat / autoplay / stop when nothing playable is left).
        PruneBlockedExplicit();

        if (UpNext.Count > 0)
        {
            DebugLogger.Info(
                DebugLogger.Category.Queue,
                "TrackEnded.Next",
                $"queueCount={UpNext.Count}, historyCount={History.Count}, reason={reason}");
            var next = UpNext[0];
            UpNext.RemoveAt(0);
            PlayTrack(next);
            RefillRadioIfNeeded();
        }
        else if (BuildRepeatAllPass() is { } allTracks)
        {
            if (allTracks.Count == 0) { StopAndClear("repeatAllNothingPlayable"); return; }
            UpNext.ReplaceAll(allTracks.Skip(1).ToList());
            PlayTrack(allTracks[0], wrapped: true);
        }
        else
        {
            if (TryContinueWithAutoplay(reason))
                return;

            DebugLogger.Info(
                DebugLogger.Category.Queue,
                "TrackEnded.NoNext",
                $"queueCount={UpNext.Count}, historyCount={History.Count}, repeat={RepeatMode}, keepPlayed={KeepPlayedInQueue}");
            if (KeepPlayedInQueue && CurrentTrack != null &&
                (!pushedCurrent || (History.Count > 0 && ReferenceEquals(History[0], CurrentTrack))))
            {
                // Keep played songs (GitHub #124): the last song stays loaded, stopped at its
                // start, so the bar stays up and its Previous / Play still work. It was pushed
                // to History above; take it back off, it is the current track again.
                if (pushedCurrent)
                {
                    History.RemoveAt(0);
                    if (_queueHistoryDepth > 0) _queueHistoryDepth--;
                }
                StopAtQueueEnd();
                return;
            }
            // Keep what played (GitHub #124): Previous goes back to the last songs.
            StopAndClear("queueEnded", keepHistory: true);
        }
    }

    /// <summary>
    /// Repeat All: the next pass of the cycle, in play order (empty when the explicit filter
    /// leaves nothing), or null when Repeat All is off or there is no cycle to repeat.
    /// </summary>
    private List<Track>? BuildRepeatAllPass()
    {
        if (RepeatMode != RepeatMode.All || (_repeatCycleTracks.Count == 0 && PlayedInThisQueue == 0))
            return null;

        // Repeat all: restart the full cycle. Prefer the uncapped cycle list; fall
        // back to what this queue played only when there isn't one (e.g. songs queued
        // onto the emptied player, or a queue restored without a cycle), and record it
        // as the cycle so the next wrap does not read the longer History again.
        if (_repeatCycleTracks.Count == 0)
            _repeatCycleTracks = History.Take(PlayedInThisQueue).Reverse().ToList();
        var allTracks = new List<Track>(_repeatCycleTracks);
        if (!_allowExplicitContent)
            allTracks.RemoveAll(IsBlockedExplicit);

        // History stays (GitHub #124): it was cleared here, so Previous on the first
        // song of a new pass did nothing. The pass just played stays this queue's.
        _originalQueue.Clear(); // clear stale shuffle state to prevent wrong restore

        if (allTracks.Count == 0) return allTracks;

        // Shuffle stays on across the wrap. The cycle holds the order the queue was
        // started in, so replaying it as-is played every pass after the first in
        // album order with Shuffle still lit. Reshuffle the new pass as ToggleShuffle
        // does, keeping the in-order cycle as the un-shuffle target.
        if (IsShuffleEnabled)
        {
            var shuffled = Helpers.ShuffleHelper.WeightedShuffle(
                allTracks.Where(t => !t.SkipWhenShuffling), recentlyPlayed: _recentlyPlayed);
            if (shuffled.Count > 0)
            {
                // shuffled[0] stays in: Shuffle off continues after it (GitHub #110).
                _originalQueue = new List<Track>(allTracks);
                allTracks = shuffled;
            }
        }
        return allTracks;
    }

    /// <summary>
    /// Tag-based Autoplay (Settings > Playback): when the queue is exhausted by a
    /// natural track end, continues playback with similar tracks from the library —
    /// same genre as the just-ended track, then same primary artist when the genre
    /// tier has nothing. Returns false (caller stops exactly as before) when the
    /// setting is off, the end wasn't natural, or neither tier has candidates.
    ///
    /// This runs after the stop-after-current guard, and repeat modes never reach
    /// the exhaustion branch at all (Repeat One replays above, Repeat All wraps the
    /// cycle), so autoplay can only extend a queue that would otherwise go silent.
    /// The first pick plays immediately; the rest are appended to Up Next so the
    /// queue popup shows where playback is heading. Selection is a synchronous O(n)
    /// scan (see <see cref="AutoplayService"/>) — cheap enough for the advance path.
    /// </summary>
    private bool TryContinueWithAutoplay(QueueAdvanceReason reason)
    {
        if (!AutoplayEnabled)
            return false;
        // Only a genuinely finished track flows into autoplay. User skips on an empty
        // queue, Previous, and playback errors all keep today's stop behavior — and a
        // queue drained by removals never advances by itself, so it can't land here.
        if (reason is not (QueueAdvanceReason.Natural or QueueAdvanceReason.AutoMix))
            return false;
        // Defensive: both repeat modes are handled before the exhaustion branch; if
        // that ever changes, autoplay must still never fight a repeat wrap.
        if (RepeatMode != RepeatMode.Off)
            return false;
        var seed = CurrentTrack; // the just-ended track (already prepended to History)
        if (seed == null)
            return false;

        // No immediate repeats: skip everything just played (History) and everything
        // autoplay already picked this session.
        var exclude = new HashSet<Guid>(_autoplayPickedIds) { seed.Id };
        foreach (var t in History)
            exclude.Add(t.Id);

        // Materialize once: the fall-back call below scans the same pool again.
        var pool = _allowExplicitContent ? _library.Tracks : PlayableLibraryTracks().ToList();
        var picks = _autoplayService.PickSimilar(seed, pool, AutoplayBatchSize, exclude);
        if (picks.Count == 0)
        {
            // Candidate pool exhausted for this run — allow reuse: start a fresh cycle
            // that only refuses to replay the seed itself back-to-back.
            _autoplayPickedIds.Clear();
            picks = _autoplayService.PickSimilar(
                seed, pool, AutoplayBatchSize, new HashSet<Guid> { seed.Id });
            if (picks.Count == 0)
                return false;
        }

        foreach (var t in picks)
            _autoplayPickedIds.Add(t.Id);

        DebugLogger.Info(
            DebugLogger.Category.Queue,
            "Autoplay.Continue",
            $"seed={seed.Title}, genre={seed.Genre}, picked={picks.Count}, reason={reason}");

        MarkQueueChanged();
        if (picks.Count > 1)
        {
            _suppressHasContentNotify = true;
            try
            {
                for (int i = 1; i < picks.Count; i++)
                    UpNext.Add(picks[i]);
            }
            finally
            {
                _suppressHasContentNotify = false;
                OnPropertyChanged(nameof(HasContent));
            }
        }
        PlayTrack(picks[0]);
        return true;
    }

    /// <summary>
    /// When Track Radio is active and the queue is running low, appends another batch
    /// of similar tracks so playback never runs dry. Excludes everything already played
    /// or queued so the radio doesn't repeat itself.
    ///
    /// The similarity scan (<see cref="IRadioService.BuildSimilar"/>) is O(library size)
    /// and runs at every track transition once the queue drains, so it is offloaded to the
    /// ThreadPool to avoid stuttering the UI thread on large libraries. The candidate pool
    /// and exclude set are snapshotted on the UI thread first so the background enumeration
    /// can't race library mutations; results are marshaled back to append to <see cref="UpNext"/>
    /// (which is bound to the UI). A re-entrancy guard prevents overlapping transitions from
    /// launching concurrent refills.
    /// </summary>
    private void RefillRadioIfNeeded()
    {
        if (!IsRadioActive || _radioSeed == null || UpNext.Count > RadioRefillThreshold)
            return;
        if (_radioRefillInFlight)
            return;

        // Snapshot on the UI thread so the background scan can't race library mutations
        // or live queue collections.
        var seed = _radioSeed;
        var snapshot = PlayableLibraryTracks().ToList();
        var exclude = new HashSet<Guid>(History.Select(t => t.Id));
        foreach (var t in UpNext) exclude.Add(t.Id);
        if (CurrentTrack != null) exclude.Add(CurrentTrack.Id);
        exclude.Add(seed.Id);

        _radioRefillInFlight = true;
        _ = Task.Run(() =>
        {
            var more = _radioService.BuildSimilar(seed, snapshot, RadioBatchSize, exclude);
            Dispatcher.UIThread.Post(() =>
            {
                _radioRefillInFlight = false;
                // The user may have replaced the queue (or re-seeded radio) during the hop;
                // discard a stale batch rather than polluting the new queue.
                if (!IsRadioActive || !ReferenceEquals(_radioSeed, seed))
                    return;
                foreach (var t in more) UpNext.Add(t);
            });
        });
    }

    private void GoBackInQueue(QueueAdvanceReason reason = QueueAdvanceReason.Previous)
    {
        if (History.Count == 0) return;
        CancelAutoMixTransition(reason == QueueAdvanceReason.Previous ? "user skipped" : "queue changed");
        MarkQueueChanged();

        // Push current track back to front of queue
        if (CurrentTrack != null)
        {
            UpNext.Insert(0, CurrentTrack);
        }

        var prev = History[0];
        History.RemoveAt(0);
        if (_queueHistoryDepth > 0) _queueHistoryDepth--;
        PlayTrack(prev, backward: true);
    }

    /// <summary>
    /// Decode width for the player-bar / now-playing artwork bitmap.
    /// 768 px keeps the ~350px now-playing / 336px mini-player covers sharp on
    /// 150–200% DPI displays (which need physical pixels beyond the logical size)
    /// and matches the album-grid surfaces (Albums/Favorites/Home use 768), so
    /// every large surface shares one <see cref="ArtworkCache"/> entry instead of
    /// decoding the same cover at a player-only size. Mismatched sizes caused
    /// visible cache-miss decodes — the artwork "flicker" on track switch.
    /// </summary>
    private const int PlayerArtDecodeWidth = 512;

    /// <summary>Bumped on every <see cref="LoadAlbumArt"/> call so a slow background
    /// decode that finishes after the track changed again is discarded.</summary>
    private int _albumArtGeneration;

    private void LoadAlbumArt(Track track)
    {
        // Bitmaps come from the shared LRU cache, which owns their lifetime — never
        // dispose them here. The cache de-dupes, so track switches no longer leak.
        // The index points a track with its own embedded cover at that cover
        // (TrackArtwork); anything else falls back to the album's.
        var artPath = !string.IsNullOrEmpty(track.AlbumArtworkPath) && File.Exists(track.AlbumArtworkPath)
            ? track.AlbumArtworkPath
            : _persistence.GetArtworkPath(track.AlbumId);
        var generation = Interlocked.Increment(ref _albumArtGeneration);

        // Drive CachedImage-based surfaces (playback bar) via a path string. They
        // handle previous-frame retention during background decode, so there's no
        // flash. Set null when the file is missing so the placeholder renders.
        var hasArtFile = !string.IsNullOrEmpty(artPath) && File.Exists(artPath);
        // This cover's own decode is started before the path goes out: the play bar's small cover,
        // asked for the moment it does, is then made from it instead of decoding the file again
        // (ArtworkCache.LoadAndCacheInBackground).
        // The decode below, the accent colour and the window's accent all read this cover now: once.
        if (hasArtFile) Noctis.Helpers.SkiaArtworkDecoder.ShareReadsOf(artPath);
        var cached = hasArtFile ? ArtworkCache.TryGet(artPath, PlayerArtDecodeWidth) : null;
        var decode = hasArtFile && cached == null ? ArtworkCache.LoadAndCacheInBackground(artPath, PlayerArtDecodeWidth) : null;
        CurrentArtPath = hasArtFile ? artPath : null;

        // No artwork available for this track — clear immediately so we don't
        // keep showing the previous track's cover. GetArtworkPath always returns
        // a computed path, so the file-existence check is what actually detects
        // a coverless track here.
        if (!hasArtFile)
        {
            AlbumArt = null;
            ArtworkAccentColor = null;
            LookUpAnimatedCover(track);
            return;
        }

        // The cover's colour for the visualizer tint: SkiaSharp file decode, path-cached after
        // the first call, so it runs off the UI thread and lands only if still current. The
        // accent source, not the share card's background colour: that one has a saturation
        // floor, which painted the bars of a black-and-white cover in a hue the cover does
        // not have (GitHub #255). A grey cover stays grey here and gets white bars.
        _ = Task.Run(() =>
        {
            Color? accent = null;
            try
            {
                if (ArtworkVibrantColor.GetAccentSourceHex(artPath) is { } hex)
                    accent = Color.Parse(hex);
            }
            catch { /* no tint for this cover */ }
            Dispatcher.UIThread.Post(() =>
            {
                if (generation == Volatile.Read(ref _albumArtGeneration))
                    ArtworkAccentColor = accent;
            });
        });

        // Fast path: a cache hit returns synchronously — no I/O or decode on the UI thread.
        if (cached != null)
        {
            AlbumArt = cached;
        }
        else if (decode != null)
        {
            // Cache miss: decode on a background thread so click-to-play doesn't stall.
            // Keep the previous AlbumArt visible until the new bitmap is ready —
            // clearing here causes a placeholder flash on every track switch.
            // The decode comes back held (acquire): until the UI thread takes it, other decodes
            // filling the cache's byte budget could evict it, and with no holder it was disposed,
            // so a busy UI thread then gave the player a disposed cover (PlayerArtworkLeaseTests).
            // AlbumArt takes its own hold; the decode's is let go either way.
            _ = decode.ContinueWith(t =>
            {
                var bitmap = t.Result;
                if (bitmap == null) return;
                Dispatcher.UIThread.Post(() =>
                {
                    var current = false;
                    try
                    {
                        current = generation == Volatile.Read(ref _albumArtGeneration);
                        if (current)
                            AlbumArt = bitmap;
                    }
                    finally
                    {
                        // A cover skipped past before it landed is not kept either.
                        if (current) ArtworkCache.Release(bitmap);
                        else ArtworkCache.ReleaseAndForget(bitmap);
                    }
                });
            }, TaskScheduler.Default);
        }

        LookUpAnimatedCover(track);
    }

    /// <summary>
    /// Re-resolves the current track's animated cover. Call after a metadata edit
    /// may have added or removed one, so player-bound surfaces (album detail header,
    /// now playing, mini-art) pick it up without a track change.
    /// </summary>
    public void RefreshAnimatedCover()
    {
        if (CurrentTrack != null) LookUpAnimatedCover(CurrentTrack);
        else
        {
            _animatedCoverLookup++;
            CurrentAnimatedCoverPath = null;
        }
    }

    /// <summary>
    /// The playing song's loop: what is known without the music's drive at once (a loop seen
    /// before plays straight away), the music folder's cover.mp4 looked for off the UI thread
    /// (12-16: a sleeping external drive held the UI thread for seconds as a song started) and its
    /// answer taken unless a later lookup or another value (a song change, a loop released for an
    /// edit) came in meanwhile.
    /// </summary>
    private void LookUpAnimatedCover(Track track)
    {
        var lookup = ++_animatedCoverLookup;
        var known = _animatedCovers.ResolveKnown(track);
        CurrentAnimatedCoverPath = known;
        AnimatedCoverChecked = CheckAsync();

        async Task CheckAsync()
        {
            string? found;
            try { found = await Task.Run(() => _animatedCovers.Resolve(track)); }
            catch (Exception ex)
            {
                DebugLog.Write("AnimatedCover", $"player lookup: {ex.Message}");
                return;
            }
            if (lookup == _animatedCoverLookup && CurrentAnimatedCoverPath == known && ReferenceEquals(CurrentTrack, track))
                CurrentAnimatedCoverPath = found;
        }
    }

    private int _animatedCoverLookup;

    /// <summary>The music folder's check of the playing song's loop (tests await it).</summary>
    internal Task AnimatedCoverChecked { get; private set; } = Task.CompletedTask;

    private void TrimHistory()
    {
        // Keep only the last 50 items
        while (History.Count > 50)
            History.RemoveAt(History.Count - 1);
    }

    private void OnDurationResolved(object? sender, TimeSpan resolvedDuration)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (resolvedDuration > TimeSpan.Zero &&
                Math.Abs((resolvedDuration - Duration).TotalMilliseconds) > 200)
            {
                Duration = resolvedDuration;
                DurationText = FormatTime(Duration);

                // Recalculate remaining and fraction with corrected duration
                var remaining = Duration - Position;
                if (remaining < TimeSpan.Zero) remaining = TimeSpan.Zero;
                RemainingTimeText = FormatTime(remaining);

                if (Duration.TotalSeconds > 0)
                    PositionFraction = Position.TotalSeconds / Duration.TotalSeconds;
            }
            RefreshMusicVideoAudio(resolvedDuration);
        });
    }

    private long _lastPositionRejectedLogTick; // UI thread only

    // Rate-limited (1/s): a tick one of the seek guards below dropped. The slider
    // snap-back / frozen-position evidence.
    private void NotePositionRejected(string guard, TimeSpan latest, double msSinceSeek)
    {
        if (!DebugLogger.IsEnabled) return;
        var now = Environment.TickCount64;
        if (now - _lastPositionRejectedLogTick < 1000) return;
        _lastPositionRejectedLogTick = now;
        DebugLogger.Info(DebugLogger.Category.Playback, "Position.Rejected",
            $"guard={guard}, latestMs={latest.TotalMilliseconds:F0}, targetMs={_lastCommittedSeekTarget.TotalMilliseconds:F0}, " +
            $"msSinceSeek={msSinceSeek:F0}, rate={PlaybackRate}");
    }

    private void OnPositionChanged(object? sender, TimeSpan pos)
    {
        // Store latest position and coalesce: if an update is already queued on the
        // UI dispatcher, just overwrite the value so only the freshest position is applied.
        // This prevents jitter when the UI thread is briefly busy (e.g. during scroll).
        _latestVlcPosition = pos;
        if (_positionUpdateQueued) return;
        _positionUpdateQueued = true;

        Dispatcher.UIThread.Post(() =>
        {
            _positionUpdateQueued = false;
            // Audio is demonstrably playing — the error-cascade breaker resets.
            if (_consecutivePlaybackErrors != 0) _consecutivePlaybackErrors = 0;
            if (_errorSkippedTracks.Count != 0) _errorSkippedTracks.Clear();
            var latest = _latestVlcPosition;

            if (_isSeeking) return; // don't update while user is dragging

            // Ignore stale position updates after seeking to prevent snap-back.
            // VLC needs time to flush old buffers and settle at the new position.
            var msSinceSeek = (DateTime.UtcNow - _lastSeekTime).TotalMilliseconds;
            if (msSinceSeek < SeekSettleWindowMs)
            {
                NotePositionRejected("settle", latest, msSinceSeek);
                // A short song's successor is staged (and handed to) without its position:
                // waiting out this window per song made a run of 0.2-0.3 s songs fall
                // behind until a seam opened cold (harness 11-19: 10-120 ms of silence).
                if (Duration > TimeSpan.Zero)
                    TryAdvanceForGapless(latest, Duration, settling: true);
                return;
            }

            // After PlayTrack() updates CurrentTrack, the single VLC player can still
            // report positions from the outgoing song while it fades/stops. Those old
            // near-end positions must not drive AutoMix for the newly selected track.
            // Media time advances at the playback rate (VLC rate / engine stretch), so
            // the elapsed allowance scales with it — else 2× ticks are dropped from ~4s.
            if (msSinceSeek < TrackStartStalePositionGuardMs)
            {
                var expectedSeconds = _lastCommittedSeekTarget.TotalSeconds;
                var maxPlausibleSeconds = expectedSeconds + (msSinceSeek / 1000d) * Math.Max(1.0, PlaybackRate) + 4;
                if (latest.TotalSeconds > maxPlausibleSeconds)
                {
                    NotePositionRejected("trackStartStale", latest, msSinceSeek);
                    return;
                }
            }

            // Extended settle: even after the base window, reject positions that are
            // clearly stale (>2s from the seek target). VLC's buffer refill can take
            // longer than SeekSettleWindowMs on some codecs/containers.
            if (msSinceSeek < SeekSettleWindowMs * 2 &&
                _lastCommittedSeekTarget > TimeSpan.Zero &&
                Math.Abs((latest - _lastCommittedSeekTarget).TotalSeconds) > 2.0)
            {
                NotePositionRejected("extendedSettle", latest, msSinceSeek);
                return;
            }

            // Clamp position to duration — VLC may report a position slightly past
            // the stored metadata duration. Prefer decoder-reported duration and
            // never force position backwards, otherwise final lyric lines can be missed.
            var decoderDuration = _audioPlayer.Duration;
            var effectiveDuration = Duration;

            if (decoderDuration > TimeSpan.Zero &&
                Math.Abs((decoderDuration - Duration).TotalSeconds) > 0.5)
            {
                effectiveDuration = decoderDuration;
                Duration = decoderDuration;
                DurationText = FormatTime(Duration);
            }

            if (effectiveDuration > TimeSpan.Zero && latest > effectiveDuration)
            {
                effectiveDuration = latest;
                Duration = effectiveDuration;
                DurationText = FormatTime(Duration);
            }

            RefreshMusicVideoAudio(decoderDuration);

            // Calculate ALL values FIRST before setting any properties
            var newPosition = latest;
            var newPositionText = FormatTime(latest);
            var newPositionFraction = effectiveDuration.TotalSeconds > 0
                ? latest.TotalSeconds / effectiveDuration.TotalSeconds
                : 0;

            // Clamp fraction to valid range
            newPositionFraction = Math.Clamp(newPositionFraction, 0.0, 1.0);

            // Calculate remaining time
            var remaining = effectiveDuration - latest;
            if (remaining < TimeSpan.Zero) remaining = TimeSpan.Zero;
            var newRemainingTimeText = FormatTime(remaining);

            // Now update ALL properties in immediate succession
            Position = newPosition;
            PositionText = newPositionText;
            PositionFraction = newPositionFraction;
            RemainingTimeText = newRemainingTimeText;

            // Before the advances below: the outgoing song's last ticks still count for it.
            AccumulateListenedTime(newPosition, effectiveDuration);

            if (TryAdvanceForAutoMix(newPosition, effectiveDuration))
                return;

            if (TryAdvanceForGapless(newPosition, effectiveDuration))
                return;

            ScheduleNaturalEndFallbackIfNeeded(newPosition, effectiveDuration);

            // Check per-track stop time (set by hand, or Skip Silence's end of the last sound)
            if (CurrentTrack != null)
            {
                if (SkipSilenceEnabled) EnsureNextSilenceScan();
                var stopTime = EffectiveStopTime(CurrentTrack, effectiveDuration);
                if (stopTime > TimeSpan.Zero && newPosition >= stopTime)
                {
                    if (CurrentTrack.StopTimeMs <= 0)
                        DebugLogger.Info(DebugLogger.Category.Playback, "SkipSilence.End",
                            $"title={CurrentTrack.Title}, positionMs={newPosition.TotalMilliseconds:F0}, durationMs={effectiveDuration.TotalMilliseconds:F0}");
                    AdvanceQueue();
                    return;
                }
            }

        });
    }

    private void ScheduleNaturalEndFallbackIfNeeded(TimeSpan position, TimeSpan duration)
    {
        if (CurrentTrack == null ||
            State != PlaybackState.Playing ||
            duration <= TimeSpan.Zero ||
            position < duration - TimeSpan.FromSeconds(NaturalEndToleranceSeconds))
        {
            return;
        }

        // Don't reschedule if a fallback for this track is already armed — let it fire.
        if (_naturalEndFallbackTimer != null) return;

        var trackId = CurrentTrack.Id;
        var sessionId = _audioPlayer.CurrentSessionId;
        var armedAtPosition = position;
        _naturalEndFallbackTimer = new System.Threading.Timer(_ =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                // The timer is one-shot and has fired — clear it up front so the
                // scheduler can re-arm if an early return below leaves the track
                // still approaching its end (e.g. bailed on a pause/drag). A spent
                // timer left in the field blocked all re-arming for the rest of
                // the track, so a missed VLC TrackEnded stalled playback at the end.
                _naturalEndFallbackTimer?.Dispose();
                _naturalEndFallbackTimer = null;

                if (CurrentTrack?.Id != trackId ||
                    _audioPlayer.CurrentSessionId != sessionId ||
                    State != PlaybackState.Playing ||
                    _isSeeking)
                {
                    return;
                }

                var durationNow = Duration;
                if (durationNow <= TimeSpan.Zero ||
                    Position < durationNow - TimeSpan.FromSeconds(NaturalEndToleranceSeconds))
                {
                    return;
                }

                // If position is still moving forward beyond where we armed, the
                // track is genuinely playing past metadata-reported duration —
                // wait for the next sample rather than advancing prematurely.
                if (Position > armedAtPosition + TimeSpan.FromSeconds(NaturalEndToleranceSeconds))
                {
                    return;
                }

                DebugLogger.Info(
                    DebugLogger.Category.Playback,
                    "TrackEnded.Fallback",
                    $"track={CurrentTrack?.Title}, queueCount={UpNext.Count}, repeat={RepeatMode}");
                AdvanceQueue(QueueAdvanceReason.Natural);
            });
        }, null, NaturalEndFallbackDelayMs, Timeout.Infinite);
    }

    private void CancelNaturalEndFallback()
    {
        _naturalEndFallbackTimer?.Dispose();
        _naturalEndFallbackTimer = null;
    }

    /// <remarks>Internal for tests (InternalsVisibleTo Noctis.Tests).</remarks>
    internal bool TryAdvanceForAutoMix(TimeSpan position, TimeSpan duration)
    {
        // Stop-after-current: no early handoff. The stop branch in AdvanceQueueCore only
        // flips State, so an advance before the real end let the track play out and its
        // TrackEnded then started the next one. Let the track end naturally instead.
        _autoMixLeftAloneNextId = Guid.Empty;
        if (AutoMixTransitionMode == Noctis.Models.AutoMixTransitionMode.Off ||
            StopAfterCurrentTrack ||
            _autoMixAdvanceQueued ||
            CurrentTrack == null ||
            UpNext.Count == 0)
            return false;

        if (State != PlaybackState.Playing || DateTime.UtcNow < _autoMixCommitGuardUntilUtc)
            return false;

        // Never pre-roll a track the explicit filter is about to skip.
        PruneBlockedExplicit();
        if (UpNext.Count == 0)
            return false;

        var nextTrack = UpNext[0];
        var nextPlayPath = ResolveNextPlayPath(nextTrack);
        // Its music video is still being looked for (off the UI thread): plan on a later tick.
        if (nextPlayPath == null)
            return false;
        // A music video's audio runs on the clip's timeline, not the song file's that the
        // beat and silence data describe: either side playing one keeps both off.
        var musicVideoAudio = IsPlayingMusicVideoAudio ||
                              !string.Equals(nextPlayPath, nextTrack.FilePath, StringComparison.Ordinal);
        var plan = AutoMixTransitionPlanner.CreateTransitionPlan(CurrentTrack, nextTrack,
            CreateAutoMixOptions(musicVideoAudio) with { SameAlbumSource = IsFromAlbumSource(CurrentTrack) && IsFromAlbumSource(nextTrack) });
        LogAutoMixPlan(CurrentTrack, nextTrack, plan);

        if (!plan.IsEnabled)
        {
            _audioPlayer.SetCrossfade(false, 6);
            _autoMixLeftAloneNextId = nextTrack.Id;
            return false;
        }

        var transitionEnd = duration;
        if (CurrentTrack.StopTimeMs > 0)
        {
            var stopTime = TimeSpan.FromMilliseconds(CurrentTrack.StopTimeMs);
            if (stopTime > TimeSpan.Zero && stopTime < transitionEnd)
                transitionEnd = stopTime;
        }

        // EndSilence is the region after a hand-set stop time, which transitionEnd already
        // stops at: subtracting it again cut the kept music short (the planner's own end got
        // this fix; this copy did not). Only an end without one loses its trailing silence.
        if (plan.UseSilenceTrim && plan.CurrentSilence.EndSilence > TimeSpan.Zero && CurrentTrack.StopTimeMs <= 0)
            transitionEnd -= plan.CurrentSilence.EndSilence;

        if (transitionEnd <= TimeSpan.Zero)
            return false;

        var fadeStart = plan.Duration > TimeSpan.Zero
            ? transitionEnd - plan.Duration
            : plan.CurrentTrackStartFadePosition;
        if (fadeStart < TimeSpan.Zero)
            fadeStart = TimeSpan.Zero;

        // A seek can land directly inside the fade window without ever crossing the
        // approach band; without a prepared snapshot the validator below would cancel
        // on every tick and the track would end with no transition at all.
        var preloadLead = TimeSpan.FromSeconds(Math.Clamp(plan.Duration.TotalSeconds + 2, 3, 8));
        if (position >= fadeStart - preloadLead && _autoMixPreparedTrackId != nextTrack.Id)
        {
            _autoMixPreparedTrackId = nextTrack.Id;
            _autoMixPreparedSnapshot = new AutoMixPreparedTransitionSnapshot(
                nextTrack.Id,
                nextTrack.FilePath,
                _queueVersion,
                IsShuffleEnabled,
                RepeatMode,
                AutoMixTransitionMode,
                _audioPlayer.CurrentSessionId,
                nextPlayPath);
            _audioPlayer.PrepareNext(nextPlayPath, (long)plan.NextTrackStartPosition.TotalMilliseconds);
            // Prepared late (already inside the window): give the async prepare a
            // tick of head start rather than committing against a cold standby.
            if (position >= fadeStart)
                return false;
        }

        if (position < fadeStart)
            return false;

        var remaining = transitionEnd - position;
        var overlapBlend = AutoMixTransitionMode == Noctis.Models.AutoMixTransitionMode.AutoMix;
        if (overlapBlend)
        {
            // AutoMix: start the overlap blend this far from the end so both tracks play
            // together through the crossover (the old's ending + the new's start), with no
            // early fade-out and no dead air.
            if (remaining > TimeSpan.FromSeconds(AutoMixOverlapLeadSeconds))
                return false;
        }
        else if (plan.Duration > TimeSpan.Zero && remaining > plan.Duration)
        {
            return false;
        }

        if (!CanHandOffEarly(nextTrack.FilePath))
        {
            DebugLogger.Warn(DebugLogger.Category.Playback, "AutoMix.PreparedInvalid", "next track unavailable");
            CancelAutoMixTransition("next track unavailable");
            return false;
        }

        var validation = AutoMixPreparedTransitionValidator.Validate(
            _autoMixPreparedSnapshot,
            nextTrack,
            _queueVersion,
            IsShuffleEnabled,
            RepeatMode,
            AutoMixTransitionMode,
            _audioPlayer.CurrentSessionId);
        if (!validation.IsValid)
        {
            DebugLogger.Warn(DebugLogger.Category.Playback, "AutoMix.PreparedInvalid", validation.Reason);
            CancelAutoMixTransition(validation.Reason);
            return false;
        }

        _autoMixAdvanceQueued = true;
        Interlocked.Exchange(ref _pendingAutoMixNextStartMs, (long)plan.NextTrackStartPosition.TotalMilliseconds);
        _autoMixTransitionArmedUntilUtc = DateTime.UtcNow.AddSeconds(3);
        if (overlapBlend)
        {
            // Overlap blend: both tracks play together through the crossover.
            _audioPlayer.SetCrossfade(true, AutoMixOverlapSeconds, plan.FadeCurve, overlap: true);
        }
        else
        {
            _audioPlayer.SetCrossfade(
                plan.TransitionType is AutoMixTransitionType.SimpleCrossfade or AutoMixTransitionType.BeatMatchedCrossfade or AutoMixTransitionType.SafeFade,
                Math.Max(1, (int)Math.Round(plan.Duration.TotalSeconds)),
                plan.FadeCurve);
        }
        AdvanceQueue(QueueAdvanceReason.AutoMix);
        return true;
    }

    // An early advance needs a target the player can hand off to: a file on disk, or a
    // media-server stream when the player stages streams (the splice engine). A URL
    // never passes File.Exists; unstaged, it waits for TrackEnded and opens cold
    // rather than cutting the outgoing tail early.
    private bool CanHandOffEarly(string? path) =>
        !string.IsNullOrWhiteSpace(path) &&
        (VlcAudioPlayer.IsRemoteStreamPath(path) ? _audioPlayer.PreparesRemoteStreams : File.Exists(path));

    private AutoMixPlannerOptions CreateAutoMixOptions(bool musicVideoAudio = false) =>
        new(
            AutoMixTransitionMode,
            AutoMixStrength,
            (AutoMixRemoveSilence || SkipSilenceEnabled) && !musicVideoAudio,
            AutoMixAvoidAlbums,
            AutoMixBeatMatch && !musicVideoAudio,
            RepeatMode,
            IsShuffleEnabled,
            false,
            _settings?.CrossfadeDuration ?? 6,
            musicVideoAudio || !SkipSilenceEnabled ? null : DetectedSilenceProfile);

    // Gapless timing: pre-roll the next track on the standby player well before
    // the end (input opened paused on its first frame), then advance ahead of the
    // final position ticks; the handoff in VlcAudioPlayer holds the swap until the
    // outgoing input actually ends and resumes the pre-rolled standby at that
    // moment, so a larger lead only buys dispatch margin — it no longer trims the
    // outgoing tail or starts the next track early. The lead must stay above one
    // position-timer period (100ms) or the end can slip past us into the
    // EndReached path; 0.5s also rides out a stalled tick (PositionTimer.Stall).
    private const double GaplessPrepareLeadSeconds = 8.0;
    private const double GaplessHandoffLeadSeconds = 0.5;

    // A song's own position can be no further than where it started plus the time since,
    // at the playback rate (the engine reports the audible position, which starts later still).
    private const double TrackStartTickSlackMs = 150;

    /// <summary>
    /// Whether a tick soon after a song started can be that song's own position: the outgoing
    /// song's late ticks run ahead of it. Pure; internal for tests.
    /// </summary>
    internal static bool IsOwnTickAtTrackStart(TimeSpan position, TimeSpan startTarget, double msSinceStart, double rate) =>
        msSinceStart >= 0 &&
        position.TotalMilliseconds <= startTarget.TotalMilliseconds +
            msSinceStart * Math.Max(1.0, rate) + TrackStartTickSlackMs;

    // AutoMix overlap blend: both tracks play together through the crossover. The blend is
    // triggered AutoMixOverlapSeconds (plus a small margin so the old stops just before its
    // natural end) from the end; the engine holds both at the blend level for that long,
    // then stops the old and rises the new back to full.
    private const int AutoMixOverlapSeconds = 3;
    private const double AutoMixOverlapLeadSeconds = AutoMixOverlapSeconds + 1.0;

    /// <remarks>Internal for tests (InternalsVisibleTo Noctis.Tests).
    /// <paramref name="settling"/>: a tick inside the settle window after the song started or
    /// a seek, whose position may still be the outgoing song's: only a song short enough to
    /// need no position is handled (see below).</remarks>
    internal bool TryAdvanceForGapless(TimeSpan position, TimeSpan duration, bool settling = false)
    {
        // StopAfterCurrentTrack: see TryAdvanceForAutoMix — the stop needs the natural end.
        // Song Transitions on: only a pair the planner left alone this tick. Those pairs used
        // to get neither a transition nor a staged next track, so the next file opened cold
        // at the seam: about half a second of silence between the songs of an album, the
        // very place gapless playback is for (GitHub #254).
        var transitionsOn = AutoMixTransitionMode != Noctis.Models.AutoMixTransitionMode.Off;
        if (!GaplessEnabled ||
            (transitionsOn && _autoMixLeftAloneNextId == Guid.Empty) ||
            StopAfterCurrentTrack ||
            _autoMixAdvanceQueued ||
            CurrentTrack == null ||
            UpNext.Count == 0 ||
            RepeatMode == RepeatMode.One ||
            EffectiveStopTime(CurrentTrack, duration) > TimeSpan.Zero)
            return false;

        if (State != PlaybackState.Playing || _isSeeking)
            return false;

        // The first seconds of a song: a track shorter than that guard used to get neither a
        // staged successor nor an early advance, so the next file opened cold at its end
        // (harness: 410-450 ms of silence after a 0.5-0.9 s track, 110-140 ms after 1.5-2 s).
        // Inside it only ticks that can be this song's own position count (the guard is there
        // for the outgoing song's late ticks), and the advance waits until the player has the
        // successor staged: a cold open here would cut this song before it is heard.
        var inStartGuard = DateTime.UtcNow < _autoMixCommitGuardUntilUtc;
        var ownTick = !settling && (!inStartGuard || IsOwnTickAtTrackStart(position, _lastCommittedSeekTarget,
                (DateTime.UtcNow - _lastSeekTime).TotalMilliseconds, PlaybackRate));

        if (duration <= TimeSpan.Zero)
            return false;

        // Inside the settle window a song no longer than the prepare lead stages its
        // successor, and one no longer than the handoff lead hands off once that successor is
        // staged: the time left is at most the song's length either way, so the tick is taken
        // as the song's start. Not before the player has taken this song's Play (its prepare
        // would be dropped as superseded by it), and only plain gapless: with Song
        // Transitions on the planner decides.
        if (!ownTick && (!settling || transitionsOn ||
                duration > TimeSpan.FromSeconds(GaplessPrepareLeadSeconds) ||
                _audioPlayer.CurrentSessionId == _sessionBeforeLastPlay))
            return false;

        // Never pre-roll a track the explicit filter is about to skip.
        PruneBlockedExplicit();
        if (UpNext.Count == 0)
            return false;

        var nextTrack = UpNext[0];
        if (transitionsOn && _autoMixLeftAloneNextId != nextTrack.Id)
            return false;
        var remaining = ownTick ? duration - position : duration;

        if (remaining <= TimeSpan.FromSeconds(GaplessPrepareLeadSeconds) &&
            _autoMixPreparedTrackId != nextTrack.Id &&
            !string.IsNullOrWhiteSpace(nextTrack.FilePath) &&
            ResolveNextPlayPath(nextTrack) is { } nextPlayPath) // null: its clip is still being looked for
        {
            _autoMixPreparedTrackId = nextTrack.Id;
            _autoMixPreparedSnapshot = new AutoMixPreparedTransitionSnapshot(
                nextTrack.Id,
                nextTrack.FilePath,
                _queueVersion,
                IsShuffleEnabled,
                RepeatMode,
                AutoMixTransitionMode,
                _audioPlayer.CurrentSessionId,
                nextPlayPath);
            var nextStartMs = nextTrack.StartTimeMs > 0
                ? nextTrack.StartTimeMs
                : string.Equals(nextPlayPath, nextTrack.FilePath, StringComparison.Ordinal) ? SilenceStartMs(nextTrack) : 0;
            _audioPlayer.PrepareNext(
                nextPlayPath,
                nextStartMs > 0 ? nextStartMs : -1);
            // Prepared inside the handoff lead (a song shorter than it): the prepare runs
            // off this thread, so the advance waits for a later tick.
            return false;
        }

        if (remaining > TimeSpan.FromSeconds(GaplessHandoffLeadSeconds))
            return false;

        if (!CanHandOffEarly(nextTrack.FilePath))
            return false;

        // Where the player can stage, only a staged successor makes the early advance a
        // handoff: unstaged (a prepare that failed or is still parsing) it opened the next file
        // cold half a second before this one ended and cut that tail (engine harness 11-29:
        // the last 443-459 ms of each such track never heard). The natural end (TrackEnded, or
        // the natural-end fallback) advances instead; a prepare that lands late still hands off
        // on a later tick. An output that cannot stage at all (Exclusive Mode) keeps the early
        // advance outside the start guard: its queue bridges the cold open, and waiting for the
        // natural end there cost 0.7-1.3 s of silence per track (exclusive harness 11-29).
        var staged = _audioPlayer.IsNextStaged(_autoMixPreparedSnapshot?.PlayPath ?? nextTrack.FilePath);
        if (!staged && (_audioPlayer.CanStageNext || inStartGuard || !ownTick))
            return false;

        var validation = AutoMixPreparedTransitionValidator.Validate(
            _autoMixPreparedSnapshot,
            nextTrack,
            _queueVersion,
            IsShuffleEnabled,
            RepeatMode,
            AutoMixTransitionMode,
            _audioPlayer.CurrentSessionId,
            gapless: true);
        if (!validation.IsValid)
        {
            // Nothing usable prepared — let the normal EndReached path advance.
            DebugLogger.Info(DebugLogger.Category.Playback, "Gapless.NotPrepared", validation.Reason);
            return false;
        }

        _autoMixAdvanceQueued = true;
        _audioPlayer.SetCrossfade(false, 6);
        DebugLogger.Info(
            DebugLogger.Category.Playback,
            "Gapless.Advance",
            $"current={CurrentTrack.Title}, next={nextTrack.Title}, remainingMs={remaining.TotalMilliseconds:F0}");
        AdvanceQueue(QueueAdvanceReason.Natural);
        return true;
    }

    partial void OnAutoMixTransitionModeChanged(AutoMixTransitionMode value)
    {
        CancelAutoMixTransition(value == Noctis.Models.AutoMixTransitionMode.Off
            ? "disabled"
            : "transition mode changed");
    }

    partial void OnAutoMixStrengthChanged(AutoMixStrength value) =>
        CancelAutoMixTransition("settings changed");

    partial void OnAutoMixRemoveSilenceChanged(bool value) =>
        CancelAutoMixTransition("settings changed");

    partial void OnAutoMixAvoidAlbumsChanged(bool value) =>
        CancelAutoMixTransition("settings changed");

    partial void OnAutoMixBeatMatchChanged(bool value) =>
        CancelAutoMixTransition("settings changed");

    partial void OnRepeatModeChanged(RepeatMode value)
    {
        if (value == RepeatMode.One)
            CancelAutoMixTransition("repeat-one enabled");
    }

    // Arming stop-after-current also drops a successor already prepared for the
    // gapless/AutoMix handoff: the splice engine (and Media3's playlist) plays a staged
    // next track on its own at the seam, so the stop would otherwise land a track late.
    partial void OnStopAfterCurrentTrackChanged(bool value)
    {
        if (value && _autoMixPreparedTrackId != Guid.Empty)
            CancelAutoMixTransition("stop after current track");
        // Fades over the end of the track; turned off (or a skip cleared it) mid-fade,
        // the level comes straight back.
        EnsurePlaybackFadeTimer();
        UpdatePlaybackFade(ChannelMixProvider.RampMs);
    }

    private void CancelAutoMixTransition(string reason)
    {
        var hadPending = _autoMixAdvanceQueued ||
                         Interlocked.Read(ref _pendingAutoMixNextStartMs) >= 0 ||
                         DateTime.UtcNow < _autoMixTransitionArmedUntilUtc;
        _autoMixAdvanceQueued = false;
        Interlocked.Exchange(ref _pendingAutoMixNextStartMs, -1);
        _autoMixTransitionArmedUntilUtc = DateTime.MinValue;
        _autoMixPreparedTrackId = Guid.Empty;
        _autoMixPreparedSnapshot = null;
        _audioPlayer.CancelPreparedNext();
        if (hadPending || AutoMixTransitionMode != Noctis.Models.AutoMixTransitionMode.Crossfade)
            _audioPlayer.SetCrossfade(false, 6);
        _lastAutoMixLogKey = string.Empty;
        if (hadPending)
            DebugLogger.Info(DebugLogger.Category.Playback, "AutoMix.Cancelled", $"reason={reason}");
    }

    private void MarkQueueChanged() => _queueVersion++;

    private void LogAutoMixPlan(Track current, Track next, AutoMixTransitionPlan plan)
    {
        var key = $"{current.Id:N}:{next.Id:N}:{plan.TransitionType}:{plan.Reason}";
        if (key == _lastAutoMixLogKey)
            return;

        _lastAutoMixLogKey = key;
        DebugLogger.Info(
            DebugLogger.Category.Playback,
            plan.IsEnabled ? "AutoMix.Planned" : "AutoMix.Skipped",
            $"{plan.Reason}; duration={plan.Duration.TotalSeconds:0.0}s; curve={plan.FadeCurve}; silenceTrim={plan.UseSilenceTrim}; bpmUsed={plan.UsedBpmData}; keyUsed={plan.UsedKeyData}; missingBpm={plan.MissingBpmData}; missingKey={plan.MissingKeyData}");
    }

    private void OnTrackEnded(object? sender, EventArgs e)
    {
        DebugLogger.Info(DebugLogger.Category.Playback, "TrackEnded", $"track={CurrentTrack?.Title}, queueCount={UpNext.Count}, repeat={RepeatMode}");
        Dispatcher.UIThread.Post(() =>
        {
            CancelNaturalEndFallback();
            AdvanceQueue();
        });
    }

    // Circuit breaker for the error→skip loop: a single missing/corrupt file is
    // skipped, but a queue full of dead paths (e.g. the music folder renamed or
    // unmounted while the app was closed) must not cascade through thousands of
    // tracks in a tight error loop. Reset by the first real position callback.
    private const int MaxConsecutivePlaybackErrors = 5;
    private int _consecutivePlaybackErrors;

    // The tracks the current error run skipped past, oldest first, each with the position
    // its start was aimed at, so ending the run can put them back (StopAfterPlaybackErrors).
    private readonly List<(Track Track, TimeSpan StartAt)> _errorSkippedTracks = new();

    private void OnPlaybackError(object? sender, string message)
    {
        DebugLogger.Error(DebugLogger.Category.Playback, "PlaybackError", $"msg={message}, track={CurrentTrack?.Title}");
        // DebugLogger is the dev-only ring (off by default) — the session log
        // must carry playback errors too, or Copy Logs shows nothing for the
        // single most-reported failure class.
        DebugLog.Write("Audio", $"Playback error: {message} — track: {CurrentTrack?.Title ?? "(none)"}");
        Dispatcher.UIThread.Post(() =>
        {
            // Said in the notice pill (it was the log only: a song that cannot be played was a
            // silent jump to the next one, Discord 12-05). One line per run, counted up.
            var count = ++_consecutivePlaybackErrors;
            MissingTracksNotice?.Invoke(this, DescribeUnplayableRun(count, CurrentTrack?.Title,
                stopped: count >= MaxConsecutivePlaybackErrors || UpNext.Count == 0,
                inUse: message.StartsWith(VlcAudioPlayer.FileInUseError, StringComparison.Ordinal)));
            if (count >= MaxConsecutivePlaybackErrors)
            {
                DebugLogger.Error(DebugLogger.Category.Playback, "PlaybackError.CascadeStop",
                    $"{_consecutivePlaybackErrors} consecutive playback errors — stopping instead of skipping");
                DebugLog.Write("Audio",
                    $"{_consecutivePlaybackErrors} consecutive playback errors — stopping playback");
                // A whole queue of dead paths almost always means the volume itself is
                // gone (drive offline, letter changed, partition remounted), not five
                // deleted files. Say so once per cascade so the log tells the story.
                if (UnreachableRootHint(CurrentTrack?.FilePath, Directory.Exists) is { } hint)
                    DebugLog.Write("Audio", hint);
                _consecutivePlaybackErrors = 0;
                StopAfterPlaybackErrors("errorCascade");
                return;
            }

            // Skip to next track on error
            if (UpNext.Count > 0)
            {
                if (CurrentTrack != null) _errorSkippedTracks.Add((CurrentTrack, Position));
                AdvanceQueue(QueueAdvanceReason.Error);
            }
            else
                StopAfterPlaybackErrors("errorNoNext");
        });
    }

    /// <summary>
    /// Ends an error run without wiping the session. StopAndClear here emptied the current
    /// track, Up Next and History — and the next queue snapshot saved that, so a Play pressed
    /// while the music drive was asleep or unplugged lost the whole queue for good. Stops on
    /// the track the run started from, with the ones it skipped past back in Up Next, so Play
    /// retries from there (at the position it was aimed at) once the files can be read again.
    /// </summary>
    private void StopAfterPlaybackErrors(string reason)
    {
        _hasPendingSeekTarget = false;
        CancelAutoMixTransition("player stopped");
        CancelNaturalEndFallback();
        MarkQueueChanged();
        _audioPlayer.Stop();
        State = PlaybackState.Stopped;

        var resumeAt = Position;
        int rewound = 0;
        for (int i = _errorSkippedTracks.Count - 1; i >= 0; i--)
        {
            var (track, startAt) = _errorSkippedTracks[i];
            // Only while it is still the newest History entry: a slow run can outlive a queue
            // replacement or a Previous, and those tracks are no longer this run's to undo.
            if (History.Count == 0 || !ReferenceEquals(History[0], track)) break;
            History.RemoveAt(0);
            if (_queueHistoryDepth > 0) _queueHistoryDepth--;
            if (CurrentTrack != null) UpNext.Insert(0, CurrentTrack);
            CurrentTrack = track;
            resumeAt = startAt;
            rewound++;
        }
        _errorSkippedTracks.Clear();

        DebugLogger.Info(DebugLogger.Category.Playback, "StopAfterPlaybackErrors",
            $"reason={reason}, track={CurrentTrack?.Id}, rewound={rewound}, upNext={UpNext.Count}, history={History.Count}");
        if (CurrentTrack == null) return;

        if (rewound > 0)
        {
            LoadAlbumArt(CurrentTrack);
            Duration = CurrentTrack.Duration;
            DurationText = FormatTime(CurrentTrack.Duration);
        }
        Position = resumeAt;
        PositionText = FormatTime(resumeAt);
        PositionFraction = Duration.TotalSeconds > 0 ? resumeAt.TotalSeconds / Duration.TotalSeconds : 0;
        RemainingTimeText = FormatTime(Duration > resumeAt ? Duration - resumeAt : TimeSpan.Zero);
        _resumePositionMs = resumeAt > TimeSpan.Zero ? (long)resumeAt.TotalMilliseconds : -1;
        _resumeTrackId = CurrentTrack.Id;
        _resumeIsForPlay = true;
        if (CurrentTrack.RememberPlaybackPosition)
        {
            CurrentTrack.SavedPositionMs = (long)resumeAt.TotalMilliseconds;
            MarkPlayStateDirty(CurrentTrack);
        }
        SaveQueueStateInBackground();
    }

    /// <summary>
    /// When a local track's drive/share root cannot be reached at all, a one-line
    /// explanation for the session log; null when the root is there (so the files
    /// themselves are missing) or the path has no file-system root.
    /// </summary>
    /// <remarks>Internal for tests (InternalsVisibleTo Noctis.Tests).</remarks>
    internal static string? UnreachableRootHint(string? filePath, Func<string, bool> rootExists)
    {
        if (string.IsNullOrWhiteSpace(filePath) || VlcAudioPlayer.IsPathlessMedia(filePath))
            return null;
        string? root;
        try { root = Path.GetPathRoot(filePath); }
        catch { return null; }
        if (string.IsNullOrEmpty(root)) return null;
        bool exists;
        try { exists = rootExists(root); }
        catch { exists = false; }
        return exists
            ? null
            : $"{root} is not reachable right now — every track stored there will fail until the drive is back " +
              "(or the music folder is re-added under its new drive letter).";
    }

    /// <summary>Library publishes reconciled this session (UI thread only). The first
    /// <see cref="ReconcileLogCap"/> are bracketed in the session log (#97).</summary>
    private int _libraryReconcileCount;
    private const int ReconcileLogCap = 20;

    private void OnLibraryUpdated(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            using var timing = UiStallWatchdog.Measure("LibraryReconcile");
            // A scan's progressive fill publishes the tracks found SO FAR every 1.5 s;
            // judging "deleted" against that partial index purged the queue and stopped
            // playback the moment a folder was removed or a rescan started (GitHub #72:
            // the playing album wasn't even in the removed folder). The authoritative
            // publish follows with IsPublishingPartial false — reconcile then.
            if (_library.IsPublishingPartial)
                return;

            // #97: a startup scan that found new albums ended the process with no managed
            // exception logged. Only such a scan reconciles a restored track here (the load
            // publish lands before the queue restore), and it runs while the scan thread
            // writes its own [Scan] lines, so without these the journal's last line would
            // blame whichever scan step was running. Always on, first few publishes only.
            var reconcile = ++_libraryReconcileCount;
            var log = reconcile <= ReconcileLogCap;
            if (log)
                DebugLog.Write("Player", $"library reconcile #{reconcile}: start " +
                    $"(library={_library.Tracks.Count}, current={(CurrentTrack != null ? "set" : "none")})");
            else if (reconcile == ReconcileLogCap + 1)
                DebugLog.Write("Player", "library reconcile: later ones are not logged");

            // If library is now empty, stop playback and clear everything — unless dropped
            // files are playing from outside the library (GitHub #84); the prune below
            // then drops only the library entries. A library whose songs are all on a drive that
            // is away is not empty: the queue keeps them (marked missing) until it is back.
            if (_library.Tracks.Count == 0 && _library.OfflineTracks.Count == 0 &&
                CurrentTrack?.IsExternal != true && !UpNext.Any(t => t.IsExternal))
            {
                StopAndClear("libraryEmpty");
                if (log) DebugLog.Write("Player", $"library reconcile #{reconcile}: done (library empty)");
                return;
            }

            // Clean up UpNext and History FIRST so that if we need to advance,
            // we only advance into tracks that still exist in the library.
            // External (dropped, non-library) tracks were never indexed — not "deleted".
            // One pass and one Reset per list: a Remove per deleted track was a linear search
            // plus a queue-panel renumber each, thousands of them when a removed folder was
            // under a whole-library shuffle.
            var keptUpNext = UpNext.Where(t => t.IsExternal || _library.GetTrackById(t.Id) != null).ToList();
            if (keptUpNext.Count != UpNext.Count)
            {
                CancelAutoMixTransition("queue changed");
                MarkQueueChanged();
                UpNext.ReplaceAll(keptUpNext);
            }

            var keptHistory = History.Where(t => t.IsExternal || _library.GetTrackById(t.Id) != null).ToList();
            if (keptHistory.Count != History.Count)
                History.ReplaceAll(keptHistory);

            // Check if current track was deleted
            if (CurrentTrack is { IsExternal: false } && _library.GetTrackById(CurrentTrack.Id) == null)
            {
                DebugLogger.Info(DebugLogger.Category.Playback, "CurrentTrackRemoved",
                    $"track={CurrentTrack.Id}, state={State}, upNext={UpNext.Count}, " +
                    $"action={(UpNext.Count == 0 ? "stop" : State == PlaybackState.Playing ? "advance" : "load")}");
                // Current track was deleted, skip to next or stop
                if (UpNext.Count > 0 && State == PlaybackState.Playing)
                {
                    // Not a natural end: Repeat One replayed the removed file and the
                    // stop-after branch flagged Stopped over a track still playing. Move on
                    // like a skip, but a pending stop-after (the sleep timer's end of track)
                    // carries over to the track that now plays.
                    var stopAfter = StopAfterCurrentTrack;
                    AdvanceQueue(QueueAdvanceReason.UserSkip);
                    if (stopAfter && State == PlaybackState.Playing)
                        StopAfterCurrentTrack = true;
                }
                else if (UpNext.Count > 0)
                {
                    LoadNextWithoutPlaying();
                }
                else
                {
                    StopAndClear("currentTrackRemoved");
                }
            }

            // Reload album art in case artwork was changed via metadata editor
            if (CurrentTrack != null)
            {
                // A rescan of the playing file (every tag save re-imports it) gave the library a
                // new Track; the player kept the old one, so the bar, lyrics page and Now Playing
                // showed the tags from before the edit (Discord, NJZ).
                if (!CurrentTrack.IsExternal && _library.GetTrackById(CurrentTrack.Id) is { } own
                    && CurrentTrack.CopyTagsFrom(own))
                    CurrentTrack.NotifyMetadataUpdated();
                // The decodes LoadAlbumArt starts run on the pool; "album art" brackets
                // only its UI-thread part (cache hit, CurrentArtPath, animated cover).
                if (log) DebugLog.Write("Player", $"library reconcile #{reconcile}: album art");
                LoadAlbumArt(CurrentTrack);
                // Force converter-based bindings on CurrentTrack.* to re-evaluate
                if (log) DebugLog.Write("Player", $"library reconcile #{reconcile}: CurrentTrack re-raise");
                OnPropertyChanged(nameof(CurrentTrack));
            }

            // The playing track's album may have just been imported (or removed).
            ViewCurrentTrackAlbumCommand.NotifyCanExecuteChanged();
            OpenTitleTargetCommand.NotifyCanExecuteChanged();
            if (log) DebugLog.Write("Player", $"library reconcile #{reconcile}: done");
        });
    }

    /// <summary>
    /// The paused or stopped current track left the library: stage the next queued track
    /// the way a restored session is staged — loaded, Stopped, waiting for Play. Advancing
    /// played it, so audio started by itself when a startup scan dropped the restored
    /// track's moved file, or when a paused track's album was removed.
    /// </summary>
    private void LoadNextWithoutPlaying()
    {
        _seekDebounceTimer?.Dispose();
        _seekDebounceTimer = null;
        _hasPendingSeekTarget = false;
        CancelAutoMixTransition("current track removed");
        CancelNaturalEndFallback();
        _audioPlayer.Stop();

        // Same pick as an advance: explicit tracks the filter blocks are passed over.
        PruneBlockedExplicit();
        if (UpNext.Count == 0)
        {
            StopAndClear("currentTrackRemoved");
            return;
        }

        MarkQueueChanged();
        var next = UpNext[0];
        UpNext.RemoveAt(0);
        _resumePositionMs = -1;
        State = PlaybackState.Stopped;
        CurrentTrack = next;
        Duration = next.Duration;
        DurationText = FormatTime(next.Duration);
        RemainingTimeText = FormatTime(next.Duration);
        Position = TimeSpan.Zero;
        PositionFraction = 0;
        PositionText = "0:00";
        SaveQueueStateInBackground();
    }

    internal static string FormatTime(TimeSpan ts)
    {
        return ts.TotalHours >= 1
            ? ts.ToString(@"h\:mm\:ss")
            : ts.ToString(@"m\:ss");
    }
}
