using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;

namespace Noctis.ViewModels;

/// <summary>
/// Settings › Artwork › Fetch animated artwork when opening an album (GitHub #167) and the
/// size of the cache those loops go into. Loaded and saved with the Built-in Features
/// settings, so Reset Everything restores them too.
/// </summary>
public partial class SettingsViewModel
{
    /// <summary>Look up the album's loop when its page opens (clear matches only).</summary>
    [ObservableProperty] private bool _animatedArtworkAutoFetch;

    /// <summary>Settings › Artwork › Artist videos: the artist's Apple Music video behind their page.</summary>
    [ObservableProperty] private bool _artistVideos;

    /// <summary>The cache cap in MB, one of <see cref="AppSettings.AnimatedArtworkCacheSizeChoices"/>.</summary>
    [ObservableProperty] private int _animatedArtworkCacheMb = 1024;

    /// <summary>How much the cache holds against its cap ("312.4 MB of 1 GB used").</summary>
    [ObservableProperty] private string _animatedArtworkCacheUsage = string.Empty;

    /// <summary>The same as a 0-100 fill for the usage bar.</summary>
    [ObservableProperty] private double _animatedArtworkCacheUsedPercent;

    /// <summary>Anything to clear: Clear Cache is greyed out on an empty cache.</summary>
    [ObservableProperty] private bool _hasAnimatedArtworkCache;

    private long _animatedArtworkCacheSizeBytes;

    /// <summary>GitHub #185: the loop quality fetched loops (on opening an album, Find Animated
    /// Artwork) are downloaded at, one of <see cref="AnimatedArtworkQualities.All"/>.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AnimatedArtworkPrefersMax), nameof(SelectedAnimatedArtworkQualityOption))]
    private string _animatedArtworkQuality = AnimatedArtworkQualities.Default;

    /// <summary>True when fetched loops should be the 2160p ones (falling back to 1080p).</summary>
    public bool AnimatedArtworkPrefersMax => AnimatedArtworkQualities.PrefersMax(AnimatedArtworkQuality);

    /// <summary>One quality in the picker: the setting's value and what the list shows.</summary>
    public sealed record AnimatedArtworkQualityOption(string Value, string Label)
    {
        public override string ToString() => Label;
    }

    public IReadOnlyList<AnimatedArtworkQualityOption> AnimatedArtworkQualityOptions
    {
        get => _animatedArtworkQualityOptions;
        private set => SetProperty(ref _animatedArtworkQualityOptions, value);
    }
    private IReadOnlyList<AnimatedArtworkQualityOption> _animatedArtworkQualityOptions = BuildAnimatedArtworkQualityOptions();

    private static IReadOnlyList<AnimatedArtworkQualityOption> BuildAnimatedArtworkQualityOptions() => new[]
    {
        new AnimatedArtworkQualityOption(AnimatedArtworkQualities.P1080, AnimatedArtworkQualities.P1080),
        new AnimatedArtworkQualityOption(AnimatedArtworkQualities.P2160, Loc.T("Settings.AnimArtQuality2160")),
    };

    /// <summary>A language switch: the quality pickers and the "312 MB of 1 GB used" line are
    /// built with Loc.T, so they kept the old language until the next restart / cache change.</summary>
    private void RelabelAnimatedArtworkStrings()
    {
        AnimatedArtworkQualityOptions = BuildAnimatedArtworkQualityOptions();
        OnPropertyChanged(nameof(SelectedAnimatedArtworkQualityOption));
        ArtistVideoQualityOptions = BuildArtistVideoQualityOptions();
        OnPropertyChanged(nameof(SelectedArtistVideoQualityOption));
        RelabelArtistArtStrings();
        UpdateAnimatedArtworkCacheUsageText();
    }

    /// <summary>Settings › Artwork › Artist Video Quality: the stream artist videos are saved and
    /// shown at, one of <see cref="ArtistVideoQualities.All"/>. A cached video of another quality
    /// is replaced in the background the next time its page opens (the old one plays meanwhile).</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SelectedArtistVideoQualityOption))]
    private string _artistVideoQuality = ArtistVideoQualities.Default;

    public IReadOnlyList<AnimatedArtworkQualityOption> ArtistVideoQualityOptions
    {
        get => _artistVideoQualityOptions;
        private set => SetProperty(ref _artistVideoQualityOptions, value);
    }
    private IReadOnlyList<AnimatedArtworkQualityOption> _artistVideoQualityOptions = BuildArtistVideoQualityOptions();

    private static IReadOnlyList<AnimatedArtworkQualityOption> BuildArtistVideoQualityOptions() => new[]
    {
        new AnimatedArtworkQualityOption(ArtistVideoQualities.Standard, Loc.T("Settings.ArtistVideoQualityStandard")),
        new AnimatedArtworkQualityOption(ArtistVideoQualities.P1080, ArtistVideoQualities.P1080),
        new AnimatedArtworkQualityOption(ArtistVideoQualities.P2160, Loc.T("Settings.AnimArtQuality2160")),
    };

    public AnimatedArtworkQualityOption? SelectedArtistVideoQualityOption
    {
        get => ArtistVideoQualityOptions.FirstOrDefault(o => o.Value == ArtistVideoQualities.Normalize(ArtistVideoQuality));
        set
        {
            // A ComboBox nulls its selection while items are rebuilt; ignore that, keep the state.
            if (value is null) return;
            ArtistVideoQuality = value.Value;
        }
    }

    partial void OnArtistVideoQualityChanged(string value)
    {
        if (_settingsLoaded) _ = SaveAsync();
    }

    public AnimatedArtworkQualityOption? SelectedAnimatedArtworkQualityOption
    {
        get => AnimatedArtworkQualityOptions.FirstOrDefault(o => o.Value == AnimatedArtworkQualities.Normalize(AnimatedArtworkQuality));
        set
        {
            // A ComboBox nulls its selection while items are rebuilt; ignore that, keep the state.
            if (value is null) return;
            AnimatedArtworkQuality = value.Value;
        }
    }

    partial void OnAnimatedArtworkQualityChanged(string value)
    {
        if (_settingsLoaded) _ = SaveAsync();
    }

    /// <summary>One cache size in the picker.</summary>
    public sealed record CacheSizeOption(int Megabytes, string Label)
    {
        public override string ToString() => Label;
    }

    public IReadOnlyList<CacheSizeOption> AnimatedArtworkCacheSizeOptions { get; } =
        AppSettings.AnimatedArtworkCacheSizeChoices
            .Select(mb => new CacheSizeOption(mb, mb < 1024 ? $"{mb} MB" : $"{mb / 1024} GB"))
            .ToList();

    public CacheSizeOption? SelectedAnimatedArtworkCacheSizeOption
    {
        get => AnimatedArtworkCacheSizeOptions.FirstOrDefault(o => o.Megabytes == AnimatedArtworkCacheMb);
        set
        {
            // A ComboBox nulls its selection while items are rebuilt; ignore that, keep the state.
            if (value is null) return;
            AnimatedArtworkCacheMb = value.Megabytes;
        }
    }

    /// <summary>The cap in bytes, as the fetcher wants it.</summary>
    internal long AnimatedArtworkCacheBytes => AnimatedArtworkCacheMb * 1024L * 1024L;

    private AnimatedArtworkCache? _animatedArtworkCache;

    /// <summary>The cache's files; the block list is not needed here.</summary>
    private AnimatedArtworkCache AnimatedArtworkCacheFiles => _animatedArtworkCache ??= new AnimatedArtworkCache(_persistence, null);

    /// <summary>The cache options (quality, size, usage, Clear) show while either fetcher is on:
    /// album loops and artist videos share the one size-capped cache.</summary>
    public bool ShowAnimatedArtworkCacheOptions => AnimatedArtworkAutoFetch || ArtistVideos;

    partial void OnAnimatedArtworkAutoFetchChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowAnimatedArtworkCacheOptions));
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnArtistVideosChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowAnimatedArtworkCacheOptions));
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnAnimatedArtworkCacheMbChanged(int value)
    {
        OnPropertyChanged(nameof(SelectedAnimatedArtworkCacheSizeOption));
        if (!_settingsLoaded) return;
        _ = SaveAsync();
        // A smaller cap applies now, not at the next fetch.
        var cap = AnimatedArtworkCacheBytes;
        _ = RefreshAnimatedArtworkCacheUsageAsync(() => AnimatedArtworkCacheFiles.Trim(cap));
    }

    /// <summary>Settings › Artwork › Clear: deletes every fetched loop (saved ones stay).</summary>
    [RelayCommand]
    private Task ClearAnimatedArtworkCache()
        => RefreshAnimatedArtworkCacheUsageAsync(() => AnimatedArtworkCacheFiles.Clear());

    /// <summary>Re-reads the cache size off the UI thread, after <paramref name="first"/> if given.</summary>
    internal async Task RefreshAnimatedArtworkCacheUsageAsync(Action? first = null)
    {
        var files = AnimatedArtworkCacheFiles;
        var bytes = await Task.Run(() =>
        {
            first?.Invoke();
            return files.SizeBytes();
        });
        _animatedArtworkCacheSizeBytes = bytes;
        UpdateAnimatedArtworkCacheUsageText();
    }

    private void UpdateAnimatedArtworkCacheUsageText()
    {
        var bytes = _animatedArtworkCacheSizeBytes;
        var cap = AnimatedArtworkCacheBytes;
        var capLabel = SelectedAnimatedArtworkCacheSizeOption?.Label ?? FormatBytes(cap);
        AnimatedArtworkCacheUsage = Loc.T("Settings.AnimArtCacheUsedOf", FormatBytes(bytes), capLabel);
        AnimatedArtworkCacheUsedPercent = cap > 0 ? Math.Min(100, bytes * 100.0 / cap) : 0;
        HasAnimatedArtworkCache = bytes > 0;
    }

    private void LoadAnimatedArtworkCacheSettings()
    {
        AnimatedArtworkAutoFetch = _settings.AnimatedArtworkAutoFetch;
        ArtistVideos = _settings.ArtistVideos;
        AnimatedArtworkCacheMb = AppSettings.SnapAnimatedArtworkCacheMb(_settings.AnimatedArtworkCacheMb);
        AnimatedArtworkQuality = AnimatedArtworkQualities.Normalize(_settings.AnimatedArtworkQuality);
        ArtistVideoQuality = ArtistVideoQualities.Normalize(_settings.ArtistVideoQuality);
        LoadArtistArtSettings();
        // Start-up: downloads a crash or a killed app left half-done go first, then the copies of
        // one loop kept for several songs of an album (GitHub #287), off the UI thread.
        var files = AnimatedArtworkCacheFiles;
        var covers = new AnimatedCoverService(_persistence);
        // Loops on screen now: their albums wait for the next start (the cover feed's file may be
        // moved under it). A cover resolved but not yet shown is caught after the merge instead.
        var showing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
            foreach (var source in Controls.AnimatedCoverFeed.Sources())
                try { showing.Add(Path.GetFullPath(source)); } catch (ArgumentException) { }
        // A cover.mp4 beside an album's music shows before its saved loop: the merge keeps that
        // album's songs' loops their own (AnimatedCoverService.ReclaimDuplicates).
        var albums = _library.Albums;
        _ = RefreshAnimatedArtworkCacheUsageAsync(() =>
        {
            files.DeleteStaleParts();
            if (covers.ReclaimDuplicates(showing.Contains, id => HasLoopBesideMusic(albums, id)).Files > 0)
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    var main = App.Services?.GetService<MainWindowViewModel>();
                    ResolveCoversAgainAfterMerge(main?.Player, main?.CurrentView as AlbumDetailViewModel);
                });
        });
    }

    /// <summary>Whether album <paramref name="albumId"/> has <c>cover.mp4</c> / <c>cover.webm</c>
    /// beside one of its songs.</summary>
    internal static bool HasLoopBesideMusic(IReadOnlyList<Models.Album> albums, Guid albumId)
    {
        try
        {
            var album = albums.FirstOrDefault(a => a.Id == albumId);
            if (album == null) return false;
            foreach (var folder in album.Tracks.Select(t => Path.GetDirectoryName(t.FilePath)).Where(f => !string.IsNullOrEmpty(f)).Distinct(StringComparer.OrdinalIgnoreCase))
                if (AnimatedCoverLocator.SidecarNames.Any(n => File.Exists(Path.Combine(folder!, n)))) return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException) { }
        return false;
    }

    /// <summary>
    /// After the start-up merge moved or deleted a loop: the player's cover, resolved a moment
    /// before (the restored song), would open a file that is gone and stay still until the next
    /// song. Resolved again (to the album's loop), through the same refresh an edit uses. So is
    /// the album page on screen (12-13: its header kept a song's loop the merge had moved).
    /// </summary>
    internal static void ResolveCoversAgainAfterMerge(PlayerViewModel? player, AlbumDetailViewModel? albumPage = null)
    {
        albumPage?.ResolveAnimatedCoverIfGone();
        // Looked up again rather than checked here: the loop may sit beside the music (12-16);
        // the same loop comes back while it is there.
        if (player?.CurrentAnimatedCoverPath is { Length: > 0 }) player.RefreshAnimatedCover();
    }

    private void SaveAnimatedArtworkCacheSettings()
    {
        _settings.AnimatedArtworkAutoFetch = AnimatedArtworkAutoFetch;
        _settings.ArtistVideos = ArtistVideos;
        _settings.AnimatedArtworkCacheMb = AppSettings.SnapAnimatedArtworkCacheMb(AnimatedArtworkCacheMb);
        _settings.AnimatedArtworkQuality = AnimatedArtworkQualities.Normalize(AnimatedArtworkQuality);
        _settings.ArtistVideoQuality = ArtistVideoQualities.Normalize(ArtistVideoQuality);
        SaveArtistArtSettings();
    }
}
