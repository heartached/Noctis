using System.ComponentModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Noctis.Services;

namespace Noctis.ViewModels;

/// <summary>
/// Settings › Artwork › Artist videos on the artist page: while the page is the current view
/// and both Animated Artwork and Artist videos are on, the artist's Apple Music motion video is
/// fetched (or taken from the cache) and the hero plays it. Leaving the page clears it, so only
/// the page on screen ever holds a video. The "…" menu removes it for good.
/// </summary>
public partial class ArtistDetailViewModel
{
    private CancellationTokenSource? _artistVideoCts;
    private PropertyChangedEventHandler? _artistVideoSettingsHandler;

    /// <summary>The shared fetcher; tests swap it out.</summary>
    internal Func<ArtistVideoAutoFetcher?> ArtistVideoFetcherProvider { get; set; } = () => MetadataHelper.ArtistVideoFetcher;

    /// <summary>The running fetch, for tests.</summary>
    internal Task ArtistVideoTask { get; private set; } = Task.CompletedTask;

    /// <summary>The cached video the hero plays; null keeps today's still hero.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasArtistVideo), nameof(CanRemoveArtistVideo))]
    private string? _artistVideoPath;

    public bool HasArtistVideo => !string.IsNullOrEmpty(ArtistVideoPath);

    /// <summary>Keeps the playing video out of the cache's eviction and Clear (LibVLC does not
    /// stop a delete of the file it plays).</summary>
    private IDisposable? _artistVideoHold;

    partial void OnArtistVideoPathChanged(string? value)
    {
        _artistVideoHold?.Dispose();
        _artistVideoHold = string.IsNullOrEmpty(value) ? null : AnimatedArtworkCache.Hold(value);
    }

    /// <summary>The hero's decode cap for the video (VideoBackdrop.MaxDecodeSide), from Settings ›
    /// Artwork › Artist Video Quality: 960 px at Standard, the stream's own size at 1080p and 2160p
    /// (decoded at 960 px they would look no sharper than Standard). Set before
    /// <see cref="ArtistVideoPath"/>, which is when the hero reads it.</summary>
    [ObservableProperty]
    private int _artistVideoDecodeSide = Noctis.Controls.VideoBackdrop.MaxLongSide;

    internal static int DecodeSideFor(string? quality)
        => Math.Max(Noctis.Controls.VideoBackdrop.MaxLongSide, Models.ArtistVideoQualities.WantedLongSide(quality));

    private string ArtistVideoQuality => Models.ArtistVideoQualities.Normalize(_settings?.ArtistVideoQuality);

    /// <summary>The hero's decoder threads for the video (VideoBackdrop.DecoderThreads), set with
    /// <see cref="ArtistVideoDecodeSide"/> before the path.</summary>
    [ObservableProperty]
    private int _artistVideoDecoderThreads = DecoderThreadsFor(Models.ArtistVideoQualities.Standard);

    /// <summary>
    /// Decoder threads per quality, instead of LibVLC's own count (6 for H.264, 10 for H.265 on a
    /// 24-thread machine; each thread holds pictures of its own). Measured with the real player
    /// (ArtistVideoPerfProbeTests.DecodeCost_PerQuality, 11-30): 2160p H.265 10-bit took ~1.43 GB
    /// at 10 threads against ~0.96 GB at 3, every frame on time at both; one thread fell behind
    /// (21.5 fps) and would on a slower laptop core too. Standard and 1080p H.264 decode at well
    /// under half a core on one thread; two leave room on a laptop.
    /// </summary>
    internal static int DecoderThreadsFor(string? quality) => Models.ArtistVideoQualities.Normalize(quality) switch
    {
        Models.ArtistVideoQualities.P2160 => 3,
        _ => 2,
    };

    /// <summary>The threads for a file: those of the setting or of the file's own quality,
    /// whichever is more (a 2160p file standing in at Standard still needs a 2160p decoder).</summary>
    internal static int DecoderThreadsFor(string? quality, string path)
        => Math.Max(DecoderThreadsFor(quality), DecoderThreadsFor(ArtistVideoAutoFetcher.QualityOfPath(path)));

    /// <summary>
    /// The artist's video is in the cache and about to play: the hero holds the sharp portrait
    /// back (only the blurred glow shows), so the page does not flash the portrait for the
    /// moment the file takes to open. It stays held back while the video is on screen: let go
    /// on the first frame, it came back for the quarter second the still art takes to fade out
    /// under the video (owner 11-27). Cleared when the video goes or does not come after all,
    /// by leaving the page, and after <see cref="ArtistVideoPendingLimit"/> without a frame
    /// (a file that never decodes: the portrait comes back).
    /// </summary>
    [ObservableProperty]
    private bool _artistVideoPending;

    /// <summary>How long the portrait waits for a cached video's first frame.</summary>
    internal static TimeSpan ArtistVideoPendingLimit { get; set; } = TimeSpan.FromSeconds(2.5);

    /// <summary>
    /// The artist's video is being looked up or downloaded (nothing cached yet): the hero shows
    /// a small loading mark, so a first visit does not look like nothing is happening for the
    /// seconds the download takes (owner 11-27). Only after <see cref="ArtistVideoLoadingDelay"/>,
    /// so a quick "Apple has none" never flashes it; cleared when the fetch ends either way.
    /// </summary>
    [ObservableProperty]
    private bool _isArtistVideoLoading;

    /// <summary>How long a fetch runs before the loading mark shows.</summary>
    internal static TimeSpan ArtistVideoLoadingDelay { get; set; } = TimeSpan.FromMilliseconds(400);

    private async Task ShowArtistVideoLoadingLaterAsync(CancellationToken ct)
    {
        try { await Task.Delay(ArtistVideoLoadingDelay, ct); }
        catch (OperationCanceledException) { return; }
        if (!ct.IsCancellationRequested && !HasArtistVideo && !ArtistVideoTask.IsCompleted)
            IsArtistVideoLoading = true;
    }

    /// <summary>The artist's own album titles in the library: they tell Apple's artists of one
    /// name apart (ITunesArtworkService.PickNamesakeByAlbumsAsync).</summary>
    internal IReadOnlyList<string> LibraryAlbumTitles()
        => _allReleases.Select(a => a.Name).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct().ToList();

    private bool _artistVideoOnScreen;

    /// <summary>The hero's video put its first frame on screen (true) or went away (false): the view.</summary>
    internal void OnArtistVideoFrame(bool hasFrame)
    {
        _artistVideoOnScreen = hasFrame;
        if (!hasFrame) ArtistVideoPending = false;
    }

    private async Task EndArtistVideoPendingLaterAsync(CancellationToken ct)
    {
        try { await Task.Delay(ArtistVideoPendingLimit, ct); }
        catch (OperationCanceledException) { return; }
        if (!_artistVideoOnScreen) ArtistVideoPending = false;
    }

    /// <summary>
    /// The Settings sheet is over the page (MainWindowViewModel). The hero video holds its
    /// frame meanwhile: under the sheet's live blur every video frame made the blur re-render
    /// the whole app (probe: ~10 stand-in retakes a second for a 24 fps hero).
    /// </summary>
    [ObservableProperty]
    private bool _isCovered;

    /// <summary>The menu's Remove Artist Video: shown while a video plays here.</summary>
    public bool CanRemoveArtistVideo => HasArtistVideo;

    /// <summary>Both switches: Animated Artwork and Artist videos.</summary>
    internal static bool ArtistVideosAllowed(SettingsViewModel? settings)
        => settings is { EnableAnimatedCovers: true, ArtistVideos: true };

    /// <summary>Follows the two switches while the page is open (turning either off stops the video).</summary>
    private void WatchArtistVideoSettings()
    {
        if (_settings == null) return;
        _artistVideoSettingsHandler = (_, e) =>
        {
            if (e.PropertyName is nameof(SettingsViewModel.EnableAnimatedCovers) or nameof(SettingsViewModel.ArtistVideos))
                Dispatcher.UIThread.Post(() =>
                {
                    if (!_isActive) return;
                    if (ArtistVideosAllowed(_settings)) { if (!HasArtistVideo) StartArtistVideo(); }
                    else StopArtistVideo();
                });
            // Another quality while the video plays: it keeps playing, and the new one is fetched
            // now, ready for the next visit (ArtistVideoAutoFetcher.ReplaceForQualityAsync).
            else if (e.PropertyName is nameof(SettingsViewModel.ArtistVideoQuality))
                Dispatcher.UIThread.Post(() =>
                {
                    if (_isActive && HasArtistVideo && _artistVideoClip is { } clip)
                        OnArtistVideoClipSize(clip.Width, clip.Height);
                });
        };
        _settings.PropertyChanged += _artistVideoSettingsHandler;
    }

    private void UnwatchArtistVideoSettings()
    {
        if (_settings != null && _artistVideoSettingsHandler != null)
            _settings.PropertyChanged -= _artistVideoSettingsHandler;
        _artistVideoSettingsHandler = null;
    }

    // ── Video or picture (Discord 12-03: "a button to switch between the video and the normal
    // artist picture"): a two-segment pill on the hero, remembered per artist ──

    private bool _showsArtistPicture;

    /// <summary>The user picked Picture for this artist: the hero shows the portrait, and the video
    /// is neither fetched nor played (its player and decoder are let go, as on leaving the page).
    /// The pill's Picture segment; setting it switches.</summary>
    public bool ShowsArtistPicture
    {
        get => _showsArtistPicture;
        set { if (value) ShowArtistPicture(); else ShowArtistVideo(); }
    }

    /// <summary>The pill's Video segment; setting it switches.</summary>
    public bool ShowsArtistVideo
    {
        get => !_showsArtistPicture;
        set { if (value) ShowArtistVideo(); else ShowArtistPicture(); }
    }

    private void SetShowsArtistPicture(bool value)
    {
        if (_showsArtistPicture == value) return;
        _showsArtistPicture = value;
        OnPropertyChanged(nameof(ShowsArtistPicture));
        OnPropertyChanged(nameof(ShowsArtistVideo));
    }

    /// <summary>The Video / Picture pill shows: the artist has a video (playing now, or cached
    /// while Picture is picked), and both switches are on.</summary>
    [ObservableProperty]
    private bool _canSwitchArtistVideo;

    /// <summary>The pill's Picture: the video stops now and stays off for this artist.</summary>
    internal void ShowArtistPicture()
    {
        if (_showsArtistPicture) return;
        ArtistVideoFetcherProvider()?.SetShowsPicture(Artist.Id, true);
        var canSwitch = CanSwitchArtistVideo;
        StopArtistVideo();
        SetShowsArtistPicture(true);
        CanSwitchArtistVideo = canSwitch;
        // The still header keeps the artist's lettering.
        if (ArtistVideosAllowed(_settings) && ArtistVideoFetcherProvider() is { } fetcher)
            StartArtistLogo(fetcher, Task.CompletedTask);
    }

    /// <summary>The pill's Video: the cached video plays again (or is fetched, if it was evicted).</summary>
    internal void ShowArtistVideo()
    {
        if (!_showsArtistPicture) return;
        ArtistVideoFetcherProvider()?.SetShowsPicture(Artist.Id, false);
        SetShowsArtistPicture(false);
        StartArtistVideo(keepSwitch: true);
    }

    // ── The artist's logo (Apple Music's lettering of the name, Discord 12-03) ──

    /// <summary>The artist's logo image (Apple Music's artistLogo), with both switches on and the
    /// artist not blocked: over the video and on the still header alike (no video, the video
    /// loading, Picture picked). Null shows the name.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasArtistLogo)), NotifyPropertyChangedFor(nameof(ArtistLogoTint))]
    private string? _artistLogoPath;

    /// <summary>The lettering's colour ("rrggbb", the logo's bgColor on the page).</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ArtistLogoTint))]
    private string? _artistLogoColor;

    /// <summary>The colour under the name: the page colour the hero fades into (the view sets it
    /// from AppMainBackground and again on every theme change). Null: not known, the name shows.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasArtistLogo)), NotifyPropertyChangedFor(nameof(ArtistLogoTint))]
    private Avalonia.Media.Color? _heroSurfaceColor;

    /// <summary>The logo stands in for the name: there is one and the surface under the name is
    /// known. Where its own colour does not read there it is drawn in <see cref="ArtistLogoTint"/>
    /// (owner 12-07: a white lettering left the plain name on a light theme, so the same artist's
    /// page looked different there).</summary>
    public bool HasArtistLogo => !string.IsNullOrEmpty(ArtistLogoPath) && HeroSurfaceColor != null;

    /// <summary>
    /// The colour the lettering is drawn in instead of its own, or null to leave it as it is: its
    /// own colour (or one that is not known) does not read on the surface under the name
    /// (<see cref="LogoReadsOn"/>), a cream logo on the Light page or a black one on a dark page.
    /// White on a dark surface, near black on a light one. The lettering is one flat colour on a
    /// clear ground, so only the colour changes.
    /// </summary>
    public Avalonia.Media.Color? ArtistLogoTint
        => !HasArtistLogo || LogoReadsOn(ArtistLogoColor, HeroSurfaceColor) ? null
            : ThemeDerivation.IsDarkSurface(HeroSurfaceColor!.Value) ? Avalonia.Media.Colors.White : LogoInkOnLight;

    /// <summary>The lettering on a light surface, when its own colour does not read there.</summary>
    internal static readonly Avalonia.Media.Color LogoInkOnLight = Avalonia.Media.Color.FromRgb(0x14, 0x14, 0x14);

    /// <summary>The contrast a logo needs against the surface under it (WCAG's 3:1 for large text).</summary>
    internal const double LogoMinContrast = 3.0;

    /// <summary>The logo's colour against the surface (its alpha aside: the hero's fade ends in the
    /// opaque page colour) reaches <see cref="LogoMinContrast"/>. False when either is not known.</summary>
    internal static bool LogoReadsOn(string? logoColor, Avalonia.Media.Color? surface)
    {
        if (surface is not { } under || string.IsNullOrEmpty(logoColor)
            || !Avalonia.Media.Color.TryParse("#" + logoColor, out var ink)) return false;
        return ThemeDerivation.ContrastRatio(ink, Avalonia.Media.Color.FromRgb(under.R, under.G, under.B)) >= LogoMinContrast;
    }

    /// <summary>The logo fetch started with the page, for tests.</summary>
    internal Task ArtistLogoTask { get; private set; } = Task.CompletedTask;

    private CancellationTokenSource? _artistLogoCts;

    /// <summary>Shows the cached logo at once, else looks it up once <paramref name="after"/> (the
    /// video lookup, which records the page's logo) is done. No page is read for it when the
    /// video lookup already read the page.</summary>
    private void StartArtistLogo(ArtistVideoAutoFetcher fetcher, Task after)
    {
        _artistLogoCts?.Cancel();
        var cts = new CancellationTokenSource();
        _artistLogoCts = cts;
        if (fetcher.CachedLogo(Artist.Id) is { } cached)
        {
            ShowLogo(cached);
            ArtistLogoTask = Task.CompletedTask;
            return;
        }
        ArtistLogoTask = FetchArtistLogoAsync(fetcher, Artist.Id, after, cts.Token);
    }

    private void ShowLogo(CachedArtistLogo? logo)
    {
        ArtistLogoColor = logo?.Color;
        ArtistLogoPath = logo?.Path;
    }

    private async Task FetchArtistLogoAsync(ArtistVideoAutoFetcher fetcher, Guid artistId, Task after, CancellationToken ct)
    {
        try
        {
            try { await after; } catch { /* the video's own handling */ }
            if (ct.IsCancellationRequested) return;
            var logo = await Task.Run(() => fetcher.FetchLogoAsync(artistId, ct), ct);
            if (ct.IsCancellationRequested) return;
            ShowLogo(logo);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            DebugLog.Write(ITunesArtworkService.LogSource, $"artist logo: artist page: {ex.Message}");
        }
    }

    /// <summary>The page is on screen: show the artist's video when the settings ask for it.</summary>
    internal void StartArtistVideo() => StartArtistVideo(keepSwitch: false);

    /// <param name="keepSwitch">Back from Picture: the pill stays while the video opens (it goes
    /// only if the video turns out to be gone for good).</param>
    private void StartArtistVideo(bool keepSwitch)
    {
        var hadSwitch = keepSwitch && CanSwitchArtistVideo;
        StopArtistVideo();
        if (!ArtistVideosAllowed(_settings) || ArtistName.Length == 0) return;
        if (ArtistVideoFetcherProvider() is not { } fetcher) return;
        SetShowsArtistPicture(fetcher.ShowsPicture(Artist.Id));
        if (_showsArtistPicture)
        {
            // Nothing is fetched or played; the pill stays so the video can be had back.
            CanSwitchArtistVideo = !fetcher.Cache.IsBlocked(Artist.Id);
            StartArtistLogo(fetcher, Task.CompletedTask);
            return;
        }
        CanSwitchArtistVideo = hadSwitch;

        var cts = new CancellationTokenSource();
        _artistVideoCts = cts;
        if (fetcher.HasCachedVideo(Artist.Id))
        {
            ArtistVideoPending = true;
            _ = EndArtistVideoPendingLaterAsync(cts.Token);
        }
        var willAsk = fetcher.WouldFetch(Artist.Id);
        ArtistVideoTask = FetchArtistVideoAsync(fetcher, Artist.Id, ArtistName, _settings!.AnimatedArtworkCacheBytes,
            LibraryAlbumTitles(), ArtistVideoQuality, cts.Token);
        if (willAsk) _ = ShowArtistVideoLoadingLaterAsync(cts.Token);
        StartArtistLogo(fetcher, ArtistVideoTask);
    }

    /// <summary>The page left the screen (or closed): stop asking, and let the hero go of the file.</summary>
    internal void StopArtistVideo()
    {
        _artistVideoCts?.Cancel();
        _artistVideoCts = null;
        _artistVideoOnScreen = false;
        _artistVideoClip = null;
        _parkCts?.Cancel();
        _parkCts = null;
        IsArtistVideoParked = false;
        ArtistVideoPending = false;
        IsArtistVideoLoading = false;
        CanSwitchArtistVideo = false;
        _artistLogoCts?.Cancel();
        _artistLogoCts = null;
        ShowLogo(null);
        ArtistVideoPath = null;
    }

    private async Task FetchArtistVideoAsync(ArtistVideoAutoFetcher fetcher, Guid artistId, string name, long capBytes,
        IReadOnlyList<string> libraryAlbums, string quality, CancellationToken ct)
    {
        try
        {
            // Off the UI thread: the cache's file checks, the lookup and the download.
            var path = await Task.Run(() => fetcher.FetchAsync(artistId, name, capBytes, ct, libraryAlbums, quality), ct);
            // Back on the caller's (UI) thread, as the album page's fetch.
            if (ct.IsCancellationRequested) return;
            IsArtistVideoLoading = false;
            if (path is null)
            {
                ArtistVideoPending = false;
                CanSwitchArtistVideo = false;
                return;
            }
            ArtistVideoDecodeSide = DecodeSideFor(quality);
            ArtistVideoDecoderThreads = DecoderThreadsFor(quality, path);
            ArtistVideoPath = path;
            CanSwitchArtistVideo = true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Left the page.
        }
        catch (Exception ex)
        {
            DebugLog.Write(ITunesArtworkService.LogSource, $"artist video: artist page: {ex.Message}");
            if (!ct.IsCancellationRequested)
            {
                ArtistVideoPending = false;
                IsArtistVideoLoading = false;
                CanSwitchArtistVideo = false;
            }
        }
    }

    // ── Parking a held video ──

    /// <summary>
    /// The hero's video has been held (scrolled away, window in the background, Settings over the
    /// page) for <see cref="ArtistVideoParkDelay"/>: the player is let go, and with it its decoder.
    /// A held 2160p player kept ~0.96 GB and ~20% of a core (LibVLC redraws a paused picture
    /// through its converters), 1080p ~160 MB (ArtistVideoPerfProbeTests.DecodeCost_PerQuality).
    /// The view shows a still of the last frame meanwhile; playing again starts the clip anew
    /// under that still, which fades out on its first frame.
    /// </summary>
    [ObservableProperty]
    private bool _isArtistVideoParked;

    internal static TimeSpan ArtistVideoParkDelay { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Set by the view: takes the still of the last frame, just before the player goes.</summary>
    internal Action? BeforeArtistVideoPark { get; set; }

    private CancellationTokenSource? _parkCts;

    /// <summary>The view: the hero's video was held (true) or plays again (false).</summary>
    internal void OnArtistVideoHeld(bool held)
    {
        _parkCts?.Cancel();
        _parkCts = null;
        if (!held)
        {
            IsArtistVideoParked = false;
            return;
        }
        if (!HasArtistVideo || IsArtistVideoParked) return;
        var cts = new CancellationTokenSource();
        _parkCts = cts;
        _ = ParkLaterAsync(cts.Token);
    }

    private async Task ParkLaterAsync(CancellationToken ct)
    {
        try { await Task.Delay(ArtistVideoParkDelay, ct); }
        catch (OperationCanceledException) { return; }
        if (ct.IsCancellationRequested || !HasArtistVideo) return;
        BeforeArtistVideoPark?.Invoke();
        IsArtistVideoParked = true;
    }

    /// <summary>The background replacement of a cached video of another quality, for tests.</summary>
    internal Task ArtistVideoShrinkTask { get; private set; } = Task.CompletedTask;

    /// <summary>The size of the clip the hero plays now (null while none).</summary>
    private (int Width, int Height)? _artistVideoClip;

    /// <summary>
    /// The hero started the cached video, which is <paramref name="width"/>x<paramref name="height"/>:
    /// one that is not what Settings › Artwork › Artist Video Quality saves (an old 1080p file at
    /// Standard, a Standard file at 2160p, …) is fetched again at that quality in the background
    /// (ArtistVideoAutoFetcher.ReplaceForQualityAsync); this one keeps playing meanwhile and the
    /// new one takes over at the next visit.
    /// </summary>
    internal void OnArtistVideoClipSize(int width, int height)
    {
        _artistVideoClip = (width, height);
        var quality = ArtistVideoQuality;
        if (!ArtistVideoAutoFetcher.NeedsReplacing(width, height, quality) || !ArtistVideosAllowed(_settings)) return;
        if (ArtistVideoFetcherProvider() is not { } fetcher) return;
        var (id, name, cap) = (Artist.Id, ArtistName, _settings!.AnimatedArtworkCacheBytes);
        ArtistVideoShrinkTask = Task.Run(async () =>
        {
            try { await fetcher.ReplaceForQualityAsync(id, name, width, height, quality, cap, CancellationToken.None); }
            catch (Exception ex) { DebugLog.Write(ITunesArtworkService.LogSource, $"artist video replace: {ex.Message}"); }
        });
    }

    /// <summary>
    /// Deletes the artist's cached video and marks the artist so it is never fetched again
    /// (Remove Animated Artwork on the album page, for artists).
    /// </summary>
    [RelayCommand]
    private async Task RemoveArtistVideo()
    {
        var fetcher = ArtistVideoFetcherProvider();
        // Release the file first: the hero holds it open while it plays.
        StopArtistVideo();
        if (fetcher != null) await fetcher.RemoveAsync(Artist.Id);
    }
}
