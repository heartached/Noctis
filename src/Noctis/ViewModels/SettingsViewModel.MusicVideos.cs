using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.Services.YouTube;

namespace Noctis.ViewModels;

/// <summary>
/// Settings › Lyrics › Music videos (Discord #feedback 11-25): "Find music videos
/// automatically" streams a song's music video from YouTube behind the lyrics. Off by
/// default — it sends the song's artist and title to YouTube. It needs yt-dlp, which the row
/// offers to install (the same copy the lyrics background video's YouTube panel installs).
/// <para>
/// "Use my browser's YouTube sign-in" (11-25, off by default): yt-dlp reads the chosen
/// browser's YouTube cookies on this computer, past YouTube's "confirm you're not a bot".
/// A note under it says when the last lookup was refused or the sign-in could not be read.
/// </para>
/// </summary>
public partial class SettingsViewModel
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowMusicVideoToolInstall))]
    private bool _musicVideoAutoFind;

    /// <summary>yt-dlp could not be found when the setting was last looked at.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowMusicVideoToolInstall))]
    private bool _musicVideoToolMissing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowMusicVideoToolInstall))]
    private bool _isInstallingMusicVideoTool;

    [ObservableProperty] private string _musicVideoToolStatus = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MusicVideoCookiesFromBrowser))]
    private bool _musicVideoUseBrowserCookies;

    /// <summary>The picker's browser, by its own name ("Firefox").</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MusicVideoCookieBrowserId), nameof(MusicVideoCookiesFromBrowser))]
    private string _musicVideoCookieBrowserName = YtDlpParsing.CookieBrowserName(YtDlpParsing.DefaultCookieBrowser);

    /// <summary>The browsers the picker lists (the ones yt-dlp reads on this OS).</summary>
    public IReadOnlyList<string> MusicVideoCookieBrowserNames { get; } =
        YtDlpParsing.CookieBrowsers().Select(YtDlpParsing.CookieBrowserName).ToList();

    /// <summary>yt-dlp's name for the picked browser ("firefox").</summary>
    public string MusicVideoCookieBrowserId =>
        YtDlpParsing.CookieBrowsers().FirstOrDefault(b => YtDlpParsing.CookieBrowserName(b) == MusicVideoCookieBrowserName)
        ?? YtDlpParsing.DefaultCookieBrowser;

    /// <summary>The picker's name for a saved browser; one this OS's yt-dlp can't read (Safari
    /// off macOS, an unknown name) falls back to the default.</summary>
    private static string CookieBrowserNameFor(string? id)
    {
        var b = YtDlpParsing.NormalizeCookieBrowser(id);
        return YtDlpParsing.CookieBrowserName(b != null && YtDlpParsing.CookieBrowsers().Contains(b) ? b : YtDlpParsing.DefaultCookieBrowser);
    }

    /// <summary>What yt-dlp gets as <c>--cookies-from-browser</c> now: the picked browser (with
    /// its profile folder, when one is given) while the setting is on, else null.</summary>
    public string? MusicVideoCookiesFromBrowser => MusicVideoUseBrowserCookies
        ? YtDlpParsing.CookieSpec(MusicVideoCookieBrowserId, MusicVideoCookiesProfile)
        : null;

    /// <summary>Optional profile folder for the sign-in (12-01: a Chromium browser yt-dlp does not
    /// list, such as Helium, is read as "chromium" from its own profile folder).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MusicVideoCookiesFromBrowser))]
    private string _musicVideoCookiesProfile = string.Empty;

    partial void OnMusicVideoCookiesProfileChanged(string value)
    {
        if (MusicVideoUseBrowserCookies) OnMusicVideoSignInChanged();
        else if (_settingsLoaded) _ = SaveAsync();
    }

    /// <summary>The last music video lookup was refused (bot check) or could not read the sign-in; empty otherwise.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMusicVideoProblem))]
    private string _musicVideoProblemText = string.Empty;

    public bool HasMusicVideoProblem => !string.IsNullOrEmpty(MusicVideoProblemText);

    private MusicVideoStreamService? _musicVideoStreams;

    /// <summary>Follows the stream service's last problem for the note (set once at start-up, and by tests).</summary>
    public void AttachMusicVideoStreams(MusicVideoStreamService? service)
    {
        if (ReferenceEquals(_musicVideoStreams, service)) return;
        if (_musicVideoStreams != null) _musicVideoStreams.ProblemChanged -= OnMusicVideoProblemChanged;
        _musicVideoStreams = service;
        if (service != null) service.ProblemChanged += OnMusicVideoProblemChanged;
        MusicVideoProblemText = service?.LastProblem?.Message ?? string.Empty;
    }

    private void OnMusicVideoProblemChanged(object? sender, EventArgs e)
    {
        void Apply() => MusicVideoProblemText = _musicVideoStreams?.LastProblem?.Message ?? string.Empty;
        if (Dispatcher.UIThread.CheckAccess()) Apply();
        else Dispatcher.UIThread.Post(Apply);
    }

    partial void OnMusicVideoUseBrowserCookiesChanged(bool value) => OnMusicVideoSignInChanged();

    partial void OnMusicVideoCookieBrowserNameChanged(string value)
    {
        if (MusicVideoUseBrowserCookies) OnMusicVideoSignInChanged();
        else if (_settingsLoaded) _ = SaveAsync();
    }

    /// <summary>The sign-in changed: the old message and the bot-check pause no longer apply,
    /// and the song playing now is looked up again with it.</summary>
    private void OnMusicVideoSignInChanged()
    {
        if (!_settingsLoaded) return;
        _ = SaveAsync();
        _musicVideoStreams?.ClearProblem();
        _player?.RetryMusicVideoStream();
    }

    /// <summary>Video quality (12-01): the tallest YouTube stream and the size a music video is
    /// decoded at, one of <see cref="MusicVideoQualities.All"/>. Per computer.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SelectedMusicVideoQualityOption))]
    private string _musicVideoQuality = MusicVideoQualities.Default;

    /// <summary>The picker's choices: "720p", "1080p", "1440p", "2160p (Max)". Rebuilt on a
    /// language switch (<see cref="RelabelMusicVideoStrings"/>): "(Max)" is translated.</summary>
    public IReadOnlyList<AnimatedArtworkQualityOption> MusicVideoQualityOptions
    {
        get => _musicVideoQualityOptions;
        private set => SetProperty(ref _musicVideoQualityOptions, value);
    }
    private IReadOnlyList<AnimatedArtworkQualityOption> _musicVideoQualityOptions = BuildMusicVideoQualityOptions();

    private static IReadOnlyList<AnimatedArtworkQualityOption> BuildMusicVideoQualityOptions() => new[]
    {
        new AnimatedArtworkQualityOption(MusicVideoQualities.P720, MusicVideoQualities.P720),
        new AnimatedArtworkQualityOption(MusicVideoQualities.P1080, MusicVideoQualities.P1080),
        new AnimatedArtworkQualityOption(MusicVideoQualities.P1440, MusicVideoQualities.P1440),
        new AnimatedArtworkQualityOption(MusicVideoQualities.P2160, Loc.T("Settings.AnimArtQuality2160")),
    };

    /// <summary>The lines this card builds with Loc.T, again in the new language: they stayed in
    /// the old one until a restart (the saved-videos line until a video was saved or removed).</summary>
    private void RelabelMusicVideoStrings()
    {
        MusicVideoQualityOptions = BuildMusicVideoQualityOptions();
        OnPropertyChanged(nameof(SelectedMusicVideoQualityOption));
        if (_savedMusicVideosUsage is { } usage) SavedMusicVideosText = SavedVideosLine(usage.Count, usage.Bytes);
    }

    public AnimatedArtworkQualityOption? SelectedMusicVideoQualityOption
    {
        get => MusicVideoQualityOptions.FirstOrDefault(o => o.Value == MusicVideoQualities.Normalize(MusicVideoQuality));
        set
        {
            // A ComboBox nulls its selection while items are rebuilt; ignore that, keep the state.
            if (value is null) return;
            MusicVideoQuality = value.Value;
        }
    }

    partial void OnMusicVideoQualityChanged(string value)
    {
        if (!_settingsLoaded) return;
        ApplyPlayerSettings();
        _ = SaveAsync();
    }

    /// <summary>Pause the video while Noctis is in the background (12-01, off by default).</summary>
    [ObservableProperty] private bool _musicVideoPauseInBackground;

    partial void OnMusicVideoPauseInBackgroundChanged(bool value)
    {
        if (!_settingsLoaded) return;
        ApplyPlayerSettings();
        _ = SaveAsync();
    }

    /// <summary>Only play saved videos (12-01, off by default): no YouTube lookups at all.</summary>
    [ObservableProperty] private bool _musicVideoOnlySaved;

    partial void OnMusicVideoOnlySavedChanged(bool value)
    {
        if (!_settingsLoaded) return;
        ApplyPlayerSettings();
        _ = SaveAsync();
    }

    private MusicVideoSaver? _musicVideoSaver;

    /// <summary>"3 saved videos · 412 MB" (the card's line), or "No saved videos".</summary>
    [ObservableProperty] private string _savedMusicVideosText = string.Empty;

    /// <summary>Follows the saved videos for the card's line (set once at start-up, and by tests).</summary>
    public void AttachMusicVideoSaver(MusicVideoSaver? saver)
    {
        if (ReferenceEquals(_musicVideoSaver, saver)) return;
        if (_musicVideoSaver != null) _musicVideoSaver.Changed -= OnSavedMusicVideosChanged;
        _musicVideoSaver = saver;
        if (saver != null) saver.Changed += OnSavedMusicVideosChanged;
        RefreshSavedMusicVideos();
    }

    private void OnSavedMusicVideosChanged(object? sender, Guid trackId)
    {
        if (Dispatcher.UIThread.CheckAccess()) RefreshSavedMusicVideos();
        else Dispatcher.UIThread.Post(RefreshSavedMusicVideos);
    }

    /// <summary>The last count the line shows, so a language switch can rebuild it without disk work.</summary>
    private (int Count, long Bytes)? _savedMusicVideosUsage;

    /// <summary>Counts the saved videos off the UI thread (a stat per file) and updates the line.</summary>
    public void RefreshSavedMusicVideos()
    {
        if (_musicVideoSaver is not { } saver) { _savedMusicVideosUsage = null; SavedMusicVideosText = string.Empty; return; }
        _ = Task.Run(saver.Usage).ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully)
                Dispatcher.UIThread.Post(() =>
                {
                    _savedMusicVideosUsage = t.Result;
                    SavedMusicVideosText = SavedVideosLine(t.Result.Count, t.Result.Bytes);
                });
        }, TaskScheduler.Default);
    }

    internal static string SavedVideosLine(int count, long bytes) => count == 0
        ? Loc.T("Settings.MusicVideoSavedNone")
        : Loc.T("Settings.MusicVideoSavedCount", count, FormatSavedBytes(bytes));

    private static string FormatSavedBytes(long bytes) => bytes >= 1024L * 1024 * 1024
        ? (bytes / (1024.0 * 1024 * 1024)).ToString("0.0 GB", System.Globalization.CultureInfo.CurrentCulture)
        : (bytes / (1024.0 * 1024)).ToString("0 MB", System.Globalization.CultureInfo.CurrentCulture);

    /// <summary>Opens the folder saved videos live in (the songs' own clips, under the data folder).</summary>
    [RelayCommand]
    private void OpenSavedMusicVideosFolder()
    {
        var dir = Path.Combine(Noctis.Helpers.AppPaths.DataRoot, "lyrics_background");
        try
        {
            Directory.CreateDirectory(dir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch (Exception ex) { DebugLogger.Warn(DebugLogger.Category.UI, "MusicVideo.OpenFolderFailed", ex.Message); }
    }

    /// <summary>The "yt-dlp is needed" row under the toggle.</summary>
    public bool ShowMusicVideoToolInstall => MusicVideoAutoFind && (MusicVideoToolMissing || IsInstallingMusicVideoTool);

    /// <summary>Tests hand their own tool in; the app uses the shared one.</summary>
    internal YtDlpTool? MusicVideoTool { get; set; }

    private YtDlpTool? ResolveMusicVideoTool() => MusicVideoTool ?? App.Services?.GetService<YtDlpTool>();

    partial void OnMusicVideoAutoFindChanged(bool value)
    {
        RefreshMusicVideoToolState();
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    /// <summary>Re-checks whether yt-dlp is there (a file lookup, no process run).</summary>
    public void RefreshMusicVideoToolState()
    {
        var tool = ResolveMusicVideoTool();
        MusicVideoToolMissing = MusicVideoAutoFind && tool is not null && !tool.IsAvailable;
    }

    [RelayCommand]
    private async Task InstallMusicVideoTool()
    {
        var tool = ResolveMusicVideoTool();
        if (tool is null || IsInstallingMusicVideoTool) return;
        IsInstallingMusicVideoTool = true;
        MusicVideoToolStatus = Loc.T("LyricsVideo.InstallingTool");
        try
        {
            await tool.InstallAsync(null, CancellationToken.None);
            MusicVideoToolStatus = string.Empty;
            RefreshMusicVideoToolState();
            // The song playing now gets its video without waiting for the next one.
            if (_player is { } player)
            {
                player.MusicVideoAutoFindEnabled = false;
                player.MusicVideoAutoFindEnabled = MusicVideoAutoFind;
            }
        }
        catch (Exception ex)
        {
            MusicVideoToolStatus = Loc.T("LyricsVideo.InstallFailed", ex.Message);
        }
        finally { IsInstallingMusicVideoTool = false; }
    }
}
