using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Services;

namespace Noctis.ViewModels;

/// <summary>The four exclusive looks of the lyrics page's background.</summary>
public enum LyricsBackgroundMode { Artwork, Solid, Gradient, Video }

/// <summary>What the playing song shows behind its lyrics, and why (the pop-up's top line).</summary>
public enum LyricsBackgroundShown
{
    /// <summary>No song: the line says what songs will show.</summary>
    NothingPlaying,
    /// <summary>The user's choice (a mode, the default video included).</summary>
    Choice,
    /// <summary>The song's own lyrics background video (looping, or in step as its music video).</summary>
    SongVideo,
    /// <summary>The song's album's own video.</summary>
    AlbumVideo,
    /// <summary>The song's music video from disk, behind the lyrics (Settings: Behind lyrics).</summary>
    MusicVideo,
    /// <summary>A music video streamed from YouTube: always behind the lyrics.</summary>
    StreamedMusicVideo,
}

/// <summary>
/// Discord 12-17 (Halil): the lyrics page's background was set in four places that silently
/// override each other (the Background Color pop-up, the Lyrics Background Video picker,
/// Settings › Lyrics › Flowing, Settings › Music videos › Behind lyrics), and Solid or Gradient
/// stopped the flowing motion while its setting still looked on. The Lyrics Background pop-up
/// (owner's design A) puts them in one place: an exclusive Artwork | Solid | Gradient | Video
/// switch with that mode's options, and a top line saying which layer the playing song shows.
///
/// Nothing new is stored but <see cref="SettingsViewModel.LyricsBackgroundMediaOn"/>: Artwork /
/// Solid / Gradient stay the lyrics page's own (LyricsViewModel, saved as before), the motion
/// and the video options stay in SettingsViewModel, and PlayerViewModel stays the truth for
/// what plays. Video = a default clip chosen and on; leaving Video turns it off but keeps the
/// file, so coming back restores it.
/// </summary>
public partial class LyricsBackgroundViewModel : ViewModelBase, IDisposable
{
    public LyricsViewModel Lyrics { get; }
    public PlayerViewModel Player { get; }
    /// <summary>Null only where no Settings exist (a bare lyrics page in tests): the motion and
    /// video options then hide.</summary>
    public SettingsViewModel? Settings { get; }

    public bool HasSettings => Settings is not null;

    /// <summary>The view's file picker for a video (null = cancelled).</summary>
    public Func<Task<string?>>? PickFile { get; set; }

    /// <summary>Video was picked with no default clip yet: its tab shows (to choose one) while
    /// the page keeps the colour mode, so it is never left blank.</summary>
    private bool _pendingVideo;
    private bool _disposed;

    public LyricsBackgroundViewModel(LyricsViewModel lyrics, PlayerViewModel player, SettingsViewModel? settings)
    {
        Lyrics = lyrics;
        Player = player;
        Settings = settings;
        Lyrics.PropertyChanged += OnLyricsChanged;
        Player.PropertyChanged += OnPlayerChanged;
        if (Settings is not null)
        {
            Settings.PropertyChanged += OnSettingsChanged;
            Settings.FlowingOptions.CollectionChanged += OnFlowingOptionsChanged;
        }
        Refresh();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Lyrics.PropertyChanged -= OnLyricsChanged;
        Player.PropertyChanged -= OnPlayerChanged;
        if (Settings is not null)
        {
            Settings.PropertyChanged -= OnSettingsChanged;
            Settings.FlowingOptions.CollectionChanged -= OnFlowingOptionsChanged;
        }
    }

    // ── The mode ──

    /// <summary>What the user's choice is (and what every song without its own video shows).</summary>
    public LyricsBackgroundMode ActiveMode =>
        Settings?.IsLyricsBackgroundVideoMode == true ? LyricsBackgroundMode.Video
        : Lyrics.IsColorModeArtwork ? LyricsBackgroundMode.Artwork
        : Lyrics.IsColorModeGradient ? LyricsBackgroundMode.Gradient
        : LyricsBackgroundMode.Solid;

    /// <summary>The switch's tab: the active mode, or Video while one is being chosen.</summary>
    public LyricsBackgroundMode ShownMode => _pendingVideo && ActiveMode != LyricsBackgroundMode.Video
        ? LyricsBackgroundMode.Video : ActiveMode;

    public bool IsShownArtwork => ShownMode == LyricsBackgroundMode.Artwork;
    public bool IsShownSolid => ShownMode == LyricsBackgroundMode.Solid;
    public bool IsShownGradient => ShownMode == LyricsBackgroundMode.Gradient;
    public bool IsShownVideo => ShownMode == LyricsBackgroundMode.Video;

    /// <summary>The switch: Artwork, Solid, Gradient or Video (the enum's name).</summary>
    [RelayCommand]
    private async Task SelectMode(string? mode)
    {
        if (!Enum.TryParse<LyricsBackgroundMode>(mode, out var chosen)) return;
        if (chosen == LyricsBackgroundMode.Video)
        {
            if (Settings is null) return;
            if (Settings.HasLyricsBackgroundMedia)
            {
                _pendingVideo = false;
                Settings.LyricsBackgroundMediaOn = true;
                Refresh();
                return;
            }
            // No default clip yet: the Video tab shows, offering Choose video, and the page keeps
            // what it shows. The tab itself never opens the file picker (owner 12-18: a click on
            // Video "automatically clicks and opens the Choose Video button"); only Choose does.
            _pendingVideo = true;
            Refresh();
            return;
        }

        _pendingVideo = false;
        // Leaving Video stops the default clip; its file stays for coming back.
        if (Settings is not null) Settings.LyricsBackgroundMediaOn = false;
        switch (chosen)
        {
            case LyricsBackgroundMode.Artwork:
                // Already Artwork: a tap is not a reset of its colours.
                if (!Lyrics.IsColorModeArtwork) await Lyrics.SelectColorModeArtworkCommand.ExecuteAsync(null);
                break;
            case LyricsBackgroundMode.Solid:
                await Lyrics.SelectColorModeSolidCommand.ExecuteAsync(null);
                break;
            case LyricsBackgroundMode.Gradient:
                await Lyrics.SelectColorModeGradientCommand.ExecuteAsync(null);
                break;
        }
        Refresh();
    }

    // ── Video ──

    public bool HasDefaultVideo => Settings?.HasLyricsBackgroundMedia == true;

    /// <summary>"MP4 · 12.4 MB" for the default clip; empty without one.</summary>
    public string DefaultVideoInfo => HasDefaultVideo
        ? LyricsBackgroundPickerViewModel.DescribeClip(Settings!.LyricsBackgroundMediaPath) : string.Empty;

    /// <summary>Choose (or Change) the default clip: copied as before, and Video mode.</summary>
    [RelayCommand]
    private async Task ChooseDefaultVideo()
    {
        if (Settings is null || PickFile is null) return;
        string? path;
        try { path = await PickFile(); }
        catch (Exception ex)
        {
            DebugLogger.Warn(DebugLogger.Category.UI, "LyricsBackground.Pick", ex.Message);
            return;
        }
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        await Settings.SetLyricsBackgroundMediaAsync(path);
        _pendingVideo = false;
        Refresh();
    }

    /// <summary>Remove the default clip (and its copy), as the picker's Remove does. The tab
    /// stays on Video, offering Choose; the page shows the colour mode.</summary>
    [RelayCommand]
    private void RemoveDefaultVideo()
    {
        if (Settings is null || !Settings.HasLyricsBackgroundMedia) return;
        _pendingVideo = true;
        Settings.ClearLyricsBackgroundMediaCommand.Execute(null);
        Refresh();
    }

    /// <summary>Where a song's music video plays: In Cover (false) or Behind Lyrics (true).
    /// The same switch as Settings › Music videos › Behind lyrics.</summary>
    public bool MusicVideoBehindLyrics
    {
        get => Settings?.MusicVideoAsBackground == true;
        set
        {
            if (Settings is null || Settings.MusicVideoAsBackground == value) return;
            Settings.MusicVideoAsBackground = value;
        }
    }

    public bool MusicVideoInCover
    {
        get => !MusicVideoBehindLyrics;
        set { if (value) MusicVideoBehindLyrics = false; }
    }

    /// <summary>"Songs: 3, albums: 1" with their own video; a hint when none has.</summary>
    public string OwnVideosText
    {
        get
        {
            var keys = Settings?.LyricsBackgroundOverrideKeys.ToList() ?? new();
            var songs = keys.Count(k => k.StartsWith("track:", StringComparison.OrdinalIgnoreCase));
            var albums = keys.Count(k => k.StartsWith("album:", StringComparison.OrdinalIgnoreCase));
            return songs + albums == 0 ? Loc.T("LyricsBg.OwnVideosNone") : Loc.T("LyricsBg.OwnVideosCount", songs, albums);
        }
    }

    // ── The top line ──

    [ObservableProperty] private LyricsBackgroundShown _shown;
    [ObservableProperty] private string _statusTitle = string.Empty;
    [ObservableProperty] private string _statusDetail = string.Empty;
    /// <summary>Something of the song's own covers the user's choice (the line is marked).</summary>
    [ObservableProperty] private bool _statusCoversChoice;
    /// <summary>The song's or album's own video can be removed from here (the file it came from stays).</summary>
    [ObservableProperty] private bool _canRemoveOverride;
    /// <summary>A music video behind the lyrics by the setting: it can go back in the cover.</summary>
    [ObservableProperty] private bool _canPutMusicVideoInCover;
    /// <summary>The line's picture: the cover (Artwork), the colour (Solid / Gradient), else a video glyph.</summary>
    [ObservableProperty] private Bitmap? _statusArt;
    [ObservableProperty] private IBrush? _statusBrush;
    [ObservableProperty] private bool _statusShowsGlyph;
    /// <summary>The glyph is a video (else the palette: Artwork with no cover yet).</summary>
    [ObservableProperty] private bool _statusGlyphIsVideo;

    /// <summary>The user's choice in words: "Artwork, Drift", "Solid, Deep Navy", "Video".</summary>
    [ObservableProperty] private string _choiceText = string.Empty;

    private string? _removeKey;

    /// <summary>Removes the song's or album's own video shown now: that override only.</summary>
    [RelayCommand]
    private void RemoveOverride()
    {
        if (_removeKey is not { } key || Settings is null) return;
        Settings.ClearLyricsBackgroundOverride(key);
        Refresh();
    }

    /// <summary>The music video behind the lyrics goes back in the cover (the Behind lyrics setting off).</summary>
    [RelayCommand]
    private void PutMusicVideoInCover() => MusicVideoBehindLyrics = false;

    private string MotionLabel()
    {
        if (Settings is null) return Loc.T("LyricsBg.Still");
        return Settings.SelectedFlowingOption?.Label ?? Loc.T("LyricsBg.Still");
    }

    private string SwatchLabel(bool gradient)
    {
        var key = Lyrics.ActiveSwatchKey ?? string.Empty;
        if (key.Length == 0) return Loc.T("LyricsBg.Auto");
        var swatches = gradient ? Lyrics.GradientSwatches : Lyrics.SolidSwatches;
        return swatches.FirstOrDefault(s => s.Key == key)?.Name ?? Loc.T("LyricsBg.Auto");
    }

    private string DescribeChoice() => ActiveMode switch
    {
        LyricsBackgroundMode.Artwork => Loc.T("LyricsBg.ModeWithDetail", Loc.T("Lyrics.Artwork"), MotionLabel()),
        LyricsBackgroundMode.Solid => Loc.T("LyricsBg.ModeWithDetail", Loc.T("Lyrics.Solid"), SwatchLabel(gradient: false)),
        LyricsBackgroundMode.Gradient => Loc.T("LyricsBg.ModeWithDetail", Loc.T("Lyrics.Gradient"), SwatchLabel(gradient: true)),
        _ => Loc.T("LyricsBg.Video"),
    };

    /// <summary>Re-reads every source: the top line, the switch, the Video options.</summary>
    public void Refresh()
    {
        if (_disposed) return;
        var choice = DescribeChoice();
        ChoiceText = choice;
        if (Settings is not null) Settings.LyricsBackgroundSummary = choice;

        var track = Player.CurrentTrack;
        string? removeKey = null;
        LyricsBackgroundShown shown;
        if (track is null) shown = LyricsBackgroundShown.NothingPlaying;
        else if (Player.ShowsMusicVideoBackdrop)
        {
            if (Player.IsOwnLyricsVideoPlaying)
            {
                shown = LyricsBackgroundShown.SongVideo;
                removeKey = LyricsBackgroundOverrides.KeyForTrack(track);
            }
            else shown = Player.IsStreamingMusicVideo ? LyricsBackgroundShown.StreamedMusicVideo : LyricsBackgroundShown.MusicVideo;
        }
        else if (Player.ShowsLyricsBackgroundMedia)
        {
            var path = Player.LyricsBackgroundMediaPath;
            var songKey = LyricsBackgroundOverrides.KeyForTrack(track);
            var albumKey = LyricsBackgroundOverrides.KeyForAlbumId(track.AlbumId);
            if (SamePath(Settings?.GetLyricsBackgroundOverridePath(songKey), path)) { shown = LyricsBackgroundShown.SongVideo; removeKey = songKey; }
            else if (SamePath(Settings?.GetLyricsBackgroundOverridePath(albumKey), path)) { shown = LyricsBackgroundShown.AlbumVideo; removeKey = albumKey; }
            else shown = LyricsBackgroundShown.Choice;
        }
        else shown = LyricsBackgroundShown.Choice;

        _removeKey = removeKey;
        Shown = shown;
        CanRemoveOverride = removeKey is not null && Settings is not null;
        CanPutMusicVideoInCover = shown == LyricsBackgroundShown.MusicVideo && Settings?.MusicVideoAsBackground == true;
        StatusCoversChoice = shown is LyricsBackgroundShown.SongVideo or LyricsBackgroundShown.AlbumVideo
            or LyricsBackgroundShown.MusicVideo or LyricsBackgroundShown.StreamedMusicVideo;
        (StatusTitle, StatusDetail) = shown switch
        {
            LyricsBackgroundShown.NothingPlaying => (Loc.T("LyricsBg.NothingPlaying"), Loc.T("LyricsBg.NothingPlayingDetail", choice)),
            LyricsBackgroundShown.SongVideo => (Loc.T("LyricsBg.SongVideo"), Loc.T("LyricsBg.CoversChoice", choice)),
            LyricsBackgroundShown.AlbumVideo => (Loc.T("LyricsBg.AlbumVideo"), Loc.T("LyricsBg.CoversChoice", choice)),
            LyricsBackgroundShown.MusicVideo => (Loc.T("LyricsBg.MusicVideoBehind"), Loc.T("LyricsBg.CoversChoice", choice)),
            LyricsBackgroundShown.StreamedMusicVideo => (Loc.T("LyricsBg.StreamBehind"), Loc.T("LyricsBg.CoversChoice", choice)),
            _ => (Loc.T("LyricsBg.ShowingNow", choice), Loc.T("LyricsBg.ShowingNowDetail")),
        };

        // The picture: what the line names.
        var pictureMode = shown is LyricsBackgroundShown.Choice or LyricsBackgroundShown.NothingPlaying ? ActiveMode : LyricsBackgroundMode.Video;
        StatusArt = pictureMode == LyricsBackgroundMode.Artwork ? Player.AlbumArt : null;
        StatusBrush = pictureMode is LyricsBackgroundMode.Solid or LyricsBackgroundMode.Gradient ? Lyrics.FullBackgroundBrush : null;
        StatusShowsGlyph = StatusArt is null && StatusBrush is null;
        StatusGlyphIsVideo = pictureMode == LyricsBackgroundMode.Video;

        OnPropertyChanged(nameof(ActiveMode));
        OnPropertyChanged(nameof(ShownMode));
        OnPropertyChanged(nameof(IsShownArtwork));
        OnPropertyChanged(nameof(IsShownSolid));
        OnPropertyChanged(nameof(IsShownGradient));
        OnPropertyChanged(nameof(IsShownVideo));
        OnPropertyChanged(nameof(HasDefaultVideo));
        OnPropertyChanged(nameof(DefaultVideoInfo));
        OnPropertyChanged(nameof(MusicVideoBehindLyrics));
        OnPropertyChanged(nameof(MusicVideoInCover));
        OnPropertyChanged(nameof(OwnVideosText));
    }

    private static bool SamePath(string? a, string? b) =>
        !string.IsNullOrEmpty(a) && !string.IsNullOrEmpty(b) && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    // ── Following the sources (song changes included, while the pop-up is open) ──

    private void OnLyricsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(LyricsViewModel.IsColorModeArtwork) or nameof(LyricsViewModel.IsColorModeSolid)
            or nameof(LyricsViewModel.IsColorModeGradient) or nameof(LyricsViewModel.ActiveSwatchKey)
            or nameof(LyricsViewModel.FullBackgroundBrush))
            Refresh();
    }

    private void OnPlayerChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PlayerViewModel.CurrentTrack) or nameof(PlayerViewModel.AlbumArt)
            or nameof(PlayerViewModel.LyricsBackgroundMediaPath) or nameof(PlayerViewModel.ShowsLyricsBackgroundMedia)
            or nameof(PlayerViewModel.ShowsMusicVideoBackdrop) or nameof(PlayerViewModel.IsOwnLyricsVideoPlaying)
            or nameof(PlayerViewModel.IsStreamingMusicVideo) or nameof(PlayerViewModel.HasVideoBehindLyrics)
            or nameof(PlayerViewModel.CurrentMusicVideoPath))
            Refresh();
    }

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SettingsViewModel.LyricsBackgroundMediaPath) or nameof(SettingsViewModel.LyricsBackgroundMediaOn)
            or nameof(SettingsViewModel.MusicVideoAsBackground) or nameof(SettingsViewModel.SelectedFlowingOption)
            or nameof(SettingsViewModel.LyricsFlowingLightEnabled) or nameof(SettingsViewModel.LyricsFlowingStyle))
            Refresh();
    }

    private void OnFlowingOptionsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) => Refresh();
}
