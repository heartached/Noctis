using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Net.Sockets;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services.Plugins;
using Noctis.Services.Server;
using Noctis.Services;
using Noctis.Services.Loon;
using Noctis.Services.MediaServer;

namespace Noctis.ViewModels;

/// <summary>
/// ViewModel for the unified Settings page (tabbed modal).
/// </summary>
public partial class SettingsViewModel : ViewModelBase
{
    private readonly IPersistenceService _persistence;
    private readonly ILibraryService _library;
    private readonly IPlayHistoryService _playHistory;
    private readonly SemaphoreSlim _saveLock = new(1, 1);
    private IAudioPlayer? _audioPlayer;
    private PlayerViewModel? _player;
    private IDiscordPresenceService? _discord;
    private LoonClient? _loon;
    private ILastFmService? _lastFm;
    private IListenBrainzService? _listenBrainz;
    private IMediaServerService? _mediaServer;
    private UpdateService? _updateService;
    private CancellationTokenSource? _updateCts;
    private string? _downloadedInstallerPath;
    private bool _autoDownloadRunning;
    private bool _autoDownloadPrerelease; // the running automatic download is a pre-release
    private bool _autoDownloadCancelled; // Cancel on an automatic download: no retry until the next launch
    private string? _autoWaitStatusText; // the "downloads automatically after …" line last shown
    private long _autoUpdateRetryTicks; // UTC ticks of AutoUpdateRetryAtUtc, 0 = none (read by the recheck loop's thread)

    /// <summary>When the recheck loop should ask GitHub before its daily check: the end of a known
    /// release's soak or download backoff, or soon after a failed check. Null = the daily check.</summary>
    internal DateTimeOffset? AutoUpdateRetryAtUtc
    {
        get
        {
            var ticks = Interlocked.Read(ref _autoUpdateRetryTicks);
            return ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
        }
        private set => Interlocked.Exchange(ref _autoUpdateRetryTicks, value?.UtcTicks ?? 0);
    }

    private AutoUpdateStore? _autoStore;
    // Under the persistence root (not AppPaths) so tests stay isolated; the same folder in the app.
    private AutoUpdateStore AutoStore => _autoStore ??= new(_persistence.DataDirectory);
    private CancellationTokenSource? _lastFmAuthCts;
    private bool _settingsLoaded;

    /// <summary>Action → gesture map behind Settings › Shortcuts and MainWindow's key dispatch.</summary>
    public ShortcutService ShortcutService { get; }

    /// <summary>Rows behind the Shortcuts tab.</summary>
    public ShortcutsSettingsViewModel Shortcuts { get; }
    private bool _suspendSettingPersistence;
    private CancellationTokenSource? _eqSaveDebounceCts;
    private CancellationTokenSource? _scanStatusClearCts;
    // Drives library-scan supersession: a folder add/remove cancels any in-flight
    // scan and re-runs against the latest folder set instead of being dropped.
    private CancellationTokenSource? _scanCts;
    private Task _scanInFlight = Task.CompletedTask;

    [ObservableProperty] private int _mediaFoldersScrollRequest;

    // ── Tabs ──
    // The Settings modal is split into named tabs; exactly one tab panel is visible at a time.
    public const string TabGeneral = "General";
    public const string TabAppearance = "Appearance";
    public const string TabAudio = "Audio";
    public const string TabLibrary = "Library";
    public const string TabShortcuts = "Shortcuts";
    public const string TabStatistics = "Statistics";
    public const string TabIntegrations = "Integrations";
    public const string TabPlugins = "Plugins";
    public const string TabAbout = "About";
    public const string TabAccountDevices = "Account & Devices";
    public const string TabPlayer = "Player";
    public const string TabLyrics = "Lyrics";
    public const string TabAdvanced = "Advanced";
    /// <summary>What each page shows (owner 12-19, layout B): Home, albums, artists, songs, playlists.</summary>
    public const string TabPages = "Pages";

    [ObservableProperty] private string _selectedSettingsTab = TabGeneral;

    /// <summary>
    /// Rail groups in display order. Each page carries the StreamGeometry key the rail
    /// draws before its label (Assets/Icons.axaml).
    /// </summary>
    public IReadOnlyList<SettingsSectionGroup> SectionGroups { get; } = BuildGroups();

    /// <summary>Every rail entry, flat, in display order; IsSelected mirrors <see cref="SelectedSettingsTab"/>.</summary>
    public IReadOnlyList<SettingsSection> Sections => _sections ??= SectionGroups.SelectMany(g => g.Sections).ToList();
    private List<SettingsSection>? _sections;

    private static IReadOnlyList<SettingsSectionGroup> BuildGroups()
    {
        static SettingsSectionGroup G(string name, params (string Key, string Icon)[] pages) =>
            new(name, pages.Select(p => new SettingsSection(p.Key, p.Icon, name)).ToList());
        var groups = new[]
        {
            // Rail* keys are one icon family (Fluent regular) so every page reads at the same weight;
            // RailFolderIcon is the open-folder shape the sidebar's Folders entry uses.
            G("App", (TabGeneral, "RailSettingsIcon"), (TabAppearance, "RailPaletteIcon"), (TabPages, "RailPagesIcon"), (TabPlayer, "RailPlayIcon"), (TabLyrics, "LyricsBubbleIcon"), (TabShortcuts, "RailKeyboardIcon")),
            G("Playback", (TabAudio, "RailSpeakerIcon")),
            G("Library", (TabLibrary, "RailFolderIcon"), (TabAdvanced, "RailWrenchIcon")),
            G("Connect", (TabAccountDevices, "RailPersonIcon"), (TabIntegrations, "RailPlugIcon"), (TabPlugins, "RailPuzzleIcon")),
            G("More", (TabStatistics, "RailStatsIcon"), (TabAbout, "RailInfoIcon")),
        };
        groups[0].Sections[0].IsSelected = true; // mirrors the TabGeneral default of SelectedSettingsTab
        return groups;
    }

    /// <summary>"Account &amp; Devices" → "AccountDevices": the resx suffix for a tab's title and description.</summary>
    internal static string TabResxSuffix(string tab) => tab.Replace(" & ", "").Replace(" ", "");

    /// <summary>Resx key of a tab's localized title (rail entry and page heading).</summary>
    internal static string TabLabelKey(string tab) => "Settings.Tab." + TabResxSuffix(tab);

    /// <summary>The page heading: the selected tab's localized title.</summary>
    public string SelectedTabTitle => Loc.T(TabLabelKey(SelectedSettingsTab));

    /// <summary>One line under the page title. Resx key: Settings.Desc.&lt;tab without spaces/ampersand&gt;.</summary>
    public string SelectedTabDescription => Loc.Platform("Settings.Desc." + TabResxSuffix(SelectedSettingsTab));

    /// <summary>Text in the rail's search box. The view applies it to the card index.</summary>
    [ObservableProperty] private string _searchQuery = string.Empty;

    public bool IsGeneralTabSelected => SelectedSettingsTab == TabGeneral;
    public bool IsAppearanceTabSelected => SelectedSettingsTab == TabAppearance;
    public bool IsAudioTabSelected => SelectedSettingsTab == TabAudio;
    public bool IsLibraryTabSelected => SelectedSettingsTab == TabLibrary;
    public bool IsShortcutsTabSelected => SelectedSettingsTab == TabShortcuts;
    public bool IsStatisticsTabSelected => SelectedSettingsTab == TabStatistics;
    public bool IsIntegrationsTabSelected => SelectedSettingsTab == TabIntegrations;
    public bool IsPluginsTabSelected => SelectedSettingsTab == TabPlugins;
    public bool IsPluginsTabVisible => IsPluginsTabSelected;
    public bool IsAboutTabSelected => SelectedSettingsTab == TabAbout;
    public bool IsAccountDevicesTabSelected => SelectedSettingsTab == TabAccountDevices;
    public bool IsAccountDevicesTabVisible => IsAccountDevicesTabSelected;
    public bool IsPlayerTabSelected => SelectedSettingsTab == TabPlayer;
    public bool IsPlayerTabVisible => IsPlayerTabSelected;
    public bool IsLyricsTabSelected => SelectedSettingsTab == TabLyrics;
    public bool IsLyricsTabVisible => IsLyricsTabSelected;
    public bool IsAdvancedTabSelected => SelectedSettingsTab == TabAdvanced;
    public bool IsAdvancedTabVisible => IsAdvancedTabSelected;
    public bool IsPagesTabSelected => SelectedSettingsTab == TabPages;
    public bool IsPagesTabVisible => IsPagesTabSelected;

    // ── Plugins tab ──
    /// <summary>The plugin host, attached by MainWindowViewModel once the player exists.</summary>
    [ObservableProperty] private PluginHost? _plugins;

    /// <summary>True once settings are read from disk; the plugin host waits for this so the disabled list is honoured.</summary>
    public bool IsSettingsLoaded => _settingsLoaded;
    public event EventHandler? SettingsLoaded;

    /// <summary>Transient line under the Installed header ("Reloaded · 2 plugins found").</summary>
    [ObservableProperty] private string _pluginsStatus = string.Empty;

    /// <summary>The folder button's tooltip: what it does, and where the folder is.</summary>
    public string PluginsFolderTip => Plugins is null
        ? Loc.T("Plugins.OpenFolder")
        : Loc.T("Plugins.OpenFolder") + Environment.NewLine + Plugins.PluginsDirectory;

    [RelayCommand]
    private void OpenPluginsFolder()
    {
        if (Plugins is null) return;
        try { Directory.CreateDirectory(Plugins.PluginsDirectory); } catch { /* shown by the OS if it fails */ }
        // OpenFolder, not OpenUrl: OpenUrl only launches http(s) URLs and silently
        // dropped the directory path, so this button did nothing.
        PlatformHelper.OpenFolder(Plugins.PluginsDirectory);
    }

    private void ShowPluginsReloaded()
    {
        if (Plugins is null) return;
        // Was a hard-coded English line ("Reloaded · 2 plugins found."): Russian showed it as is.
        var n = Plugins.Plugins.Count;
        TransientStatus.Show(nameof(PluginsStatus), v => PluginsStatus = v,
            n == 0 ? Loc.T("Plugins.ReloadedNone") : n == 1 ? Loc.T("Plugins.ReloadedOne") : Loc.T("Plugins.ReloadedMany", n));
    }

    /// <summary>True while the refresh button works; the button shows a spinner instead of its icon.</summary>
    [ObservableProperty] private bool _isRefreshingPlugins;

    /// <summary>The Plugins header's one refresh button: reads the plugins folder again and fetches
    /// the list again.</summary>
    [RelayCommand]
    private async Task RefreshPlugins()
    {
        if (IsRefreshingPlugins) return;
        IsRefreshingPlugins = true;
        var started = Environment.TickCount64;
        try
        {
            PluginsStatus = string.Empty;
            Plugins?.LoadAll();
            await LoadOfficialPluginsAsync();
            // Long enough to read as a refresh, not a flicker.
            var left = 600 - (Environment.TickCount64 - started);
            if (left > 0) await Task.Delay((int)left);
        }
        finally { IsRefreshingPlugins = false; }
        ShowPluginsReloaded(); // the check line once the spinner is done
    }

    /// <summary>The "Community plugins" switch; off = restricted mode for community plugins (official ones still run).</summary>
    [ObservableProperty] private bool _communityPluginsEnabled;
    private bool _syncingCommunityPlugins;

    /// <summary>Shows plugin dialogs (permission approval, turn on, remove, update). Tests and
    /// the screenshot harness can swap it; the default is the app's ConfirmationDialog.</summary>
    internal Func<Views.ConfirmationRequest, Task<Views.ConfirmationResult>> ShowPluginDialog { get; set; }
        = Views.ConfirmationDialog.ShowAsync;

    /// <summary>Opens a file picker for a plugin .zip; null = cancelled. Swappable for tests.</summary>
    internal Func<Task<string?>> PickPluginPackage { get; set; } = PickPluginZipAsync;

    partial void OnCommunityPluginsEnabledChanged(bool value)
    {
        if (_syncingCommunityPlugins || Plugins is null || value == Plugins.CommunityPluginsEnabled) return;
        if (value) _ = ConfirmTurnOnCommunityPluginsAsync();
        else Plugins.SetCommunityPluginsEnabled(false);
    }

    private async Task ConfirmTurnOnCommunityPluginsAsync()
    {
        var result = await ShowPluginDialog(new Views.ConfirmationRequest(
            Loc.T("Plugins.TurnOnBody"),
            Title: Loc.T("Plugins.TurnOnTitle"),
            ConfirmText: Loc.T("Plugins.TurnOnConfirm"),
            Width: 440));
        if (result.Confirmed) Plugins?.SetCommunityPluginsEnabled(true);
        SyncCommunityPluginsSwitch();
    }

    private void SyncCommunityPluginsSwitch()
    {
        _syncingCommunityPlugins = true;
        try { CommunityPluginsEnabled = Plugins?.CommunityPluginsEnabled ?? false; }
        finally { _syncingCommunityPlugins = false; }
        OnPropertyChanged(nameof(ShowCommunitySection));
        OnPropertyChanged(nameof(ShowNoPluginMatches));
    }

    /// <summary>The first-enable approval: what the plugin declares, and what that does and does not mean.</summary>
    internal async Task<bool> ConfirmEnablePluginAsync(LoadedPlugin plugin)
    {
        var details = plugin.Permissions.Count == 0
            ? new List<string> { Loc.T("Plugins.NoPermissions") }
            : plugin.Permissions.Select(PermissionLabel).ToList();
        // The verified copy of an official listing credits its maker, like its card's "by" line.
        var author = _pluginCardOrder.Any(c => c.IsOfficial && ReferenceEquals(c.Installed, plugin))
            ? PluginTrust.OfficialMaker : plugin.Author;
        var who = author.Length > 0 ? Loc.T("Plugins.EnableBodyBy", plugin.Name, plugin.Version, author)
                                           : Loc.T("Plugins.EnableBody", plugin.Name, plugin.Version);
        var result = await ShowPluginDialog(new Views.ConfirmationRequest(
            who,
            Title: Loc.T("Plugins.EnableTitle", plugin.Name),
            Details: details,
            Note: Loc.T("Plugins.SafetyNote"),
            ConfirmText: Loc.T("Plugins.EnableConfirm"),
            Width: 460));
        return result.Confirmed;
    }

    /// <summary>"playback.control" → "Control playback (play, pause, skip, seek)".</summary>
    public static string PermissionLabel(string permission) => PluginPermissionText.Describe(permission);

    [RelayCommand]
    private async Task InstallPluginFromFileAsync()
    {
        if (Plugins is null) return;
        var path = await PickPluginPackage();
        if (string.IsNullOrEmpty(path)) return;
        await InstallPluginPackageAsync(path);
    }

    /// <summary>
    /// Install flow after the file is picked: refuse duplicates, offer an update when newer.
    /// <paramref name="official"/> is set for a verified Get plugins download: the zip must then
    /// be that plugin and version, and its Update button already asked, so no second dialog.
    /// True when the plugin was installed or updated.
    /// </summary>
    internal async Task<bool> InstallPluginPackageAsync(string zipPath, PluginCatalogEntry? official = null, bool replaceUnverified = false)
    {
        if (Plugins is null) return false;
        PluginPackage package;
        LoadedPlugin? existing;
        try { (package, existing) = Plugins.InspectPackage(zipPath); }
        catch (PluginInstallException ex)
        {
            ShowPluginStatus(Loc.T("Plugins.InstallFailed", ex.Message));
            return false;
        }

        if (official is not null && (!string.Equals(package.Manifest.Id, official.Id, StringComparison.OrdinalIgnoreCase)
                                     || PluginVersion.Compare(package.Manifest.Version, official.Version) != 0))
        {
            ShowPluginStatus(Loc.T("Plugins.Get.WrongPackage", official.Name, official.Version));
            return false;
        }

        // Install from file of a zip that is on the list (same id and version): the host checks its
        // SHA-256 against the listing, so the official zip installed by hand is verified too, and
        // anything else with that id and version is not.
        var listing = official ?? OfficialPlugins.Select(o => o.Entry).FirstOrDefault(e =>
            string.Equals(e.Id, package.Manifest.Id, StringComparison.OrdinalIgnoreCase)
            && PluginVersion.Compare(e.Version, package.Manifest.Version) == 0);

        // Get plugins' Replace: the listed zip over a copy that was not checked against the list.
        if (existing is not null && official is not null && replaceUnverified)
        {
            var replaced = Plugins.InstallPackage(zipPath, allowUpdate: true, listing, replaceExisting: true);
            ShowPluginStatus(replaced.Outcome == PluginInstallOutcome.Failed
                ? Loc.T("Plugins.InstallFailed", replaced.Message)
                : Loc.T("Plugins.Updated", replaced.Plugin!.Name, replaced.Plugin.Version));
            return replaced.Outcome is PluginInstallOutcome.Installed or PluginInstallOutcome.Updated;
        }

        var allowUpdate = false;
        if (existing is not null)
        {
            if (PluginVersion.Compare(package.Manifest.Version, existing.Version) <= 0)
            {
                ShowPluginStatus(Loc.T("Plugins.AlreadyInstalled", existing.Name, existing.Version, package.Manifest.Version));
                return false;
            }
            if (official is null)
            {
                var update = await ShowPluginDialog(new Views.ConfirmationRequest(
                    Loc.T("Plugins.UpdateBody"),
                    Title: Loc.T("Plugins.UpdateTitle", existing.Name, existing.Version, package.Manifest.Version),
                    ConfirmText: Loc.T("Plugins.UpdateConfirm"),
                    Width: 420));
                if (!update.Confirmed) return false;
            }
            allowUpdate = true;
        }

        var result = Plugins.InstallPackage(zipPath, allowUpdate, listing);
        ShowPluginStatus(result.Outcome switch
        {
            PluginInstallOutcome.Installed when result.Plugin!.IsContentPack => Loc.T("Plugins.InstalledContent", result.Plugin.Name, result.Plugin.Version),
            PluginInstallOutcome.Installed => Loc.T("Plugins.Installed", result.Plugin!.Name, result.Plugin.Version),
            PluginInstallOutcome.Updated => Loc.T("Plugins.Updated", result.Plugin!.Name, result.Plugin.Version),
            PluginInstallOutcome.Failed => Loc.T("Plugins.InstallFailed", result.Message),
            _ => result.Message,
        });
        var done = result.Outcome is PluginInstallOutcome.Installed or PluginInstallOutcome.Updated;
        // Install from file, like Get plugins: a code plugin that ends up a community one while the
        // switch is off offers to turn it on (the Community section, its card, is hidden while off).
        if (done && official is null && result.Plugin is { IsCodePlugin: true } p && !Plugins.CommunityPluginsEnabled
            && !Plugins.IsTrustedOfficial(p))
            await ConfirmTurnOnCommunityPluginsAsync();
        return done;
    }

    /// <summary>
    /// Uninstall, for every installed plugin, official and community alike (Discord "Plugins
    /// feedback" 11-03: release builds could only switch the listed ones off). Its views close
    /// (Stop withdraws them), its folder goes; data stays unless the switch says otherwise, and
    /// a listed plugin can be installed again from its page.
    /// </summary>
    [RelayCommand]
    private async Task RemovePluginAsync(LoadedPlugin? plugin)
    {
        if (Plugins is null || plugin is null || !Plugins.Plugins.Contains(plugin)) return;
        var answer = await ShowPluginDialog(new Views.ConfirmationRequest(
            Loc.T("Plugins.RemoveBody"),
            Title: Loc.T("Plugins.RemoveTitle", plugin.Name),
            ConfirmText: Loc.T("Plugins.Remove"),
            OptionText: Loc.T("Plugins.RemoveDeleteData"),
            Width: 420));
        if (!answer.Confirmed) return;
        var removed = Plugins.Remove(plugin, deleteData: answer.OptionChecked);
        ShowPluginStatus(removed ? Loc.T("Plugins.Removed", plugin.Name) : Loc.T("Plugins.RemoveFailed", plugin.Directory));
    }

    [RelayCommand]
    private void OpenPluginDirectory(LoadedPlugin? plugin)
    {
        if (plugin is null) return;
        PlatformHelper.OpenFolder(plugin.Directory);
    }

    private void ShowPluginStatus(string text)
        => TransientStatus.Show(nameof(PluginsStatus), v => PluginsStatus = v, text, TimeSpan.FromSeconds(8));

    private static async Task<string?> PickPluginZipAsync()
    {
        if (Avalonia.Application.Current?.ApplicationLifetime is not
            Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop) return null;
        if (desktop.MainWindow is not Avalonia.Controls.Window owner) return null;
        var top = Avalonia.Controls.TopLevel.GetTopLevel(owner);
        if (top == null) return null;
        var picks = await top.StorageProvider.OpenFilePickerAsync(new Avalonia.Platform.Storage.FilePickerOpenOptions
        {
            Title = Loc.T("Plugins.InstallPickerTitle"),
            AllowMultiple = false,
            FileTypeFilter = new[] { new Avalonia.Platform.Storage.FilePickerFileType(Noctis.Localization.Loc.T("Picker.PluginZip")) { Patterns = new[] { "*.zip" } } },
        });
        return picks.Count > 0 ? picks[0].Path.LocalPath : null;
    }

    public bool IsGeneralTabVisible => IsGeneralTabSelected;
    public bool IsAppearanceTabVisible => IsAppearanceTabSelected;
    public bool IsAudioTabVisible => IsAudioTabSelected;
    public bool IsLibraryTabVisible => IsLibraryTabSelected;
    public bool IsShortcutsTabVisible => IsShortcutsTabSelected;
    public bool IsStatisticsTabVisible => IsStatisticsTabSelected;
    public bool IsIntegrationsTabVisible => IsIntegrationsTabSelected;
    public bool IsAboutTabVisible => IsAboutTabSelected;

    partial void OnSelectedSettingsTabChanged(string value)
    {
        LeavePluginView();
        CloseDestructiveConfirms();
        foreach (var section in Sections)
            section.IsSelected = section.Key == value;

        OnPropertyChanged(nameof(IsGeneralTabSelected));
        OnPropertyChanged(nameof(IsAppearanceTabSelected));
        OnPropertyChanged(nameof(IsAudioTabSelected));
        OnPropertyChanged(nameof(IsLibraryTabSelected));
        OnPropertyChanged(nameof(IsShortcutsTabSelected));
        OnPropertyChanged(nameof(IsStatisticsTabSelected));
        OnPropertyChanged(nameof(IsIntegrationsTabSelected));
        OnPropertyChanged(nameof(IsPluginsTabSelected));
        OnPropertyChanged(nameof(IsPluginsTabVisible));
        OnPropertyChanged(nameof(IsAboutTabSelected));
        OnPropertyChanged(nameof(IsGeneralTabVisible));
        OnPropertyChanged(nameof(IsAppearanceTabVisible));
        OnPropertyChanged(nameof(IsAudioTabVisible));
        OnPropertyChanged(nameof(IsLibraryTabVisible));
        OnPropertyChanged(nameof(IsShortcutsTabVisible));
        OnPropertyChanged(nameof(IsStatisticsTabVisible));
        OnPropertyChanged(nameof(IsIntegrationsTabVisible));
        OnPropertyChanged(nameof(IsAboutTabVisible));
        OnPropertyChanged(nameof(IsAccountDevicesTabSelected));
        OnPropertyChanged(nameof(IsAccountDevicesTabVisible));
        OnPropertyChanged(nameof(IsPlayerTabSelected));
        OnPropertyChanged(nameof(IsPlayerTabVisible));
        OnPropertyChanged(nameof(IsLyricsTabSelected));
        OnPropertyChanged(nameof(IsLyricsTabVisible));
        OnPropertyChanged(nameof(IsAdvancedTabSelected));
        OnPropertyChanged(nameof(IsAdvancedTabVisible));
        OnPropertyChanged(nameof(IsPagesTabSelected));
        OnPropertyChanged(nameof(IsPagesTabVisible));
        OnSubTabsTabChanged();
        OnPropertyChanged(nameof(SelectedTabTitle));
        OnPropertyChanged(nameof(SelectedTabDescription));
        OnFeatureTabOpened(value);
        // The pairing QR lives only on its own tab: leaving folds the panel and kills the code.
        if (value != TabAccountDevices) IsPairingVisible = false;
        // The storage count is the Advanced tab's: leaving stops it (and its loading circles).
        if (value != TabAdvanced) CancelStorageRefresh();
        if (value == TabPlugins) OnPluginsPageOpened();

        // Transient validation hints (e.g. ListenBrainz "Token required") are tied to
        // a Connect click, not to persisted state — drop them when navigating tabs so
        // they don't reappear when returning to Integrations.
        ListenBrainzError = "";
        ClearTransientServerError();

        RefreshTabData(value);

        // The GitHub release list is otherwise fetched only when Developer Mode
        // flips on (once at startup for users who keep it enabled), so a release
        // published while the app runs would never appear or claim the "Latest"
        // pill. Re-fetch whenever the About tab opens with the version manager
        // visible; the old rows stay on screen until the new list arrives.
        if (value == TabAbout && DeveloperMode)
            _ = RefreshReleasesAsync();
    }

    [RelayCommand]
    private void SelectSettingsTab(string tab) => SelectedSettingsTab = tab;

    /// <summary>Settings opened: refresh what the tab it opens on shows (see <see cref="RefreshTabData"/>).</summary>
    public void RefreshShownTabData()
    {
        RefreshTabData(SelectedSettingsTab);
        // Closing stopped the devices' ticker (OnSettingsLeft): back on with its tab.
        SetPhoneDevicesTicker(SelectedSettingsTab == TabAccountDevices);
    }

    /// <summary>
    /// Refreshes the figures <paramref name="tab"/> shows that change while Settings is
    /// closed. Every open used to recompute all of them whatever the tab: the whole
    /// play log folded over the library, playlists.json and settings.json re-read and
    /// re-parsed, the artwork cache walked — ~14.5 MB of garbage per open on a 2,000-song
    /// library with 20,000 plays (SettingsOpenCostTests), and every collection it set off
    /// paused the audio thread too (GitHub #139). Now each tab pays on being shown.
    /// </summary>
    private void RefreshTabData(string tab)
    {
        // Play counts change during the session without a LibraryUpdated event.
        if (tab == TabStatistics)
        {
            RefreshLibraryStats();
            // TotalPlaylists has no other writer, so without this the Statistics tab
            // reported "0 playlists" to every user who had any.
            _ = RefreshPlaylistCountAsync();
            // A play logged while the tab is shown refreshes it (owner 12-20, layout B).
            StartStatsWatch();
        }
        // Snoozes expire and Remove ("Keep Files") happens outside Settings; both lists
        // used to ride on the open's stats pass.
        else if (tab == TabLibrary)
        {
            RefreshSnoozedTracks();
            _ = RefreshRemovedTracksAsync();
        }
        else if (tab == TabAdvanced)
        {
            _ = RefreshStorageInfoAsync();
            RefreshDataFolderState();
            // The log pane is rebuilt only while it can be seen: bring it up to date.
            if (DeveloperMode) DevLogText = ComposeDevLogPaneText();
        }
        // Albums opened since the last look filled the animated artwork cache; the usage
        // line was read once at launch and kept saying "0 B".
        else if (tab == TabAppearance && (AnimatedArtworkAutoFetch || ArtistVideos))
        {
            _ = RefreshAnimatedArtworkCacheUsageAsync();
        }
        // GitHub #283: how far the background lyrics lookup is.
        else if (tab == TabLyrics)
        {
            StartLyricsAutoFindStatus();
        }
        // GitHub #186: playlists are renamed, made and deleted while Settings is closed.
        else if (tab == TabPlayer)
        {
            RefreshQuickPlaylistOptions();
            OnPropertyChanged(nameof(ShowTrashFolderMissingHint));
            // Windows' Transparency effects can be switched while Noctis runs; the note under
            // Frosted Background was only re-read when the switch itself moved.
            OnPropertyChanged(nameof(MiniPlayerFrostUnavailable));
        }
        else if (tab == TabIntegrations)
        {
            RefreshTidalConnected();
        }
    }

    // ── Profile ──
    [ObservableProperty] private string _profileName = string.Empty;
    [ObservableProperty] private string _profileAvatarPath = string.Empty;

    partial void OnProfileNameChanged(string value)
    {
        if (!_settingsLoaded) return;
        QueueSettingsSave();
        QueueProfileNameLog(value);
    }
    partial void OnProfileAvatarPathChanged(string value) { if (_settingsLoaded) _ = SaveAsync(); }

    private CancellationTokenSource? _profileNameLogCts;

    /// <summary>Logs the name once typing pauses, not once per keystroke.</summary>
    private void QueueProfileNameLog(string value)
    {
        _profileNameLogCts?.Cancel();
        _profileNameLogCts?.Dispose();
        var cts = _profileNameLogCts = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(1000, cts.Token); }
            catch (OperationCanceledException) { return; }
            LogProfileChange($"Name changed to \"{value}\"");
        });
    }

    /// <summary>Profile edits go to the session log (Advanced → Developer Mode → Copy Logs).</summary>
    private static void LogProfileChange(string message)
    {
        DebugLog.Write("Profile", message);
        DebugLogger.Info(DebugLogger.Category.State, "Profile.Changed", message);
    }

    /// <summary>Where <see cref="SetProfileAvatarAsync"/> keeps the copy of the chosen picture.</summary>
    public string ProfileAvatarDirectory => Path.Combine(_persistence.DataDirectory, "profile");

    /// <summary>
    /// Stores a user-picked profile picture: copies it into <see cref="ProfileAvatarDirectory"/>
    /// (so the setting survives the source moving) and points the setting at the copy.
    ///
    /// The copy gets a fresh, unique name every time. It used to be a fixed "avatar.ext",
    /// which broke changing the picture: a second pick with the same extension wrote to the
    /// same path, so the bound path never changed (no property notification) and the image
    /// cache, keyed by path, kept serving the first picture. Runs the copy off the UI thread —
    /// the picker admits large animated images on slow shares.
    /// </summary>
    public async Task SetProfileAvatarAsync(string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath)) return;
        var dir = ProfileAvatarDirectory;
        var ext = Path.GetExtension(sourcePath).ToLowerInvariant();
        var target = Path.Combine(dir, $"avatar-{DateTime.UtcNow:yyyyMMddHHmmssfff}{ext}");

        await Task.Run(() =>
        {
            Directory.CreateDirectory(dir);
            // One picture on disk at a time: drop every earlier copy.
            foreach (var existing in Directory.EnumerateFiles(dir, "avatar*"))
            {
                if (!string.Equals(existing, target, StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(existing); } catch { }
                }
            }
            File.Copy(sourcePath, target, overwrite: true);
        });

        ProfileAvatarPath = target;
        LogProfileChange($"Avatar set from \"{sourcePath}\" → {Path.GetFileName(target)}");
    }

    /// <summary>
    /// Back to the initial-letter placeholder. The picker copies the picture into
    /// <see cref="ProfileAvatarDirectory"/>, so that copy is deleted too — it used to stay
    /// behind for good. A path anywhere else is the user's own file and is left alone.
    /// </summary>
    [RelayCommand]
    private async Task ClearProfileAvatarAsync()
    {
        var path = ProfileAvatarPath;
        ProfileAvatarPath = string.Empty;
        if (string.IsNullOrEmpty(path)) return;

        var dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(ProfileAvatarDirectory));
        string full;
        try { full = Path.GetFullPath(path); }
        catch { return; }
        var ownsFile = full.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    || full.StartsWith(dir + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        if (!ownsFile) return;

        // Off-thread: the file may be a large animated image on a slow disk.
        await Task.Run(() => { try { File.Delete(full); } catch { } });
        LogProfileChange($"Avatar removed ({Path.GetFileName(full)})");
    }

    private AppSettings _settings;

    /// <summary>Bumped to bring Settings › Lyrics › Lyrics background into view (Discord 11-29).</summary>
    [ObservableProperty] private int _lyricsBackgroundScrollRequest;

    /// <summary>The lyrics page's island ⋯ ▸ Lyrics background settings, and Lyrics Studio's
    /// backdrops button: the Lyrics tab, scrolled to its Lyrics background section.</summary>
    public void RequestLyricsBackgroundSection()
    {
        ShowSettingsTab(TabLyrics, SubLyricsBackground);
        LyricsBackgroundScrollRequest++;
    }

    public void RequestMediaFoldersSection()
    {
        // The media-folders card lives on the Library tab; switch there so the
        // scroll anchor is actually in the visual tree before the view scrolls.
        ShowSettingsTab(TabLibrary, SubLibraryFolders);
        MediaFoldersScrollRequest++;
    }

    // ── Appearance ──
    // Six theme buttons (Gray is the default). Exactly one of these is true at any time so
    // the Settings UI can highlight the active card (none while a custom or pack theme is on).

    [ObservableProperty] private bool _isGrayTheme = true;
    [ObservableProperty] private bool _isDarkTheme;
    [ObservableProperty] private bool _isLightTheme;
    [ObservableProperty] private bool _isMidnightTheme;
    [ObservableProperty] private bool _isInkTheme;
    [ObservableProperty] private bool _isSmokeTheme;

    /// <summary>"Follow system": dark mode uses <see cref="SystemDarkTheme"/>, light mode uses Light.</summary>
    [ObservableProperty] private bool _isSystemTheme;

    public static IReadOnlyList<string> SystemDarkThemes { get; } = new[] { "Gray", "Dark", "Midnight", "Ink", "Smoke" };

    private string _systemDarkTheme = "Gray";
    public string SystemDarkTheme
    {
        get => _systemDarkTheme;
        set
        {
            if (!SystemDarkThemes.Contains(value) || value == _systemDarkTheme) return;
            _systemDarkTheme = value;
            _settings.SystemDarkTheme = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SelectedSystemDarkThemeOption));
            if (_settingsLoaded && !_suspendSettingPersistence) _ = SaveAsync();
            if (IsSystemTheme) RaiseSystemThemeIfChanged();
        }
    }

    /// <summary>The dark themes System can use, by their shown (translated) names.</summary>
    public IReadOnlyList<LyricsChoiceOption> SystemDarkThemeOptions
    {
        get => _systemDarkThemeOptions;
        private set => SetProperty(ref _systemDarkThemeOptions, value);
    }
    private IReadOnlyList<LyricsChoiceOption> _systemDarkThemeOptions = BuildSystemDarkThemeOptions();

    private static IReadOnlyList<LyricsChoiceOption> BuildSystemDarkThemeOptions() =>
        SystemDarkThemes.Select(t => new LyricsChoiceOption(t, Loc.T($"Settings.{t}"))).ToList();

    public LyricsChoiceOption? SelectedSystemDarkThemeOption
    {
        get => SystemDarkThemeOptions.FirstOrDefault(o => o.Value == SystemDarkTheme);
        set
        {
            // A ComboBox nulls its selection while its items are rebuilt; keep the choice.
            if (value is null) return;
            SystemDarkTheme = value.Value;
        }
    }

    /// <summary>The theme System resolved to when it was last applied: Windows also raises
    /// its colour event for an accent or wallpaper change, which must not re-theme the app.</summary>
    private string? _appliedSystemTheme;

    private void RaiseSystemThemeIfChanged()
    {
        var resolved = ResolveSystemTheme();
        if (resolved == _appliedSystemTheme) return;
        ThemeChanged?.Invoke(this, ResolveActiveThemeKey());
    }

    private Avalonia.Platform.IPlatformSettings? _platformSettings;

    partial void OnIsSystemThemeChanged(bool value)
    {
        _platformSettings ??= Avalonia.Application.Current?.PlatformSettings;
        if (_platformSettings == null) return;
        _platformSettings.ColorValuesChanged -= OnSystemColorsChanged;
        if (value) _platformSettings.ColorValuesChanged += OnSystemColorsChanged;
    }

    private void OnSystemColorsChanged(object? sender, Avalonia.Platform.PlatformColorValues e) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (IsSystemTheme) RaiseSystemThemeIfChanged();
        });

    /// <summary>The OS colour mode, replaceable in tests. Anything but a reported Light is dark.</summary>
    internal Func<bool>? SystemIsLightOverride { get; set; }

    private string ResolveSystemTheme()
    {
        var light = SystemIsLightOverride?.Invoke()
                    ?? (_platformSettings?.GetColorValues().ThemeVariant == Avalonia.Platform.PlatformThemeVariant.Light);
        return light ? "Light" : SystemDarkTheme;
    }

    /// <summary>The OS switched between dark and light (the platform's colour event lands here).</summary>
    internal void OnSystemColorModeChanged()
    {
        if (IsSystemTheme) RaiseSystemThemeIfChanged();
    }

    /// <summary>User-created themes shown in the Themes row alongside the built-ins.</summary>
    public ObservableCollection<CustomThemeTile> CustomThemes { get; } = new();

    [ObservableProperty] private string? _activeCustomThemeId;

    // ── Accent colour ──

    /// <summary>Curated swatches from App.AccentPresets; the active one is highlighted in the UI.</summary>
    public ObservableCollection<AccentSwatch> AccentSwatches { get; } = new();

    [ObservableProperty] private string _activeAccentHex = "#E74856";
    [ObservableProperty] private string _activeAccentName = "Crimson";
    [ObservableProperty] private string _customAccentHex = "#E74856";
    [ObservableProperty] private bool _isCustomAccentSelected;

    /// <summary>Accent follows the playing cover (MainWindow applies it on track change).</summary>
    [ObservableProperty] private bool _accentFollowsArtwork;

    partial void OnAccentFollowsArtworkChanged(bool value)
    {
        if (_settingsLoaded) _ = SaveAsync();
    }

    /// <summary>GitHub #125: accent-coloured artist/album/genre names in song lists (MainWindow applies it).</summary>
    [ObservableProperty] private bool _accentTrackLinks = true;

    partial void OnAccentTrackLinksChanged(bool value)
    {
        if (_settingsLoaded) _ = SaveAsync();
    }

    /// <summary>Discord 12-19 (Andre): a row picked by a plain click keeps its mark (MainWindow's
    /// quiet-click-select class when off).</summary>
    [ObservableProperty] private bool _highlightClickedSong = true;

    partial void OnHighlightClickedSongChanged(bool value)
    {
        if (_settingsLoaded) _ = SaveAsync();
    }

    /// <summary>Playing Song Highlight values: the accent fill, or the title alone in the accent.</summary>
    public const string PlayingHighlightFullRow = "FullRow";
    public const string PlayingHighlightTitleOnly = "TitleOnly";

    /// <summary>Discord 12-19 (Luwi): how song lists mark the playing song (MainWindow's
    /// playing-title-only class for <see cref="PlayingHighlightTitleOnly"/>).</summary>
    [ObservableProperty] private string _playingSongHighlight = PlayingHighlightFullRow;

    private static string NormalizePlayingHighlight(string? value) =>
        value == PlayingHighlightTitleOnly ? PlayingHighlightTitleOnly : PlayingHighlightFullRow;

    partial void OnPlayingSongHighlightChanged(string value)
    {
        var normal = NormalizePlayingHighlight(value);
        if (normal != value)
        {
            PlayingSongHighlight = normal;
            return;
        }
        OnPropertyChanged(nameof(SelectedPlayingHighlightOption));
        if (_settingsLoaded) _ = SaveAsync();
    }

    /// <summary>One row of the Playing Song Highlight picker.</summary>
    public sealed record PlayingHighlightOption(string Value, string Label)
    {
        public override string ToString() => Label;
    }

    public IReadOnlyList<PlayingHighlightOption> PlayingHighlightOptions
    {
        get => _playingHighlightOptions;
        private set => SetProperty(ref _playingHighlightOptions, value);
    }
    private IReadOnlyList<PlayingHighlightOption> _playingHighlightOptions = BuildPlayingHighlightOptions();

    private static IReadOnlyList<PlayingHighlightOption> BuildPlayingHighlightOptions() => new[]
    {
        new PlayingHighlightOption(PlayingHighlightFullRow, Loc.T("Settings.PlayingSongHighlightFullRow")),
        new PlayingHighlightOption(PlayingHighlightTitleOnly, Loc.T("Settings.PlayingSongHighlightTitleOnly")),
    };

    public PlayingHighlightOption? SelectedPlayingHighlightOption
    {
        get => PlayingHighlightOptions.FirstOrDefault(o => o.Value == PlayingSongHighlight);
        set
        {
            // A ComboBox nulls its selection while items are rebuilt; ignore that, keep the state.
            if (value is null) return;
            PlayingSongHighlight = value.Value;
        }
    }

    /// <summary>GitHub #240: the window and page background take a subtle shade of the accent
    /// (MainWindow applies it through App.SetTintWindowWithAccent).</summary>
    [ObservableProperty] private bool _tintWindowWithAccent;

    partial void OnTintWindowWithAccentChanged(bool value)
    {
        if (_settingsLoaded) _ = SaveAsync();
    }

    /// <summary>Discord 12-15 (Halil): Settings › Appearance › Borders (MainWindow applies it
    /// through App.SetBorders). One of <see cref="BorderStrength.Levels"/>.</summary>
    [ObservableProperty] private string _borders = BorderStrength.Normal;

    partial void OnBordersChanged(string value)
    {
        var level = BorderStrength.Normalize(value);
        if (level != value)
        {
            Borders = level;
            return;
        }
        OnPropertyChanged(nameof(SelectedBordersOption));
        if (_settingsLoaded) _ = SaveAsync();
    }

    /// <summary>One row of the Borders picker.</summary>
    public sealed record BordersOption(string Level, string Label)
    {
        public override string ToString() => Label;
    }

    public IReadOnlyList<BordersOption> BordersOptions
    {
        get => _bordersOptions;
        private set => SetProperty(ref _bordersOptions, value);
    }
    private IReadOnlyList<BordersOption> _bordersOptions = BuildBordersOptions();

    private static IReadOnlyList<BordersOption> BuildBordersOptions() =>
        BorderStrength.Levels.Select(l => new BordersOption(l, Loc.T("Settings.Borders" + l))).ToArray();

    public BordersOption? SelectedBordersOption
    {
        get => BordersOptions.FirstOrDefault(o => o.Level == Borders);
        set
        {
            // A ComboBox nulls its selection while items are rebuilt; ignore that, keep the state.
            if (value is null) return;
            Borders = value.Level;
        }
    }

    /// <summary>Drives the custom colour-picker flyout.</summary>
    [ObservableProperty] private Avalonia.Media.Color _pickerColor = Avalonia.Media.Color.Parse("#E74856");

    public event EventHandler<string>? AccentChanged;

    partial void OnPickerColorChanged(Avalonia.Media.Color value)
    {
        if (_suppressPickerSync) return;
        // Live-preview the colour as the user drags inside the custom picker.
        var hex = $"#{value.R:X2}{value.G:X2}{value.B:X2}";
        if (!string.Equals(hex, ActiveAccentHex, StringComparison.OrdinalIgnoreCase))
            CustomAccentHex = hex;
    }

    partial void OnCustomAccentHexChanged(string value)
    {
        if (_suppressCustomHexHandler) return;
        if (!_settingsLoaded || _suspendSettingPersistence)
            return;

        var hex = NormalizeAccentHex(value);
        if (hex == null)
            return;

        try
        {
            var parsed = Avalonia.Media.Color.Parse(hex);
            if (!_suppressPickerSync && parsed != PickerColor)
            {
                _suppressPickerSync = true;
                try { PickerColor = parsed; }
                finally { _suppressPickerSync = false; }
            }

            ApplyAccent(hex, "Custom");
        }
        catch
        {
            // Ignore incomplete input while the user is still typing.
        }
    }

    // ── Audio Playback ──

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCrossfade3s))]
    [NotifyPropertyChangedFor(nameof(IsCrossfade6s))]
    [NotifyPropertyChangedFor(nameof(IsCrossfade10s))]
    private double _crossfadeDuration = 6;

    // Preset chips beside the slider (3s / 6s / 10s); the slider keeps the fine control.
    public bool IsCrossfade3s => Math.Abs(CrossfadeDuration - 3) < 0.5;
    public bool IsCrossfade6s => Math.Abs(CrossfadeDuration - 6) < 0.5;
    public bool IsCrossfade10s => Math.Abs(CrossfadeDuration - 10) < 0.5;

    [RelayCommand]
    private void SetCrossfadePreset(string? seconds)
    {
        if (double.TryParse(seconds, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var s))
            CrossfadeDuration = Math.Clamp(s, 1, 12);
    }

    // ── Song Transitions (Apple-style; drives the player's AutoMix engine) ──
    [ObservableProperty] private bool _songTransitionsEnabled;
    [ObservableProperty] private string _transitionStyle = "Crossfade";
    [ObservableProperty] private string _songTransitionStrength = "Balanced";
    [ObservableProperty] private bool _songTransitionBeatMatch = true;
    public bool IsCrossfadeStyle { get => string.Equals(TransitionStyle, "Crossfade", StringComparison.OrdinalIgnoreCase); set { if (value) TransitionStyle = "Crossfade"; } }
    public bool IsAutoMixStyle { get => string.Equals(TransitionStyle, "AutoMix", StringComparison.OrdinalIgnoreCase); set { if (value) TransitionStyle = "AutoMix"; } }

    [ObservableProperty] private bool _soundCheckEnabled;

    /// <summary>GitHub #71: fade the level out before a pause lands and back in after a
    /// resume, so play/pause never cuts hard. Duration in milliseconds.</summary>
    [ObservableProperty] private bool _playPauseFadeEnabled;
    [ObservableProperty] private double _playPauseFadeMs = 300;

    /// <summary>Skip Silence (Discord, Spark 11-23): songs start at their first sound and end
    /// after their last one. The level is in dBFS.</summary>
    [ObservableProperty] private bool _skipSilenceEnabled;
    [ObservableProperty] private double _skipSilenceThresholdDb = AppSettings.SkipSilenceThresholdDefault;

    /// <summary>GitHub #101: percent of a song that has to be heard before the play counts
    /// (0 = as soon as it starts). The player reads it on every position tick, so a change
    /// also applies to the rest of the song playing now.</summary>
    [ObservableProperty] private int _playCountThresholdPercent = 50;

    /// <summary>Settings ▸ Lyrics ▸ Save lyrics to (GitHub #135): "Sidecar", "Embedded" or "Both".</summary>
    [ObservableProperty] private string _lyricsSaveTarget = nameof(Models.LyricsSaveTarget.Sidecar);

    /// <summary>Settings ▸ Lyrics ▸ Automatically download lyrics (GitHub #135).</summary>
    [ObservableProperty] private bool _lyricsAutoDownload;

    /// <summary>Settings ▸ Lyrics ▸ Preferred lyrics type (GitHub #135): "WordSynced", "LineSynced" or "Plain".</summary>
    [ObservableProperty] private string _lyricsPreferredType = nameof(Models.LyricsPreferredType.WordSynced);

    /// <summary>Settings ▸ Lyrics ▸ Upgrade lyrics (GitHub #194): on = at least plain → synced.</summary>
    [ObservableProperty] private bool _lyricsUpgradePlain;
    /// <summary>GitHub #326: the same row's "To word-synced": line-synced lyrics are looked up too.</summary>
    [ObservableProperty] private bool _lyricsUpgradeLineSynced;

    /// <summary>Settings ▸ Lyrics ▸ Find lyrics for new songs (GitHub #195).</summary>
    [ObservableProperty] private bool _lyricsAutoFindNew;
    [ObservableProperty] private bool _lyricsAutoFindLibrary;

    /// <summary>One row of a string-valued picker (lyrics saving, Discord status, queue rows): the stored value and its label.</summary>
    public sealed record LyricsChoiceOption(string Value, string Label)
    {
        public override string ToString() => Label;
    }

    public IReadOnlyList<LyricsChoiceOption> LyricsSaveTargetOptions
    {
        get => _lyricsSaveTargetOptions;
        private set => SetProperty(ref _lyricsSaveTargetOptions, value);
    }
    private IReadOnlyList<LyricsChoiceOption> _lyricsSaveTargetOptions = BuildLyricsSaveTargetOptions();

    private static IReadOnlyList<LyricsChoiceOption> BuildLyricsSaveTargetOptions() =>
        Enum.GetValues<Models.LyricsSaveTarget>()
            .Select(t => new LyricsChoiceOption(t.ToString(), Loc.T($"Settings.LyricsSaveTarget.{t}")))
            .ToList();

    public LyricsChoiceOption? SelectedLyricsSaveTargetOption
    {
        get
        {
            var current = LyricsSaveOptions.ParseTarget(LyricsSaveTarget).ToString();
            return LyricsSaveTargetOptions.FirstOrDefault(o => o.Value == current);
        }
        set
        {
            // A ComboBox nulls its selection while items are rebuilt; ignore that, keep the state.
            if (value is null) return;
            LyricsSaveTarget = value.Value;
        }
    }

    public IReadOnlyList<LyricsChoiceOption> LyricsPreferredTypeOptions
    {
        get => _lyricsPreferredTypeOptions;
        private set => SetProperty(ref _lyricsPreferredTypeOptions, value);
    }
    private IReadOnlyList<LyricsChoiceOption> _lyricsPreferredTypeOptions = BuildLyricsPreferredTypeOptions();

    private static IReadOnlyList<LyricsChoiceOption> BuildLyricsPreferredTypeOptions() =>
        Enum.GetValues<Models.LyricsPreferredType>()
            .Select(t => new LyricsChoiceOption(t.ToString(), Loc.T($"Settings.LyricsPreferredType.{t}")))
            .ToList();

    public LyricsChoiceOption? SelectedLyricsPreferredTypeOption
    {
        get
        {
            var current = LyricsSaveOptions.ParsePreferredType(LyricsPreferredType).ToString();
            return LyricsPreferredTypeOptions.FirstOrDefault(o => o.Value == current);
        }
        set
        {
            if (value is null) return;
            LyricsPreferredType = value.Value;
        }
    }

    /// <summary>GitHub #326: Upgrade lyrics' choices, over the two saved switches (older files keep
    /// their meaning: <see cref="LyricsUpgradePlain"/> alone is "Plain to synced").</summary>
    internal const string LyricsUpgradeOff = "Off", LyricsUpgradeSynced = "Synced", LyricsUpgradeWordSynced = "WordSynced";

    public IReadOnlyList<LyricsChoiceOption> LyricsUpgradeOptions
    {
        get => _lyricsUpgradeOptions;
        private set => SetProperty(ref _lyricsUpgradeOptions, value);
    }
    private IReadOnlyList<LyricsChoiceOption> _lyricsUpgradeOptions = BuildLyricsUpgradeOptions();

    private static IReadOnlyList<LyricsChoiceOption> BuildLyricsUpgradeOptions() =>
        new[] { LyricsUpgradeOff, LyricsUpgradeSynced, LyricsUpgradeWordSynced }
            .Select(v => new LyricsChoiceOption(v, Loc.T($"Settings.LyricsUpgrade.{v}")))
            .ToList();

    public LyricsChoiceOption? SelectedLyricsUpgradeOption
    {
        get
        {
            var current = !LyricsUpgradePlain ? LyricsUpgradeOff : LyricsUpgradeLineSynced ? LyricsUpgradeWordSynced : LyricsUpgradeSynced;
            return LyricsUpgradeOptions.FirstOrDefault(o => o.Value == current);
        }
        set
        {
            if (value is null) return;
            LyricsUpgradeLineSynced = value.Value == LyricsUpgradeWordSynced;
            LyricsUpgradePlain = value.Value != LyricsUpgradeOff;
        }
    }

    public IReadOnlyList<LyricsChoiceOption> DiscordStatusDisplayOptions
    {
        get => _discordStatusDisplayOptions;
        private set => SetProperty(ref _discordStatusDisplayOptions, value);
    }
    private IReadOnlyList<LyricsChoiceOption> _discordStatusDisplayOptions = BuildDiscordStatusDisplayOptions();

    private static IReadOnlyList<LyricsChoiceOption> BuildDiscordStatusDisplayOptions() =>
        Enum.GetValues<Models.DiscordStatusDisplay>()
            .Select(d => new LyricsChoiceOption(d.ToString(), Loc.T($"Settings.DiscordStatusDisplay.{d}")))
            .ToList();

    public LyricsChoiceOption? SelectedDiscordStatusDisplayOption
    {
        get
        {
            var current = DiscordPresenceOptions.ParseStatusDisplay(DiscordStatusDisplay).ToString();
            return DiscordStatusDisplayOptions.FirstOrDefault(o => o.Value == current);
        }
        set
        {
            if (value is null) return;
            DiscordStatusDisplay = value.Value;
        }
    }

    /// <summary>Settings ▸ Player ▸ Queue ▸ Queue rows (GitHub #147): what each queue row shows,
    /// as <see cref="QueueRowField"/> / <see cref="QueueRowSide"/> names (see AppSettings.QueueRowLine1).</summary>
    [ObservableProperty] private string _queueRowLine1 = nameof(QueueRowField.Title);
    [ObservableProperty] private string _queueRowLine1Extra = nameof(QueueRowField.None);
    [ObservableProperty] private string _queueRowLine2 = nameof(QueueRowField.Artist);
    [ObservableProperty] private string _queueRowLine2Extra = nameof(QueueRowField.None);
    [ObservableProperty] private string _queueRowRight = nameof(QueueRowSide.Position);

    /// <summary>Settings ▸ Player ▸ Queue ▸ Queue width (GitHub #147); the panel's left-edge
    /// drag drives the same value through <see cref="SetQueuePanelWidth"/>.</summary>
    [ObservableProperty] private double _queuePanelWidth = QueuePanelMetrics.Default;

    /// <summary>The five queue-row pickers as one layout (unknown values read as the defaults).</summary>
    public QueueRowLayout CurrentQueueRowLayout =>
        QueueRowLayout.From(QueueRowLine1, QueueRowLine1Extra, QueueRowLine2, QueueRowLine2Extra, QueueRowRight);

    /// <summary>First-line picker: every field but None.</summary>
    public IReadOnlyList<LyricsChoiceOption> QueueLine1Options
    {
        get => _queueLine1Options;
        private set => SetProperty(ref _queueLine1Options, value);
    }
    private IReadOnlyList<LyricsChoiceOption> _queueLine1Options = BuildQueueFieldOptions(QueueRowLayout.Line1Choices);

    /// <summary>Second-line and both "and" pickers: None first.</summary>
    public IReadOnlyList<LyricsChoiceOption> QueueOptionalFieldOptions
    {
        get => _queueOptionalFieldOptions;
        private set => SetProperty(ref _queueOptionalFieldOptions, value);
    }
    private IReadOnlyList<LyricsChoiceOption> _queueOptionalFieldOptions = BuildQueueFieldOptions(QueueRowLayout.OptionalChoices);

    public IReadOnlyList<LyricsChoiceOption> QueueRightOptions
    {
        get => _queueRightOptions;
        private set => SetProperty(ref _queueRightOptions, value);
    }
    private IReadOnlyList<LyricsChoiceOption> _queueRightOptions = BuildQueueRightOptions();

    private static IReadOnlyList<LyricsChoiceOption> BuildQueueFieldOptions(IEnumerable<QueueRowField> fields) =>
        fields.Select(f => new LyricsChoiceOption(f.ToString(), Loc.T($"Settings.QueueField.{f}"))).ToList();

    private static IReadOnlyList<LyricsChoiceOption> BuildQueueRightOptions() =>
        Enum.GetValues<QueueRowSide>()
            .Select(r => new LyricsChoiceOption(r.ToString(), Loc.T($"Settings.QueueSide.{r}")))
            .ToList();

    public LyricsChoiceOption? SelectedQueueLine1Option
    {
        get => QueueLine1Options.FirstOrDefault(o => o.Value == CurrentQueueRowLayout.Line1.ToString());
        set { if (value is not null) QueueRowLine1 = value.Value; }
    }

    public LyricsChoiceOption? SelectedQueueLine1ExtraOption
    {
        get => QueueOptionalFieldOptions.FirstOrDefault(o => o.Value == CurrentQueueRowLayout.Line1Extra.ToString());
        set { if (value is not null) QueueRowLine1Extra = value.Value; }
    }

    public LyricsChoiceOption? SelectedQueueLine2Option
    {
        get => QueueOptionalFieldOptions.FirstOrDefault(o => o.Value == CurrentQueueRowLayout.Line2.ToString());
        set { if (value is not null) QueueRowLine2 = value.Value; }
    }

    public LyricsChoiceOption? SelectedQueueLine2ExtraOption
    {
        get => QueueOptionalFieldOptions.FirstOrDefault(o => o.Value == CurrentQueueRowLayout.Line2Extra.ToString());
        set { if (value is not null) QueueRowLine2Extra = value.Value; }
    }

    public LyricsChoiceOption? SelectedQueueRightOption
    {
        get => QueueRightOptions.FirstOrDefault(o => o.Value == CurrentQueueRowLayout.Right.ToString());
        set { if (value is not null) QueueRowRight = value.Value; }
    }

    partial void OnQueueRowLine1Changed(string value) => OnQueueRowChoiceChanged();
    partial void OnQueueRowLine1ExtraChanged(string value) => OnQueueRowChoiceChanged();
    partial void OnQueueRowLine2Changed(string value) => OnQueueRowChoiceChanged();
    partial void OnQueueRowLine2ExtraChanged(string value) => OnQueueRowChoiceChanged();
    partial void OnQueueRowRightChanged(string value) => OnQueueRowChoiceChanged();

    private void OnQueueRowChoiceChanged()
    {
        OnPropertyChanged(nameof(SelectedQueueLine1Option));
        OnPropertyChanged(nameof(SelectedQueueLine1ExtraOption));
        OnPropertyChanged(nameof(SelectedQueueLine2Option));
        OnPropertyChanged(nameof(SelectedQueueLine2ExtraOption));
        OnPropertyChanged(nameof(SelectedQueueRightOption));
        // Live: the queue's rows re-read the new layout.
        if (_player != null) _player.QueueRowLayout = CurrentQueueRowLayout;
        if (_settingsLoaded && !_suspendSettingPersistence) _ = SaveAsync();
    }

    /// <summary>Slider path of the queue width: clamp, push to the panel live, persist debounced.</summary>
    partial void OnQueuePanelWidthChanged(double value)
    {
        var clamped = QueuePanelMetrics.Clamp(value);
        if (clamped != value)
        {
            QueuePanelWidth = clamped;
            return;
        }
        if (_player != null) _player.QueuePanelWidth = clamped;
        if (_settingsLoaded && !_suspendSettingPersistence) QueueSettingsSave();
    }

    /// <summary>Persists a finished drag of the queue panel's left edge (GitHub #147).</summary>
    public void SetQueuePanelWidth(double width) => QueuePanelWidth = QueuePanelMetrics.Clamp(width);

    partial void OnLyricsSaveTargetChanged(string value)
    {
        OnPropertyChanged(nameof(SelectedLyricsSaveTargetOption));
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnLyricsAutoDownloadChanged(bool value)
    {
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnLyricsUpgradePlainChanged(bool value)
    {
        OnPropertyChanged(nameof(SelectedLyricsUpgradeOption));
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnLyricsUpgradeLineSyncedChanged(bool value)
    {
        OnPropertyChanged(nameof(SelectedLyricsUpgradeOption));
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnLyricsAutoFindNewChanged(bool value)
    {
        // Turning it off drops the songs still waiting and stops a lookup in progress.
        if (!value)
            _ = App.Services?.GetService<Services.Lyrics.LyricsAutoFindService>()?.ClearAsync();
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnLyricsAutoFindLibraryChanged(bool value)
    {
        if (_settingsLoaded) _ = SaveAsync();
        if (!_settingsLoaded) return;
        // GitHub #219: on, a sweep starts shortly (after the save above, which it reads); off, the
        // library's waiting songs are dropped (new ones stay while "Find lyrics for new songs" is on).
        var auto = App.Services?.GetService<Services.Lyrics.LyricsAutoFindService>();
        if (value) auto?.ScheduleLibrarySweep();
        else auto?.StopLibrarySweep();
        StartLyricsAutoFindStatus();
    }

    // ── GitHub #283: what "Find lyrics for the whole library" is doing, under its switch ──

    /// <summary>"Looking up lyrics: 1,240 of 52,300 songs", "Up to date…"; empty while the switch is off.</summary>
    [ObservableProperty] private string _lyricsAutoFindStatusText = string.Empty;
    private DispatcherTimer? _lyricsAutoFindStatusTimer;

    /// <summary>Test seam: Settings is on screen (the modal, or the Settings page).</summary>
    internal Func<bool> IsSettingsShown { get; set; } = () =>
        App.Services?.GetService<MainWindowViewModel>() is { } main
        && (main.IsSettingsModalOpen || main.CurrentView is SettingsViewModel);

    /// <summary>Reads the lookup's state now and then about once a second while the Lyrics tab is shown
    /// with the switch on; the timer stops itself as soon as that is no longer so.</summary>
    private void StartLyricsAutoFindStatus()
    {
        if (!UpdateLyricsAutoFindStatus()) return;
        _lyricsAutoFindStatusTimer ??= new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background,
            (_, _) => { if (!UpdateLyricsAutoFindStatus()) _lyricsAutoFindStatusTimer?.Stop(); });
        _lyricsAutoFindStatusTimer.Start();
    }

    /// <summary>Refreshes the status line; false when it is not shown (nothing to keep up to date).</summary>
    private bool UpdateLyricsAutoFindStatus()
    {
        if (!LyricsAutoFindLibrary)
        {
            LyricsAutoFindStatusText = string.Empty;
            return false;
        }
        if (SelectedSettingsTab != TabLyrics || !SafeIsSettingsShown()) return false;
        var status = App.Services?.GetService<Services.Lyrics.LyricsAutoFindService>()?.Status;
        LyricsAutoFindStatusText = status is { } s ? FormatLyricsAutoFindStatus(s) : string.Empty;
        return true;
    }

    private bool SafeIsSettingsShown()
    {
        try { return IsSettingsShown(); }
        catch { return false; }
    }

    internal static string FormatLyricsAutoFindStatus(Services.Lyrics.LyricsAutoFindStatus status) => status.State switch
    {
        Services.Lyrics.LyricsAutoFindState.Starting => Loc.T("Settings.LyricsAutoFindStatus.Starting"),
        Services.Lyrics.LyricsAutoFindState.Running => Loc.Plural("Settings.LyricsAutoFindStatus.Running", status.Total, status.Done),
        Services.Lyrics.LyricsAutoFindState.Offline => Loc.Plural("Settings.LyricsAutoFindStatus.Offline", status.Total, status.Done),
        Services.Lyrics.LyricsAutoFindState.WaitingForScan => Loc.Plural("Settings.LyricsAutoFindStatus.WaitingForScan", status.Total, status.Done),
        Services.Lyrics.LyricsAutoFindState.UpToDate => Loc.T("Settings.LyricsAutoFindStatus.UpToDate"),
        _ => string.Empty,
    };

    partial void OnLyricsPreferredTypeChanged(string value)
    {
        OnPropertyChanged(nameof(SelectedLyricsPreferredTypeOption));
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    /// <summary>One row of the "Count a play after" picker.</summary>
    public sealed record PlayCountThresholdOption(int Percent, string Label)
    {
        public override string ToString() => Label;
    }

    public IReadOnlyList<PlayCountThresholdOption> PlayCountThresholdOptions
    {
        get => _playCountThresholdOptions;
        private set => SetProperty(ref _playCountThresholdOptions, value);
    }
    private IReadOnlyList<PlayCountThresholdOption> _playCountThresholdOptions = BuildPlayCountThresholdOptions();

    private static IReadOnlyList<PlayCountThresholdOption> BuildPlayCountThresholdOptions() =>
        AppSettings.PlayCountThresholdChoices
            .Select(p => new PlayCountThresholdOption(p, p == 0
                ? Loc.T("Settings.PlayCountAfterImmediately")
                : Loc.T("Settings.PlayCountAfterPercent", p)))
            .ToList();

    public PlayCountThresholdOption? SelectedPlayCountThresholdOption
    {
        get => PlayCountThresholdOptions.FirstOrDefault(o => o.Percent == PlayCountThresholdPercent);
        set
        {
            // A ComboBox nulls its selection while items are rebuilt; ignore that, keep the state.
            if (value is null) return;
            PlayCountThresholdPercent = value.Percent;
        }
    }

    /// <summary>Settings ▸ Appearance ▸ Interface Size (GitHub #145), in percent; applied live
    /// to every window through UiScale.</summary>
    [ObservableProperty] private int _uiScalePercent = 100;

    /// <summary>One row of the Interface Size picker.</summary>
    public sealed record UiScaleOption(int Percent, string Label)
    {
        public override string ToString() => Label;
    }

    public IReadOnlyList<UiScaleOption> UiScaleOptions
    {
        get => _uiScaleOptions;
        private set => SetProperty(ref _uiScaleOptions, value);
    }
    private IReadOnlyList<UiScaleOption> _uiScaleOptions = BuildUiScaleOptions();

    private static IReadOnlyList<UiScaleOption> BuildUiScaleOptions() =>
        AppSettings.UiScaleChoices
            .Select(p => new UiScaleOption(p, p == 100
                ? Loc.T("Settings.UiScaleDefault", p)
                : Loc.T("Settings.UiScalePercent", p)))
            .ToList();

    public UiScaleOption? SelectedUiScaleOption
    {
        get => UiScaleOptions.FirstOrDefault(o => o.Percent == UiScalePercent);
        set
        {
            // A ComboBox nulls its selection while items are rebuilt; ignore that, keep the state.
            if (value is null) return;
            UiScalePercent = value.Percent;
        }
    }

    /// <summary>Settings ▸ Appearance ▸ Title Bar (Discord 12-15): a <see cref="TitleBarStyleSettings"/>
    /// name. The main window applies it live (MainWindow.TitleBar.cs).</summary>
    [ObservableProperty] private string _titleBarStyle = TitleBarStyleSettings.DefaultSetting;

    /// <summary>The style the window shows: the stored one where this platform draws it, else the
    /// system bar (WindowTitleBar).</summary>
    public Noctis.Models.TitleBarStyle TitleBarStyleMode =>
        Noctis.Helpers.WindowTitleBar.Effective(TitleBarStyleSettings.Parse(TitleBarStyle));

    /// <summary>The row shows where there is more than the system bar (not on Linux).</summary>
    public bool IsTitleBarStyleChoiceOffered => Noctis.Helpers.WindowTitleBar.IsChoiceOffered;

    /// <summary>The Title Bar picker's choices this platform draws.</summary>
    public IReadOnlyList<LyricsChoiceOption> TitleBarStyleOptions
    {
        get => _titleBarStyleOptions;
        private set => SetProperty(ref _titleBarStyleOptions, value);
    }
    private IReadOnlyList<LyricsChoiceOption> _titleBarStyleOptions = BuildTitleBarStyleOptions();

    private static IReadOnlyList<LyricsChoiceOption> BuildTitleBarStyleOptions() =>
        Enum.GetValues<Noctis.Models.TitleBarStyle>()
            .Where(Noctis.Helpers.WindowTitleBar.IsSupported)
            .Select(s => new LyricsChoiceOption(s.ToString(), Loc.T("Settings.TitleBar." + s)))
            .ToList();

    public LyricsChoiceOption? SelectedTitleBarStyleOption
    {
        get => TitleBarStyleOptions.FirstOrDefault(o => o.Value == TitleBarStyleMode.ToString());
        set
        {
            // A ComboBox nulls its selection while items are rebuilt; ignore that, keep the state.
            if (value is null) return;
            TitleBarStyle = value.Value;
        }
    }

    partial void OnTitleBarStyleChanged(string value)
    {
        OnPropertyChanged(nameof(TitleBarStyleMode));
        OnPropertyChanged(nameof(SelectedTitleBarStyleOption));
        if (_settingsLoaded && !_suspendSettingPersistence) QueueSettingsSave();
    }

    /// <summary>GitHub #71: drops import into the library or play/queue in place (the default).</summary>
    [ObservableProperty] private bool _importDroppedMedia;

    /// <summary>GitHub #74: playlist page furniture toggles (all on by default).</summary>
    [ObservableProperty] private bool _playlistShowAlbumHeaders = true;
    [ObservableProperty] private bool _playlistShowNewBadge = true;
    [ObservableProperty] private bool _playlistShowAddedColumn = true;
    [ObservableProperty] private bool _playlistShowFavoriteColumn = true;
    /// <summary>Album page song rows: clickable heart on every row (Discord 11-24, sina).</summary>
    [ObservableProperty] private bool _albumShowSongHearts = true;
    /// <summary>Album page: the songs of the album the library lacks (Discord 12-15, Otter).</summary>
    [ObservableProperty] private bool _albumShowMissingSongs = true;
    [ObservableProperty] private bool _trackTitleMarqueeEnabled = true;
    [ObservableProperty] private bool _artistMarqueeEnabled = true;
    [ObservableProperty] private bool _coverFlowMarqueeEnabled = true;
    [ObservableProperty] private bool _coverFlowArtistMarqueeEnabled = true;
    [ObservableProperty] private bool _coverFlowAlbumMarqueeEnabled = true;
    [ObservableProperty] private bool _lyricsTitleMarqueeEnabled = true;
    [ObservableProperty] private bool _lyricsArtistMarqueeEnabled = true;
    [ObservableProperty] private bool _miniPlayerTitleMarqueeEnabled = true;
    [ObservableProperty] private bool _miniPlayerAlbumMarqueeEnabled = true;
    [ObservableProperty] private bool _enableAnimatedCovers = true;
    /// <summary>The full-size cover viewer plays the animated cover (its play/pause button).</summary>
    [ObservableProperty] private bool _artworkViewerAnimated = true;
    /// <summary>Album pages tinted by the cover's edge colour (Appearance tab). Album
    /// detail view-models watch this and rebuild their background live.</summary>
    [ObservableProperty] private bool _albumPageTintEnabled = true;
    /// <summary>Percent (0–100) of the cover colour a tinted album page takes on; 100 is the
    /// full cover colour. Open album pages re-blend live on change.</summary>
    [ObservableProperty] private int _albumPageTintStrength = AppSettings.AlbumPageTintStrengthDefault;

    /// <summary>A tinted album page's colour also runs under Other Versions / More By.</summary>
    [ObservableProperty] private bool _albumPageTintWholePage = AppSettings.AlbumPageTintWholePageDefault;

    /// <summary>The window around the islands takes a tinted album page's colour too.</summary>
    [ObservableProperty] private bool _albumPageTintWholeWindow;

    /// <summary>Persisted name of the now-playing artwork costume ("Cover", "CompactDisc",
    /// "Vinyl", "Cassette"). The Player page picker binds the Is* flags below, the same
    /// shape as the Song Transitions style cards.</summary>
    [ObservableProperty] private string _nowPlayingArtworkStyle = ArtworkMediums.DefaultSetting;

    /// <summary>Disc scratching: the CD / vinyl record can be grabbed and turned to move
    /// through the song. The lyrics page and the Sleeve mini player bind it directly.</summary>
    [ObservableProperty] private bool _discScratching;

    /// <summary>Typed view of <see cref="NowPlayingArtworkStyle"/> for the lyrics page's MediaArtwork.</summary>
    public ArtworkMedium NowPlayingArtworkMedium => ArtworkMediums.Parse(NowPlayingArtworkStyle);

    public bool IsArtworkStyleCover { get => NowPlayingArtworkMedium == ArtworkMedium.Cover; set { if (value) NowPlayingArtworkStyle = nameof(ArtworkMedium.Cover); } }
    public bool IsArtworkStyleCompactDisc { get => NowPlayingArtworkMedium == ArtworkMedium.CompactDisc; set { if (value) NowPlayingArtworkStyle = nameof(ArtworkMedium.CompactDisc); } }
    public bool IsArtworkStyleVinyl { get => NowPlayingArtworkMedium == ArtworkMedium.Vinyl; set { if (value) NowPlayingArtworkStyle = nameof(ArtworkMedium.Vinyl); } }
    public bool IsArtworkStyleCassette { get => NowPlayingArtworkMedium == ArtworkMedium.Cassette; set { if (value) NowPlayingArtworkStyle = nameof(ArtworkMedium.Cassette); } }

    /// <summary>Mini player design picker (Player page): the classic resizable card or one
    /// of the fixed community designs. The mini player VM follows this live.</summary>
    [ObservableProperty] private string _miniPlayerStyle = MiniPlayerStyles.DefaultSetting;

    public MiniPlayerStyle MiniPlayerStyleMode => MiniPlayerStyles.Parse(MiniPlayerStyle);

    public bool IsMiniStyleClassic { get => MiniPlayerStyleMode == Models.MiniPlayerStyle.Classic; set { if (value) MiniPlayerStyle = nameof(Models.MiniPlayerStyle.Classic); } }
    public bool IsMiniStylePill { get => MiniPlayerStyleMode == Models.MiniPlayerStyle.Pill; set { if (value) MiniPlayerStyle = nameof(Models.MiniPlayerStyle.Pill); } }
    public bool IsMiniStyleSleeve { get => MiniPlayerStyleMode == Models.MiniPlayerStyle.Sleeve; set { if (value) MiniPlayerStyle = nameof(Models.MiniPlayerStyle.Sleeve); } }

    /// <summary>Player Island Buttons (Player page): the podcast/audiobook extras on the bar.
    /// Mirrored onto PlayerViewModel by ApplyPlayerSettings, like the marquee flags.</summary>
    [ObservableProperty] private bool _playbackBarShowSkipButtons;
    [ObservableProperty] private int _playbackBarSkipSeconds = 15;
    [ObservableProperty] private bool _playbackBarShowPlaybackSpeed;
    [ObservableProperty] private bool _playbackBarShowSleepTimer;
    [ObservableProperty] private bool _playbackBarShowShuffle;
    /// <summary>GitHub #94: EQ on/off button on the island.</summary>
    [ObservableProperty] private bool _playbackBarShowEqualizer;
    [ObservableProperty] private bool _playbackBarShowRepeat;
    [ObservableProperty] private bool _playbackBarShowFavorite;
    [ObservableProperty] private bool _playbackBarShowMiniPlayer = true;
    /// <summary>GitHub #183: the island's lyrics button (on by default).</summary>
    [ObservableProperty] private bool _playbackBarShowLyrics = true;
    /// <summary>GitHub #183: what a click on the island's artwork opens (<see cref="IslandArtworkClicks"/>).</summary>
    [ObservableProperty] private string _playbackBarArtworkClick = IslandArtworkClicks.DefaultSetting;

    public IReadOnlyList<LyricsChoiceOption> ArtworkClickOptions
    {
        get => _artworkClickOptions;
        private set => SetProperty(ref _artworkClickOptions, value);
    }
    private IReadOnlyList<LyricsChoiceOption> _artworkClickOptions = BuildArtworkClickOptions(miniPlayerEnabled: true);

    /// <summary>The Mini Player choice is left out while the feature is switched off in
    /// Plugins › Built-in Features.</summary>
    private static IReadOnlyList<LyricsChoiceOption> BuildArtworkClickOptions(bool miniPlayerEnabled) =>
        Enum.GetValues<IslandArtworkClick>()
            .Where(a => miniPlayerEnabled || a != IslandArtworkClick.MiniPlayer)
            .Select(a => new LyricsChoiceOption(a.ToString(), Loc.T($"Settings.ArtworkClick.{a}")))
            .ToList();

    /// <summary>
    /// Rebuilds the picker's list (the Mini Player feature switched, the language changed) and
    /// re-reads the selection. While the list is swapped the picker hands back the option it
    /// was showing, and that is no pick: with the feature just switched back on it was the
    /// stand-in Lyrics Page, which then replaced the user's stored Mini Player for good.
    /// </summary>
    private void RebuildArtworkClickOptions()
    {
        _rebuildingArtworkClickOptions = true;
        try
        {
            ArtworkClickOptions = BuildArtworkClickOptions(MiniPlayerEnabled);
            // The picker also keeps showing that option, and a selection it was already sent
            // is not applied a second time: empty it first (the getter reads null while the
            // list is rebuilt), then send the real one below.
            OnPropertyChanged(nameof(SelectedArtworkClickOption));
        }
        finally { _rebuildingArtworkClickOptions = false; }
        OnPropertyChanged(nameof(SelectedArtworkClickOption));
    }
    private bool _rebuildingArtworkClickOptions;

    /// <summary>What a click on the island's artwork does now: the stored choice, with Mini
    /// Player read as the lyrics page while that feature is off (the stored choice is kept).</summary>
    private IslandArtworkClick EffectiveArtworkClick =>
        IslandArtworkClicks.Parse(PlaybackBarArtworkClick).Effective(MiniPlayerEnabled);

    public LyricsChoiceOption? SelectedArtworkClickOption
    {
        get
        {
            if (_rebuildingArtworkClickOptions) return null; // see RebuildArtworkClickOptions
            var current = EffectiveArtworkClick.ToString();
            return ArtworkClickOptions.FirstOrDefault(o => o.Value == current);
        }
        set
        {
            // A ComboBox nulls its selection while items are rebuilt; ignore that, keep the state.
            if (value is null || _rebuildingArtworkClickOptions) return;
            // Echoing the shown option back is no pick: a stored Mini Player shown as the
            // lyrics page (feature off) stays stored for when the feature comes back.
            if (value.Value == EffectiveArtworkClick.ToString()) return;
            PlaybackBarArtworkClick = value.Value;
        }
    }

    /// <summary>The lyrics button is hidden and the artwork doesn't open lyrics either: the
    /// Settings row says where the lyrics page still opens from.</summary>
    public bool ShowArtworkLyricsHint =>
        !PlaybackBarShowLyrics && !EffectiveArtworkClick.OpensLyrics();

    /// <summary>GitHub #186: the island's Move to Trash button (off by default).</summary>
    [ObservableProperty] private bool _playbackBarShowTrash;
    /// <summary>GitHub #186: where Move to Trash puts the song; empty = the Recycle Bin / Trash.</summary>
    [ObservableProperty] private string _playbackBarTrashFolder = string.Empty;
    /// <summary>GitHub #186: the island's Quick Add to Playlist button (off by default).</summary>
    [ObservableProperty] private bool _playbackBarShowQuickPlaylist;
    /// <summary>Discord: the island's Chapters button, for audiobooks (off by default).</summary>
    [ObservableProperty] private bool _playbackBarShowChapters;
    /// <summary>Discord: the island's Stop button, after Play/Pause (off by default).</summary>
    [ObservableProperty] private bool _playbackBarShowStop;
    /// <summary>Discord: the Stop button shows only while Exclusive Mode is on.</summary>
    [ObservableProperty] private bool _playbackBarStopOnlyInExclusiveMode;

    /// <summary>The Trash folder row's status: a set folder that's gone falls back to the bin.</summary>
    public bool ShowTrashFolderMissingHint =>
        !string.IsNullOrWhiteSpace(PlaybackBarTrashFolder) && !TrashFolderMover.IsUsable(PlaybackBarTrashFolder);

    /// <summary>GitHub #186: the three quick playlist slots (<see cref="Guid.Empty"/> = None).</summary>
    private Guid[] _quickPlaylistSlots = new Guid[QuickPlaylists.MaxSlots];

    /// <summary>The quick playlist pickers' rows: None, then every manual playlist by its
    /// current name. Rebuilt when the Player tab is shown (<see cref="RefreshQuickPlaylistOptions"/>).</summary>
    public IReadOnlyList<LyricsChoiceOption> QuickPlaylistOptions
    {
        get => _quickPlaylistOptions;
        private set => SetProperty(ref _quickPlaylistOptions, value);
    }
    private IReadOnlyList<LyricsChoiceOption> _quickPlaylistOptions = new[] { NoQuickPlaylistOption() };

    private static LyricsChoiceOption NoQuickPlaylistOption() => new(string.Empty, Loc.T("Settings.QuickPlaylistNone"));

    /// <summary>Re-reads the playlists (renamed, added, deleted since the last look) into the
    /// pickers; a slot whose playlist is gone shows None.</summary>
    public void RefreshQuickPlaylistOptions()
    {
        var options = new List<LyricsChoiceOption> { NoQuickPlaylistOption() };
        // In the playlists' order (GitHub #285), as Add to Playlist lists them.
        if (_player?.Playlists is { } playlists)
            options.AddRange(Helpers.PlaylistOrder.Sort(playlists.Where(p => !p.IsSmartPlaylist), PlaylistsSortMode,
                    p => p.Name, p => p.CreatedAt, p => p.ModifiedAt, p => p.TrackIds.Count)
                .Select(p => new LyricsChoiceOption(p.Id.ToString(), p.Name)));
        QuickPlaylistOptions = options;
        RaiseQuickPlaylistSelections();
    }

    public LyricsChoiceOption? SelectedQuickPlaylist1 { get => QuickPlaylistOption(0); set => SetQuickPlaylistSlot(0, value); }
    public LyricsChoiceOption? SelectedQuickPlaylist2 { get => QuickPlaylistOption(1); set => SetQuickPlaylistSlot(1, value); }
    public LyricsChoiceOption? SelectedQuickPlaylist3 { get => QuickPlaylistOption(2); set => SetQuickPlaylistSlot(2, value); }

    /// <summary>The slots as stored (and as the player reads them).</summary>
    public IReadOnlyList<Guid> QuickPlaylistSlots => _quickPlaylistSlots;

    private LyricsChoiceOption QuickPlaylistOption(int slot)
    {
        var id = _quickPlaylistSlots[slot];
        var value = id == Guid.Empty ? string.Empty : id.ToString();
        return QuickPlaylistOptions.FirstOrDefault(o => o.Value == value) ?? QuickPlaylistOptions[0];
    }

    private void SetQuickPlaylistSlot(int slot, LyricsChoiceOption? option)
    {
        // A ComboBox nulls its selection while items are rebuilt; ignore that, keep the state.
        if (option is null) return;
        var id = Guid.TryParse(option.Value, out var parsed) ? parsed : Guid.Empty;
        if (_quickPlaylistSlots[slot] == id) return;
        var slots = (Guid[])_quickPlaylistSlots.Clone();
        slots[slot] = id;
        SetQuickPlaylistSlots(slots);
    }

    /// <summary>Loads, resets and the pickers all land here. A fresh array each time, so the
    /// player sees a new list (its own change notification) rather than an edit in place.</summary>
    private void SetQuickPlaylistSlots(IEnumerable<Guid>? stored)
    {
        _quickPlaylistSlots = QuickPlaylists.Slots(stored);
        RaiseQuickPlaylistSelections();
        ApplyPlayerSettings();
        if (_settingsLoaded && !_suspendSettingPersistence) _ = SaveAsync();
    }

    private void RaiseQuickPlaylistSelections()
    {
        OnPropertyChanged(nameof(SelectedQuickPlaylist1));
        OnPropertyChanged(nameof(SelectedQuickPlaylist2));
        OnPropertyChanged(nameof(SelectedQuickPlaylist3));
        OnPropertyChanged(nameof(QuickPlaylistSlots));
    }

    /// <summary>Settings → Player → Trash folder → Browse.</summary>
    [RelayCommand]
    private async Task BrowseTrashFolderAsync()
    {
        try
        {
            var path = await PickTrashFolder();
            if (!string.IsNullOrWhiteSpace(path))
                PlaybackBarTrashFolder = path;
        }
        catch (Exception ex)
        {
            DebugLog.Write("Settings", $"trash folder picker failed: {ex.Message}");
        }
    }

    /// <summary>Trash folder → Clear: back to the Recycle Bin / Trash.</summary>
    [RelayCommand]
    private void ClearTrashFolder() => PlaybackBarTrashFolder = string.Empty;

    /// <summary>The folder picker behind <see cref="BrowseTrashFolderCommand"/>; internal for tests.</summary>
    internal Func<Task<string?>> PickTrashFolder { get; set; } = PickTrashFolderFromMainWindowAsync;

    private static async Task<string?> PickTrashFolderFromMainWindowAsync()
    {
        var owner = (Avalonia.Application.Current?.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        var top = owner is null ? null : Avalonia.Controls.TopLevel.GetTopLevel(owner);
        if (top is null) return null;
        var folders = await top.StorageProvider.OpenFolderPickerAsync(new Avalonia.Platform.Storage.FolderPickerOpenOptions
        {
            Title = Loc.T("Settings.TrashFolder"),
            AllowMultiple = false
        });
        return folders.Count > 0 ? folders[0].Path.LocalPath : null;
    }
    [ObservableProperty] private bool _playbackBarShowIdlePill;
    [ObservableProperty] private bool _playbackBarShowTime;
    /// <summary>The island time's lower line shows the total length instead of the time left
    /// (a click on the time swaps it, Discord 11-23).</summary>
    [ObservableProperty] private bool _playbackBarTimeShowsTotal;
    /// <summary>Always show the volume slider on the island (Discord 11-23). Off by default.</summary>
    [ObservableProperty] private bool _playbackBarInlineVolume;
    [ObservableProperty] private bool _playbackBarSpreadControls;
    /// <summary>GitHub #93: waveform in the island / mini player seek bars (off by default).</summary>
    [ObservableProperty] private bool _waveformSeekBarEnabled;
    /// <summary>GitHub #181: waveform in the lyrics page's progress bar (off by default).</summary>
    [ObservableProperty] private bool _lyricsWaveformSeekBarEnabled;

    public bool IsSkipSeconds10 { get => PlaybackBarSkipSeconds == 10; set { if (value) PlaybackBarSkipSeconds = 10; } }
    public bool IsSkipSeconds15 { get => PlaybackBarSkipSeconds == 15; set { if (value) PlaybackBarSkipSeconds = 15; } }
    public bool IsSkipSeconds30 { get => PlaybackBarSkipSeconds == 30; set { if (value) PlaybackBarSkipSeconds = 30; } }

    /// <summary>Persisted name of the Cover Flow layout ("Carousel", "Cascade", "Collage").
    /// Two-way with CoverFlowViewModel.Layout via MainWindowViewModel, so the top-bar pill
    /// segment and the Player page picker stay in step.</summary>
    [ObservableProperty] private string _coverFlowLayout = CoverFlowLayouts.DefaultSetting;

    public CoverFlowLayout CoverFlowLayoutMode
    {
        get => CoverFlowLayouts.Parse(CoverFlowLayout);
        set => CoverFlowLayout = value.ToString();
    }

    public bool IsCoverFlowCarousel { get => CoverFlowLayoutMode == Models.CoverFlowLayout.Carousel; set { if (value) CoverFlowLayout = nameof(Models.CoverFlowLayout.Carousel); } }
    public bool IsCoverFlowCascade { get => CoverFlowLayoutMode == Models.CoverFlowLayout.Cascade; set { if (value) CoverFlowLayout = nameof(Models.CoverFlowLayout.Cascade); } }
    public bool IsCoverFlowCollage { get => CoverFlowLayoutMode == Models.CoverFlowLayout.Collage; set { if (value) CoverFlowLayout = nameof(Models.CoverFlowLayout.Collage); } }

    /// <summary>Persisted name of what Cover Flow shows ("UpNext", "Albums"); two-way with
    /// CoverFlowViewModel.Source via MainWindowViewModel (the View menu's Show row).</summary>
    [ObservableProperty] private string _coverFlowSource = CoverFlowSources.DefaultSetting;

    public CoverFlowSource CoverFlowSourceMode
    {
        get => CoverFlowSources.Parse(CoverFlowSource);
        set => CoverFlowSource = value.ToString();
    }

    /// <summary>Explicit Content toggle (Audio tab). Off = explicit tracks never play
    /// automatically; see <see cref="AppSettings.AllowExplicitContent"/>.</summary>
    [ObservableProperty] private bool _allowExplicitContent = true;
    [ObservableProperty] private bool _lyricsFlowingLightEnabled;
    /// <summary>Live spectrum visualizer behind the lyrics page (Lyrics tab).</summary>
    [ObservableProperty] private bool _lyricsVisualizerEnabled;
    /// <summary>Visualizer look, stored as a <see cref="VisualizerStyle"/> name; the picker
    /// binds the Is* flags below like the Now Playing Artwork cards.</summary>
    [ObservableProperty] private string _lyricsVisualizerStyle = VisualizerStyles.DefaultSetting;
    /// <summary>Visualizer bars take the artwork's colour (Lyrics tab).</summary>
    [ObservableProperty] private bool _lyricsVisualizerArtworkColor = true;
    /// <summary>GitHub #205: Full spectrum, the analyser-weighted visualizer (Lyrics tab).</summary>
    [ObservableProperty] private bool _lyricsVisualizerFullSpectrum;

    /// <summary>One entry of the Language picker: "" = follow the OS, else a shipped culture.</summary>
    public sealed record LanguageOption(string Code, string Display)
    {
        public override string ToString() => Display;
    }

    /// <summary>
    /// System language first, then every shipped translation as "native name (English name)",
    /// e.g. "한국어 (Korean)". Rebuilt on a culture change so the "System language" entry follows.
    /// </summary>
    public IReadOnlyList<LanguageOption> LanguageOptions
    {
        get => _languageOptions;
        private set => SetProperty(ref _languageOptions, value);
    }
    private IReadOnlyList<LanguageOption> _languageOptions = BuildLanguageOptions();

    private static IReadOnlyList<LanguageOption> BuildLanguageOptions(ContentCatalog? packs = null)
    {
        var list = new List<LanguageOption> { new(Loc.SystemLanguage, Loc.T("Settings.Language.System")) };
        foreach (var code in Loc.Supported)
        {
            // A language pack names its source: "English (Pseudo) · by Sample Pack".
            var pack = packs?.FindLanguage(code);
            var display = pack is null ? DescribeCulture(code)
                : $"{pack.Name ?? DescribeCulture(code)} · {Loc.T("Plugins.ByPack", pack.PackName)}";
            list.Add(new(code, display));
        }
        return list;
    }

    /// <summary>"Español (Spanish)", "中文（简体） (Chinese, Simplified)"; just "English" when both names agree.</summary>
    internal static string DescribeCulture(string code) => Loc.DescribeCulture(code);

    [ObservableProperty] private LanguageOption? _languageChoice;
    private bool _relabelingLanguages;

    partial void OnLanguageChoiceChanged(LanguageOption? value)
    {
        if (value is null || _relabelingLanguages) return;
        _settings.Language = value.Code;
        var before = Loc.Instance.Culture.Name;
        Loc.Instance.SetCulture(value.Code);
        if (Loc.Instance.Culture.Name != before) RelabelCachedStrings(value.Code);
        if (_settingsLoaded) _ = SaveAsync();
    }

    /// <summary>
    /// Strings this view-model caches (page description, picker entries, labels built with
    /// Loc.T) re-read after a language switch; {loc:T} bindings in the view refresh on their
    /// own. Called from the picker only, so it runs on the UI thread with this view-model live.
    /// </summary>
    private void RelabelCachedStrings(string code)
    {
        _relabelingLanguages = true;
        try
        {
            LanguageOptions = BuildLanguageOptions(PackContent);
            LanguageChoice = LanguageOptions.FirstOrDefault(o => o.Code == code) ?? LanguageOptions[0];
        }
        finally { _relabelingLanguages = false; }
        RefreshPackItems(); // "by <pack>" labels
        RelabelPluginCards();
        OnPropertyChanged(nameof(SelectedTabTitle));
        OnPropertyChanged(nameof(SelectedTabDescription));
        OnPropertyChanged(nameof(ShowOlderVersionsLabel));
        foreach (var group in SectionGroups) group.Relabel();
        RelabelSubTabs();
        RelabelStatistics();
        RelabelSidebarPages();
        RefreshFlowingStyleOptions();
        RefreshLyricsRendererOptions(); // "Noctis", "<name> (plugin off)"
        PlayCountThresholdOptions = BuildPlayCountThresholdOptions();
        OnPropertyChanged(nameof(SelectedPlayCountThresholdOption));
        RelabelScrobbleRules();
        MissingSongsOptions = BuildMissingSongsOptions();
        OnPropertyChanged(nameof(SelectedMissingSongsOption));
        ReplayGainModeChoices = BuildReplayGainModeChoices();
        OnPropertyChanged(nameof(SelectedReplayGainModeOption));
        NewPlaylistPositionOptions = BuildNewPlaylistPositionOptions();
        OnPropertyChanged(nameof(SelectedNewPlaylistPositionOption));
        RelabelBackupIntervalOptions();
        UiScaleOptions = BuildUiScaleOptions();
        OnPropertyChanged(nameof(SelectedUiScaleOption));
        TitleBarStyleOptions = BuildTitleBarStyleOptions();
        OnPropertyChanged(nameof(SelectedTitleBarStyleOption));
        BordersOptions = BuildBordersOptions();
        OnPropertyChanged(nameof(SelectedBordersOption));
        PlayingHighlightOptions = BuildPlayingHighlightOptions();
        OnPropertyChanged(nameof(SelectedPlayingHighlightOption));
        RelabelAnimatedArtworkStrings();
        RelabelMusicVideoStrings();
        SystemDarkThemeOptions = BuildSystemDarkThemeOptions();
        OnPropertyChanged(nameof(SelectedSystemDarkThemeOption));
        LyricsSaveTargetOptions = BuildLyricsSaveTargetOptions();
        OnPropertyChanged(nameof(SelectedLyricsSaveTargetOption));
        LyricsLocationOptions = BuildLyricsLocationOptions();
        OnPropertyChanged(nameof(SelectedLyricsLocationOption));
        RelabelPlaylistNewBadgeDays();
        RelabelSmallArtistMinSongs();
        RebuildArtworkClickOptions();
        MiniPlayerLayerOptions = BuildMiniPlayerLayerOptions();
        OnPropertyChanged(nameof(SelectedMiniPlayerLayerOption));
        LyricsPreferredTypeOptions = BuildLyricsPreferredTypeOptions();
        OnPropertyChanged(nameof(SelectedLyricsPreferredTypeOption));
        LyricsUpgradeOptions = BuildLyricsUpgradeOptions();
        OnPropertyChanged(nameof(SelectedLyricsUpgradeOption));
        DiscordStatusDisplayOptions = BuildDiscordStatusDisplayOptions();
        OnPropertyChanged(nameof(SelectedDiscordStatusDisplayOption));
        QueueLine1Options = BuildQueueFieldOptions(QueueRowLayout.Line1Choices);
        QueueOptionalFieldOptions = BuildQueueFieldOptions(QueueRowLayout.OptionalChoices);
        QueueRightOptions = BuildQueueRightOptions();
        OnPropertyChanged(nameof(SelectedQueueLine1Option));
        OnPropertyChanged(nameof(SelectedQueueLine1ExtraOption));
        OnPropertyChanged(nameof(SelectedQueueLine2Option));
        OnPropertyChanged(nameof(SelectedQueueLine2ExtraOption));
        OnPropertyChanged(nameof(SelectedQueueRightOption));
        // Slider readouts and notes built with Loc.T: raised only when their source moved,
        // so "Off" / "Center" stayed in the old language until the slider was touched.
        OnPropertyChanged(nameof(BackgroundBlurLabel));
        OnPropertyChanged(nameof(AudioBalanceLabel));
        RefreshChannelMixAvailability();
        // Endpoint list is live, but its labels (default marker, disconnected row)
        // are localized — rebuild it with the same selection.
        RebuildOutputDeviceOptions(_selectedOutputDeviceId);
        // The view gives each drop-down its choice back (SettingsViewModel.DropDowns.cs).
        OnPropertyChanged(DropDownsRelabeled);
    }

    public VisualizerStyle LyricsVisualizerStyleMode => VisualizerStyles.Parse(LyricsVisualizerStyle);
    public bool IsVisualizerStyleBars { get => LyricsVisualizerStyleMode == VisualizerStyle.Bars; set { if (value) LyricsVisualizerStyle = nameof(VisualizerStyle.Bars); } }
    public bool IsVisualizerStyleMirror { get => LyricsVisualizerStyleMode == VisualizerStyle.Mirror; set { if (value) LyricsVisualizerStyle = nameof(VisualizerStyle.Mirror); } }
    public bool IsVisualizerStyleWave { get => LyricsVisualizerStyleMode == VisualizerStyle.Wave; set { if (value) LyricsVisualizerStyle = nameof(VisualizerStyle.Wave); } }
    /// <summary>Looping video/GIF behind the lyrics page (Appearance tab); empty = none.
    /// The file lives under the data root — SettingsView copies the pick there.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLyricsBackgroundMedia))]
    [NotifyPropertyChangedFor(nameof(LyricsBackgroundMediaName))]
    [NotifyPropertyChangedFor(nameof(IsLyricsBackgroundVideoMode))]
    private string _lyricsBackgroundMediaPath = string.Empty;
    public bool HasLyricsBackgroundMedia => !string.IsNullOrEmpty(LyricsBackgroundMediaPath);

    /// <summary>The Lyrics Background pop-up's Video mode (Discord 12-17): off keeps the default
    /// clip on disk and in <see cref="LyricsBackgroundMediaPath"/> but hands the player none, so
    /// the colour mode shows; switching back to Video plays it again.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLyricsBackgroundVideoMode))]
    private bool _lyricsBackgroundMediaOn = true;

    /// <summary>The default clip shows behind every song without its own (Video mode).</summary>
    public bool IsLyricsBackgroundVideoMode => HasLyricsBackgroundMedia && LyricsBackgroundMediaOn;

    /// <summary>Settings › Lyrics › Lyrics background: the current choice in words ("Artwork,
    /// Drift"). Kept up to date by the Lyrics Background pop-up's view model, which knows the
    /// lyrics page's colour mode.</summary>
    [ObservableProperty] private string _lyricsBackgroundSummary = string.Empty;
    public string LyricsBackgroundMediaName =>
        string.IsNullOrEmpty(LyricsBackgroundMediaPath) ? "None" : Path.GetFileName(LyricsBackgroundMediaPath);
    /// <summary>Per-song / per-album clips ("track:{id}" / "album:{id}" → copied file); see
    /// Helpers.LyricsBackgroundOverrides for the menus that fill it.</summary>
    private Dictionary<string, string> _lyricsBackgroundOverrides = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Per-song in step / loop choices for the song's own clip; see AppSettings.LyricsBackgroundSyncModes.</summary>
    private Dictionary<string, string> _lyricsBackgroundSyncModes = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Video offsets of the songs' local music videos; see AppSettings.LocalMusicVideoOffsets.</summary>
    private Dictionary<string, LocalMusicVideoOffset> _localMusicVideoOffsets = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>"Don't scrobble" keys (Helpers.ScrobbleExclusionKeys); see AppSettings.ScrobbleExcludedKeys.</summary>
    private HashSet<string> _scrobbleExclusions = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Freeze the lyrics background video while playback is paused.</summary>
    [ObservableProperty] private bool _lyricsBackgroundPausesWithPlayback;
    [ObservableProperty] private bool _lyricsBackgroundPreloadsVideo;

    /// <summary>Music videos next to the song replace the cover on the lyrics page.</summary>
    [ObservableProperty] private bool _musicVideosEnabled = true;
    [ObservableProperty] private bool _musicVideoRoundedCorners = true;

    partial void OnMusicVideosEnabledChanged(bool value)
    {
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnMusicVideoRoundedCornersChanged(bool value)
    {
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    /// <summary>A song with a music video plays the clip's own audio (from the next song).</summary>
    [ObservableProperty] private bool _musicVideoUseVideoAudio;

    partial void OnMusicVideoUseVideoAudioChanged(bool value)
    {
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    /// <summary>The music video plays behind the lyrics instead of in the cover slot.</summary>
    [ObservableProperty] private bool _musicVideoAsBackground;

    partial void OnMusicVideoAsBackgroundChanged(bool value)
    {
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    [RelayCommand]
    private void ToggleMusicVideos() => MusicVideosEnabled = !MusicVideosEnabled;

    [RelayCommand]
    private void ToggleMusicVideoAsBackground() => MusicVideoAsBackground = !MusicVideoAsBackground;

    [RelayCommand]
    private void ToggleMusicVideoAudio() => MusicVideoUseVideoAudio = !MusicVideoUseVideoAudio;
    [ObservableProperty] private bool _lyricsFullScreenFocusEnabled;
    [ObservableProperty] private bool _lyricsFullScreenHideIsland;
    /// <summary>Discord 12-08: the pointer hides when it rests in full screen (lyrics page, Cover
    /// Flow). MainWindow's FullScreenPointerIdle reads it.</summary>
    [ObservableProperty] private bool _fullScreenHideIdlePointer = true;
    /// <summary>Percent floor (0–60) under the dimmed lyric lines; 0 = default ramp.</summary>
    [ObservableProperty] private int _lyricsMinLineOpacity;
    [ObservableProperty] private bool _lyricsJoinSplitWords;
    [ObservableProperty] private bool _lyricsGlowAndLift = true;
    /// <summary>Plugin API 1.8: the lyrics renderer key ("" = Noctis's own). See <see cref="AppSettings.LyricsRenderer"/>.</summary>
    [ObservableProperty] private string _lyricsRenderer = "";
    [ObservableProperty] private bool _lyricsCenterWhenNoLyrics = true;
    /// <summary>See <see cref="AppSettings.LyricsAutoReturnToLine"/>.</summary>
    [ObservableProperty] private bool _lyricsAutoReturnToLine = true;
    /// <summary>Discord 12-08: see <see cref="AppSettings.LyricsPanelDocked"/>. MainWindowViewModel
    /// reads it for the panel's place and what closes it.</summary>
    [ObservableProperty] private bool _lyricsPanelDocked;
    /// <summary>See <see cref="AppSettings.LyricsPanelOpen"/>: kept in step with the panel by
    /// MainWindowViewModel while <see cref="LyricsPanelDocked"/> is on.</summary>
    [ObservableProperty] private bool _lyricsPanelOpen;
    /// <summary>Discord 12-08: the lyrics panel's width, set by dragging its left edge
    /// (LyricsPanelResizeGrip) through <see cref="SetLyricsPanelWidth"/>.</summary>
    [ObservableProperty] private double _lyricsPanelWidth = LyricsPanelMetrics.Default;
    /// <summary>Discord (f7uh): the lyrics page shows the centred player with its lyrics hidden.</summary>
    [ObservableProperty] private bool _lyricsPageHideLyrics;

    [RelayCommand]
    private void ToggleLyricsPageHideLyrics() => LyricsPageHideLyrics = !LyricsPageHideLyrics;
    [ObservableProperty] private bool _lyricsBackgroundBehindSidebar;
    /// <summary>Discord 12-08: see <see cref="AppSettings.LyricsPanelPlainBackground"/>.</summary>
    [ObservableProperty] private bool _lyricsPanelPlainBackground;
    [ObservableProperty] private bool _lyricsShowTranslations = true;
    [ObservableProperty] private bool _lyricsShowRomanization = true;
    [ObservableProperty] private bool _lyricsShowBackgroundVocals = true;

    /// <summary>Minimize hides the main window to the system tray.</summary>
    [ObservableProperty] private bool _minimizeToTray;

    /// <summary>Close hides the main window to the system tray instead of exiting.</summary>
    [ObservableProperty] private bool _closeToTray;

    /// <summary>Launch Noctis automatically when the user logs into the computer.
    /// The OS entry (registry / LaunchAgent / autostart .desktop) is the source of
    /// truth — there's no AppSettings copy to drift out of sync.</summary>
    [ObservableProperty] private bool _launchAtStartup;

    /// <summary>When launched at login, start hidden in the tray (only meaningful when
    /// LaunchAtStartup is on; honored at startup only if the tray is available).</summary>
    [ObservableProperty] private bool _startMinimizedToTray;

    /// <summary>GitHub #289: the main window opens in full screen (read at launch).</summary>
    [ObservableProperty] private bool _openInFullScreen;

    /// <summary>Restore the last-played track (paused) into the playbar on reopen.</summary>
    [ObservableProperty] private bool _restoreLastTrackOnStartup = true;

    partial void OnMinimizeToTrayChanged(bool value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnCloseToTrayChanged(bool value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnOpenInFullScreenChanged(bool value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnRestoreLastTrackOnStartupChanged(bool value) { if (_settingsLoaded) _ = SaveAsync(); }
    /// <summary>Shown under the launch-at-login toggle when the OS refused the change.</summary>
    [ObservableProperty] private string _launchAtStartupError = string.Empty;

    partial void OnLaunchAtStartupChanged(bool value)
    {
        if (!_settingsLoaded || _suppressLaunchAtStartupHandler) return;
        ApplyLaunchAtStartup(value, StartMinimizedToTray);
    }

    private bool _suppressLaunchAtStartupHandler;

    /// <summary>
    /// Writes the OS autostart entry and re-asserts the toggle from what the OS actually
    /// reports. The result used to be discarded entirely, so under a locked-down HKCU, a
    /// read-only ~/.config/autostart or an unbundled macOS run the switch stayed ON while
    /// nothing had been registered.
    /// </summary>
    private void ApplyLaunchAtStartup(bool value, bool startMinimized)
    {
        var ok = Helpers.StartupHelper.SetEnabled(value, startMinimized);
        var actual = Helpers.StartupHelper.IsEnabled();

        if (ok && actual == value)
        {
            LaunchAtStartupError = string.Empty;
            return;
        }

        LaunchAtStartupError = !value
            ? Loc.T("Settings.LaunchAtLoginRemoveFailed")
            : Helpers.StartupHelper.IsStoreCopy
                ? Loc.T("Settings.LaunchAtLoginStore")
            : OperatingSystem.IsMacOS() && !Helpers.StartupHelper.IsRunningFromMacAppBundle
                ? Loc.T("Settings.LaunchAtLoginNeedsAppBundle")
                : Loc.T("Settings.LaunchAtLoginRegisterFailed");

        if (actual != value)
        {
            // Posted: this runs inside the toggle's own TwoWay write, and a value raised from
            // there never reaches the switch, so it stayed drawn ON with nothing registered.
            Dispatcher.UIThread.Post(() =>
            {
                _suppressLaunchAtStartupHandler = true;
                try { LaunchAtStartup = actual; }
                finally { _suppressLaunchAtStartupHandler = false; }
            });
        }
    }

    partial void OnStartMinimizedToTrayChanged(bool value)
    {
        if (!_settingsLoaded) return;
        _ = SaveAsync();
        // Re-register so the autostart command's --minimized flag matches the new value
        // (only when autostart is actually on; the toggle is disabled in the UI otherwise).
        if (LaunchAtStartup) ApplyLaunchAtStartup(true, value);
    }

    // ── Songs page optional columns ──

    [ObservableProperty] private bool _showArtworkColumn = true;
    [ObservableProperty] private bool _showGenreColumn = true;
    [ObservableProperty] private bool _showRatingColumn = true;
    /// <summary>AppSettings.ShowStarRatings (Discord 11-24, Halil).</summary>
    [ObservableProperty] private bool _showStarRatings = true;
    [ObservableProperty] private bool _showBpmColumn;
    [ObservableProperty] private bool _showBitrateColumn;
    [ObservableProperty] private bool _showSampleRateColumn;

    // Formerly always-on columns; hideable since the chooser moved into View Options.
    [ObservableProperty] private bool _showTimeColumn = true;
    [ObservableProperty] private bool _showArtistColumn = true;
    [ObservableProperty] private bool _showAlbumColumn = true;
    [ObservableProperty] private bool _showFavoritesColumn = true;
    [ObservableProperty] private bool _showPlaysColumn = true;

    // GitHub #151: extra fields for the header menu / View Options (off by default), and the
    // Songs and Artists list column order and dragged widths (see ColumnLayout).
    [ObservableProperty] private bool _showYearColumn;
    [ObservableProperty] private bool _showAlbumArtistColumn;
    [ObservableProperty] private bool _showComposerColumn;
    [ObservableProperty] private bool _showFormatColumn;
    [ObservableProperty] private bool _showDateAddedColumn;
    [ObservableProperty] private bool _showReplayGainColumn;
    [ObservableProperty] private string _songsColumnOrder = string.Empty;
    [ObservableProperty] private string _songsColumnWidths = string.Empty;
    [ObservableProperty] private string _artistListColumnOrder = string.Empty;
    [ObservableProperty] private string _artistListColumnWidths = string.Empty;
    [ObservableProperty] private string _artistListHiddenColumns = string.Empty;

    partial void OnShowArtworkColumnChanged(bool value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnShowGenreColumnChanged(bool value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnShowRatingColumnChanged(bool value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnShowStarRatingsChanged(bool value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnShowBpmColumnChanged(bool value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnShowBitrateColumnChanged(bool value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnShowSampleRateColumnChanged(bool value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnShowTimeColumnChanged(bool value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnShowArtistColumnChanged(bool value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnShowAlbumColumnChanged(bool value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnShowFavoritesColumnChanged(bool value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnShowPlaysColumnChanged(bool value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnShowYearColumnChanged(bool value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnShowAlbumArtistColumnChanged(bool value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnShowComposerColumnChanged(bool value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnShowFormatColumnChanged(bool value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnShowDateAddedColumnChanged(bool value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnShowReplayGainColumnChanged(bool value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnSongsColumnOrderChanged(string value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnSongsColumnWidthsChanged(string value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnArtistListColumnOrderChanged(string value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnArtistListColumnWidthsChanged(string value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnArtistListHiddenColumnsChanged(string value) { if (_settingsLoaded) _ = SaveAsync(); }

    // ── Songs page sort / filter, Albums grid sort ──
    //
    // Persisted view state rather than user-facing Settings toggles: nothing in
    // SettingsView binds these, except the Player page's Albums View card (the album
    // view, carousel case and glow, see IsAlbumViewGrid below). They live here because SettingsViewModel owns the
    // AppSettings round-trip, and the Songs/Albums view models read and write them
    // through it — the same route the column flags already take.

    [ObservableProperty] private string _songsSortColumn = "Date Added";
    [ObservableProperty] private bool _songsSortAscending;
    [ObservableProperty] private bool _songsShowOnlyFavorites;
    [ObservableProperty] private string _albumSortMode = "default";
    /// <summary>Albums page layout: "grid" or "carousel" (GitHub #149).</summary>
    [ObservableProperty] private string _albumViewMode = "grid";
    /// <summary>Artist page Albums tab layout: "grid" or "carousel" (GitHub #149).</summary>
    [ObservableProperty] private string _artistAlbumsViewMode = "grid";
    /// <summary>Artist page Singles &amp; EPs / Live Albums tab layouts: "grid" or "carousel".</summary>
    [ObservableProperty] private string _artistSinglesViewMode = "grid";
    [ObservableProperty] private string _artistLiveViewMode = "grid";
    /// <summary>Album carousel case style (<see cref="AlbumCarouselStyles"/>), both carousels.</summary>
    [ObservableProperty] private string _albumCarouselStyle = AlbumCarouselStyles.DefaultSetting;
    /// <summary>GitHub #233: a soft cover-coloured glow behind the carousel's centred album.</summary>
    [ObservableProperty] private bool _albumCarouselGlow = true;
    /// <summary>GitHub #233: albums wearing their own carousel style, album id ("N") → style
    /// name; see <see cref="AlbumCarouselStyleOverrides"/>.</summary>
    private Dictionary<string, string> _albumCarouselStyleOverrides = new(StringComparer.OrdinalIgnoreCase);
    [ObservableProperty] private bool _albumSortAscending = true;
    [ObservableProperty] private bool _albumSortNewestFirst;
    [ObservableProperty] private string _albumReleaseTypeFilter = "";
    [ObservableProperty] private string _artistSortMode = "name";
    [ObservableProperty] private bool _artistSortAscending = true;
    /// <summary>Artists page layout: "grid" (portrait tiles, default) or "list" (Songs-style rows).</summary>
    [ObservableProperty] private string _artistViewMode = "grid";
    [ObservableProperty] private string _genreSortMode = "name";
    [ObservableProperty] private bool _genreSortAscending = true;
    [ObservableProperty] private string _genreViewMode = "grid";
    [ObservableProperty] private string _foldersSortMode = "default";
    /// <summary>GitHub #285: Playlists page, Add to Playlist and sidebar playlist order (PlaylistOrder).</summary>
    [ObservableProperty] private string _playlistsSortMode = "default";
    [ObservableProperty] private string _artistReleaseSortMode = "newest";
    [ObservableProperty] private string _artistSongSortMode = "plays";
    [ObservableProperty] private bool _artistSimilarExpanded = true;
    [ObservableProperty] private bool _artistOverviewShowAllReleases;
    [ObservableProperty] private bool _albumOtherVersionsExpanded = true;
    [ObservableProperty] private bool _albumMoreByExpanded = true;

    partial void OnSongsSortColumnChanged(string value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnSongsSortAscendingChanged(bool value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnSongsShowOnlyFavoritesChanged(bool value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnAlbumSortModeChanged(string value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnAlbumViewModeChanged(string value)
    {
        OnPropertyChanged(nameof(IsAlbumViewGrid));
        OnPropertyChanged(nameof(IsAlbumViewCarousel));
        if (_settingsLoaded) _ = SaveAsync();
    }
    partial void OnArtistAlbumsViewModeChanged(string value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnArtistSinglesViewModeChanged(string value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnArtistLiveViewModeChanged(string value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnAlbumCarouselGlowChanged(bool value)
    {
        AlbumCarouselStyleOverrides.RaiseChanged();
        if (_settingsLoaded) _ = SaveAsync();
    }

    /// <summary>The album's own carousel style (GitHub #233), or null when it follows the global one.</summary>
    public AlbumCarouselStyle? GetAlbumCarouselStyleOverride(Guid albumId) =>
        _albumCarouselStyleOverrides.TryGetValue(albumId.ToString("N"), out var name) ? AlbumCarouselStyles.Parse(name) : null;

    /// <summary>Gives the album its own carousel style, or (null) back to the global one; saved.</summary>
    public void SetAlbumCarouselStyleOverride(Guid albumId, AlbumCarouselStyle? style)
    {
        var key = albumId.ToString("N");
        var changed = style is { } s
            ? !_albumCarouselStyleOverrides.TryGetValue(key, out var old) || old != s.ToString()
            : _albumCarouselStyleOverrides.ContainsKey(key);
        if (!changed) return;
        if (style is { } pick) _albumCarouselStyleOverrides[key] = pick.ToString();
        else _albumCarouselStyleOverrides.Remove(key);
        AlbumCarouselStyleOverrides.RaiseChanged();
        if (_settingsLoaded) _ = SaveAsync();
    }

    /// <summary>Every album's own carousel style, by album id (a copy).</summary>
    public IReadOnlyDictionary<Guid, AlbumCarouselStyle> AlbumCarouselStyleOverrideMap()
    {
        var map = new Dictionary<Guid, AlbumCarouselStyle>();
        foreach (var (key, name) in _albumCarouselStyleOverrides)
            if (Guid.TryParseExact(key, "N", out var id)) map[id] = AlbumCarouselStyles.Parse(name);
        return map;
    }

    partial void OnAlbumCarouselStyleChanged(string value)
    {
        OnPropertyChanged(nameof(IsAlbumCaseCover));
        OnPropertyChanged(nameof(IsAlbumCaseJewelCase));
        OnPropertyChanged(nameof(IsAlbumCaseVinyl));
        OnPropertyChanged(nameof(IsAlbumCaseCassette));
        if (_settingsLoaded) _ = SaveAsync();
    }

    // Settings › Player "Albums View" card (owner 11-02): the same AlbumViewMode /
    // AlbumCarouselStyle the Albums page View menu writes, so either place moves the other.
    public bool IsAlbumViewGrid { get => AlbumViewMode != "carousel"; set { if (value) AlbumViewMode = "grid"; } }
    public bool IsAlbumViewCarousel { get => AlbumViewMode == "carousel"; set { if (value) AlbumViewMode = "carousel"; } }
    public bool IsAlbumCaseCover { get => AlbumCarouselStyles.Parse(AlbumCarouselStyle) == Models.AlbumCarouselStyle.Cover; set { if (value) AlbumCarouselStyle = nameof(Models.AlbumCarouselStyle.Cover); } }
    public bool IsAlbumCaseJewelCase { get => AlbumCarouselStyles.Parse(AlbumCarouselStyle) == Models.AlbumCarouselStyle.JewelCase; set { if (value) AlbumCarouselStyle = nameof(Models.AlbumCarouselStyle.JewelCase); } }
    public bool IsAlbumCaseVinyl { get => AlbumCarouselStyles.Parse(AlbumCarouselStyle) == Models.AlbumCarouselStyle.Vinyl; set { if (value) AlbumCarouselStyle = nameof(Models.AlbumCarouselStyle.Vinyl); } }
    public bool IsAlbumCaseCassette { get => AlbumCarouselStyles.Parse(AlbumCarouselStyle) == Models.AlbumCarouselStyle.Cassette; set { if (value) AlbumCarouselStyle = nameof(Models.AlbumCarouselStyle.Cassette); } }

    partial void OnAlbumSortAscendingChanged(bool value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnAlbumSortNewestFirstChanged(bool value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnAlbumReleaseTypeFilterChanged(string value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnArtistSortModeChanged(string value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnArtistSortAscendingChanged(bool value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnArtistViewModeChanged(string value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnGenreSortModeChanged(string value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnGenreSortAscendingChanged(bool value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnGenreViewModeChanged(string value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnFoldersSortModeChanged(string value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnPlaylistsSortModeChanged(string value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnArtistReleaseSortModeChanged(string value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnArtistSongSortModeChanged(string value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnArtistSimilarExpandedChanged(bool value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnArtistOverviewShowAllReleasesChanged(bool value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnAlbumOtherVersionsExpandedChanged(bool value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnAlbumMoreByExpandedChanged(bool value) { if (_settingsLoaded) _ = SaveAsync(); }

    // ── Home (owner 12-18, Home design E) ──
    //
    // Persisted UI state, not Settings toggles: each Home section's ⌄ menu moves or hides it,
    // and Most Played's Show pill sets its size. HomeViewModel reads and writes these here.

    /// <summary>Appearance toggle: whether Home shows the "Heavy rotation" row at all.</summary>
    [ObservableProperty] private bool _homeShowHeavyRotation = true;

    /// <summary>Home's sections top to bottom (every key of <see cref="HomeSections"/>).</summary>
    [ObservableProperty] private IReadOnlyList<string> _homeSectionOrder = HomeSections.DefaultOrder.ToList();

    /// <summary>The Home sections hidden with their menu's Hide.</summary>
    [ObservableProperty] private IReadOnlyList<string> _homeHiddenSections = Array.Empty<string>();

    /// <summary>Songs Home's Most Played list shows (12 or 24).</summary>
    [ObservableProperty] private int _homeMostPlayedCount = 12;

    /// <summary>Settings › Home: the "Show again" row shows while any section is hidden.</summary>
    public bool HasHiddenHomeSections => HomeHiddenSections.Count > 0;

    partial void OnHomeShowHeavyRotationChanged(bool value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnHomeSectionOrderChanged(IReadOnlyList<string> value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnHomeHiddenSectionsChanged(IReadOnlyList<string> value)
    {
        OnPropertyChanged(nameof(HasHiddenHomeSections));
        if (_settingsLoaded) _ = SaveAsync();
    }
    partial void OnHomeMostPlayedCountChanged(int value) { if (_settingsLoaded) _ = SaveAsync(); }

    /// <summary>Settings › Home: every section hidden from Home shows again.</summary>
    [RelayCommand]
    private void ShowHiddenHomeSections() => HomeHiddenSections = Array.Empty<string>();

    // ── Noctis server (OpenSubsonic API for phones / other clients) ──

    private NoctisServer? _noctisServer;
    private ServerUserStore? _serverUsers;
    private string ServerDataDirectory => Path.Combine(_persistence.DataDirectory, "server");
    private ServerUserStore ServerUsers => _serverUsers ??= new ServerUserStore(Path.Combine(ServerDataDirectory, "users.db"));

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsPhoneCardOpen))] private bool _noctisServerEnabled;
    [ObservableProperty] private int _noctisServerPort = 4747;
    /// <summary>https://ip:port while running; empty when off.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsPhoneCardOpen))] private string _noctisServerUrl = string.Empty;
    /// <summary>SHA-256 fingerprint of the server certificate — what a phone pins when it accepts the self-signed cert.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(NoctisServerFingerprintDisplay))] private string _noctisServerFingerprint = string.Empty;
    /// <summary>Four lines of four-digit groups, exactly as the phone shows it (SecurityCode), so
    /// the two read line by line without a wall of colons.</summary>
    public string NoctisServerFingerprintDisplay => SecurityCode.Format(NoctisServerFingerprint);
    [ObservableProperty] private bool _noctisServerStartFailed;
    [ObservableProperty] private string _noctisServerError = string.Empty;
    [ObservableProperty] private bool _noctisServerUrlCopied;

    public ObservableCollection<ServerUser> ServerUsersList { get; } = new();
    [ObservableProperty] private string _newServerUserName = string.Empty;
    [ObservableProperty] private string _newServerUserPassword = string.Empty;
    /// <summary>The API key just issued — shown once, cleared when the user leaves the tab.</summary>
    [ObservableProperty] private string _issuedApiKey = string.Empty;
    [ObservableProperty] private string _issuedApiKeyUser = string.Empty;
    [ObservableProperty] private string _serverUserError = string.Empty;
    public bool HasIssuedApiKey => IssuedApiKey.Length > 0;

    /// <summary>Drives the key panel's fold. Separate from <see cref="HasIssuedApiKey"/> so Done
    /// folds the panel shut with the key still in it (as Web Remote keeps its URL) and the key
    /// is cleared once the fold is over: emptying it first made the panel jump, then fold.</summary>
    [ObservableProperty] private bool _isIssuedApiKeyOpen;

    /// <summary>The panel's close (CollapsibleContent's Glide close, 240 ms) plus a margin.</summary>
    internal static TimeSpan IssuedApiKeyClearDelay { get; set; } = TimeSpan.FromMilliseconds(320);

    /// <summary>The key shows as dots until the eye is pressed: it is a password, and Settings
    /// is on screen during calls and screen shares. Each new key starts hidden again.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayedApiKey))]
    private bool _isIssuedApiKeyRevealed;

    [ObservableProperty] private bool _issuedApiKeyCopied;

    /// <summary>What the key box shows: the key, or its prefix and a row of dots.</summary>
    public string DisplayedApiKey => IsIssuedApiKeyRevealed || IssuedApiKey.Length == 0
        ? IssuedApiKey
        : IssuedApiKey[..Math.Min(3, IssuedApiKey.Length)] + new string('•', 24);

    partial void OnIssuedApiKeyChanged(string value)
    {
        // Cleared straight (the account removed, the tab left): the panel closes with it.
        IsIssuedApiKeyOpen = value.Length > 0;
        IsIssuedApiKeyRevealed = false;
        IssuedApiKeyCopied = false;
        OnPropertyChanged(nameof(HasIssuedApiKey));
        OnPropertyChanged(nameof(DisplayedApiKey));
    }

    [RelayCommand]
    private void ToggleIssuedApiKeyReveal() => IsIssuedApiKeyRevealed = !IsIssuedApiKeyRevealed;

    partial void OnNoctisServerEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowsGuestsNeedServer));
        if (_settingsLoaded)
        {
            // The phone card's switch: sync comes on with it (unless switched off before), and
            // turning it off folds the pairing details away with the server.
            if (value) TurnOnSyncByDefault();
            else IsPairingVisible = false;
            _ = SaveAsync();
        }
        _ = UpdateNoctisServerStateAsync();
    }

    partial void OnNoctisServerPortChanged(int value)
    {
        if (!_settingsLoaded) return;
        _settings.NoctisServerPort = value;
        _ = SaveAsync();
        if (NoctisServerEnabled) _ = UpdateNoctisServerStateAsync(restart: true);
    }

    /// <summary>
    /// The public address as typed (Account &amp; Devices › Phone app › Advanced; 12-12). Kept
    /// and put in the QR code only once it reads as one (<see cref="PublicServerAddress"/>);
    /// while it does not, <see cref="NoctisServerPublicAddressError"/> says so and the last
    /// good address stays. Empty = none.
    /// </summary>
    [ObservableProperty] private string _noctisServerPublicAddress = string.Empty;

    [ObservableProperty] private string _noctisServerPublicAddressError = string.Empty;

    /// <summary>The public address in use ("https://music.example.com"), or null.</summary>
    internal string? NoctisServerPublicUrl =>
        PublicServerAddress.TryNormalize(NoctisServerPublicAddress, out var url) ? url : null;

    partial void OnNoctisServerPublicAddressChanged(string value)
    {
        var empty = string.IsNullOrWhiteSpace(value);
        var valid = PublicServerAddress.TryNormalize(value, out var url);
        NoctisServerPublicAddressError = empty || valid ? string.Empty : Loc.T("Phone.PublicAddressInvalid");
        if (!_settingsLoaded || !(empty || valid)) return;
        _settings.NoctisServerPublicUrl = valid ? url : string.Empty;
        _ = SaveAsync();
        // The code on screen names the old address: a new one.
        if (IsPairingVisible) RefreshPairingQr();
    }

    /// <summary>One start/stop at a time: the phone card's switch flipped on, off, on used to
    /// let the first start finish after the stop (it awaits the certificate off the UI thread),
    /// leaving the server listening under a switch that read off. Each pass reads the switch
    /// once it holds the gate, so the last flip wins.</summary>
    private readonly SemaphoreSlim _noctisServerGate = new(1, 1);

    private async Task UpdateNoctisServerStateAsync(bool restart = false)
    {
        await _noctisServerGate.WaitAsync();
        try
        {
            await UpdateNoctisServerStateCoreAsync(restart);
        }
        finally { _noctisServerGate.Release(); }
    }

    private async Task UpdateNoctisServerStateCoreAsync(bool restart)
    {
        try
        {
            // Start and stop run on a worker thread: building and starting Kestrel (the
            // WebApplication builder, HTTPS) ran on the UI thread after the certificate's await,
            // 150-350 ms the first time the switch went on, which froze its slide and the card.
            if (restart && _noctisServer is { } restarting) await Task.Run(restarting.StopAsync);

            if (!NoctisServerEnabled)
            {
                StopPairingQr();
                if (_noctisServer is { } running) await Task.Run(running.StopAsync);
                NoctisServerUrl = string.Empty;
                NoctisServerStartFailed = false;
                NoctisServerError = string.Empty;
                return;
            }

            // The phone list off the UI thread: the switch also turns sync on, whose ledger seed
            // would hold the ledger while this read waited for it.
            RefreshServerUsers(phonesInBackground: true);
            if (_noctisServer is null)
            {
                // The library's collections are bound to views: mutations from Kestrel
                // threads hop onto the dispatcher (the headless host serialises instead).
                var adapter = new LibraryServerAdapter(_library, _persistence, _playHistory,
                    () => App.Services?.GetService<MainWindowViewModel>()?.Sidebar.LoadPlaylistsAsync() ?? Task.CompletedTask,
                    marshal: work => Dispatcher.UIThread.CheckAccess() ? work() : Dispatcher.UIThread.InvokeAsync(work),
                    // getAvatar: the profile picture, so a signed-in phone shows the same face
                    // (one reference read per request, safe off the UI thread).
                    avatarPath: () => ProfileAvatarPath,
                    // Sign-in by the profile name ("Username"), as well as the account's email.
                    profileName: () => ProfileName,
                    // Songs a phone sends go where dropped files go (Noctis Imports), then into the library.
                    uploadRoot: ct => App.Services?.GetService<MainWindowViewModel>()?.EnsureManagedImportRootAsync(ct)
                                      ?? Task.FromResult<string?>(null),
                    // A phone's "Pick Up on Computer" queue lands where the window offers it from.
                    handoff: App.Services?.GetService<PhoneHandoffInbox>(),
                    // A phone in Through Computer mode: its counted plays go on to this computer's
                    // Last.fm / ListenBrainz, under this computer's settings and exclusions.
                    forwardScrobble: (track, startedAt) => App.Services?.GetService<MainWindowViewModel>()?.ForwardPhoneScrobbleAsync(track, startedAt)
                                                           ?? Task.CompletedTask,
                    scrobbleServices: () => App.Services?.GetService<MainWindowViewModel>()?.PhoneScrobbleServices ?? (false, false),
                    // Its "Don't scrobble" list, for a phone that sends its plays itself (read on the UI thread).
                    scrobbleExcluded: () => _scrobbleExclusions.ToArray());
                // Covers shrink to what the phone asks for (cached under server/covers); the
                // desktop's server is for the home network, so other addresses get a 403.
                var covers = new ServerCoverResizer(Path.Combine(ServerDataDirectory, "covers"));
                // ALAC songs as FLAC for phones without an ALAC decoder (format=flac), made with
                // the converter's ffmpeg and cached under server/transcode. No ffmpeg → originals.
                var ffmpeg = App.Services?.GetService<IAudioConverterService>();
                var flac = new FlacTranscodeCache(Path.Combine(ServerDataDirectory, "transcode"),
                    new ServerFlacTranscoder(() => ffmpeg?.GetFfmpegPath()).TranscodeAsync);
                _noctisServer = new NoctisServer(adapter, ServerUsers, UpdateService.CurrentVersionDisplay, Sync, covers.ResizeAsync, flac.GetAsync)
                {
                    PrivateClientsOnly = true,
                    // Phone sign-in waits with the rest of the account features (AccountFeatures).
                    DeviceSignInEnabled = AccountFeatures.Enabled,
                    // A phone asking for a song's lyrics also gets what the lyrics page fetched online.
                    LyricsCacheDirectory = LyricsViewModel.LyricsCacheDir,
                    // The signed-in phone's remote for this window's player (Account page › Remote).
                    Remote = _player is { } player ? new PlayerServerRemote(player) : null,
                };
                _noctisServer.DevicesChanged += (_, _) => Dispatcher.UIThread.Post(RefreshPhoneDevicesInBackground);
                _noctisServer.PairingCodeUsed += (_, _) => Dispatcher.UIThread.Post(OnPairingCodeUsed);
            }
            var server = _noctisServer;
            var port = _settings.NoctisServerPort is >= 1024 and <= 65535 ? _settings.NoctisServerPort : 4747;
            var dataDirectory = ServerDataDirectory;
            var (fingerprint, ip) = await Task.Run(async () =>
            {
                string? print = null;
                if (!server.IsRunning)
                {
                    var cert = ServerCertificate.LoadOrCreate(dataDirectory);
                    print = ServerCertificate.Fingerprint(cert);
                    await server.StartAsync(port, cert).ConfigureAwait(false);
                }
                return (print, WebRemoteServer.GetLocalAddress() ?? "<this-pc-ip>");
            });
            if (fingerprint is not null) NoctisServerFingerprint = fingerprint;
            // Switched off while it started: the stop queued behind this pass closes it, so
            // don't open the card for a moment in between.
            if (!NoctisServerEnabled) return;
            NoctisServerUrl = $"https://{ip}:{server.Port}";
            NoctisServerStartFailed = false;
            NoctisServerError = string.Empty;
            // A restart (new port) killed the old code; the panel open shows one for this run.
            RefreshPairingQr();
        }
        catch (Exception ex)
        {
            StopPairingQr();
            NoctisServerStartFailed = true;
            NoctisServerError = ex.Message;
            NoctisServerUrl = string.Empty;
            DebugLogger.Error(DebugLogger.Category.Error, "Server", $"start failed: {ex.Message}");
        }
    }

    /// <summary>App exit: stop listening so the port is released and in-flight streams end cleanly.</summary>
    public async Task StopNoctisServerAsync()
    {
        // After any start still in flight, so that start cannot finish after this stop.
        await _noctisServerGate.WaitAsync();
        try
        {
            if (_noctisServer is null) return;
            try { await _noctisServer.StopAsync(); }
            catch (Exception ex) { DebugLogger.Error(DebugLogger.Category.Error, "Server", $"stop: {ex.Message}"); }
        }
        finally { _noctisServerGate.Release(); }
    }

    private void RefreshServerUsers(bool phonesInBackground = false)
    {
        try { ReadServerUsersList(); }
        catch (Exception ex) { ShowServerUserError(ex); }
        // Deleting an account or changing its password signs its devices out.
        if (phonesInBackground) RefreshPhoneDevicesInBackground();
        else RefreshPhoneDevices();
    }

    private void ReadServerUsersList()
    {
        ServerUsersList.Clear();
        foreach (var u in ServerUsers.List()) ServerUsersList.Add(u);
        RaiseAccountDerivedProperties();
    }

    /// <summary>
    /// At settings load: the accounts, so the Account card knows which half to show before its
    /// page is first built. They used to be read only when the phone server started or the tab
    /// opened; with the phone app off, a page the warm-up had built while Settings sat open came
    /// up with the create form, and the tab's open then glided it away (owner 11-26). One local
    /// read; no users.db yet means no account, and none is created here.
    /// </summary>
    private void LoadServerUsersAtStartup()
    {
        if (ServerUsersList.Count > 0 || !File.Exists(Path.Combine(ServerDataDirectory, "users.db"))) return;
        try { ReadServerUsersList(); }
        catch (Exception ex) { DebugLogger.Warn(DebugLogger.Category.State, "Account.LoadFailed", ex.Message); }
    }

    /// <summary>Account errors ("Use a password of at least 8 characters.") leave on their own like
    /// every other confirmation text in Settings (<see cref="TransientStatus"/>).</summary>
    private void ShowServerUserError(string message)
        => TransientStatus.Show(nameof(ServerUserError), v => ServerUserError = v, message);

    private void ShowServerUserError(Exception ex) => ShowServerUserError(AccountErrorText(ex, guest: false));

    /// <summary>
    /// What the account store refused, in the app language: the store's own message is English
    /// (kept for logs and the command-line tool), its <see cref="ServerUserProblem"/> says why.
    /// <paramref name="guest"/>: the guest form, where the name is a name, not an email address.
    /// Anything else (a disk error) shows as it came.
    /// </summary>
    internal static string AccountErrorText(Exception ex, bool guest) => ex is ServerUserException e
        ? e.Problem switch
        {
            ServerUserProblem.NameMissing => Loc.T(guest ? "Guests.NameNeeded" : "AccountSync.EmailNeeded"),
            ServerUserProblem.NameTooLong => Loc.T(guest ? "Guests.NameTooLong" : "AccountSync.EmailTooLong", ServerUserStore.MaxNameLength),
            ServerUserProblem.NameHasBadCharacters => Loc.T("AccountSync.NameBadCharacters"),
            ServerUserProblem.PasswordTooShort => Loc.T("Guests.PasswordTooShort"),
            ServerUserProblem.NameTaken => Loc.T(guest ? "Guests.NameTaken" : "AccountSync.EmailTaken"),
            ServerUserProblem.NoSuchUser => Loc.T("AccountSync.AccountGone"),
            _ => e.Message,
        }
        : ex.Message;

    [RelayCommand(CanExecute = nameof(AccountFeaturesEnabled))]
    private void AddServerUser()
    {
        if (!AccountFeatures.Enabled) return; // parked; CreatePrimaryAccount calls Execute directly
        ServerUserError = string.Empty;
        try
        {
            // No API key up front: the phone trades the password for its own device key, and a
            // key nobody asked for (shown once, in a card that may be folded) is just a live
            // credential lying around. "New API key" makes one for a Subsonic app when needed.
            // The owner's first account is the admin, also when a guest was made before it.
            ServerUsers.Create(NewServerUserName, NewServerUserPassword, isAdmin: !ServerUsersList.Any(u => !u.IsGuest));
            NewServerUserName = string.Empty;
            NewServerUserPassword = string.Empty;
            RefreshServerUsers();
        }
        catch (Exception ex) { ShowServerUserError(ex); }
    }

    [RelayCommand]
    private async Task DeleteServerUserAsync(ServerUser user)
    {
        // The trash button sits beside Change password, and deleting also drops every phone's
        // key (ServerUserStore.Delete): one stray click used to sign every phone out.
        var answer = await ShowPluginDialog(new Views.ConfirmationRequest(
            Loc.T("AccountSync.DeleteBody"),
            Title: Loc.T("AccountSync.DeleteTitle"),
            ConfirmText: Loc.T("AccountSync.DeleteConfirm"),
            Width: 420));
        if (!answer.Confirmed) return;
        ServerUserError = string.Empty;
        try
        {
            ServerUsers.Delete(user.Name);
            if (IssuedApiKeyUser == user.Name) { IssuedApiKey = string.Empty; IssuedApiKeyUser = string.Empty; }
            RefreshServerUsers();
        }
        catch (Exception ex) { ShowServerUserError(ex); }
    }

    [RelayCommand]
    private void RegenerateServerApiKey(ServerUser user)
    {
        ServerUserError = string.Empty;
        try
        {
            IssuedApiKey = ServerUsers.RegenerateApiKey(user.Name);
            IssuedApiKeyUser = user.Name;
            RefreshServerUsers();
        }
        catch (Exception ex) { ShowServerUserError(ex); }
    }

    [RelayCommand]
    private async Task HideIssuedApiKeyAsync()
    {
        IsIssuedApiKeyOpen = false;
        var key = IssuedApiKey;
        await Task.Delay(IssuedApiKeyClearDelay);
        // A key issued while the panel was closing is a new one: leave it.
        if (IsIssuedApiKeyOpen || IssuedApiKey != key) return;
        IssuedApiKey = string.Empty;
        IssuedApiKeyUser = string.Empty;
    }

    [RelayCommand]
    private async Task CopyNoctisServerUrlAsync()
    {
        var clipboard = (Avalonia.Application.Current?.ApplicationLifetime
            as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)
            ?.MainWindow?.Clipboard;
        if (clipboard is null) return;
        try { await clipboard.SetTextAsync(NoctisServerUrl); } catch { return; }
        NoctisServerUrlCopied = true;
        await Task.Delay(1500);
        NoctisServerUrlCopied = false;
    }

    [RelayCommand]
    private async Task CopyIssuedApiKeyAsync()
    {
        var clipboard = (Avalonia.Application.Current?.ApplicationLifetime
            as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)
            ?.MainWindow?.Clipboard;
        if (clipboard is null || IssuedApiKey.Length == 0) return;
        try { await clipboard.SetTextAsync(IssuedApiKey); } catch { return; }
        IssuedApiKeyCopied = true;
        await Task.Delay(1500);
        IssuedApiKeyCopied = false;
    }

    // ── Web remote ──

    private WebRemoteServer? _webRemote;

    /// <summary>Local-network web remote (phone control page). Off by default.</summary>
    [ObservableProperty] private bool _webRemoteEnabled;

    /// <summary>Display URL for the running remote. Kept (not cleared) after the remote is
    /// turned off, so the card folds shut with its contents instead of emptying first;
    /// <see cref="IsWebRemoteCardOpen"/> is what hides it.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsWebRemoteCardOpen))]
    private string _webRemoteUrl = string.Empty;

    /// <summary>Drives the card's fold: on, and either running or showing why it failed.</summary>
    public bool IsWebRemoteCardOpen => WebRemoteEnabled && WebRemoteUrl.Length > 0;

    /// <summary>QR code for <see cref="WebRemoteUrl"/>, or null when the remote is off
    /// or failed to start. Saves typing the address on the phone (Discord request).</summary>
    [ObservableProperty] private Avalonia.Media.Imaging.Bitmap? _webRemoteQr;

    /// <summary>Token-free URL for on-screen display. The full auth-bearing URL stays
    /// off the card — a settings screenshot leaked a live token on Discord — and is
    /// carried by the QR code, the copy button and the enlarge flyout instead
    /// (same reasoning as DebugLog's no-auth-URLs rule).</summary>
    [ObservableProperty] private string _webRemoteDisplayUrl = string.Empty;

    /// <summary>True when the remote is enabled but the server threw on start —
    /// drives the error row (WebRemoteUrl then holds the failure text).</summary>
    [ObservableProperty] private bool _webRemoteStartFailed;

    /// <summary>True briefly after the remote URL is copied — inline "Copied!".</summary>
    [ObservableProperty] private bool _webRemoteUrlCopied;

    /// <summary>True while a phone is actively using the remote — flips the card's
    /// status line from "waiting" to "connected", so a scan that silently goes
    /// nowhere (wrong network, firewall) is visible as a problem. The remote page
    /// polls /api/status every 2 s while open, so requests going quiet means the
    /// phone left: reverts after ~3 missed polls instead of latching forever.</summary>
    [ObservableProperty] private bool _webRemotePhoneSeen;

    /// <summary>Guard for the phone-seen quiet-window reset (same idiom as the search
    /// generation counters): bumped on every authorized request, so only the reset
    /// scheduled by the newest request may flip the flag back off.</summary>
    private int _webRemotePhoneSeenGeneration;

    private const int WebRemotePhoneQuietMs = 6500;

    private void OnWebRemoteClientConnected()
    {
        WebRemotePhoneSeen = true;
        var generation = ++_webRemotePhoneSeenGeneration;
        _ = ResetWebRemotePhoneSeenAfterQuietAsync(generation);
    }

    private async Task ResetWebRemotePhoneSeenAfterQuietAsync(int generation)
    {
        await Task.Delay(WebRemotePhoneQuietMs);
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (generation == _webRemotePhoneSeenGeneration)
                WebRemotePhoneSeen = false;
        });
    }

    /// <summary>Copies the full remote URL (including the access key).</summary>
    [RelayCommand]
    private async Task CopyWebRemoteUrlAsync()
    {
        var clipboard = (Avalonia.Application.Current?.ApplicationLifetime
            as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)
            ?.MainWindow?.Clipboard;
        if (clipboard is null) return;

        try { await clipboard.SetTextAsync(WebRemoteUrl); } catch { return; }

        WebRemoteUrlCopied = true;
        await Task.Delay(1500);
        WebRemoteUrlCopied = false;
    }

    private void SetWebRemoteQr(Avalonia.Media.Imaging.Bitmap? qr)
    {
        var old = WebRemoteQr;
        WebRemoteQr = qr;
        // Dispose after the swap so a bound Image never paints a disposed bitmap.
        old?.Dispose();
    }

    partial void OnWebRemoteEnabledChanged(bool value)
    {
        if (_settingsLoaded) _ = SaveAsync();
        UpdateWebRemoteState();
        OnPropertyChanged(nameof(IsWebRemoteCardOpen));
    }

    private void UpdateWebRemoteState()
    {
        if (WebRemoteEnabled && _player != null)
        {
            try
            {
                if (_webRemote == null)
                {
                    _webRemote = new WebRemoteServer(_player);
                    _webRemote.ClientConnected += (_, _) =>
                        Avalonia.Threading.Dispatcher.UIThread.Post(OnWebRemoteClientConnected);
                }
                if (!_webRemote.IsRunning)
                {
                    try
                    {
                        _webRemote.Start(_settings.WebRemotePort);
                    }
                    catch (SocketException)
                    {
                        // The port was in use. This used to leave WebRemoteUrl reading
                        // "Failed to start: …" for the rest of the session with nothing
                        // the user could do about it — the port is settings.json-only.
                        // Bind an ephemeral port instead and show the one actually bound.
                        _webRemote.Start(0);
                    }
                }
                var ip = WebRemoteServer.GetLocalAddress() ?? "<this-pc-ip>";
                WebRemoteUrl = $"http://{ip}:{_webRemote.Port}/?k={_webRemote.Token}";
                WebRemoteDisplayUrl = $"http://{ip}:{_webRemote.Port}";
                WebRemoteStartFailed = false;
                WebRemotePhoneSeen = false;
                SetWebRemoteQr(Helpers.QrCodeBitmap.TryRender(WebRemoteUrl));
            }
            catch (Exception ex)
            {
                WebRemoteUrl = Loc.T("Settings.WebRemoteStartFailed", ex.Message);
                WebRemoteDisplayUrl = string.Empty;
                WebRemoteStartFailed = true;
                SetWebRemoteQr(null);
                DebugLogger.Error(DebugLogger.Category.Error, "WebRemote.StartFailed", ex.Message);
            }
        }
        else
        {
            // URL, display URL and QR stay as they were: the card is folding shut around
            // them (IsWebRemoteCardOpen), and clearing them here emptied it before the
            // fold could play. The next start overwrites all three.
            _webRemote?.Stop();
            _webRemotePhoneSeenGeneration++; // cancel any pending quiet-window reset
            WebRemotePhoneSeen = false;
        }
    }

    // ── Local API (127.0.0.1 automation, docs/LOCAL-API.md) ──

    private WebRemoteServer? _localApi;
    private Services.LocalApi.LocalApiTokenStore? _localApiTokens;
    private Services.LocalApi.LocalApiTokenStore LocalApiTokens =>
        _localApiTokens ??= new Services.LocalApi.LocalApiTokenStore(_persistence.DataDirectory);

    /// <summary>Loopback automation API for Stream Deck / OBS / scripts. Off by default.</summary>
    [ObservableProperty] private bool _localApiEnabled;

    /// <summary>Port actually bound while running, else 0.</summary>
    [ObservableProperty] private int _localApiBoundPort;

    [ObservableProperty] private string _localApiToken = string.Empty;

    /// <summary>The token is masked on the card until revealed (a Settings screenshot
    /// once leaked the web remote's key on Discord).</summary>
    [ObservableProperty] private bool _localApiTokenRevealed;

    [ObservableProperty] private bool _localApiTokenCopied;

    /// <summary>Start failure text; empty when fine.</summary>
    [ObservableProperty] private string _localApiError = string.Empty;

    public bool LocalApiRunning => LocalApiBoundPort > 0;

    /// <summary>Last port bound this session. The address keeps reading it after Stop, so the
    /// card folds shut with its contents instead of the address line blanking first.</summary>
    private int _localApiShownPort;
    public string LocalApiBaseUrl => _localApiShownPort > 0 ? $"http://127.0.0.1:{_localApiShownPort}/api/v1" : string.Empty;
    /// <summary>Always-masked preview on the button row; Show glides the full token open
    /// below it, so the row (and its buttons) never re-flows.</summary>
    public string LocalApiTokenDisplay => LocalApiToken.Length < 8
        ? LocalApiToken
        : new string('•', 12) + LocalApiToken[^4..];
    public string LocalApiDiscoveryPath => LocalApiTokens.FilePath;

    partial void OnLocalApiBoundPortChanged(int value)
    {
        if (value > 0) _localApiShownPort = value;
        OnPropertyChanged(nameof(LocalApiRunning));
        OnPropertyChanged(nameof(LocalApiBaseUrl));
    }

    partial void OnLocalApiTokenChanged(string value) => OnPropertyChanged(nameof(LocalApiTokenDisplay));

    partial void OnLocalApiEnabledChanged(bool value)
    {
        if (_settingsLoaded) _ = SaveAsync();
        UpdateLocalApiState();
    }

    private void UpdateLocalApiState()
    {
        if (LocalApiEnabled && _player != null)
        {
            try
            {
                var token = LocalApiTokens.LoadOrCreateToken();
                _localApi ??= new WebRemoteServer(_player, new LocalApiOptions
                {
                    Library = _library,
                    Persistence = _persistence,
                    Lyrics = new Services.LocalApi.LyricsViewModelLyricsSource(
                        () => App.Services?.GetService<MainWindowViewModel>()?.Lyrics),
                });
                if (!_localApi.IsRunning)
                {
                    try { _localApi.Start(_settings.LocalApiPort, token); }
                    catch (SocketException) { _localApi.Start(0, token); } // port taken: any free one, recorded in the file
                }
                LocalApiTokens.WriteState(token, _localApi.Port, running: true);
                if (!LocalApiRunning) LocalApiTokenRevealed = false; // opens masked, every time
                LocalApiToken = token;
                LocalApiBoundPort = _localApi.Port;
                LocalApiError = string.Empty;
            }
            catch (Exception ex)
            {
                _localApi?.Stop();
                LocalApiBoundPort = 0;
                LocalApiError = ex.Message;
                DebugLogger.Error(DebugLogger.Category.Error, "LocalApi.StartFailed", ex.Message);
            }
        }
        else
        {
            StopLocalApi();
        }
    }

    /// <summary>Stops the Local API and marks local-api.json as not running (toggle off, app exit).</summary>
    public void StopLocalApi()
    {
        var wasRunning = _localApi?.IsRunning == true;
        _localApi?.Stop();
        LocalApiBoundPort = 0;
        if (wasRunning && LocalApiToken.Length > 0)
        {
            try { LocalApiTokens.WriteState(LocalApiToken, port: null, running: false); }
            catch (Exception ex) { DebugLogger.Error(DebugLogger.Category.Error, "LocalApi.Stop", ex.Message); }
        }
    }

    [RelayCommand]
    private void ToggleLocalApiTokenReveal() => LocalApiTokenRevealed = !LocalApiTokenRevealed;

    [RelayCommand]
    private async Task CopyLocalApiTokenAsync()
    {
        var clipboard = (Avalonia.Application.Current?.ApplicationLifetime
            as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)
            ?.MainWindow?.Clipboard;
        if (clipboard is null || LocalApiToken.Length == 0) return;
        try { await clipboard.SetTextAsync(LocalApiToken); } catch { return; }
        LocalApiTokenCopied = true;
        await Task.Delay(1500);
        LocalApiTokenCopied = false;
    }

    /// <summary>New token: written to local-api.json and swapped into the running server,
    /// which drops event streams opened with the old one.</summary>
    [RelayCommand]
    private void RegenerateLocalApiToken()
    {
        try
        {
            var token = LocalApiTokens.Regenerate();
            _localApi?.SetToken(token);
            LocalApiToken = token;
        }
        catch (Exception ex)
        {
            LocalApiError = ex.Message;
            DebugLogger.Error(DebugLogger.Category.Error, "LocalApi.Regenerate", ex.Message);
        }
    }
    [ObservableProperty] private double _playbackBarBackgroundOpacity = 0.4;
    /// <summary>Background Blur behind pop-ups and the Settings sheet, 0–1, far left = off.
    /// Mirrors <see cref="AppSettings.BackgroundBlurAmount"/>; applied live through BackdropSnapshot.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BackgroundBlurLabel))]
    private double _backgroundBlurAmount = AppSettings.BackgroundBlurAmountDefault;
    /// <summary>The slider's readout: "Off" at the far left, else a percent like the opacity sliders.</summary>
    public string BackgroundBlurLabel => BackgroundBlurAmount < AppSettings.BackgroundBlurOffBelow
        ? Loc.T("Settings.BackgroundBlurOff")
        : BackgroundBlurAmount.ToString("P0", System.Globalization.CultureInfo.CurrentCulture);

    /// <summary>The backdrop radius for a slider amount: 0 (off) at the far left, else a
    /// share of BackdropSnapshot.MaxBlurRadius (the default 10% is radius 1).</summary>
    internal static double BackdropRadiusFor(double amount) =>
        amount < AppSettings.BackgroundBlurOffBelow ? 0 : amount * Noctis.Controls.BackdropSnapshot.MaxBlurRadius;
    /// <summary>Opacity of the track box inside the player bar. Mirrors
    /// <see cref="AppSettings.PlaybackBarTrackBoxOpacity"/>.</summary>
    [ObservableProperty] private double _playbackBarTrackBoxOpacity = 0.07;
    /// <summary>Player island width in DIPs (GitHub #50): the Player page slider and the
    /// bar's edge-grip drag drive the same value. Mirrors <see cref="AppSettings.PlaybackBarWidth"/>.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPlaybackBarWidthCustom))]
    private double _playbackBarIslandWidth = PlaybackBarDefaultWidth;
    public const double PlaybackBarDefaultWidth = 536;

    /// <summary>The island has a width of the user's own (slider or edge-grip drag): shows the
    /// Reset button beside the Player Island Width slider (Discord 11-23; the only way back was
    /// double-clicking the island's invisible edge grip).</summary>
    public bool IsPlaybackBarWidthCustom => Math.Abs(PlaybackBarIslandWidth - PlaybackBarDefaultWidth) >= 0.5;

    /// <summary>Player Island Width ▸ Reset: back to the stock width, saved and pushed to the bar
    /// like a slider move (the bar adds the extra buttons' room to the stock width itself).</summary>
    [RelayCommand]
    private void ResetPlaybackBarWidth() => PlaybackBarIslandWidth = PlaybackBarDefaultWidth;
    public const double PlaybackBarMinWidth = AppSettings.PlaybackBarMinWidth;
    public const double PlaybackBarMaxWidth = AppSettings.PlaybackBarMaxWidth;

    /// <summary>The Player page slider's right end: as wide as the grip drag can take the
    /// island (its host width, <see cref="PlayerViewModel.IslandAvailableWidth"/>), and never
    /// below the current width, so a wider stored bar reads as itself and touching the slider
    /// does not cut it down.</summary>
    public double PlaybackBarIslandSliderMaximum => Math.Max(
        _player is { IslandAvailableWidth: > 0 } p ? Math.Min(p.IslandAvailableWidth, PlaybackBarMaxWidth) : PlaybackBarMaxWidth,
        PlaybackBarIslandWidth);
    // True while a grip drag pushes its width into the slider property, so the
    // property handler doesn't turn around and re-persist the same value.
    private bool _syncingPlaybackBarWidth;
    /// <summary>Bound straight to the mini player card's fill brush (no player plumbing —
    /// the mini player's view model exposes this view model directly).</summary>
    [ObservableProperty] private double _miniPlayerBackgroundOpacity = 0.35;
    /// <summary>OS blur-behind for the mini player (GitHub #76). Mirrors
    /// <see cref="AppSettings.MiniPlayerFrostedBackground"/>; the open mini player window
    /// listens to this property and swaps its transparency hint live.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MiniPlayerFrostUnavailable))]
    private bool _miniPlayerFrostedBackground;
    /// <summary>The frost uses Windows' acrylic / blur-behind backdrop; the row is hidden
    /// elsewhere (same pattern as <see cref="IsTaskbarProgressSupported"/>).</summary>
    public bool IsMiniPlayerFrostSupported => OperatingSystem.IsWindows();
    /// <summary>The frost is switched on but Windows' Transparency effects are off, so DWM
    /// gives no blur (the mini player then shows the plain card; see MiniPlayerWindow.WantsFrost).
    /// Drives the note under the switch.</summary>
    public bool MiniPlayerFrostUnavailable =>
        MiniPlayerFrostedBackground && OperatingSystem.IsWindows() && !Helpers.TrayMenuFrost.TransparencyEffectsOn();
    /// <summary>Mirrors <see cref="AppSettings.MiniPlayerScaleControls"/>; the open mini player
    /// window listens to this property and rescales its controls live.</summary>
    [ObservableProperty] private bool _miniPlayerScaleControls;
    /// <summary>Album cover sizing for the Albums/Favorites grids. Auto = classic five per
    /// row; otherwise the grids derive their column count from the target size. The album
    /// and favorites view models react through this view model's PropertyChanged.</summary>
    [ObservableProperty] private bool _albumTileSizeAuto = true;
    /// <summary>GitHub #213: Masonry layout for the Albums grid.</summary>
    [ObservableProperty] private bool _albumGridMasonry;
    /// <summary>Wider spacing between albums (GitHub #210's 18px gaps, rows fit their captions);
    /// off is 1.6.9's close grid. The album grid view models watch this property.</summary>
    [ObservableProperty] private bool _albumGridWideSpacing;
    /// <summary>GitHub #258: album cards show the song count on their caption (default on).</summary>
    [ObservableProperty] private bool _showAlbumSongCount = true;
    /// <summary>GitHub #218: hover zoom in the Albums grid.</summary>
    [ObservableProperty] private bool _albumHoverZoom;
    [ObservableProperty] private double _albumTileTargetSize = 220;
    [ObservableProperty] private bool _sidebarHoverExpand = true;
    [ObservableProperty] private bool _sidebarAlwaysExpanded = false;
    /// <summary>Discord 11-27: the expanded sidebar's width, set by dragging its right edge
    /// (SidebarResizeGrip) through <see cref="SetSidebarExpandedWidth"/>.</summary>
    [ObservableProperty] private double _sidebarExpandedWidth = SidebarWidthMetrics.Default;
    /// <summary>GitHub #233: hide the sidebar until the pointer reaches the left window edge
    /// (MainWindow.UpdateSidebarHidden, SidebarEdgePeek).</summary>
    [ObservableProperty] private bool _sidebarAutoHide;
    /// <summary>Discord 11-24 (sina): new playlists and folders go first in the sidebar list.</summary>
    [ObservableProperty] private bool _newPlaylistsAtTop;
    /// <summary>Discord 11-24 (sina): a folder whose last playlist leaves is removed too.</summary>
    [ObservableProperty] private bool _removeEmptyPlaylistFolders;

    /// <summary>One row of the New Playlist and Folder Position picker.</summary>
    public sealed record NewPlaylistPositionOption(bool Top, string Label)
    {
        public override string ToString() => Label;
    }

    public IReadOnlyList<NewPlaylistPositionOption> NewPlaylistPositionOptions
    {
        get => _newPlaylistPositionOptions;
        private set => SetProperty(ref _newPlaylistPositionOptions, value);
    }
    private IReadOnlyList<NewPlaylistPositionOption> _newPlaylistPositionOptions = BuildNewPlaylistPositionOptions();

    private static IReadOnlyList<NewPlaylistPositionOption> BuildNewPlaylistPositionOptions() => new[]
    {
        new NewPlaylistPositionOption(true, Loc.T("Settings.NewPlaylistPositionTop")),
        new NewPlaylistPositionOption(false, Loc.T("Settings.NewPlaylistPositionBottom")),
    };

    public NewPlaylistPositionOption? SelectedNewPlaylistPositionOption
    {
        get => NewPlaylistPositionOptions.FirstOrDefault(o => o.Top == NewPlaylistsAtTop);
        set
        {
            // A ComboBox nulls its selection while items are rebuilt; ignore that, keep the state.
            if (value is null) return;
            NewPlaylistsAtTop = value.Top;
        }
    }
    /// <summary>Liquid Glass needs OS blur-behind (Acrylic/Mica/vibrancy). On Linux/X11
    /// none of those exist and the hint would degrade to a plain see-through window
    /// (issue #26), so the Settings card is hidden there (same pattern as
    /// <see cref="IsExclusiveAudioSupported"/>) and MainWindow ignores the value.</summary>
    public bool IsLiquidGlassSupported => !OperatingSystem.IsLinux();
    /// <summary>Taskbar progress rides ITaskbarList3, which only exists on Windows.</summary>
    public bool IsTaskbarProgressSupported => OperatingSystem.IsWindows();

    // ── File types (Windows "Open with" / Default apps registration) ──
    // Not in a Microsoft Store copy: the package manifest declares the file types, and
    // registry keys written from here would stay private to the package.
    public bool IsFileAssociationSupported =>
        OperatingSystem.IsWindows() && UpdateService.Source != InstallSource.Store;
    [ObservableProperty] private bool _isRegisteredForAudioFiles;
    [ObservableProperty] private string _fileTypesStatus = string.Empty;

    private static string? CurrentExePath => Environment.ProcessPath;

    public void RefreshFileAssociationState()
    {
        if (!OperatingSystem.IsWindows() || CurrentExePath is not { } exe) { IsRegisteredForAudioFiles = false; return; }
        IsRegisteredForAudioFiles = WindowsFileAssociations.IsRegistered(exe);
        if (!IsRegisteredForAudioFiles && !_fileAssociationRepointAttempted)
        {
            // A registration the user made earlier may point at an exe that no longer
            // exists (app moved/renamed/updated in place). Quietly move it to this copy —
            // HKCU only, no prompt — so "Open with Noctis" keeps working. Off the UI
            // thread: the registry walk is a dozen key writes and SHChangeNotify.
            _fileAssociationRepointAttempted = true;
            _ = Task.Run(() =>
            {
                if (!WindowsFileAssociations.TryRepointToCurrentExe(exe)) return;
                DebugLogger.Info(DebugLogger.Category.UI, "FileTypes.Repoint", $"exe={exe}");
                Dispatcher.UIThread.Post(() => IsRegisteredForAudioFiles = WindowsFileAssociations.IsRegistered(exe));
            });
        }
    }

    /// <summary>Stores a user-picked lyrics background video/GIF: copies it into the data
    /// root (so the setting survives the source moving) and points the setting at the copy.
    /// Runs the copy off the UI thread — the picker admits large files on slow shares.</summary>
    public async Task SetLyricsBackgroundMediaAsync(string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath)) return;
        var dir = Path.Combine(AppPaths.DataRoot, "lyrics_background");
        var ext = Path.GetExtension(sourcePath).ToLowerInvariant();
        var target = Path.Combine(dir, "background" + ext);
        await Task.Run(() =>
        {
            Directory.CreateDirectory(dir);
            // One background at a time: drop a previous pick with a different extension.
            foreach (var existing in Directory.EnumerateFiles(dir, "background.*"))
            {
                if (!string.Equals(existing, target, StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(existing); } catch { }
                }
            }
            File.Copy(sourcePath, target, overwrite: true);
        });
        // Same path twice must still re-play the new file: bounce through empty so the
        // player-side property change fires and the lyrics backdrop restarts.
        if (string.Equals(LyricsBackgroundMediaPath, target, StringComparison.OrdinalIgnoreCase))
            LyricsBackgroundMediaPath = string.Empty;
        LyricsBackgroundMediaPath = target;
        // A video just chosen is meant to show: Video mode.
        LyricsBackgroundMediaOn = true;
    }

    /// <summary>Removes the lyrics background video/GIF and its copy under the data root.</summary>
    [RelayCommand]
    private void ClearLyricsBackgroundMedia()
    {
        var path = LyricsBackgroundMediaPath;
        LyricsBackgroundMediaPath = string.Empty;
        if (string.IsNullOrEmpty(path)) return;
        _ = Task.Run(() => { try { File.Delete(path); } catch { } });
    }

    private bool _fileAssociationRepointAttempted;

    /// <summary>Registers (or unregisters) Noctis as an Open-with / Default-apps choice for
    /// its audio formats, then opens Windows' Default apps page so the user can pick it —
    /// modern Windows will not let an app assign itself the default.</summary>
    [RelayCommand]
    private void RegisterFileTypes()
    {
        if (!OperatingSystem.IsWindows() || CurrentExePath is not { } exe)
        {
            FileTypesStatus = Loc.T("Settings.WindowsOnly");
            return;
        }
        try
        {
            if (IsRegisteredForAudioFiles)
            {
                WindowsFileAssociations.Unregister();
                TransientStatus.Show(nameof(FileTypesStatus), v => FileTypesStatus = v, Loc.T("Settings.FileTypesRemoved"));
            }
            else
            {
                WindowsFileAssociations.Register(exe);
                TransientStatus.Show(nameof(FileTypesStatus), v => FileTypesStatus = v, Loc.T("Settings.FileTypesRegistered"));
                try { Process.Start(new ProcessStartInfo("ms-settings:defaultapps") { UseShellExecute = true }); } catch { }
            }
        }
        catch (Exception ex)
        {
            TransientStatus.Show(nameof(FileTypesStatus), v => FileTypesStatus = v, Loc.T("Settings.FileTypesFailed", ex.Message));
        }
        RefreshFileAssociationState();
    }
    [ObservableProperty] private bool _taskbarProgressEnabled;
    [ObservableProperty] private bool _taskbarMediaControlsEnabled = true;
    [ObservableProperty] private bool _liquidGlassEnabled;
    [ObservableProperty] private bool _collapseAlbumEditions;
    /// <summary>GitHub #193: the automatic album grouping of untagged songs (#178), on by default.</summary>
    [ObservableProperty] private bool _albumGroupingEnabled = true;
    /// <summary>GitHub #190: also write the grouping into the files (off by default).</summary>
    [ObservableProperty] private bool _albumGroupingWriteTags;
    [ObservableProperty] private bool _mergeFeaturedFromTitles = true;
    [ObservableProperty] private bool _showArtistsAsTagged;

    // ── Artist grouping (GitHub #51) ──

    /// <summary>Persisted name of the Artists-section grouping ("Artist" or "AlbumArtist").</summary>
    [ObservableProperty] private string _artistGroupMode = ArtistGroupModes.DefaultSetting;

    public bool IsArtistGroupByArtist
    {
        get => ArtistGroupModes.Parse(ArtistGroupMode) == Models.ArtistGroupMode.Artist;
        set { if (value) ArtistGroupMode = nameof(Models.ArtistGroupMode.Artist); }
    }

    public bool IsArtistGroupByAlbumArtist
    {
        get => ArtistGroupModes.Parse(ArtistGroupMode) == Models.ArtistGroupMode.AlbumArtist;
        set { if (value) ArtistGroupMode = nameof(Models.ArtistGroupMode.AlbumArtist); }
    }

    /// <summary>Separators that split a multi-artist tag into credited names. Edited as
    /// chips; every change re-tokenizes app-wide and regroups the artist index.</summary>
    public ObservableCollection<string> ArtistTagSeparators { get; } = new();

    /// <summary>Text of the "add separator" box on the Library tab.</summary>
    [ObservableProperty] private string _newArtistSeparator = string.Empty;

    /// <summary>GitHub #260: separators that split a genre tag into several genres, on top of
    /// ';' (always on, so not listed). Edited as chips; every change regroups at once.</summary>
    public ObservableCollection<string> GenreTagSeparators { get; } = new(GenreSeparators.Defaults);

    /// <summary>Text of the "add genre separator" box on the Library tab.</summary>
    [ObservableProperty] private string _newGenreSeparator = string.Empty;

    /// <summary>"Keep these names together": names the separators never cut apart
    /// ("Tyler, The Creator"). Edited as chips. Starts on the built-ins so a regroup that
    /// runs before settings load (the mode or separators arriving first) keeps them.</summary>
    public ObservableCollection<string> ArtistProtectedNames { get; } = new(ArtistCredit.DefaultProtectedNames);

    /// <summary>Text of the "add name" box under <see cref="ArtistProtectedNames"/>.</summary>
    [ObservableProperty] private string _newArtistProtectedName = string.Empty;

    // ── Artist sort: ignore leading words (GitHub #99) ──

    /// <summary>When on, the Artists grid's name sort skips a leading word from
    /// <see cref="ArtistSortIgnoredWords"/>. Names still display in full.</summary>
    [ObservableProperty] private bool _ignoreLeadingWordsInArtistSort;

    /// <summary>Leading words the Artists name sort skips while the toggle is on. Edited as chips.</summary>
    public ObservableCollection<string> ArtistSortIgnoredWords { get; } = new();

    /// <summary>Text of the "add word" box under the toggle.</summary>
    [ObservableProperty] private string _newArtistSortIgnoredWord = string.Empty;

    /// <summary>The words the Artists grid skips right now: the list while the toggle is on,
    /// nothing while it is off. Raised on every toggle or list edit; MainWindowViewModel
    /// pushes it into LibraryArtistsViewModel.</summary>
    public IReadOnlyList<string> ActiveArtistSortIgnoredWords =>
        IgnoreLeadingWordsInArtistSort ? ArtistSortIgnoredWords.ToArray() : Array.Empty<string>();

    // ── Hide small artists (GitHub #233) ──

    /// <summary>The song counts the "hide artists with fewer than" picker offers.</summary>
    public static readonly int[] SmallArtistMinSongsValues = { 2, 3, 5, 10 };

    /// <summary>When on, the Artists page leaves out artists with fewer than
    /// <see cref="SmallArtistMinSongs"/> songs. Search and artist links still find them.</summary>
    [ObservableProperty] private bool _hideSmallArtists;

    /// <summary>The threshold, one of <see cref="SmallArtistMinSongsValues"/>.</summary>
    [ObservableProperty] private int _smallArtistMinSongs = 3;

    /// <summary>Rebuilt on a language switch (<see cref="RelabelSmallArtistMinSongs"/>): the shown
    /// choice only re-reads its "3 songs" when it is a different value.</summary>
    public IReadOnlyList<ArtistMinSongsOption> SmallArtistMinSongsOptions
    {
        get => _smallArtistMinSongsOptions;
        private set => SetProperty(ref _smallArtistMinSongsOptions, value);
    }
    private IReadOnlyList<ArtistMinSongsOption> _smallArtistMinSongsOptions = BuildSmallArtistMinSongsOptions();

    private static IReadOnlyList<ArtistMinSongsOption> BuildSmallArtistMinSongsOptions() =>
        SmallArtistMinSongsValues.Select(n => new ArtistMinSongsOption(n, Loc.Plural("Count.Songs", n))).ToArray();

    /// <summary>The picker's selection, the option of the current threshold.</summary>
    public ArtistMinSongsOption? SmallArtistMinSongsChoice
    {
        get => _reselectingRebuiltPicker ? null : SmallArtistMinSongsOptions.FirstOrDefault(o => o.Songs == SmallArtistMinSongs);
        // A ComboBox nulls its selection while items are rebuilt; ignore that, keep the state.
        set { if (value != null) SmallArtistMinSongs = value.Songs; }
    }

    /// <summary>The UI language changed: the picker's "3 songs" read in it.</summary>
    private void RelabelSmallArtistMinSongs()
    {
        SmallArtistMinSongsOptions = BuildSmallArtistMinSongsOptions();
        ReselectRebuiltPicker(nameof(SmallArtistMinSongsChoice));
    }

    /// <summary>The threshold in force: 0 while the toggle is off. MainWindowViewModel pushes it
    /// into LibraryArtistsViewModel.</summary>
    public int ActiveArtistMinSongs => HideSmallArtists ? SmallArtistMinSongs : 0;

    partial void OnHideSmallArtistsChanged(bool value)
    {
        OnPropertyChanged(nameof(ActiveArtistMinSongs));
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnSmallArtistMinSongsChanged(int value)
    {
        if (Array.IndexOf(SmallArtistMinSongsValues, value) < 0)
        {
            SmallArtistMinSongs = 3; // a hand-edited file: back to the default choice
            return;
        }
        OnPropertyChanged(nameof(SmallArtistMinSongsChoice));
        OnPropertyChanged(nameof(ActiveArtistMinSongs));
        if (_settingsLoaded) _ = SaveAsync();
    }

    // ── Lyrics Providers ──

    [ObservableProperty] private bool _lrcLibEnabled = true;
    [ObservableProperty] private bool _netEaseEnabled = true;
    [ObservableProperty] private bool _musixmatchEnabled;
    [ObservableProperty] private bool _kugouEnabled = true;
    [ObservableProperty] private bool _lrcRedEnabled = true;
    [ObservableProperty] private bool _unisonEnabled = true;
    [ObservableProperty] private bool _lrcMuxEnabled;
    [ObservableProperty] private bool _geniusEnabled = true;
    [ObservableProperty] private bool _youTubeMusicLyricsEnabled;

    // ── Metadata Providers ──
    [ObservableProperty] private bool _deezerEnabled = true;
    [ObservableProperty] private bool _musicBrainzEnabled = true;

    [ObservableProperty] private string _ffmpegPath = string.Empty;
    [ObservableProperty] private string _ffmpegStatus = string.Empty;

    [ObservableProperty] private string _externalOpenAppPath = string.Empty;

    /// <summary>One row of the ReplayGain Mode picker: the stored mode and its name in the app
    /// language (the picker listed the raw "Off" / "Track" / "Album" / "Auto" in every language).</summary>
    public sealed record ReplayGainModeOption(string Mode, string Label)
    {
        public override string ToString() => Label;
    }

    public IReadOnlyList<ReplayGainModeOption> ReplayGainModeChoices
    {
        get => _replayGainModeChoices;
        private set => SetProperty(ref _replayGainModeChoices, value);
    }
    private IReadOnlyList<ReplayGainModeOption> _replayGainModeChoices = BuildReplayGainModeChoices();

    private static IReadOnlyList<ReplayGainModeOption> BuildReplayGainModeChoices() =>
        new[] { "Off", "Track", "Album", "Auto" }
            .Select(m => new ReplayGainModeOption(m, Loc.T("Settings.ReplayGainMode" + m)))
            .ToList();

    public ReplayGainModeOption? SelectedReplayGainModeOption
    {
        get => ReplayGainModeChoices.FirstOrDefault(o => string.Equals(o.Mode, ReplayGainMode, StringComparison.OrdinalIgnoreCase));
        set
        {
            // A ComboBox nulls its selection while items are rebuilt; ignore that, keep the state.
            if (value is null) return;
            ReplayGainMode = value.Mode;
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedReplayGainModeOption))]
    private string _replayGainMode = "Off";
    [ObservableProperty] private double _replayGainPreampDb;
    /// <summary>On/off mirror of <see cref="ReplayGainMode"/> for the Settings toggle.</summary>
    [ObservableProperty] private bool _replayGainEnabled;
    private const string FirstReplayGainMode = "Auto";
    private string _lastActiveReplayGainMode = FirstReplayGainMode;
    private bool _suppressRgNotify;

    [ObservableProperty] private bool _gaplessPlaybackEnabled = true;

    /// <summary>Autoplay: when the queue ends naturally, keep playing similar songs
    /// from the library. Off by default (new behavior-changing extras ship opt-in).</summary>
    [ObservableProperty] private bool _autoplayEnabled;

    /// <summary>Keep played songs in the queue (GitHub #124). Off by default.</summary>
    [ObservableProperty] private bool _keepPlayedInQueue;

    /// <summary>Keep Shuffle On (Discord 11-23): starting new music leaves Shuffle on. Off by default.</summary>
    [ObservableProperty] private bool _keepShuffleOn;

    /// <summary>Previous Restarts the Song (Discord 12-16, PlayerViewModel.PreviousRestartsSong). On by default.</summary>
    [ObservableProperty] private bool _previousRestartsSong = true;

    /// <summary>Discord 11-24 (sina): "Playing from …" in the queue drawer (PlayerViewModel.ShowPlaySource).</summary>
    [ObservableProperty] private bool _showPlaySource = true;

    /// <summary>Discord 11-24 (sina): the island title opens where the song plays from
    /// (PlayerViewModel.TitleOpensPlaySource).</summary>
    [ObservableProperty] private bool _titleOpensPlaySource;

    /// <summary>Missing Songs (GitHub #154): a queued song whose file is gone is taken off the
    /// queue when it is passed over, instead of staying in it marked. Off by default.</summary>
    [ObservableProperty] private bool _removeMissingFromQueue;

    /// <summary>One row of the Missing Songs picker.</summary>
    public sealed record MissingSongsOption(bool Remove, string Label)
    {
        public override string ToString() => Label;
    }

    public IReadOnlyList<MissingSongsOption> MissingSongsOptions
    {
        get => _missingSongsOptions;
        private set => SetProperty(ref _missingSongsOptions, value);
    }
    private IReadOnlyList<MissingSongsOption> _missingSongsOptions = BuildMissingSongsOptions();

    private static IReadOnlyList<MissingSongsOption> BuildMissingSongsOptions() => new[]
    {
        new MissingSongsOption(false, Loc.T("Settings.MissingSongsMark")),
        new MissingSongsOption(true, Loc.T("Settings.MissingSongsRemove")),
    };

    public MissingSongsOption? SelectedMissingSongsOption
    {
        get => MissingSongsOptions.FirstOrDefault(o => o.Remove == RemoveMissingFromQueue);
        set
        {
            // A ComboBox nulls its selection while items are rebuilt; ignore that, keep the state.
            if (value is null) return;
            RemoveMissingFromQueue = value.Remove;
        }
    }

    // ── Audio analysis (background BPM/key detection) ──

    [ObservableProperty] private bool _bpmKeyAnalysisEnabled = true;
    [ObservableProperty] private bool _writeAnalysisToTags;

    /// <summary>Scan new files for ReplayGain automatically (GitHub #148). Off by default.</summary>
    [ObservableProperty] private bool _autoReplayGainScanEnabled;

    // ── Output device (Windows WASAPI) ──

    public bool IsOutputDeviceSupported => OperatingSystem.IsWindows();

    /// <summary>One row of the Output Device picker: the MMDevice endpoint id (""
    /// follows the Windows default) plus the display label.</summary>
    public sealed record OutputDeviceOption(string Id, string Label, bool IsMissing)
    {
        public override string ToString() => Label;
    }

    public IReadOnlyList<OutputDeviceOption> OutputDeviceOptions
    {
        get => _outputDeviceOptions;
        private set => SetProperty(ref _outputDeviceOptions, value);
    }
    private IReadOnlyList<OutputDeviceOption> _outputDeviceOptions = new List<OutputDeviceOption>();

    /// <summary>The pinned endpoint id ("" = follow the Windows default). The picker's
    /// selection derives from it against the current option list, so item rebuilds
    /// (device plugged/unplugged, language switch) never lose it.</summary>
    private string _selectedOutputDeviceId = "";

    public OutputDeviceOption? SelectedOutputDevice
    {
        get => OutputDeviceOptions.FirstOrDefault(o => o.Id == _selectedOutputDeviceId)
               ?? OutputDeviceOptions.FirstOrDefault(o => o.Id.Length == 0);
        set
        {
            // A ComboBox nulls its selection while items are rebuilt; ignore that, keep state.
            if (value is null || _selectedOutputDeviceId == value.Id) return;
            _selectedOutputDeviceId = value.Id;
            OnPropertyChanged();
            OnPropertyChanged(nameof(OutputDeviceMissing));
            // Empty means "system default" — passed as null down the player API.
            _audioPlayer?.SetOutputDevice(IsOutputDeviceSupported && value.Id.Length > 0 ? value.Id : null);
            _player?.RefreshSignalPath();
            if (_settingsLoaded) _ = SaveAsync();
        }
    }

    /// <summary>True when the pinned endpoint is not connected right now — playback
    /// falls back to the system default until it returns.</summary>
    public bool OutputDeviceMissing =>
        IsOutputDeviceSupported && SelectedOutputDevice is { Id.Length: > 0, IsMissing: true };

    // Friendly names of endpoints seen this session, so a disconnected pick keeps its
    // name in the list instead of collapsing into a raw endpoint id.
    private readonly Dictionary<string, string> _outputDeviceNames = new(StringComparer.Ordinal);

    /// <summary>Re-enumerates the endpoints (also runs when the picker's dropdown opens,
    /// so a just-plugged DAC shows up without leaving Settings).</summary>
    [RelayCommand]
    private void RefreshOutputDevices() => RebuildOutputDeviceOptions(_selectedOutputDeviceId);

    internal void RebuildOutputDeviceOptions(string selectedId)
    {
        var devices = AudioOutputDeviceCatalog.Enumerate();
        foreach (var d in devices)
            _outputDeviceNames[d.Id] = d.Name;
        OutputDeviceOptions = BuildOutputDeviceOptions(devices, selectedId,
            _outputDeviceNames.GetValueOrDefault(selectedId));
        _selectedOutputDeviceId = selectedId;
        OnPropertyChanged(nameof(SelectedOutputDevice));
        OnPropertyChanged(nameof(OutputDeviceMissing));
    }

    /// <summary>Pure option-list builder: "System Default" first, then the endpoints
    /// (the Windows default marked), and the pinned-but-disconnected endpoint kept as a
    /// "(not connected)" row so the user sees why audio falls back. Testable without
    /// COM (empty device list on non-Windows).</summary>
    internal static IReadOnlyList<OutputDeviceOption> BuildOutputDeviceOptions(
        IReadOnlyList<Services.AudioOutputDevice> devices, string selectedId, string? knownMissingName)
    {
        var options = new List<OutputDeviceOption>
        {
            new("", Loc.T("Settings.OutputDeviceDefault"), IsMissing: false),
        };
        foreach (var d in devices)
            options.Add(new OutputDeviceOption(d.Id,
                d.IsDefault
                    ? $"{d.Name} ({Loc.T("Settings.OutputDeviceDefaultMarker")})"
                    : d.Name,
                IsMissing: false));
        if (!string.IsNullOrEmpty(selectedId) && devices.All(d => d.Id != selectedId))
        {
            var name = knownMissingName ?? Loc.T("Settings.OutputDeviceMissingEntry");
            options.Add(new OutputDeviceOption(selectedId,
                $"{name} ({Loc.T("Settings.OutputDeviceDisconnected")})", IsMissing: true));
        }
        return options;
    }

    // ── Exclusive mode (Windows WASAPI) ──

    public bool IsExclusiveAudioSupported => OperatingSystem.IsWindows();
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanUseSongTransitions))]
    [NotifyPropertyChangedFor(nameof(SongTransitionsOpacity))]
    private bool _exclusiveAudioEnabled;

    /// <summary>Song transitions need two overlapping audio streams; Exclusive Mode is
    /// single-stream, so every transition style (AutoMix and Crossfade) is unavailable
    /// while it's active. Drives the Song Transitions card's enabled state.</summary>
    public bool CanUseSongTransitions => !ExclusiveAudioEnabled;

    /// <summary>The transitions the player runs: the switch, unless Exclusive Mode greys it
    /// out. The switch kept its value under the greyed card and still armed early AutoMix /
    /// crossfade advances that the single exclusive stream cannot fade, and kept the
    /// gapless pre-roll (which only runs with transitions off) from ever running.</summary>
    private bool SongTransitionsActive => SongTransitionsEnabled && CanUseSongTransitions;

    /// <summary>Whether a plain crossfade runs now (the player's signal path reads it). Was a
    /// stored mirror set only at load and reset, so the signal path showed the launch value.</summary>
    public bool CrossfadeEnabled => SongTransitionsActive && IsCrossfadeStyle;

    /// <summary>Grays the Song Transitions card while it's unavailable (exclusive on).</summary>
    public double SongTransitionsOpacity => ExclusiveAudioEnabled ? 0.5 : 1.0;
    /// <summary>Live output-path status from the player ("Exclusive output active: 44.1 kHz / 24-bit",
    /// "Exclusive mode unavailable (device in use) — using shared output", ...).</summary>
    [ObservableProperty] private string _exclusiveAudioStatus = "";

    // ── Equalizer ──

    /// <summary>Master switch (GitHub #94). Off bypasses the EQ — per-track presets included —
    /// without touching the curve, so switching back on restores it exactly.</summary>
    [ObservableProperty]
    private bool _equalizerEnabled = true;
    // 0 = Custom curve (also a user preset, named by SelectedEqPresetName), 1 = Flat, 2+ = VLC preset
    [ObservableProperty] private int _selectedEqPresetIndex = 1;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanDeleteSelectedEqPreset))]
    private string _selectedEqPresetName = "Flat";
    /// <summary>EQ pre-amp in dB relative to native (0 = unchanged); rides presets and custom curves alike.</summary>
    [ObservableProperty] private double _eqPreampDb;

    /// <summary>Preset names shown in the dropdown. The list stays stable so the open popup does not re-layout.</summary>
    public ObservableCollection<string> VisibleEqPresets { get; } = CreateDefaultVisiblePresets();
    private static ObservableCollection<string> CreateDefaultVisiblePresets()
    {
        var list = new ObservableCollection<string>();
        for (int i = 0; i < EqPresetNames.Length; i++)
            list.Add(EqPresetNames[i]);
        return list;
    }
    /// <summary>Editable parametric EQ bands (frequency / gain / Q).</summary>
    public ObservableCollection<EqBandViewModel> EqBands { get; } = new();

    public bool CanAddEqBand => EqBands.Count < ParametricEqMath.MaxBands;
    public bool CanRemoveEqBand => EqBands.Count > ParametricEqMath.MinBands;

    // ── EQ presets (GitHub #95) ──
    // User presets are Custom curves with a name: selecting one loads its bands + pre-amp and
    // leaves SelectedEqPresetIndex at 0, so everything downstream treats it as Custom.
    // Built-ins are never removed, only hidden, so deleting one is reversible.
    private readonly List<UserEqPreset> _userEqPresets = new();
    private readonly HashSet<string> _hiddenEqPresets = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The playing track's own preset (null = global curve), re-applied when the
    /// master switch comes back on mid-track.</summary>
    private string? _trackEqPresetOverride;
    public const int MaxEqPresetNameLength = 40;

    /// <summary>Names of the user presets, in save order.</summary>
    public IReadOnlyList<string> UserEqPresetNames => _userEqPresets.Select(p => p.Name).ToList();
    /// <summary>Text box of the Save preset flyout.</summary>
    [ObservableProperty] private string _newEqPresetName = "";
    /// <summary>Why the last save was refused ("" = no error).</summary>
    [ObservableProperty] private string _eqPresetSaveError = "";
    /// <summary>User presets and built-ins other than Custom / Flat (Flat is the reset target).</summary>
    public bool CanDeleteSelectedEqPreset => IsDeletableEqPreset(SelectedEqPresetName);
    public bool HasHiddenEqPresets => _hiddenEqPresets.Count > 0;

    private bool _suppressEqNotify;
    private const int EqSaveDebounceMs = 280;

    /// <summary>EQ preset names. Index 0 = Custom, 1-18 = VLC built-in presets.</summary>
    public static readonly string[] EqPresetNames =
    {
        "Custom", "Flat", "Classical", "Club", "Dance",
        "Full Bass", "Full Bass + Treble", "Full Treble",
        "Headphones", "Large Hall", "Live", "Party",
        "Pop", "Reggae", "Rock", "Ska",
        "Soft", "Soft Rock", "Techno"
    };

    // ── Accounts / Integrations ──

    [ObservableProperty] private bool _discordRichPresenceEnabled;
    /// <summary>Album line on the Discord card; see <see cref="AppSettings.DiscordShowAlbum"/>.</summary>
    [ObservableProperty] private bool _discordShowAlbum = true;
    /// <summary>A paused song keeps its Discord card; see <see cref="AppSettings.DiscordShowWhenPaused"/>.</summary>
    [ObservableProperty] private bool _discordShowWhenPaused;
    /// <summary>The album's animated cover on the Discord card; see <see cref="AppSettings.DiscordAnimatedArtwork"/>.</summary>
    [ObservableProperty] private bool _discordAnimatedArtwork;
    /// <summary>The card's title reads the artist or song instead of "Noctis"; see <see cref="AppSettings.DiscordSongInfoAsCardTitle"/>.</summary>
    [ObservableProperty] private bool _discordSongInfoAsCardTitle;
    /// <summary>Discord status line: "Artist", "Title" or "AppName"; see <see cref="AppSettings.DiscordStatusDisplay"/>.</summary>
    [ObservableProperty] private string _discordStatusDisplay = nameof(Models.DiscordStatusDisplay.Artist);
    [ObservableProperty] private bool _lastFmScrobblingEnabled;
    [ObservableProperty] private string _lastFmUsername = "";
    [ObservableProperty] private bool _isLastFmConnected;
    /// <summary>Why Connect could not start a sign-in (no sign-in page, no browser), under the
    /// card's title; empty = hidden. The card has no status line otherwise.</summary>
    [ObservableProperty] private string _lastFmError = "";
    /// <summary>GitHub #177: Home's Last.fm mixes and Discover; see <see cref="AppSettings.LastFmTasteEnabled"/>.</summary>
    [ObservableProperty] private bool _lastFmTasteEnabled = true;
    /// <summary>GitHub #222: the Statistics page's source; see <see cref="AppSettings.StatisticsSource"/>.</summary>
    [ObservableProperty] private string _statisticsSource = "Library";

    // ── ListenBrainz ──
    [ObservableProperty] private bool _listenBrainzScrobblingEnabled; // AppSettings default: off until a token validates
    [ObservableProperty] private string _listenBrainzToken = "";
    [ObservableProperty] private string _listenBrainzUsername = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ListenBrainzServerDisplay))]
    private bool _isListenBrainzConnected;
    [ObservableProperty] private string _listenBrainzError = "";
    /// <summary>Typed API URL for a self-hosted ListenBrainz-compatible server; blank = official.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ListenBrainzServerDisplay))]
    private string _listenBrainzApiUrl = "";

    /// <summary>"SERVER" line on the connected card: the custom server's address, empty for the official one.</summary>
    public string ListenBrainzServerDisplay
    {
        get
        {
            if (!IsListenBrainzConnected) return "";
            var url = ListenBrainzService.NormalizeApiUrl(ListenBrainzApiUrl);
            return url == null || url == ListenBrainzService.DefaultApiUrl ? "" : url;
        }
    }

    // ── Waiting scrobbles (GitHub #197) ──
    private ScrobbleQueue? _scrobbleQueue;

    /// <summary>Under the Last.fm card's title: why it is signed out here when another computer
    /// sharing the data folder holds the login, and how many plays wait to be sent. Empty = hidden.</summary>
    [ObservableProperty] private string _lastFmQueueNote = "";

    /// <summary>The same for the ListenBrainz card.</summary>
    [ObservableProperty] private string _listenBrainzQueueNote = "";

    /// <summary>The queue the main window sends scrobbles through.</summary>
    public void SetScrobbleQueue(ScrobbleQueue queue)
    {
        _scrobbleQueue = queue;
        queue.Changed += (_, _) => Dispatcher.UIThread.Post(RefreshScrobbleNotes);
    }

    partial void OnIsLastFmConnectedChanged(bool value) => RefreshScrobbleNotes();

    partial void OnIsListenBrainzConnectedChanged(bool value) => RefreshScrobbleNotes();

    private void RefreshScrobbleNotes()
    {
        LastFmQueueNote = ScrobbleNote(IsLastFmConnected, PersistenceService.LastFmSessionKeyField, ScrobbleService.LastFm);
        ListenBrainzQueueNote = ScrobbleNote(IsListenBrainzConnected, PersistenceService.ListenBrainzTokenField, ScrobbleService.ListenBrainz);
    }

    private string ScrobbleNote(bool connected, string field, ScrobbleService service)
    {
        var parts = new List<string>(2);
        if (!connected && _settings.HasOtherComputerSecret(field))
            parts.Add(Loc.T("Settings.Scrobble.OtherComputer"));
        var waiting = _scrobbleQueue?.PendingCount(service) ?? 0;
        if (waiting > 0)
            parts.Add(waiting == 1 ? Loc.T("Settings.Scrobble.OneWaiting") : Loc.T("Settings.Scrobble.Waiting", waiting));
        return string.Join(" ", parts);
    }

    // ── Media server ──
    // The editable fields below are typing state; the authoritative connected
    // state is _mediaServerConnection (token/user id inside), which is what
    // SyncToSettings persists. Credentials follow the ListenBrainz idiom: no
    // autosave, persisted only by the Connect/Disconnect commands.
    // Named presets rather than a protocol pair: Navidrome/Airsonic/Gonic users
    // shouldn't have to know they are "a Subsonic". Everything except Jellyfin
    // speaks the Subsonic protocol underneath (SourceType.Navidrome).
    // "Subsonic (other)" stays last: connections saved before presets existed fall back to it.
    public string[] MediaServerTypeOptions { get; } =
        { "Jellyfin", "Navidrome", "Ampache", "Airsonic", "Gonic", "Subsonic (other)" };
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsAmpacheSelected))] private string _mediaServerType = "Jellyfin";
    [ObservableProperty] private string _mediaServerUrl = "";
    [ObservableProperty] private string _mediaServerUsername = "";
    [ObservableProperty] private string _mediaServerPassword = "";
    /// <summary>Optional name for the server being added ("Home", "Friend's Ampache").</summary>
    [ObservableProperty] private string _mediaServerName = "";
    /// <summary>True while at least one server is connected (GitHub #268: there can be several).</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsMediaServerFormOpen))] private bool _isMediaServerConnected;
    /// <summary>"Add server" was clicked while servers are connected: the form shows under the list.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsMediaServerFormOpen))] private bool _isAddingMediaServer;
    [ObservableProperty] private bool _isMediaServerBusy;
    [ObservableProperty] private string _mediaServerStatusText = Loc.T("Settings.NotConnected");
    /// <summary>True while the status line shows a failure — drives the red status styling.</summary>
    [ObservableProperty] private bool _hasMediaServerError;

    /// <summary>The connection form shows with no server yet, or after "Add server".</summary>
    public bool IsMediaServerFormOpen => !IsMediaServerConnected || IsAddingMediaServer;

    /// <summary>Ampache's Subsonic API does not take the login password (Ampache stores it
    /// hashed); the form says which password to use.</summary>
    public bool IsAmpacheSelected => MediaServerType == "Ampache";

    /// <summary>Switching preset starts a fresh form: stale credentials for another
    /// server would only produce a confusing failed connect.</summary>
    partial void OnMediaServerTypeChanged(string value)
    {
        if (!_settingsLoaded || IsMediaServerBusy) return;
        MediaServerUrl = string.Empty;
        MediaServerUsername = string.Empty;
        MediaServerPassword = string.Empty;
        if (!IsMediaServerConnected) MediaServerStatusText = Loc.T("Settings.NotConnected");
        HasMediaServerError = false;
    }

    /// <summary>The connected servers, in priority order (an album on several plays from the first).</summary>
    public ObservableCollection<MediaServerEntryViewModel> MediaServers { get; } = new();

    /// <summary>Raised after Connect/Remove/Enable so the shell can show/hide the Server section.</summary>
    public event EventHandler? MediaServerConnectionChanged;

    // ── Preferences ──

    [ObservableProperty] private bool _scanOnStartup = true;

    [ObservableProperty] private bool _watchFoldersEnabled = true;

    /// <summary>Settings › Library › Hide Songs on Disconnected Drives (AppSettings.HideSongsOnDisconnectedDrives).</summary>
    [ObservableProperty] private bool _hideSongsOnDisconnectedDrives;

    /// <summary>Settings › Folders and scanning › Skip songs you already have (AppSettings.SkipKnownSongs).</summary>
    [ObservableProperty] private bool _skipKnownSongs;

    /// <summary>Settings › Library › Inbox for New Music (AppSettings.InboxEnabled).</summary>
    [ObservableProperty] private bool _inboxEnabled;

    [ObservableProperty] private bool _useEmbeddedArtwork = true;

    [ObservableProperty] private string _organizePattern = "{AlbumArtist}/{Album}/{TrackNo} {Title}";
    [ObservableProperty] private string _organizeTargetRoot = string.Empty;

    // OrganizeFilesViewModel writes both of these back here when Apply runs, but
    // nothing persisted them — unlike every other setting they had no change handler, so
    // they only reached disk if some unrelated save happened to run afterwards. Killing
    // the process before that lost the user's organize template.
    partial void OnOrganizePatternChanged(string value) { if (_settingsLoaded) QueueSettingsSave(); }
    partial void OnOrganizeTargetRootChanged(string value) { if (_settingsLoaded) QueueSettingsSave(); }

    // ── Library overview stats ──

    [ObservableProperty] private int _totalSongs;
    [ObservableProperty] private int _totalArtists;
    [ObservableProperty] private int _totalAlbums;
    [ObservableProperty] private int _totalPlaylists;

    [ObservableProperty] private string _totalFileSize = "0 MB";
    [ObservableProperty] private string _totalListeningTime = "0 min";

    // ── Listening statistics ──

    [ObservableProperty] private string _totalPlays = "0";
    [ObservableProperty] private string _timeListened = "0 min";
    [ObservableProperty] private string _avgTrackLength = "0:00";
    [ObservableProperty] private int _likedTracks;

    /// <summary>Any play in the picked period (<see cref="StatsPeriod"/>): without one the listening
    /// cards and top lists show a note (<see cref="StatsEmptyText"/>).</summary>
    [ObservableProperty] private bool _hasPlays;

    /// <summary>The Library block, the same one the Statistics page shows.</summary>
    [ObservableProperty] private StatsLibrarySummary _librarySummary = StatsLibrarySummary.Empty;

    public BulkObservableCollection<StatsArtistTile> TopArtists { get; } = new();
    public BulkObservableCollection<StatsRankRow> TopAlbums { get; } = new();

    // ── Audio quality ──

    [ObservableProperty] private int _losslessCount;
    [ObservableProperty] private int _lossyCount;
    [ObservableProperty] private int _hiResCount;

    // ── Storage ──

    // Each figure is null until it has been counted (owner 12-16: the rows said "0 B" while the
    // sizes were being counted and looked frozen). While a count runs a row with no number yet
    // shows the loading circle (Is…Pending); a row counted before keeps its number until the
    // new one lands, so opening Settings again shows the last numbers at once.
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsStorageLibrarySizePending))] private string? _storageLibrarySize;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsStorageLibraryDataPending))] private string? _storageLibraryData;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsStorageArtworkPending))] private string? _storageArtwork;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsStoragePlaylistsPending))] private string? _storagePlaylists;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsStorageSettingsPending))] private string? _storageSettings;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsStorageTotalPending))] private string? _storageTotal;

    /// <summary>A storage count is running (<see cref="RefreshStorageInfoAsync"/>).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStorageLibrarySizePending), nameof(IsStorageLibraryDataPending),
        nameof(IsStorageArtworkPending), nameof(IsStoragePlaylistsPending), nameof(IsStorageSettingsPending),
        nameof(IsStorageTotalPending))]
    private bool _isStorageCounting;

    public bool IsStorageLibrarySizePending => IsStorageCounting && StorageLibrarySize == null;
    public bool IsStorageLibraryDataPending => IsStorageCounting && StorageLibraryData == null;
    public bool IsStorageArtworkPending => IsStorageCounting && StorageArtwork == null;
    public bool IsStoragePlaylistsPending => IsStorageCounting && StoragePlaylists == null;
    public bool IsStorageSettingsPending => IsStorageCounting && StorageSettings == null;
    public bool IsStorageTotalPending => IsStorageCounting && StorageTotal == null;

    // ── Files / Scan ──

    [ObservableProperty] private bool _isScanning;
    [ObservableProperty] private int _scanProgress;
    [ObservableProperty] private string _scanStatusText = "";
    [ObservableProperty] private bool _isResetConfirmVisible;

    /// <summary>Configured music folder paths.</summary>
    public ObservableCollection<string> MusicFolders { get; } = new();

    /// <summary>Persistent include/exclude scan rules.</summary>
    public ObservableCollection<FolderRule> FolderRules { get; } = new();

    /// <summary>Folders hidden from the library from the Folders view (mirrors
    /// <see cref="ILibraryService.HiddenFolders"/>), each with a Show button here.</summary>
    public ObservableCollection<string> HiddenLibraryFolders { get; } = new();

    public bool HasHiddenLibraryFolders => HiddenLibraryFolders.Count > 0;

    private void SyncHiddenLibraryFolders()
    {
        var current = _library.HiddenFolders;
        if (current.SequenceEqual(HiddenLibraryFolders)) return;
        HiddenLibraryFolders.Clear();
        foreach (var folder in current)
            HiddenLibraryFolders.Add(folder);
        OnPropertyChanged(nameof(HasHiddenLibraryFolders));
    }

    [RelayCommand]
    private Task ShowHiddenFolder(string folder) => _library.SetFolderHiddenAsync(folder, hidden: false);

    /// <summary>Formatted display of the current media folder path.</summary>
    public string MediaFolderDisplay => MusicFolders.Count > 0
        ? string.Join(", ", MusicFolders.Select(FormatFolderDisplay))
        : Loc.T("Settings.NoFolderSelected");

    private static string FormatFolderDisplay(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
            return folderPath;

        // Trim trailing separators so "C:\\Music\\" doesn't become "C: >".
        var normalized = folderPath.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrWhiteSpace(normalized))
            return folderPath;

        var parts = normalized.Split(
            new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
            StringSplitOptions.RemoveEmptyEntries);

        if (parts.Length >= 2)
            return $"{parts[0]} > {parts[^1]}";

        return normalized;
    }

    // ── About ──

    /// <summary>About's version line, "Version 1.8.0" in the UI language (CurrentVersionDisplay is
    /// English; the phone's server line keeps it). The word is the phone Settings' own.</summary>
    public string AppVersion => $"{Loc.T("Mobile.Settings.Version")} {UpdateService.CurrentVersion.ToString(3)}";

    /// <summary>True when the installed build is a pre-release — drives the
    /// "Pre-release" badge next to the version in the About section.</summary>
    public bool IsPrereleaseBuild => UpdateService.IsPrereleaseBuild;

    [ObservableProperty] private string _updateStatusText = "";
    /// <summary>The status line reports a failure (red, with a "!" badge). Any new text clears it.</summary>
    [ObservableProperty] private bool _updateStatusIsError;
    partial void OnUpdateStatusTextChanged(string value) => UpdateStatusIsError = false;
    private void ShowUpdateError(string text)
    {
        UpdateStatusText = text;
        UpdateStatusIsError = true;
    }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CheckForUpdatesButtonText))]
    private bool _isCheckingForUpdate;

    /// <summary>True once a check (startup or manual) finds no newer release; drives the
    /// persistent "Up to date" label on the Check-for-Updates button.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CheckForUpdatesButtonText))]
    private bool _isUpToDate;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCheckForUpdatesButton))]
    [NotifyPropertyChangedFor(nameof(ShowInAppUpdateButton))]
    [NotifyPropertyChangedFor(nameof(ShowManualUpdateButton))]
    [NotifyPropertyChangedFor(nameof(ShowUpdateBadge))]
    private bool _isUpdateAvailable;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCheckForUpdatesButton))]
    [NotifyPropertyChangedFor(nameof(IsDownloadStarting))]
    private bool _isDownloadingUpdate;
    /// <summary>0-100. The About download pill glides toward it (SmoothProgressBar).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DownloadFraction))]
    [NotifyPropertyChangedFor(nameof(IsDownloadStarting))]
    [NotifyPropertyChangedFor(nameof(DownloadPillText))]
    [NotifyPropertyChangedFor(nameof(DownloadPercentText))]
    [NotifyPropertyChangedFor(nameof(IsDownloadVerifying))]
    private double _downloadProgress;

    public double DownloadFraction => Math.Clamp(DownloadProgress / 100.0, 0, 1);
    /// <summary>No bytes yet (asking GitHub for the asset, connecting): the pill sweeps instead.
    /// Gated on IsDownloadingUpdate so it flips (and starts the sweep) once the pill is shown.</summary>
    public bool IsDownloadStarting => IsDownloadingUpdate && DownloadProgress <= 0;
    /// <summary>All bytes in: the SHA-256 check still runs before Install &amp; Restart.</summary>
    public bool IsDownloadVerifying => DownloadProgress >= 100;
    public string DownloadPillText => DownloadProgress <= 0 ? Loc.T("Settings.DownloadStarting") : IsDownloadVerifying ? Loc.T("Settings.DownloadVerifying") : Loc.T("Settings.DownloadingPill");
    public string DownloadPercentText => DownloadProgress <= 0 || IsDownloadVerifying ? "" : $"{Math.Floor(DownloadProgress):0}%"; // 99.7 is not "100%" yet
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCheckForUpdatesButton))]
    [NotifyPropertyChangedFor(nameof(ShowPostponeButton))]
    [NotifyPropertyChangedFor(nameof(ShowUpdateBadge))]
    private bool _isReadyToInstall;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UpdateButtonText))]
    private string _latestVersionTag = "";
    [ObservableProperty] private bool _isLatestPrerelease;
    [ObservableProperty] private bool _includePrereleaseUpdates;

    /// <summary>Opt-in "Update automatically" (About): background download, install at next launch.</summary>
    [ObservableProperty] private bool _autoInstallUpdates;
    /// <summary>The ready installer is queued in auto-update.json for the next launch.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowPostponeButton))]
    [NotifyPropertyChangedFor(nameof(ShowUpdateBadge))]
    private bool _isAutoInstallPending;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowPostponeButton))]
    private bool _isAutoInstallPostponed;
    /// <summary>The small "new" dot on About's What's new button: this version's notes haven't
    /// been opened since an update (SettingsViewModel.WhatsNew.cs keeps it).</summary>
    [ObservableProperty] private bool _showWhatsNew;

    /// <summary>False for Scoop / portable / read-only copies and Debug builds: the toggle is hidden.</summary>
    public bool CanAutoUpdate => UpdateService.AutoMode != AutoUpdateMode.Off;
    public bool AutoUpdateInstallsAtLaunch => UpdateService.AutoMode == AutoUpdateMode.InstallAtLaunch;

    /// <summary>The status line for a downloaded, queued update.</summary>
    private string QueuedUpdateText(string tag) => AutoUpdateInstallsAtLaunch
        ? Loc.T("Settings.UpdateInstallsAtLaunch", tag)
        : Loc.T("Settings.UpdateDownloadedClickInstall", tag);
    public bool AutoUpdateDownloadOnly => UpdateService.AutoMode == AutoUpdateMode.DownloadOnly;
    public bool ShowPostponeButton => IsReadyToInstall && IsAutoInstallPending && !IsAutoInstallPostponed && AutoUpdateInstallsAtLaunch;
    private bool AutoUpdateActive => AutoInstallUpdates && CanAutoUpdate;
    /// <summary>Sidebar / About badge: an update to act on, including a macOS background download
    /// that still waits for Install &amp; Restart (it clears IsUpdateAvailable when it starts).</summary>
    public bool ShowUpdateBadge => IsUpdateAvailable || (IsReadyToInstall && IsAutoInstallPending && AutoUpdateDownloadOnly);
    /// <summary>A verified download may be queued: auto-update is on and the release is on the chosen channel.</summary>
    private bool MayQueue(UpdateInfo update) => AutoUpdateActive && (IncludePrereleaseUpdates || !update.IsPrerelease);

    /// <summary>Hidden while downloading too: the download pill takes its place (and a Check
    /// there used to cancel the download through the shared token).</summary>
    public bool ShowCheckForUpdatesButton => !IsUpdateAvailable && !IsReadyToInstall && !IsDownloadingUpdate;

    /// <summary>Label for the Check-for-Updates pill, reflecting progress/result inline:
    /// "Checking..." while polling, "Up to date" once a check found nothing newer,
    /// otherwise (not checked yet / check failed) a neutral "Check for updates" —
    /// "Update" is reserved for the pill that appears when a newer release exists.</summary>
    public string CheckForUpdatesButtonText =>
        IsCheckingForUpdate ? Loc.T("Settings.Checking")
        : IsUpToDate ? Loc.T("Settings.UpToDate")
        : Loc.T("Settings.CheckForUpdates");

    /// <summary>Label for the update-available buttons, naming the target version
    /// when known (e.g. "Update to 1.2.8").</summary>
    public string UpdateButtonText => string.IsNullOrEmpty(LatestVersionTag)
        ? Loc.T("Settings.UpdateAvailable")
        : Loc.T("Settings.UpdateTo", LatestVersionTag.TrimStart('v', 'V'));

    /// <summary>True when this copy can update itself via the bundled installer
    /// (Inno install on Windows, or any non-Windows build). False for Scoop /
    /// portable copies, which update through their own channel.</summary>
    public bool CanInstallInApp => UpdateService.SupportsInAppUpdate;

    /// <summary>Shows the in-app "Update available" (download &amp; install) button.</summary>
    public bool ShowInAppUpdateButton => IsUpdateAvailable && CanInstallInApp;

    /// <summary>Shows the "Update available" button that opens GitHub for Scoop /
    /// portable copies, which can't safely use the in-app installer.</summary>
    public bool ShowManualUpdateButton =>
        IsUpdateAvailable && !CanInstallInApp && UpdateService.Source != InstallSource.Store;

    /// <summary>Manager-specific update guidance for Scoop / portable copies
    /// (e.g. "Update with: scoop update noctis"); null for in-app-updatable builds.</summary>
    public string? ExternalUpdateHint => UpdateService.ExternalUpdateHint;

    // ── Events ──

    /// <summary>Fires when the theme changes so the App can update. Payload is the theme key.</summary>
    public event EventHandler<string>? ThemeChanged;

    /// <summary>Fires when the Liquid Glass appearance toggle changes so the main window
    /// can switch its transparency hint, acrylic backdrop and surface brushes.</summary>
    public event EventHandler<bool>? LiquidGlassChanged;

    /// <summary>Fires when "Keep sidebar expanded" changes so the main window can pin the
    /// sidebar open (or collapse it back to the icon rail) immediately.</summary>
    public event EventHandler<bool>? SidebarAlwaysExpandedChanged;

    /// <summary>Fires after a full settings reset so the shell can reload playlists, etc.</summary>
    public event EventHandler? SettingsReset;

    /// <summary>Fires once the persisted list view state (Songs sort/filter, Albums sort)
    /// has been read from disk, so the library view models can adopt it. They are built
    /// during startup, before the settings load completes.</summary>
    public event EventHandler? ViewStateLoaded;

    /// <summary>Fires when a media folder is added or removed so the Folders view can rebuild its tree.</summary>
    public event EventHandler? MusicFoldersChanged;

    /// <summary>Raised when the user asks to open the full standalone Statistics page
    /// from the Settings → Statistics tab. The shell closes the modal and navigates.</summary>
    public event EventHandler? OpenStatisticsRequested;

    /// <summary>Raised when the user asks for the listening story from the Settings › Statistics
    /// tab. The shell closes the modal and opens the story for this year.</summary>
    public event EventHandler? OpenRecapRequested;

    public SettingsViewModel(IPersistenceService persistence, ILibraryService library, IPlayHistoryService playHistory,
        IMediaServerService? mediaServer = null, ShortcutService? shortcuts = null)
    {
        _persistence = persistence;
        _library = library;
        _playHistory = playHistory;
        _mediaServer = mediaServer;
        _settings = new AppSettings();
        MusicFolders.CollectionChanged += (_, _) => SyncLyricsMusicRoots();
        // Rebindable keys live in the shared service (MainWindow matches against it); the
        // view-model only owns persistence. Saved through the same debounce as every toggle.
        ShortcutService = shortcuts ?? new ShortcutService();
        ShortcutService.Changed += (_, _) => { if (_settingsLoaded) QueueSettingsSave(); };
        HookIntegrationTiles();
        HookAccountTiles();
        Shortcuts = new ShortcutsSettingsViewModel(ShortcutService);
        RefreshFlowingStyleOptions();

        _library.ScanProgress += (_, count) =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                ScanProgress = count;
                ScanStatusText = Loc.T("Settings.ScanningLibraryCount", count);
                // A scan Settings didn't start (Scan on Startup, the folder watcher) never
                // reaches RunScanCoreAsync's closing status, so its count stayed up for the
                // rest of the session.
                if (!IsScanning)
                    _ = ClearExternalScanStatusWhenDoneAsync();
            });
        };

        // The library drops a configured root when it's gone from disk and contributes no
        // tracks. It now says so directly: this used to hang off LibraryUpdated and do a
        // full LoadSettingsAsync (file read + JSON parse + DPAPI unprotect) just to compare
        // the folder set — on every scan, drop-import, removal and metadata write.
        // A scan that finds a configured folder missing (drive offline, letter changed
        // after a partition change, share down) keeps the old library on purpose — but
        // it used to finish with "N tracks found." as if nothing were wrong, so a user
        // pressing Refresh to fix silent playback learned nothing. Remember the roots;
        // RunScanCoreAsync turns them into the status line once ScanAsync returns.
        _library.ScanAborted += (_, roots) => _scanAbortedRoots = roots;
        _library.FoldersHeldBack += (_, roots) => _scanHeldBackRoots = roots;
        // Skip songs you already have: a Settings scan says how many at its end; a scan or import
        // started elsewhere (on start, the folder watcher, a drop) says it on its own.
        _library.KnownSongsSkipped += (_, count) =>
        {
            Interlocked.Add(ref _skippedKnownSongs, count);
            Dispatcher.UIThread.Post(() =>
            {
                if (IsScanning) return;
                var skipped = Interlocked.Exchange(ref _skippedKnownSongs, 0);
                if (skipped > 0) SetScanStatus(SkippedKnownSongsText(skipped));
            });
        };

        // GitHub #190: songs grouped after a later scan are written in the background; the
        // status line says so, and how many files could not be saved.
        _library.AlbumGroupingWritten += (_, result) => Dispatcher.UIThread.Post(() => ReportAlbumGroupingWrite(result));

        // Hiding/showing a folder (Folders view) republishes the library; the list is in
        // memory, so this is a cheap compare on every other LibraryUpdated.
        SyncHiddenLibraryFolders();
        _library.LibraryUpdated += (_, _) => Dispatcher.UIThread.Post(() => UiStallWatchdog.Time("SettingsHiddenFolders", SyncHiddenLibraryFolders));

        _library.MusicFoldersChanged += (_, folders) =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                var updated = new HashSet<string>(folders, StringComparer.OrdinalIgnoreCase);
                var displayed = new HashSet<string>(MusicFolders, StringComparer.OrdinalIgnoreCase);
                if (updated.SetEquals(displayed)) return;

                MusicFolders.Clear();
                foreach (var folder in folders)
                    MusicFolders.Add(folder);
                _settings.MusicFolders = folders;
                OnPropertyChanged(nameof(MediaFolderDisplay));
            });
        };

        // Keep the Developer Mode log view live while it's visible. Coalesced: every
        // write used to queue its own re-join of the whole 500-line ring (a large string
        // per log line, often LOH-sized), so a burst of playback warnings — themselves
        // mirrored here in dev mode — piled N full rebuilds onto the UI thread.
        DebugLog.Changed += () =>
        {
            if (Interlocked.Exchange(ref _devLogRefreshQueued, 1) == 1) return;
            try
            {
                Dispatcher.UIThread.Post(() =>
                {
                    Volatile.Write(ref _devLogRefreshQueued, 0);
                    // Only while the pane can be seen (Advanced, Settings open); its tab
                    // showing makes it current (RefreshTabData).
                    if (DeveloperMode && SelectedSettingsTab == TabAdvanced && SafeIsSettingsShown())
                        DevLogText = ComposeDevLogPaneText();
                }, DispatcherPriority.Background);
            }
            catch
            {
                // Nothing was queued: let the next write try again instead of leaving the
                // log view stuck. (DebugLog contains the exception itself.)
                Volatile.Write(ref _devLogRefreshQueued, 0);
                throw;
            }
        };

        if (Avalonia.Application.Current is Noctis.App app)
        {
            app.CustomThemeResolver = id =>
            {
                var t = CustomThemes.FirstOrDefault(x => x.Id == id);
                if (t == null) return null;
                return new CustomThemeDefinition
                {
                    Id = t.Id,
                    Name = t.Name,
                    BaseMode = t.BaseMode,
                    MainBackgroundHex = t.MainHex,
                    SidebarBackgroundHex = t.SidebarHex,
                    AccentHex = t.AccentHex,
                };
            };
            app.PackThemeResolver = key => Plugins?.Content.FindTheme(key);
        }

        // Read once up front: filled in on the first Advanced visit instead, the path's change
        // notification retook the blurred snapshot under the sheet on a plain tab switch.
        try { RefreshDataFolderState(); }
        catch (Exception ex) { Debug.WriteLine($"[Settings] Data folder state: {ex.Message}"); }
    }

    /// <summary>Sets the audio player reference for applying audio settings.</summary>
    public void SetAudioPlayer(IAudioPlayer audioPlayer)
    {
        _audioPlayer = audioPlayer;
        OnPropertyChanged(nameof(HeadphoneSurroundNeedsRestart));
        OnPropertyChanged(nameof(MultichannelOutputNeedsRestart));
        RefreshChannelMixAvailability();
        // Only surface the output-mode status while Exclusive Mode is enabled (it
        // describes the exclusive/fell-back-to-shared state). When exclusive is off
        // the line stays hidden. This also prevents a flicker: toggling exclusive
        // OFF clears the status synchronously (card shrinks), and without this gate
        // the async "Shared output…" notice would immediately re-populate it (card
        // grows again) — a visible shrink-then-grow that jolted the toggle/text.
        audioPlayer.OutputModeChanged += (_, status) =>
        {
            // Output-path transitions (exclusive engaged, fell back to shared,
            // sink rebuilt after a device error) are exactly what an audio bug
            // report needs, and they are rare — log them all.
            DebugLog.Write("Audio", $"Output path: {status}");
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                ExclusiveAudioStatus = ExclusiveStatusFor(status);
                RefreshChannelMixAvailability();
            });
        };
        ApplyAudioSettings();
    }

    /// <summary>Sets the player reference for applying playback UI settings.</summary>
    public void SetPlayer(PlayerViewModel player)
    {
        _player = player;
        player.LocalMusicVideoOffsetChanged += OnLocalMusicVideoOffsetChanged;
        // The island's drag limit sizes the Player page width slider.
        player.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(PlayerViewModel.IslandAvailableWidth))
                OnPropertyChanged(nameof(PlaybackBarIslandSliderMaximum));
        };
        ApplyPlayerSettings();
        // A server started before the player was handed over gets its remote now.
        if (_noctisServer is { Remote: null } server) server.Remote = new PlayerServerRemote(player);
    }

    /// <summary>Sets the Discord presence service reference.</summary>
    public void SetDiscordPresence(IDiscordPresenceService discord) => _discord = discord;

    /// <summary>Sets the loon client reference for Discord cover art.</summary>
    public void SetLoonClient(LoonClient loon) => _loon = loon;

    private DiscordArtworkPicker? _discordArtwork;

    /// <summary>Sets what picks the Discord card's picture (the cover or the animated cover).</summary>
    public void SetDiscordArtwork(DiscordArtworkPicker picker) => _discordArtwork = picker;

    /// <summary>Sets the Last.fm service reference.</summary>
    public void SetLastFm(ILastFmService lastFm)
    {
        _lastFm = lastFm;
        // A session restored from settings.json with no saved name (seen 11-03: key kept, name
        // empty) read "connected" with no ACCOUNT line; take the name the session check finds.
        lastFm.UsernameResolved += (_, name) => Dispatcher.UIThread.Post(() =>
        {
            if (!IsLastFmConnected || LastFmUsername == name) return;
            LastFmUsername = name;
            _ = SaveAsync();
        });
    }
    public void SetListenBrainz(IListenBrainzService listenBrainz) => _listenBrainz = listenBrainz;

    // ── TIDAL (playlist import sign-in) ───────────────────────
    private ITidalAuthService? _tidal;
    [ObservableProperty] private bool _isTidalConnected;
    [ObservableProperty] private bool _isTidalBusy;
    /// <summary>The tile only shows in builds that carry a TIDAL client id (settable for tests).</summary>
    public bool IsTidalAvailable
    {
        get => _isTidalAvailable;
        internal set => SetProperty(ref _isTidalAvailable, value);
    }
    private bool _isTidalAvailable = TidalOAuth.IsConfigured;

    public void SetTidal(ITidalAuthService tidal)
    {
        _tidal = tidal;
        IsTidalConnected = tidal.IsConnected;
    }

    [RelayCommand]
    private async Task ConnectTidal()
    {
        if (_tidal is null || IsTidalBusy) return;
        IsTidalBusy = true;
        using var cts = new CancellationTokenSource();
        _tidalLoginCts = cts;
        try { IsTidalConnected = await _tidal.LoginAsync(cts.Token); }
        catch (OperationCanceledException) { }
        finally
        {
            _tidalLoginCts = null;
            IsTidalBusy = false;
        }
    }

    [RelayCommand]
    private void DisconnectTidal()
    {
        _tidal?.Disconnect();
        IsTidalConnected = false;
    }

    public void SetUpdateService(UpdateService updateService) => _updateService = updateService;

    /// <summary>Loads settings from disk and populates the view.</summary>
    public async Task LoadAsync()
    {
        if (_settingsLoaded)
            return;

        _suspendSettingPersistence = true;
        try
        {
            _settings = await _persistence.LoadSettingsAsync();
            InitWhatsNewSeen();
            ShortcutService.Load(_settings);
            // Content packs (pure JSON) are read now, ahead of the full plugin load, so a pack
            // theme or language chosen last session applies from the first frame.
            Plugins?.PreloadContent();

            // Theme — with one-shot migration from the v1 schema where "Dark" denoted today's Gray.
            // Also collapse any prior "MidnightBlack" choice into "Dark" since the two themes
            // are now visually identical.
            var storedTheme = _settings.Theme;
            if (storedTheme == "Dark" && !_settings.ThemeV2Migrated)
            {
                storedTheme = "Gray";
                _settings.Theme = "Gray";
            }
            else if (storedTheme == "MidnightBlack")
            {
                storedTheme = "Dark";
                _settings.Theme = "Dark";
            }
            _settings.ThemeV2Migrated = true;

            _systemDarkTheme = SystemDarkThemes.Contains(_settings.SystemDarkTheme) ? _settings.SystemDarkTheme : "Gray";
            OnPropertyChanged(nameof(SystemDarkTheme));
            OnPropertyChanged(nameof(SelectedSystemDarkThemeOption));
            SetActiveThemeFlags(storedTheme);

            // Hydrate user-created themes.
            CustomThemes.Clear();
            foreach (var def in _settings.CustomThemes)
                CustomThemes.Add(MapDefToTile(def));

            // If active theme is Custom:<id>, mark the matching tile and clear built-in flags.
            if (storedTheme.StartsWith("Custom:", StringComparison.Ordinal))
            {
                var id = storedTheme.Substring("Custom:".Length);
                ActiveCustomThemeId = id;
                foreach (var t in CustomThemes) t.IsActive = t.Id == id;
                if (!CustomThemes.Any(t => t.Id == id))
                {
                    // Stale reference — fall back to Gray and persist.
                    ActiveCustomThemeId = null;
                    SetActiveThemeFlags("Gray");
                    _settings.Theme = "Gray";
                }
                else
                {
                    SetActiveThemeFlags("__Custom"); // clears all five built-in flags
                }
            }
            RestorePackTheme(storedTheme);

            // Profile
            ProfileName = _settings.ProfileName ?? string.Empty;
            ProfileAvatarPath = _settings.ProfileAvatarPath ?? string.Empty;

            // Accent colour
            ActiveAccentHex = string.IsNullOrWhiteSpace(_settings.AccentColorHex) ? "#E74856" : _settings.AccentColorHex;
            ActiveAccentName = string.IsNullOrWhiteSpace(_settings.AccentPresetName) ? "Crimson" : _settings.AccentPresetName;
            _accentBeforeCustomThemeHex = _settings.AccentBeforeCustomThemeHex;
            _accentBeforeCustomThemeName = _settings.AccentBeforeCustomThemeName;
            CustomAccentHex = ActiveAccentHex;
            AccentFollowsArtwork = _settings.AccentFollowsArtwork;
            AccentTrackLinks = _settings.AccentTrackLinks;
            HighlightClickedSong = _settings.HighlightClickedSong;
            PlayingSongHighlight = NormalizePlayingHighlight(_settings.PlayingSongHighlight);
            TintWindowWithAccent = _settings.TintWindowWithAccent;
            Borders = BorderStrength.Normalize(_settings.Borders);
            AppIcon = AppIconService.Normalize(_settings.AppIcon);
            AppIconService.Apply(AppIcon); // also when it equals the field default (no change event)
            try
            {
                _suppressPickerSync = true;
                PickerColor = Avalonia.Media.Color.Parse(ActiveAccentHex);
            }
            catch { }
            finally { _suppressPickerSync = false; }
            RebuildAccentSwatches();

            ScanOnStartup = _settings.ScanOnStartup;
            WatchFoldersEnabled = _settings.WatchFoldersEnabled;
            HideSongsOnDisconnectedDrives = _settings.HideSongsOnDisconnectedDrives;
            SkipKnownSongs = _settings.SkipKnownSongs;
            InboxEnabled = _settings.InboxEnabled;
            UseEmbeddedArtwork = _settings.UseEmbeddedArtwork;
            OrganizePattern = _settings.OrganizePattern;
            OrganizeTargetRoot = _settings.OrganizeTargetRoot;
            IncludePrereleaseUpdates = _settings.IncludePrereleaseUpdates;
            AutoInstallUpdates = _settings.AutoInstallUpdates;
            DeveloperMode = _settings.DeveloperMode;

            // Playback
            MigrateTransitionSettings(_settings);
            PlayPauseFadeEnabled = _settings.PlayPauseFadeEnabled;
            PlayPauseFadeMs = Math.Clamp(_settings.PlayPauseFadeMs, 100, 2000);
            SkipSilenceEnabled = _settings.SkipSilenceEnabled;
            SkipSilenceThresholdDb = Math.Clamp(_settings.SkipSilenceThresholdDb, AppSettings.SkipSilenceThresholdMin, AppSettings.SkipSilenceThresholdMax);
            PlayCountThresholdPercent = AppSettings.SnapPlayCountThreshold(_settings.PlayCountThresholdPercent);
            ImportDroppedMedia = _settings.ImportDroppedMedia;
            PlaylistShowAlbumHeaders = _settings.PlaylistShowAlbumHeaders;
            PlaylistShowNewBadge = _settings.PlaylistShowNewBadge;
            PlaylistNewBadgeDays = AppSettings.SnapPlaylistNewBadgeDays(_settings.PlaylistNewBadgeDays);
            PlaylistShowAddedColumn = _settings.PlaylistShowAddedColumn;
            PlaylistShowFavoriteColumn = _settings.PlaylistShowFavoriteColumn;
            AlbumShowSongHearts = _settings.AlbumShowSongHearts;
            AlbumShowMissingSongs = _settings.AlbumShowMissingSongs;
            CrossfadeDuration = Math.Clamp(_settings.CrossfadeDuration, 1, 12);
            SongTransitionsEnabled = _settings.SongTransitionsEnabled;
            TransitionStyle = string.IsNullOrWhiteSpace(_settings.TransitionStyle) ? "Crossfade" : _settings.TransitionStyle;
            SongTransitionStrength = string.IsNullOrWhiteSpace(_settings.SongTransitionStrength) ? "Balanced" : _settings.SongTransitionStrength;
            SongTransitionBeatMatch = _settings.SongTransitionBeatMatch;
            OnPropertyChanged(nameof(IsCrossfadeStyle));
            OnPropertyChanged(nameof(IsAutoMixStyle));
            SoundCheckEnabled = _settings.SoundCheckEnabled;
            TrackTitleMarqueeEnabled = _settings.TrackTitleMarqueeEnabled;
            ArtistMarqueeEnabled = _settings.ArtistMarqueeEnabled;
            CoverFlowMarqueeEnabled = _settings.CoverFlowMarqueeEnabled;
            CoverFlowArtistMarqueeEnabled = _settings.CoverFlowArtistMarqueeEnabled;
            CoverFlowAlbumMarqueeEnabled = _settings.CoverFlowAlbumMarqueeEnabled;
            LyricsTitleMarqueeEnabled = _settings.LyricsTitleMarqueeEnabled;
            LyricsArtistMarqueeEnabled = _settings.LyricsArtistMarqueeEnabled;
            MiniPlayerTitleMarqueeEnabled = _settings.MiniPlayerTitleMarqueeEnabled;
            MiniPlayerAlbumMarqueeEnabled = _settings.MiniPlayerAlbumMarqueeEnabled;
            EnableAnimatedCovers = _settings.EnableAnimatedCovers;
            ArtworkViewerAnimated = _settings.ArtworkViewerAnimated;
            AlbumPageTintEnabled = _settings.AlbumPageTintEnabled;
            AlbumPageTintStrength = Math.Clamp(_settings.AlbumPageTintStrength, 0, 100);
            AlbumPageTintWholePage = _settings.AlbumPageTintWholePage;
            AlbumPageTintWholeWindow = _settings.AlbumPageTintWholeWindow;
            // Round-trip through Parse so a stale/unknown file value normalizes to "Cover".
            NowPlayingArtworkStyle = ArtworkMediums.Parse(_settings.NowPlayingArtworkStyle).ToString();
            DiscScratching = _settings.DiscScratching;
            CoverFlowLayout = CoverFlowLayouts.Parse(_settings.CoverFlowLayout).ToString();
            CoverFlowSource = CoverFlowSources.Parse(_settings.CoverFlowSource).ToString();
            MiniPlayerStyle = MiniPlayerStyles.Parse(_settings.MiniPlayerStyle).ToString();
            PlaybackBarShowSkipButtons = _settings.PlaybackBarShowSkipButtons;
            PlaybackBarSkipSeconds = _settings.PlaybackBarSkipSeconds;
            PlaybackBarShowPlaybackSpeed = _settings.PlaybackBarShowPlaybackSpeed;
            PlaybackBarShowSleepTimer = _settings.PlaybackBarShowSleepTimer;
            PlaybackBarShowShuffle = _settings.PlaybackBarShowShuffle;
            PlaybackBarShowEqualizer = _settings.PlaybackBarShowEqualizer;
            PlaybackBarShowRepeat = _settings.PlaybackBarShowRepeat;
            PlaybackBarShowFavorite = _settings.PlaybackBarShowFavorite;
            PlaybackBarShowMiniPlayer = _settings.PlaybackBarShowMiniPlayer;
            PlaybackBarShowLyrics = _settings.PlaybackBarShowLyrics;
            PlaybackBarArtworkClick = IslandArtworkClicks.Parse(_settings.PlaybackBarArtworkClick).ToString();
            PlaybackBarShowTrash = _settings.PlaybackBarShowTrash;
            PlaybackBarTrashFolder = _settings.PlaybackBarTrashFolder ?? string.Empty;
            PlaybackBarShowQuickPlaylist = _settings.PlaybackBarShowQuickPlaylist;
            PlaybackBarShowChapters = _settings.PlaybackBarShowChapters;
            PlaybackBarShowStop = _settings.PlaybackBarShowStop;
            PlaybackBarStopOnlyInExclusiveMode = _settings.PlaybackBarStopOnlyInExclusiveMode;
            SetQuickPlaylistSlots(_settings.PlaybackBarQuickPlaylistIds);
            PlaybackBarShowIdlePill = _settings.PlaybackBarShowIdlePill;
            PlaybackBarShowTime = _settings.PlaybackBarShowTime;
            PlaybackBarTimeShowsTotal = _settings.PlaybackBarTimeShowsTotal;
            PlaybackBarInlineVolume = _settings.PlaybackBarInlineVolume;
            PlaybackBarSpreadControls = _settings.PlaybackBarSpreadControls;
            WaveformSeekBarEnabled = _settings.WaveformSeekBarEnabled;
            LyricsWaveformSeekBarEnabled = _settings.LyricsWaveformSeekBarEnabled;
            PlaybackBarIslandWidth = _settings.PlaybackBarWidth;
            LyricsFlowingLightEnabled = _settings.LyricsFlowingLightEnabled;
            LyricsFlowingStyle = FlowingStyles.Normalize(_settings.LyricsFlowingStyle);
            LyricsKawarpWarp = Math.Clamp(_settings.LyricsKawarpWarp, 0, 3);
            LyricsKawarpBlur = Math.Clamp(_settings.LyricsKawarpBlur, 1, 16);
            LyricsDriftMovement = Math.Clamp(_settings.LyricsDriftMovement, 0, 300);
            LyricsDriftSaturation = Math.Clamp(_settings.LyricsDriftSaturation, 0, 200);
            LyricsDriftBlur = Math.Clamp(_settings.LyricsDriftBlur, 0, 200);
            LyricsVisualizerEnabled = _settings.LyricsVisualizerEnabled;
            LyricsVisualizerStyle = _settings.LyricsVisualizerStyle;
            LyricsVisualizerArtworkColor = _settings.LyricsVisualizerArtworkColor;
            LyricsVisualizerFullSpectrum = _settings.LyricsVisualizerFullSpectrum;
            LanguageOptions = BuildLanguageOptions(PackContent); // pack languages were preloaded above
            LanguageChoice = LanguageOptions.FirstOrDefault(o => o.Code == (_settings.Language ?? string.Empty)) ?? LanguageOptions[0];
            LyricsBackgroundMediaPath = File.Exists(_settings.LyricsBackgroundMediaPath)
                ? _settings.LyricsBackgroundMediaPath
                : string.Empty;
            LyricsBackgroundMediaOn = _settings.LyricsBackgroundMediaOn;
            _lyricsBackgroundOverrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, path) in _settings.LyricsBackgroundMediaOverrides ?? new Dictionary<string, string>())
                if (!string.IsNullOrEmpty(path) && File.Exists(path)) _lyricsBackgroundOverrides[key] = path;
            _lyricsBackgroundSyncModes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, mode) in _settings.LyricsBackgroundSyncModes ?? new Dictionary<string, string>())
                if (LyricsVideoSync.ParseMode(mode) != null) _lyricsBackgroundSyncModes[key] = mode;
            _localMusicVideoOffsets = new Dictionary<string, LocalMusicVideoOffset>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, local) in _settings.LocalMusicVideoOffsets ?? new Dictionary<string, LocalMusicVideoOffset>())
                if (local is { OffsetMs: not 0, Clip.Length: > 0 }) _localMusicVideoOffsets[key] = local;
            _scrobbleExclusions = new HashSet<string>(
                (_settings.ScrobbleExcludedKeys ?? new List<string>()).Where(k => !string.IsNullOrWhiteSpace(k)),
                StringComparer.OrdinalIgnoreCase);
            LyricsBackgroundPausesWithPlayback = _settings.LyricsBackgroundPausesWithPlayback;
            LyricsBackgroundPreloadsVideo = _settings.LyricsBackgroundPreloadsVideo;
            MusicVideosEnabled = _settings.MusicVideosEnabled;
            MusicVideoRoundedCorners = _settings.MusicVideoRoundedCorners;
            MusicVideoUseVideoAudio = _settings.MusicVideoUseVideoAudio;
            MusicVideoAsBackground = _settings.MusicVideoAsBackground;
            MusicVideoAutoFind = _settings.MusicVideoAutoFind;
            MusicVideoUseBrowserCookies = _settings.MusicVideoUseBrowserCookies;
            MusicVideoCookieBrowserName = CookieBrowserNameFor(_settings.MusicVideoCookiesBrowser);
            MusicVideoQuality = MusicVideoQualities.Normalize(_settings.MusicVideoQuality);
            MusicVideoCookiesProfile = _settings.MusicVideoCookiesProfile ?? string.Empty;
            MusicVideoPauseInBackground = _settings.MusicVideoPauseInBackground;
            MusicVideoOnlySaved = _settings.MusicVideoOnlySaved;
            LyricsFullScreenFocusEnabled = _settings.LyricsFullScreenFocusEnabled;
            LyricsFullScreenHideIsland = _settings.LyricsFullScreenHideIsland;
            FullScreenHideIdlePointer = _settings.FullScreenHideIdlePointer;
            LyricsMinLineOpacity = Math.Clamp(_settings.LyricsMinLineOpacity, 0, 60);
            LyricsJoinSplitWords = _settings.LyricsJoinSplitWords;
            LyricsGlowAndLift = _settings.LyricsGlowAndLift;
            LyricsRenderer = _settings.LyricsRenderer ?? "";
            LyricsCenterWhenNoLyrics = _settings.LyricsCenterWhenNoLyrics;
            LyricsAutoReturnToLine = _settings.LyricsAutoReturnToLine;
            // Open before Docked: MainWindowViewModel opens the panel when Docked comes on with it.
            LyricsPanelOpen = _settings.LyricsPanelOpen;
            LyricsPanelDocked = _settings.LyricsPanelDocked;
            LyricsPanelWidth = LyricsPanelMetrics.Clamp(_settings.LyricsPanelWidth);
            LyricsPageHideLyrics = _settings.LyricsPageHideLyrics;
            LyricsBackgroundBehindSidebar = _settings.LyricsBackgroundBehindSidebar || !_settings.LyricsBehindSidebarDefaultApplied;
            LyricsPanelPlainBackground = _settings.LyricsPanelPlainBackground;
            LyricsSaveTarget = LyricsSaveOptions.ParseTarget(_settings.LyricsSaveTarget).ToString();
            LyricsFolder = _settings.LyricsFolder ?? string.Empty;
            LyricsLocationMode = _settings.LyricsLocationMode ?? nameof(Services.LyricsLocationMode.Beside);
            LyricsSubfolderName = _settings.LyricsSubfolderName ?? LyricsSidecarLocator.DefaultSubfolderName;
            SyncLyricsLocator();
            LyricsAutoDownload = _settings.LyricsAutoDownload;
            LyricsPreferredType = LyricsSaveOptions.ParsePreferredType(_settings.LyricsPreferredType).ToString();
            LyricsUpgradePlain = _settings.LyricsUpgradePlain;
            LyricsUpgradeLineSynced = _settings.LyricsUpgradeLineSynced;
            LyricsAutoFindNew = _settings.LyricsAutoFindNew;
            LyricsAutoFindLibrary = _settings.LyricsAutoFindLibrary;
            LyricsShowTranslations = _settings.LyricsShowTranslations;
            LyricsShowRomanization = _settings.LyricsShowRomanization;
            LyricsShowBackgroundVocals = _settings.LyricsShowBackgroundVocals;
            MinimizeToTray = _settings.MinimizeToTray;
            CloseToTray = _settings.CloseToTray;
            // Reflect the real OS autostart state (not an AppSettings copy) so the
            // toggle matches reality even if changed via Task Manager / Login Items.
            LaunchAtStartup = Helpers.StartupHelper.IsEnabled();
            StartMinimizedToTray = _settings.StartMinimizedToTray;
            OpenInFullScreen = _settings.OpenInFullScreen;
            RestoreLastTrackOnStartup = _settings.RestoreLastTrackOnStartup;
            WebRemoteEnabled = _settings.WebRemoteEnabled;
            LocalApiEnabled = _settings.LocalApiEnabled;
            NoctisServerPort = _settings.NoctisServerPort;
            NoctisServerPublicAddress = PublicServerAddress.TryNormalize(_settings.NoctisServerPublicUrl, out var publicUrl)
                ? PublicServerAddress.ToCompact(publicUrl) : string.Empty;
            NoctisServerEnabled = AccountFeatures.Enabled && _settings.NoctisServerEnabled;
            LoadServerUsersAtStartup();
            ShowArtworkColumn = _settings.ShowArtworkColumn;
            ShowGenreColumn = _settings.ShowGenreColumn;
            ShowRatingColumn = _settings.ShowRatingColumn;
            ShowStarRatings = _settings.ShowStarRatings;
            ShowBpmColumn = _settings.ShowBpmColumn;
            ShowBitrateColumn = _settings.ShowBitrateColumn;
            ShowSampleRateColumn = _settings.ShowSampleRateColumn;
            ShowTimeColumn = _settings.ShowTimeColumn;
            ShowArtistColumn = _settings.ShowArtistColumn;
            ShowAlbumColumn = _settings.ShowAlbumColumn;
            ShowFavoritesColumn = _settings.ShowFavoritesColumn;
            ShowPlaysColumn = _settings.ShowPlaysColumn;
            ShowYearColumn = _settings.ShowYearColumn;
            ShowAlbumArtistColumn = _settings.ShowAlbumArtistColumn;
            ShowComposerColumn = _settings.ShowComposerColumn;
            ShowFormatColumn = _settings.ShowFormatColumn;
            ShowDateAddedColumn = _settings.ShowDateAddedColumn;
            ShowReplayGainColumn = _settings.ShowReplayGainColumn;
            SongsColumnOrder = _settings.SongsColumnOrder ?? string.Empty;
            SongsColumnWidths = _settings.SongsColumnWidths ?? string.Empty;
            ArtistListColumnOrder = _settings.ArtistListColumnOrder ?? string.Empty;
            ArtistListColumnWidths = _settings.ArtistListColumnWidths ?? string.Empty;
            ArtistListHiddenColumns = _settings.ArtistListHiddenColumns ?? string.Empty;
            SongsSortColumn = _settings.SongsSortColumn;
            SongsSortAscending = _settings.SongsSortAscending;
            SongsShowOnlyFavorites = _settings.SongsShowOnlyFavorites;
            AlbumSortMode = _settings.AlbumSortMode;
            AlbumViewMode = _settings.AlbumViewMode;
            ArtistAlbumsViewMode = _settings.ArtistAlbumsViewMode;
            ArtistSinglesViewMode = _settings.ArtistSinglesViewMode;
            ArtistLiveViewMode = _settings.ArtistLiveViewMode;
            AlbumCarouselStyle = _settings.AlbumCarouselStyle;
            AlbumCarouselGlow = _settings.AlbumCarouselGlow;
            _albumCarouselStyleOverrides = new Dictionary<string, string>(
                _settings.AlbumCarouselStyleOverrides ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase);
            AlbumCarouselStyleOverrides.RaiseChanged();
            AlbumSortAscending = _settings.AlbumSortAscending;
            AlbumSortNewestFirst = _settings.AlbumSortNewestFirst;
            AlbumReleaseTypeFilter = _settings.AlbumReleaseTypeFilter;
            ArtistSortMode = _settings.ArtistSortMode;
            ArtistSortAscending = _settings.ArtistSortAscending;
            ArtistViewMode = _settings.ArtistViewMode;
            GenreSortMode = _settings.GenreSortMode;
            GenreSortAscending = _settings.GenreSortAscending;
            GenreViewMode = _settings.GenreViewMode;
            HideSmallArtists = _settings.HideSmallArtists;
            SmallArtistMinSongs = _settings.SmallArtistMinSongs;
            FoldersSortMode = _settings.FoldersSortMode;
            PlaylistsSortMode = Helpers.PlaylistOrder.Normalize(_settings.PlaylistsSortMode);
            ArtistReleaseSortMode = _settings.ArtistReleaseSortMode;
            ArtistSongSortMode = _settings.ArtistSongSortMode;
            ArtistSimilarExpanded = _settings.ArtistSimilarExpanded;
            ArtistOverviewShowAllReleases = _settings.ArtistOverviewShowAllReleases;
            AlbumOtherVersionsExpanded = _settings.AlbumOtherVersionsExpanded;
            AlbumMoreByExpanded = _settings.AlbumMoreByExpanded;
            HomeShowHeavyRotation = _settings.HomeShowHeavyRotation;
            HomeSectionOrder = HomeSections.NormalizeOrder(_settings.HomeSectionOrder);
            HomeHiddenSections = HomeSections.NormalizeHidden(_settings.HomeHiddenSections);
            HomeMostPlayedCount = AppSettings.SnapHomeMostPlayedCount(_settings.HomeMostPlayedCount);
            PlaybackBarBackgroundOpacity = Math.Clamp(_settings.PlaybackBarBackgroundOpacity, 0, 1);
            BackgroundBlurAmount = Math.Clamp(_settings.BackgroundBlurAmount, 0, 1);
            Noctis.Controls.BackdropSnapshot.BlurRadius = BackdropRadiusFor(BackgroundBlurAmount);
            UiScalePercent = AppSettings.SnapUiScale(_settings.UiScalePercent);
            TitleBarStyle = TitleBarStyleSettings.Parse(_settings.TitleBarStyle).ToString();
            PlaybackBarTrackBoxOpacity = Math.Clamp(_settings.PlaybackBarTrackBoxOpacity, 0, 1);
            MiniPlayerBackgroundOpacity = Math.Clamp(_settings.MiniPlayerBackgroundOpacity, 0, 1);
            MiniPlayerFrostedBackground = _settings.MiniPlayerFrostedBackground;
            MiniPlayerScaleControls = _settings.MiniPlayerScaleControls;
            AlbumTileSizeAuto = _settings.AlbumTileSizeAuto;
            AlbumGridMasonry = _settings.AlbumGridMasonry;
            AlbumGridWideSpacing = _settings.AlbumGridWideSpacing;
            ShowAlbumSongCount = _settings.ShowAlbumSongCount;
            AlbumHoverZoom = _settings.AlbumHoverZoom;
            AlbumTileTargetSize = Math.Clamp(_settings.AlbumTileTargetSize,
                Helpers.AlbumGridMetrics.MinTargetSize, Helpers.AlbumGridMetrics.MaxTargetSize);
            SidebarHoverExpand = _settings.SidebarHoverExpand;
            SidebarAlwaysExpanded = _settings.SidebarAlwaysExpanded;
            SidebarExpandedWidth = SidebarWidthMetrics.Clamp(_settings.SidebarExpandedWidth);
            SidebarAutoHide = _settings.SidebarAutoHide;
            NewPlaylistsAtTop = _settings.NewPlaylistsAtTop;
            RemoveEmptyPlaylistFolders = _settings.RemoveEmptyPlaylistFolders;
            LoadSidebarLayout(_settings);
            LiquidGlassEnabled = _settings.LiquidGlassEnabled;
            TaskbarProgressEnabled = _settings.TaskbarProgressEnabled;
            TaskbarMediaControlsEnabled = _settings.TaskbarMediaControlsEnabled;
            RefreshFileAssociationState();
            CollapseAlbumEditions = _settings.CollapseAlbumEditions;
            AlbumGroupingEnabled = _settings.AlbumGroupingEnabled;
            AlbumGroupingWriteTags = _settings.AlbumGroupingWriteTags;
            MergeFeaturedFromTitles = _settings.MergeFeaturedFromTitles;
            ShowArtistsAsTagged = _settings.ShowArtistsAsTagged;
            ArtistGroupMode = ArtistGroupModes.Parse(_settings.ArtistGroupMode).ToString();
            ReplaceArtistTagSeparators(_settings.ArtistTagSeparators);
            ReplaceArtistProtectedNames(_settings.ArtistProtectedNames ?? ArtistCredit.DefaultProtectedNames.ToList());
            ReplaceGenreTagSeparators(_settings.GenreTagSeparators ?? GenreSeparators.Defaults.ToList());
            LoadGenreRules(_settings);
            IgnoreLeadingWordsInArtistSort = _settings.IgnoreLeadingWordsInArtistSort;
            ReplaceArtistSortIgnoredWords(_settings.ArtistSortIgnoredWords);

            // Lyrics providers
            LrcLibEnabled = _settings.LrcLibEnabled;

            // Metadata providers
            DeezerEnabled = _settings.DeezerEnabled;
            MusicBrainzEnabled = _settings.MusicBrainzEnabled;
            FfmpegPath = _settings.FfmpegPath;
            RefreshFfmpegStatus();
            ExternalOpenAppPath = _settings.ExternalOpenAppPath;
            ReplayGainMode = string.IsNullOrEmpty(_settings.ReplayGainMode) ? "Off" : _settings.ReplayGainMode;
            // The ±12 dB bounds were UI-only (SettingsView.axaml PreampSlider), so a
            // hand-edited or corrupt settings.json rendered a nonsense value on the slider.
            ReplayGainPreampDb = Math.Clamp(_settings.ReplayGainPreampDb, -12, 12);
            ReplayGainEnabled = !string.Equals(ReplayGainMode, "Off", StringComparison.OrdinalIgnoreCase);
            GaplessPlaybackEnabled = _settings.GaplessPlaybackEnabled;
            AutoplayEnabled = _settings.AutoplayEnabled;
            KeepPlayedInQueue = _settings.KeepPlayedInQueue;
            KeepShuffleOn = _settings.KeepShuffleOn;
            PreviousRestartsSong = _settings.PreviousRestartsSong;
            ShowPlaySource = _settings.ShowPlaySource;
            TitleOpensPlaySource = _settings.TitleOpensPlaySource;
            RemoveMissingFromQueue = _settings.RemoveMissingFromQueue;
            var queueRows = QueueRowLayout.FromSettings(_settings);
            QueueRowLine1 = queueRows.Line1.ToString();
            QueueRowLine1Extra = queueRows.Line1Extra.ToString();
            QueueRowLine2 = queueRows.Line2.ToString();
            QueueRowLine2Extra = queueRows.Line2Extra.ToString();
            QueueRowRight = queueRows.Right.ToString();
            QueuePanelWidth = QueuePanelMetrics.Clamp(_settings.QueuePanelWidth);
            AllowExplicitContent = _settings.AllowExplicitContent;
            BpmKeyAnalysisEnabled = _settings.BpmKeyAnalysisEnabled;
            WriteAnalysisToTags = _settings.WriteAnalysisToTags;
            AutoReplayGainScanEnabled = _settings.AutoReplayGainScanEnabled;
            ExclusiveAudioEnabled = _settings.ExclusiveAudioEnabled && IsExclusiveAudioSupported;
            // The pin was already applied at player construction (Program.cs reads it
            // before the player exists); this only builds the picker's option list.
            RebuildOutputDeviceOptions(IsOutputDeviceSupported ? _settings.AudioOutputDeviceId : "");
            NetEaseEnabled = _settings.NetEaseEnabled;
            MusixmatchEnabled = _settings.MusixmatchEnabled;
            KugouEnabled = _settings.KugouEnabled;
            LrcRedEnabled = _settings.LrcRedEnabled;
            UnisonEnabled = _settings.UnisonEnabled;
            LrcMuxEnabled = _settings.LrcMuxEnabled;
            GeniusEnabled = _settings.GeniusEnabled;
            YouTubeMusicLyricsEnabled = _settings.YouTubeMusicLyricsEnabled;
            LoadFeatureSettings();
            LoadBuiltInFeatureSettings();

            // Equalizer
            _suppressEqNotify = true;
            EqualizerEnabled = _settings.EqualizerEnabled;
            EqPreampDb = Math.Clamp(_settings.EqPreampDb, ParametricEqMath.EqPreampMinDb, ParametricEqMath.EqPreampMaxDb);
            LoadEqPresetLists(_settings);
            int loadedIdx = Math.Clamp(_settings.EqualizerPresetIndex + 1, 0, EqPresetNames.Length - 1);
            var loadedName = EqPresetNames[loadedIdx];
            if (FindUserEqPreset(_settings.SelectedUserEqPreset) is { } loadedUser)
            {
                loadedIdx = 0;
                loadedName = loadedUser.Name;
            }
            else if (_hiddenEqPresets.Contains(loadedName))
            {
                // Deleted while selected (or a hand-edited file): keep the stored curve as Custom.
                loadedIdx = 0;
                loadedName = EqPresetNames[0];
            }
            SelectedEqPresetIndex = loadedIdx;
            SelectedEqPresetName = loadedName;
            // Parametric bands are the source of truth; settings files written
            // before the parametric EQ migrate from the legacy 10-band gains.
            var loadedBands = _settings.ParametricEqBands is { Count: > 0 } pb
                ? pb
                : ParametricEqMath.FromGraphicBands(_settings.EqualizerBands);
            SetEqBands(loadedBands);
            _suppressEqNotify = false;

            // Music folders
            MusicFolders.Clear();
            foreach (var folder in _settings.MusicFolders)
                MusicFolders.Add(folder);
            FolderRules.Clear();
            foreach (var rule in _settings.FolderRules)
                FolderRules.Add(new FolderRule
                {
                    Path = rule.Path,
                    Include = rule.Include,
                    Enabled = rule.Enabled
                });
            OnPropertyChanged(nameof(MediaFolderDisplay));

            // Stats/storage are refreshed on navigation to Settings; library is not
            // loaded yet at this point, so calling them here would just report zeros.

            // Integrations
            DiscordRichPresenceEnabled = _settings.DiscordRichPresenceEnabled;
            DiscordShowAlbum = _settings.DiscordShowAlbum;
            DiscordShowWhenPaused = _settings.DiscordShowWhenPaused;
            DiscordAnimatedArtwork = _settings.DiscordAnimatedArtwork;
            DiscordSongInfoAsCardTitle = _settings.DiscordSongInfoAsCardTitle;
            DiscordStatusDisplay = DiscordPresenceOptions.ParseStatusDisplay(_settings.DiscordStatusDisplay).ToString();
            LastFmScrobblingEnabled = _settings.LastFmScrobblingEnabled;
            LastFmUsername = _settings.LastFmUsername;
            LastFmTasteEnabled = _settings.LastFmTasteEnabled;
            StatisticsSource = _settings.StatisticsSource ?? "Library";
            LoadPlayCountImportSettings(_settings);
            LoadBackupSettings(_settings);
            LoadScrobbleRuleSettings(_settings);

            if (_lastFm != null && !string.IsNullOrEmpty(_settings.LastFmSessionKey))
            {
                _lastFm.Configure(_settings.LastFmSessionKey);
                IsLastFmConnected = true;
            }

            // ListenBrainz
            ListenBrainzScrobblingEnabled = _settings.ListenBrainzScrobblingEnabled;
            ListenBrainzToken = _settings.ListenBrainzToken;
            ListenBrainzUsername = _settings.ListenBrainzUsername;
            ListenBrainzApiUrl = _settings.ListenBrainzApiUrl;
            _listenBrainz?.SetApiUrl(_settings.ListenBrainzApiUrl);
            if (_listenBrainz != null && !string.IsNullOrEmpty(_settings.ListenBrainzToken))
            {
                _listenBrainz.Configure(_settings.ListenBrainzToken);
                IsListenBrainzConnected = !string.IsNullOrEmpty(_settings.ListenBrainzUsername);
            }
            RefreshScrobbleNotes();

            // Media servers (GitHub #268: every stored Subsonic/Jellyfin connection, in
            // order). A settings file from a build with one server holds one such
            // connection, so it loads unchanged as the only entry. The credential
            // (Subsonic password / Jellyfin token) stays in the connection object only —
            // never surfaced back into the password box.
            MediaServers.Clear();
            foreach (var serverConnection in _settings.SourceConnections
                         .Where(c => c.Type is SourceType.Navidrome or SourceType.Jellyfin))
                MediaServers.Add(CreateMediaServerEntry(serverConnection));
            if (MediaServers.Count > 0)
            {
                MediaServerStatusText = MediaServers.Count == 1
                    ? Loc.T("Settings.ConnectedTo", MediaServers[0].Url)
                    : Loc.T("Settings.Server.Connected");
                ApplyMediaServers();
            }

            if (_discord != null)
            {
                // Lets the service's background reconnect stop as soon as the user turns
                // the setting off, instead of retrying against a disabled feature. Wired
                // unconditionally: setting it only when the feature was already on left it
                // null for anyone who enabled Discord later in the session, and the retry
                // loop then had no way to notice a subsequent toggle-off.
                _discord.IsEnabled = () => DiscordRichPresenceEnabled;

                if (DiscordRichPresenceEnabled)
                {
                    _ = _discord.ConnectAsync();
                    // Loon exists solely to serve Discord cover art — it follows the
                    // presence lifecycle instead of connecting unconditionally at
                    // startup (an always-on remote channel nobody may be using).
                    _ = ConnectLoonAsync();
                }
            }

            // Ensure player gets the persisted startup settings even if no toggle changed.
            // SetPlayer runs in the MainWindowViewModel constructor — before this load —
            // so fields without an OnChanged partial (e.g. the playback-bar width) would
            // otherwise only ever see their defaults. Both applies are idempotent.
            ApplyAudioSettings();
            ApplyPlayerSettings();

            // Apply the persisted theme on startup
            ThemeChanged?.Invoke(this, ResolveActiveThemeKey());

            // Apply the persisted accent colour on startup
            AccentChanged?.Invoke(this, ActiveAccentHex);

            // Apply the persisted Liquid Glass state on startup. The change handler
            // already fired during the load when the stored value was true; this
            // explicit (idempotent) invoke keeps the window consistent either way.
            LiquidGlassChanged?.Invoke(this, LiquidGlassEnabled);

            // Same deal for the pinned sidebar: idempotent re-invoke so the window
            // reflects the persisted state even if it subscribed after the load.
            SidebarAlwaysExpandedChanged?.Invoke(this, SidebarAlwaysExpanded);

            // The Songs/Albums view models are constructed before this async load
            // finishes, so they start on hardcoded defaults. Tell them the persisted
            // sort/filter is now readable rather than having them watch three
            // properties each and guess when the last one landed.
            ViewStateLoaded?.Invoke(this, EventArgs.Empty);

            // Read straight from _settings (no observable property carries it).
            OnPropertyChanged(nameof(SelectedMiniPlayerLayerOption));

            _settingsLoaded = true;
            SettingsLoaded?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            _suspendSettingPersistence = false;
        }
    }

    /// <summary>
    /// GitHub #230: when the data folder was last saved by a newer Noctis than this one, the
    /// notice to show — once per newer version (remembered in the shared settings) — else null.
    /// </summary>
    public string? TakeNewerVersionNotice()
    {
        if (!_settingsLoaded || _settings.OpenedFromNewerVersion is not { Length: > 0 } newer) return null;
        if (string.Equals(_settings.NewerVersionNoticeShownFor, newer, StringComparison.Ordinal)) return null;
        _settings.NewerVersionNoticeShownFor = newer;
        // Straight to the file: SaveAsync re-bases on the file first, which would undo it.
        _ = _persistence.UpdateSettingsAsync(s => s.NewerVersionNoticeShownFor = newer);
        return Loc.T("Settings.DataFolderNewerVersion", newer);
    }

    /// <summary>UI-thread milliseconds of the save in progress (under _saveLock), for Slow.SettingsSave.</summary>
    private double _saveUiMs;

    /// <summary>Saves current settings to disk.</summary>
    public async Task SaveAsync()
    {
        if (!_settingsLoaded || _suspendSettingPersistence)
            return;

        await _saveLock.WaitAsync();
        try
        {
            var saveStart = Stopwatch.GetTimestamp();
            _saveUiMs = 0;
            var onDisk = await MergeExternalSettingChangesAsync();
            var uiStart = Stopwatch.GetTimestamp();
            SyncToSettings();
            // The file work runs on the thread pool (Task.Run). Awaited from here, the
            // persistence calls continued on the UI thread: the parse, DPAPI, backup copy,
            // ACL and serialize all ran there — 108 ms for a cold save, 12 ms warm, measured
            // (MiniPlayerUnifiedControlsTests), and the owner's log showed a 274 ms stall
            // right after picking a mini player design (that pick saves at once).
            if (onDisk is null)
            {
                // No file to merge with (a first save, or an unreadable file): the whole live
                // object is written, so it is serialized here on the UI thread, where nothing
                // else can change it meanwhile. Rare, unlike the update below.
                var write = _persistence.SaveSettingsAsync(_settings);
                _saveUiMs += Stopwatch.GetElapsedTime(uiStart).TotalMilliseconds;
                await write;
            }
            else
            {
                // The merge read the file outside the settings.json gate, so a gated update from
                // elsewhere (the lyrics page, the library) could land before this save and be
                // overwritten by the copy read before it. Save only what this view-model changed
                // against that read (taken here, on the UI thread), onto the file as it is under
                // the gate.
                var changes = ChangesSinceMerge(onDisk);
                _saveUiMs += Stopwatch.GetElapsedTime(uiStart).TotalMilliseconds;
                // The file work (load under the gate, settings.json.bak copy, computers.json
                // write, DPAPI, serialize) on the thread pool: with the gate free it all ran
                // synchronously on the UI thread up to the final write.
                await Task.Run(() => _persistence.UpdateSettingsAsync(current =>
                {
                    foreach (var (prop, value) in changes) prop.SetValue(current, value);
                }));
            }
            // ms is the whole save, file work on the pool and waits for the settings.json gate
            // included; uiMs is the part that ran on the calling (UI) thread.
            UiStallWatchdog.ReportIfSlow("SettingsSave", saveStart,
                string.Create(System.Globalization.CultureInfo.InvariantCulture, $"uiMs={_saveUiMs:0}"));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[SettingsViewModel] Failed to save settings: {ex.Message}");
        }
        finally
        {
            _saveLock.Release();
        }
    }

    /// <summary>
    /// Re-bases <see cref="_settings"/> on what is currently on disk, then lets
    /// <see cref="SyncToSettings"/> re-apply the fields this view-model owns.
    ///
    /// This view-model loads one AppSettings at startup and keeps it for the whole
    /// session, but it is not the only writer: LibraryService writes ExcludedFilePaths
    /// and MetadataSchemaVersion, LyricsViewModel writes the lyrics background fields —
    /// each on its own instance, loaded and saved independently. SyncToSettings never
    /// touches those, so every save here wrote the app-start values back over them.
    /// Concretely: remove a track, close the window (which always saves), and the
    /// exclusion was erased — the next startup scan re-imported the file. The same
    /// mechanism reverted the lyrics background on every restart and made the
    /// MetadataSchemaVersion backfill (a full-library tag re-read) re-run every launch.
    ///
    /// Copying every readable/writable property means a field added by another component
    /// in future is preserved automatically, rather than silently reverting until someone
    /// remembers to extend a hand-written list.
    /// </summary>
    /// <summary>
    /// Window geometry is the one group of fields the merge must NOT pull back from disk.
    /// It is written straight onto <see cref="_settings"/> by the windows themselves
    /// (MainWindow.CaptureWindowPlacement, MiniPlayerWindow's move/resize capture) rather
    /// than by a view-model property, so <see cref="SyncToSettings"/> has nothing to
    /// re-apply afterwards — the merge simply restored the app-start values and the save
    /// wrote those back. That silently defeated geometry persistence entirely: the
    /// window's size and position never survived a restart. Nothing outside this process
    /// writes these keys, so the in-memory value is always the newer one.
    /// </summary>
    private static readonly HashSet<string> ProcessOwnedPlacementKeys = new(StringComparer.Ordinal)
    {
        nameof(AppSettings.WindowWidth),
        nameof(AppSettings.WindowHeight),
        nameof(AppSettings.WindowX),
        nameof(AppSettings.WindowY),
        nameof(AppSettings.MainWindowState),
        nameof(AppSettings.MiniPlayerWidth),
        nameof(AppSettings.MiniPlayerHeight),
        nameof(AppSettings.MiniPlayerX),
        nameof(AppSettings.MiniPlayerY),
        // Also written straight onto _settings by the mini player (SetMiniPlayerPinned).
        nameof(AppSettings.MiniPlayerPinned),
        nameof(AppSettings.MiniPlayerLayer),
        nameof(AppSettings.MiniPlayerFullArtwork),
        nameof(AppSettings.MiniPlayerFullArtworkWidth), nameof(AppSettings.MiniPlayerFullArtworkHeight),
        nameof(AppSettings.MiniPlayerLyricsBelow),
        nameof(AppSettings.MiniPlayerLyricsBelowWidth), nameof(AppSettings.MiniPlayerLyricsBelowHeight),
        // Written straight onto _settings by the plugin host (enable/disable, approvals,
        // plugin settings, the community-plugins switch). Pulling them back from disk
        // before the save undid every plugin toggle.
        nameof(AppSettings.DisabledPlugins),
        nameof(AppSettings.SidebarHiddenPlugins),
        nameof(AppSettings.CommunityPluginsEnabled),
        nameof(AppSettings.PluginPermissionGrants),
        nameof(AppSettings.PluginSettingValues),
        nameof(AppSettings.VerifiedOfficialPlugins),
        // Made once at load straight onto _settings (LoadFeatureSettings): pulled back from a
        // file without one, the first save emptied it and the ledger got a new id per launch.
        nameof(AppSettings.SyncDeviceId),
    };

    private static readonly System.Reflection.PropertyInfo[] MergedSettingsProperties = typeof(AppSettings)
        .GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
        .Where(p => p.CanRead && p.CanWrite)
        .ToArray();

    /// <summary>Returns the settings read from disk, or null when the merge failed.</summary>
    private async Task<AppSettings?> MergeExternalSettingChangesAsync()
    {
        try
        {
            // On the thread pool: the load deserializes settings.json, reads computers.json and
            // DPAPI-decrypts the sign-ins, and its continuations used to come back here on the UI
            // thread (11-27 log: Slow.SettingsSave ms=289 next to a UI.Stall of 274 ms after a
            // mini player menu click). The merge below stays on the caller, where _settings lives.
            var onDisk = await Task.Run(() => _persistence.LoadSettingsAsync());
            if (onDisk == null) return null;

            var mergeStart = Stopwatch.GetTimestamp();
            foreach (var prop in MergedSettingsProperties)
            {
                if (ProcessOwnedPlacementKeys.Contains(prop.Name)) continue;
                prop.SetValue(_settings, prop.GetValue(onDisk));
            }
            _saveUiMs += Stopwatch.GetElapsedTime(mergeStart).TotalMilliseconds;
            return onDisk;
        }
        catch (Exception ex)
        {
            // A failed merge must not block the save — worst case we write the
            // in-memory view, which is the old behaviour.
            Debug.WriteLine($"[SettingsViewModel] Settings merge failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// The fields of <see cref="_settings"/> that differ from <paramref name="onDisk"/>, the file as
    /// the merge read it: what <see cref="SyncToSettings"/> wrote, plus the process-owned keys the
    /// merge leaves alone. A field the merge copied and nothing changed since is the same value
    /// (the same instance for lists), so the file's current value stands for it.
    /// </summary>
    private List<(System.Reflection.PropertyInfo Prop, object? Value)> ChangesSinceMerge(AppSettings onDisk)
    {
        var changes = new List<(System.Reflection.PropertyInfo, object?)>();
        foreach (var prop in MergedSettingsProperties)
        {
            var value = prop.GetValue(_settings);
            if (!Equals(value, prop.GetValue(onDisk))) changes.Add((prop, value));
        }
        return changes;
    }

    private void SyncToSettings()
    {
        ShortcutService.SaveTo(_settings);
        if (IsGrayTheme) _settings.Theme = "Gray";
        else if (IsDarkTheme) _settings.Theme = "Dark";
        else if (IsLightTheme) _settings.Theme = "Light";
        else if (IsMidnightTheme) _settings.Theme = "Midnight";
        else if (IsInkTheme) _settings.Theme = "Ink";
        else if (IsSmokeTheme) _settings.Theme = "Smoke";
        else if (IsSystemTheme) _settings.Theme = "System";
        else _settings.Theme = "Gray";
        _settings.SystemDarkTheme = SystemDarkTheme;

        if (!string.IsNullOrEmpty(ActiveCustomThemeId)) _settings.Theme = "Custom:" + ActiveCustomThemeId;
        else if (!string.IsNullOrEmpty(ActivePackThemeKey)) _settings.Theme = App.PackThemePrefix + ActivePackThemeKey;

        // GitHub #230: these lists are rebuilt from the view on every save; what a newer Noctis
        // stored on an entry (members this build does not know) goes over to the rebuilt entry.
        _settings.CustomThemes = JsonExtensible.CarryOver(_settings.CustomThemes, CustomThemes.Select(t => new CustomThemeDefinition
        {
            Id = t.Id,
            Name = t.Name,
            BaseMode = t.BaseMode,
            MainBackgroundHex = t.MainHex,
            SidebarBackgroundHex = t.SidebarHex,
            AccentHex = t.AccentHex,
        }).ToList(), t => t.Id);

        _settings.ThemeV2Migrated = true;
        _settings.ProfileName = ProfileName ?? string.Empty;
        _settings.ProfileAvatarPath = ProfileAvatarPath ?? string.Empty;
        _settings.AccentColorHex = ActiveAccentHex;
        _settings.AccentPresetName = ActiveAccentName;
        _settings.AccentBeforeCustomThemeHex = _accentBeforeCustomThemeHex;
        _settings.AccentBeforeCustomThemeName = _accentBeforeCustomThemeName;
        _settings.AccentFollowsArtwork = AccentFollowsArtwork;
        _settings.AccentTrackLinks = AccentTrackLinks;
        _settings.HighlightClickedSong = HighlightClickedSong;
        _settings.PlayingSongHighlight = NormalizePlayingHighlight(PlayingSongHighlight);
        _settings.TintWindowWithAccent = TintWindowWithAccent;
        _settings.Borders = BorderStrength.Normalize(Borders);
        _settings.AppIcon = AppIconService.Normalize(AppIcon);

        _settings.ScanOnStartup = ScanOnStartup;
        _settings.WatchFoldersEnabled = WatchFoldersEnabled;
        _settings.HideSongsOnDisconnectedDrives = HideSongsOnDisconnectedDrives;
        _settings.SkipKnownSongs = SkipKnownSongs;
        _settings.InboxEnabled = InboxEnabled;
        _settings.UseEmbeddedArtwork = UseEmbeddedArtwork;
        _settings.OrganizePattern = OrganizePattern;
        _settings.OrganizeTargetRoot = OrganizeTargetRoot;
        // The change handlers write these straight into _settings, but SaveAsync
        // re-bases _settings on the on-disk file first (MergeExternalSettingChangesAsync),
        // so any VM-owned field not re-applied here is silently reverted on every save —
        // both About-tab toggles turned back off on the next launch.
        _settings.IncludePrereleaseUpdates = IncludePrereleaseUpdates;
        _settings.AutoInstallUpdates = AutoInstallUpdates;
        _settings.DeveloperMode = DeveloperMode;
        // Same trap (Discord, Mistery 2026-09-21: "language changes to system default after
        // restart"): the picker wrote _settings.Language once, the merge put the on-disk ""
        // back, and the file was saved with the old value.
        _settings.Language = LanguageChoice?.Code ?? string.Empty;
        _settings.MusicFolders = _collectionSnapshot?.MusicFolders ?? MusicFolders.ToList();
        _settings.FolderRules = JsonExtensible.CarryOver(_settings.FolderRules, _collectionSnapshot?.FolderRules ?? FolderRules
            .Where(r => !string.IsNullOrWhiteSpace(r.Path))
            .Select(r => new FolderRule
            {
                Path = r.Path.Trim(),
                Include = r.Include,
                Enabled = r.Enabled
            })
            .ToList(), r => r.Path);
        _settings.SongTransitionsEnabled = SongTransitionsEnabled;
        _settings.PlayPauseFadeEnabled = PlayPauseFadeEnabled;
        _settings.PlayPauseFadeMs = (int)Math.Round(Math.Clamp(PlayPauseFadeMs, 100, 2000));
        _settings.SkipSilenceEnabled = SkipSilenceEnabled;
        _settings.SkipSilenceThresholdDb = (int)Math.Round(Math.Clamp(SkipSilenceThresholdDb, AppSettings.SkipSilenceThresholdMin, AppSettings.SkipSilenceThresholdMax));
        _settings.PlayCountThresholdPercent = AppSettings.SnapPlayCountThreshold(PlayCountThresholdPercent);
        _settings.ImportDroppedMedia = ImportDroppedMedia;
        _settings.PlaylistShowAlbumHeaders = PlaylistShowAlbumHeaders;
        _settings.PlaylistShowNewBadge = PlaylistShowNewBadge;
        _settings.PlaylistNewBadgeDays = AppSettings.SnapPlaylistNewBadgeDays(PlaylistNewBadgeDays);
        _settings.PlaylistShowAddedColumn = PlaylistShowAddedColumn;
        _settings.PlaylistShowFavoriteColumn = PlaylistShowFavoriteColumn;
        _settings.AlbumShowSongHearts = AlbumShowSongHearts;
        _settings.AlbumShowMissingSongs = AlbumShowMissingSongs;
        _settings.TransitionStyle = TransitionStyle ?? "Crossfade";
        _settings.SongTransitionStrength = SongTransitionStrength ?? "Balanced";
        _settings.SongTransitionBeatMatch = SongTransitionBeatMatch;
        // Back-compat mirror so older builds still crossfade when appropriate.
        _settings.CrossfadeEnabled = SongTransitionsEnabled && IsCrossfadeStyle;
        _settings.CrossfadeDuration = Math.Clamp(CrossfadeDuration, 1, 12);
        _settings.SoundCheckEnabled = SoundCheckEnabled;
        _settings.TrackTitleMarqueeEnabled = TrackTitleMarqueeEnabled;
        _settings.ArtistMarqueeEnabled = ArtistMarqueeEnabled;
        _settings.CoverFlowMarqueeEnabled = CoverFlowMarqueeEnabled;
        _settings.CoverFlowArtistMarqueeEnabled = CoverFlowArtistMarqueeEnabled;
        _settings.CoverFlowAlbumMarqueeEnabled = CoverFlowAlbumMarqueeEnabled;
        _settings.LyricsTitleMarqueeEnabled = LyricsTitleMarqueeEnabled;
        _settings.LyricsArtistMarqueeEnabled = LyricsArtistMarqueeEnabled;
        _settings.MiniPlayerTitleMarqueeEnabled = MiniPlayerTitleMarqueeEnabled;
        _settings.MiniPlayerAlbumMarqueeEnabled = MiniPlayerAlbumMarqueeEnabled;
        _settings.EnableAnimatedCovers = EnableAnimatedCovers;
        _settings.ArtworkViewerAnimated = ArtworkViewerAnimated;
        _settings.AlbumPageTintEnabled = AlbumPageTintEnabled;
        _settings.AlbumPageTintStrength = AlbumPageTintStrength;
        _settings.AlbumPageTintWholePage = AlbumPageTintWholePage;
        _settings.AlbumPageTintWholeWindow = AlbumPageTintWholeWindow;
        _settings.NowPlayingArtworkStyle = NowPlayingArtworkStyle ?? ArtworkMediums.DefaultSetting;
        _settings.DiscScratching = DiscScratching;
        _settings.CoverFlowLayout = CoverFlowLayout ?? CoverFlowLayouts.DefaultSetting;
        _settings.CoverFlowSource = CoverFlowSource ?? CoverFlowSources.DefaultSetting;
        _settings.MiniPlayerStyle = MiniPlayerStyle ?? MiniPlayerStyles.DefaultSetting;
        _settings.PlaybackBarShowSkipButtons = PlaybackBarShowSkipButtons;
        _settings.PlaybackBarSkipSeconds = PlaybackBarSkipSeconds;
        _settings.PlaybackBarShowPlaybackSpeed = PlaybackBarShowPlaybackSpeed;
        _settings.PlaybackBarShowSleepTimer = PlaybackBarShowSleepTimer;
        _settings.PlaybackBarShowShuffle = PlaybackBarShowShuffle;
        _settings.PlaybackBarShowEqualizer = PlaybackBarShowEqualizer;
        _settings.PlaybackBarShowRepeat = PlaybackBarShowRepeat;
        _settings.PlaybackBarShowFavorite = PlaybackBarShowFavorite;
        _settings.PlaybackBarShowMiniPlayer = PlaybackBarShowMiniPlayer;
        _settings.PlaybackBarShowLyrics = PlaybackBarShowLyrics;
        _settings.PlaybackBarArtworkClick = IslandArtworkClicks.Parse(PlaybackBarArtworkClick).ToString();
        _settings.PlaybackBarShowTrash = PlaybackBarShowTrash;
        _settings.PlaybackBarTrashFolder = PlaybackBarTrashFolder ?? string.Empty;
        _settings.PlaybackBarShowQuickPlaylist = PlaybackBarShowQuickPlaylist;
        _settings.PlaybackBarShowChapters = PlaybackBarShowChapters;
        _settings.PlaybackBarShowStop = PlaybackBarShowStop;
        _settings.PlaybackBarStopOnlyInExclusiveMode = PlaybackBarStopOnlyInExclusiveMode;
        _settings.PlaybackBarQuickPlaylistIds = _quickPlaylistSlots.ToList();
        _settings.PlaybackBarShowIdlePill = PlaybackBarShowIdlePill;
        _settings.PlaybackBarShowTime = PlaybackBarShowTime;
        _settings.PlaybackBarTimeShowsTotal = PlaybackBarTimeShowsTotal;
        _settings.PlaybackBarInlineVolume = PlaybackBarInlineVolume;
        _settings.PlaybackBarSpreadControls = PlaybackBarSpreadControls;
        _settings.WaveformSeekBarEnabled = WaveformSeekBarEnabled;
        _settings.LyricsWaveformSeekBarEnabled = LyricsWaveformSeekBarEnabled;
        _settings.LyricsFlowingLightEnabled = LyricsFlowingLightEnabled;
        _settings.LyricsFlowingStyle = LyricsFlowingStyle;
        _settings.LyricsKawarpWarp = LyricsKawarpWarp;
        _settings.LyricsKawarpBlur = LyricsKawarpBlur;
        _settings.LyricsDriftMovement = LyricsDriftMovement;
        _settings.LyricsDriftSaturation = LyricsDriftSaturation;
        _settings.LyricsDriftBlur = LyricsDriftBlur;
        _settings.LyricsVisualizerEnabled = LyricsVisualizerEnabled;
        _settings.LyricsVisualizerStyle = LyricsVisualizerStyle;
        _settings.LyricsVisualizerArtworkColor = LyricsVisualizerArtworkColor;
        _settings.LyricsVisualizerFullSpectrum = LyricsVisualizerFullSpectrum;
        _settings.LyricsBackgroundMediaPath = LyricsBackgroundMediaPath ?? string.Empty;
        _settings.LyricsBackgroundMediaOn = LyricsBackgroundMediaOn;
        _settings.LyricsBackgroundMediaOverrides = new Dictionary<string, string>(_lyricsBackgroundOverrides);
        _settings.LyricsBackgroundSyncModes = _lyricsBackgroundSyncModes.Count > 0
            ? new Dictionary<string, string>(_lyricsBackgroundSyncModes)
            : null;
        _settings.LocalMusicVideoOffsets = _localMusicVideoOffsets.Count > 0
            ? new Dictionary<string, LocalMusicVideoOffset>(_localMusicVideoOffsets)
            : null;
        _settings.ScrobbleExcludedKeys = _scrobbleExclusions.Count > 0 ? _scrobbleExclusions.ToList() : null;
        _settings.LyricsBackgroundPausesWithPlayback = LyricsBackgroundPausesWithPlayback;
        _settings.LyricsBackgroundPreloadsVideo = LyricsBackgroundPreloadsVideo;
        _settings.MusicVideosEnabled = MusicVideosEnabled;
        _settings.MusicVideoRoundedCorners = MusicVideoRoundedCorners;
        _settings.MusicVideoUseVideoAudio = MusicVideoUseVideoAudio;
        _settings.MusicVideoAsBackground = MusicVideoAsBackground;
        _settings.MusicVideoAutoFind = MusicVideoAutoFind;
        _settings.MusicVideoUseBrowserCookies = MusicVideoUseBrowserCookies;
        _settings.MusicVideoCookiesBrowser = MusicVideoCookieBrowserId;
        _settings.MusicVideoQuality = MusicVideoQualities.Normalize(MusicVideoQuality);
        _settings.MusicVideoCookiesProfile = MusicVideoCookiesProfile.Trim();
        _settings.MusicVideoPauseInBackground = MusicVideoPauseInBackground;
        _settings.MusicVideoOnlySaved = MusicVideoOnlySaved;
        _settings.LyricsFullScreenFocusEnabled = LyricsFullScreenFocusEnabled;
        _settings.LyricsFullScreenHideIsland = LyricsFullScreenHideIsland;
        _settings.FullScreenHideIdlePointer = FullScreenHideIdlePointer;
        _settings.LyricsMinLineOpacity = LyricsMinLineOpacity;
        _settings.LyricsJoinSplitWords = LyricsJoinSplitWords;
        _settings.LyricsGlowAndLift = LyricsGlowAndLift;
        _settings.LyricsRenderer = LyricsRenderer ?? "";
        _settings.LyricsCenterWhenNoLyrics = LyricsCenterWhenNoLyrics;
        _settings.LyricsAutoReturnToLine = LyricsAutoReturnToLine;
        _settings.LyricsPanelDocked = LyricsPanelDocked;
        _settings.LyricsPanelOpen = LyricsPanelOpen;
        _settings.LyricsPanelWidth = LyricsPanelMetrics.Clamp(LyricsPanelWidth);
        _settings.LyricsPageHideLyrics = LyricsPageHideLyrics;
        _settings.LyricsBackgroundBehindSidebar = LyricsBackgroundBehindSidebar;
        _settings.LyricsBehindSidebarDefaultApplied = true;
        _settings.LyricsPanelPlainBackground = LyricsPanelPlainBackground;
        _settings.LyricsSaveTarget = LyricsSaveOptions.ParseTarget(LyricsSaveTarget).ToString();
        _settings.LyricsFolder = LyricsFolder ?? string.Empty;
        _settings.LyricsLocationMode = LyricsSidecarLocator.ParseMode(LyricsLocationMode).ToString();
        _settings.LyricsSubfolderName = LyricsSubfolderName;
        _settings.LyricsAutoDownload = LyricsAutoDownload;
        _settings.LyricsPreferredType = LyricsSaveOptions.ParsePreferredType(LyricsPreferredType).ToString();
        _settings.LyricsUpgradePlain = LyricsUpgradePlain;
        _settings.LyricsUpgradeLineSynced = LyricsUpgradeLineSynced;
        _settings.LyricsAutoFindNew = LyricsAutoFindNew;
        _settings.LyricsAutoFindLibrary = LyricsAutoFindLibrary;
        _settings.LyricsShowTranslations = LyricsShowTranslations;
        _settings.LyricsShowRomanization = LyricsShowRomanization;
        _settings.LyricsShowBackgroundVocals = LyricsShowBackgroundVocals;
        _settings.MinimizeToTray = MinimizeToTray;
        _settings.CloseToTray = CloseToTray;
        _settings.StartMinimizedToTray = StartMinimizedToTray;
        _settings.OpenInFullScreen = OpenInFullScreen;
        _settings.RestoreLastTrackOnStartup = RestoreLastTrackOnStartup;
        _settings.WebRemoteEnabled = WebRemoteEnabled;
        _settings.LocalApiEnabled = LocalApiEnabled;
        if (AccountFeatures.Enabled) _settings.NoctisServerEnabled = NoctisServerEnabled;
        _settings.NoctisServerPort = NoctisServerPort;
        // A text that is not an address (still being typed) never replaces the saved one.
        if (string.IsNullOrWhiteSpace(NoctisServerPublicAddress)) _settings.NoctisServerPublicUrl = string.Empty;
        else if (NoctisServerPublicUrl is { } publicAddress) _settings.NoctisServerPublicUrl = publicAddress;
        _settings.ShowArtworkColumn = ShowArtworkColumn;
        _settings.ShowGenreColumn = ShowGenreColumn;
        _settings.ShowRatingColumn = ShowRatingColumn;
        _settings.ShowStarRatings = ShowStarRatings;
        _settings.ShowBpmColumn = ShowBpmColumn;
        _settings.ShowBitrateColumn = ShowBitrateColumn;
        _settings.ShowSampleRateColumn = ShowSampleRateColumn;
        _settings.ShowTimeColumn = ShowTimeColumn;
        _settings.ShowArtistColumn = ShowArtistColumn;
        _settings.ShowAlbumColumn = ShowAlbumColumn;
        _settings.ShowFavoritesColumn = ShowFavoritesColumn;
        _settings.ShowPlaysColumn = ShowPlaysColumn;
        _settings.ShowYearColumn = ShowYearColumn;
        _settings.ShowAlbumArtistColumn = ShowAlbumArtistColumn;
        _settings.ShowComposerColumn = ShowComposerColumn;
        _settings.ShowFormatColumn = ShowFormatColumn;
        _settings.ShowDateAddedColumn = ShowDateAddedColumn;
        _settings.ShowReplayGainColumn = ShowReplayGainColumn;
        _settings.SongsColumnOrder = SongsColumnOrder;
        _settings.SongsColumnWidths = SongsColumnWidths;
        _settings.ArtistListColumnOrder = ArtistListColumnOrder;
        _settings.ArtistListColumnWidths = ArtistListColumnWidths;
        _settings.ArtistListHiddenColumns = ArtistListHiddenColumns;
        _settings.SongsSortColumn = SongsSortColumn;
        _settings.SongsSortAscending = SongsSortAscending;
        _settings.SongsShowOnlyFavorites = SongsShowOnlyFavorites;
        _settings.AlbumSortMode = AlbumSortMode;
        _settings.AlbumViewMode = AlbumViewMode;
        _settings.ArtistAlbumsViewMode = ArtistAlbumsViewMode;
        _settings.ArtistSinglesViewMode = ArtistSinglesViewMode;
        _settings.ArtistLiveViewMode = ArtistLiveViewMode;
        _settings.AlbumCarouselStyle = AlbumCarouselStyle;
        _settings.AlbumCarouselGlow = AlbumCarouselGlow;
        _settings.AlbumCarouselStyleOverrides = _albumCarouselStyleOverrides.Count > 0
            ? new Dictionary<string, string>(_albumCarouselStyleOverrides)
            : null;
        _settings.AlbumSortAscending = AlbumSortAscending;
        _settings.AlbumSortNewestFirst = AlbumSortNewestFirst;
        _settings.AlbumReleaseTypeFilter = AlbumReleaseTypeFilter;
        _settings.ArtistSortMode = ArtistSortMode;
        _settings.ArtistSortAscending = ArtistSortAscending;
        _settings.ArtistViewMode = ArtistViewMode;
        _settings.GenreSortMode = GenreSortMode;
        _settings.GenreSortAscending = GenreSortAscending;
        _settings.GenreViewMode = GenreViewMode;
        _settings.HideSmallArtists = HideSmallArtists;
        _settings.SmallArtistMinSongs = SmallArtistMinSongs;
        _settings.FoldersSortMode = FoldersSortMode;
        _settings.PlaylistsSortMode = PlaylistsSortMode;
        _settings.ArtistReleaseSortMode = ArtistReleaseSortMode;
        _settings.ArtistSongSortMode = ArtistSongSortMode;
        _settings.ArtistSimilarExpanded = ArtistSimilarExpanded;
        _settings.ArtistOverviewShowAllReleases = ArtistOverviewShowAllReleases;
        _settings.AlbumOtherVersionsExpanded = AlbumOtherVersionsExpanded;
        _settings.AlbumMoreByExpanded = AlbumMoreByExpanded;
        _settings.HomeShowHeavyRotation = HomeShowHeavyRotation;
        _settings.HomeSectionOrder = HomeSectionOrder.SequenceEqual(HomeSections.DefaultOrder) ? new() : HomeSectionOrder.ToList();
        _settings.HomeHiddenSections = HomeHiddenSections.ToList();
        _settings.HomeMostPlayedCount = AppSettings.SnapHomeMostPlayedCount(HomeMostPlayedCount);
        _settings.PlaybackBarBackgroundOpacity = Math.Clamp(PlaybackBarBackgroundOpacity, 0, 1);
        _settings.BackgroundBlurAmount = Math.Clamp(BackgroundBlurAmount, 0, 1);
        _settings.UiScalePercent = AppSettings.SnapUiScale(UiScalePercent);
        _settings.TitleBarStyle = TitleBarStyleSettings.Parse(TitleBarStyle).ToString();
        _settings.PlaybackBarTrackBoxOpacity = Math.Clamp(PlaybackBarTrackBoxOpacity, 0, 1);
        _settings.MiniPlayerBackgroundOpacity = Math.Clamp(MiniPlayerBackgroundOpacity, 0, 1);
        _settings.MiniPlayerFrostedBackground = MiniPlayerFrostedBackground;
        _settings.MiniPlayerScaleControls = MiniPlayerScaleControls;
        _settings.AlbumTileSizeAuto = AlbumTileSizeAuto;
        _settings.AlbumGridMasonry = AlbumGridMasonry;
        _settings.AlbumGridWideSpacing = AlbumGridWideSpacing;
        _settings.ShowAlbumSongCount = ShowAlbumSongCount;
        _settings.AlbumHoverZoom = AlbumHoverZoom;
        _settings.AlbumTileTargetSize = Math.Clamp(AlbumTileTargetSize,
            Helpers.AlbumGridMetrics.MinTargetSize, Helpers.AlbumGridMetrics.MaxTargetSize);
        _settings.SidebarHoverExpand = SidebarHoverExpand;
        _settings.SidebarAlwaysExpanded = SidebarAlwaysExpanded;
        _settings.SidebarExpandedWidth = SidebarWidthMetrics.Clamp(SidebarExpandedWidth);
        _settings.SidebarAutoHide = SidebarAutoHide;
        _settings.NewPlaylistsAtTop = NewPlaylistsAtTop;
        _settings.RemoveEmptyPlaylistFolders = RemoveEmptyPlaylistFolders;
        SaveSidebarLayout();
        _settings.LiquidGlassEnabled = LiquidGlassEnabled;
        _settings.TaskbarProgressEnabled = TaskbarProgressEnabled;
        _settings.TaskbarMediaControlsEnabled = TaskbarMediaControlsEnabled;
        _settings.CollapseAlbumEditions = CollapseAlbumEditions;
        _settings.AlbumGroupingEnabled = AlbumGroupingEnabled;
        _settings.AlbumGroupingWriteTags = AlbumGroupingWriteTags;
        _settings.MergeFeaturedFromTitles = MergeFeaturedFromTitles;
        _settings.ShowArtistsAsTagged = ShowArtistsAsTagged;
        _settings.ArtistGroupMode = ArtistGroupModes.Parse(ArtistGroupMode).ToString();
        _settings.ArtistTagSeparators = ArtistTagSeparators.ToList();
        _settings.ArtistProtectedNames = ArtistProtectedNames.ToList();
        _settings.GenreTagSeparators = GenreTagSeparators.ToList();
        SaveGenreRules(_settings);
        _settings.IgnoreLeadingWordsInArtistSort = IgnoreLeadingWordsInArtistSort;
        _settings.ArtistSortIgnoredWords = ArtistSortIgnoredWords.ToList();
        _settings.LrcLibEnabled = LrcLibEnabled;
        _settings.DeezerEnabled = DeezerEnabled;
        _settings.MusicBrainzEnabled = MusicBrainzEnabled;
        _settings.FfmpegPath = FfmpegPath ?? string.Empty;
        _settings.ExternalOpenAppPath = ExternalOpenAppPath ?? string.Empty;
        _settings.ReplayGainMode = ReplayGainMode ?? "Off";
        _settings.ReplayGainPreampDb = ReplayGainPreampDb;
        _settings.GaplessPlaybackEnabled = GaplessPlaybackEnabled;
        _settings.AutoplayEnabled = AutoplayEnabled;
        _settings.KeepPlayedInQueue = KeepPlayedInQueue;
        _settings.KeepShuffleOn = KeepShuffleOn;
        _settings.PreviousRestartsSong = PreviousRestartsSong;
        _settings.ShowPlaySource = ShowPlaySource;
        _settings.TitleOpensPlaySource = TitleOpensPlaySource;
        _settings.RemoveMissingFromQueue = RemoveMissingFromQueue;
        var queueRows = CurrentQueueRowLayout;
        _settings.QueueRowLine1 = queueRows.Line1.ToString();
        _settings.QueueRowLine1Extra = queueRows.Line1Extra.ToString();
        _settings.QueueRowLine2 = queueRows.Line2.ToString();
        _settings.QueueRowLine2Extra = queueRows.Line2Extra.ToString();
        _settings.QueueRowRight = queueRows.Right.ToString();
        _settings.QueuePanelWidth = QueuePanelMetrics.Clamp(QueuePanelWidth);
        _settings.AllowExplicitContent = AllowExplicitContent;
        SaveFeatureSettings();
        SaveBuiltInFeatureSettings();
        _settings.BpmKeyAnalysisEnabled = BpmKeyAnalysisEnabled;
        _settings.WriteAnalysisToTags = WriteAnalysisToTags;
        _settings.AutoReplayGainScanEnabled = AutoReplayGainScanEnabled;
        _settings.ExclusiveAudioEnabled = ExclusiveAudioEnabled;
        _settings.AudioOutputDeviceId = IsOutputDeviceSupported ? _selectedOutputDeviceId : "";
        _settings.NetEaseEnabled = NetEaseEnabled;
        _settings.MusixmatchEnabled = MusixmatchEnabled;
        _settings.KugouEnabled = KugouEnabled;
        _settings.LrcRedEnabled = LrcRedEnabled;
        _settings.UnisonEnabled = UnisonEnabled;
        _settings.LrcMuxEnabled = LrcMuxEnabled;
        _settings.GeniusEnabled = GeniusEnabled;
        _settings.YouTubeMusicLyricsEnabled = YouTubeMusicLyricsEnabled;
        _settings.EqualizerEnabled = EqualizerEnabled;
        _settings.EqPreampDb = EqPreampDb;
        _settings.EqualizerPresetIndex = SelectedEqPresetIndex - 1;
        _settings.SelectedUserEqPreset = FindUserEqPreset(SelectedEqPresetName)?.Name;
        _settings.UserEqPresets = JsonExtensible.CarryOver(_settings.UserEqPresets, _userEqPresets.Select(CloneUserEqPreset).ToList(), p => p.Name);
        _settings.HiddenEqPresets = EqPresetNames.Where(_hiddenEqPresets.Contains).ToList();
        var earlierBands = _settings.ParametricEqBands;
        _settings.ParametricEqBands = EqBands
            .Select((b, i) => new ParametricEqBand
            {
                FrequencyHz = b.FrequencyHz, GainDb = b.GainDb, Q = b.Q,
                ExtensionData = earlierBands is { } e && i < e.Count ? e[i]?.ExtensionData : null,
            })
            .ToList();
        // Downgrade-safe mirror of the applied 10-band curve.
        _settings.EqualizerBands = GetGraphicEqBands().bands;
        _settings.DiscordRichPresenceEnabled = DiscordRichPresenceEnabled;
        _settings.DiscordShowAlbum = DiscordShowAlbum;
        _settings.DiscordShowWhenPaused = DiscordShowWhenPaused;
        _settings.DiscordAnimatedArtwork = DiscordAnimatedArtwork;
        _settings.DiscordSongInfoAsCardTitle = DiscordSongInfoAsCardTitle;
        _settings.DiscordStatusDisplay = DiscordPresenceOptions.ParseStatusDisplay(DiscordStatusDisplay).ToString();
        _settings.LastFmScrobblingEnabled = LastFmScrobblingEnabled;
        _settings.LastFmUsername = LastFmUsername;
        _settings.LastFmTasteEnabled = LastFmTasteEnabled;
        _settings.StatisticsSource = StatisticsSource;
        SavePlayCountImportSettings(_settings);
        SaveBackupSettings(_settings);
        SaveScrobbleRuleSettings(_settings);
        if (_lastFm is LastFmService lfm)
            _settings.LastFmSessionKey = lfm.GetSessionKey() ?? "";

        _settings.ListenBrainzScrobblingEnabled = ListenBrainzScrobblingEnabled;
        // Persist-on-Connect contract (see OnListenBrainzTokenChanged): a token typed
        // but never validated must not ride along with unrelated saves — only a
        // connected (validated) token is stored.
        _settings.ListenBrainzToken = IsListenBrainzConnected ? (ListenBrainzToken ?? string.Empty) : string.Empty;
        _settings.ListenBrainzUsername = ListenBrainzUsername ?? string.Empty;
        // Not a secret, so it is kept even while disconnected (logout leaves the server in place).
        _settings.ListenBrainzApiUrl = ListenBrainzApiUrl?.Trim() ?? string.Empty;

        // Media servers: this VM owns the Subsonic/Jellyfin connections, so the
        // stored list is rebuilt from the connected servers on every save (the on-disk
        // merge above would otherwise revert a connect/remove). Connector types
        // this UI doesn't manage (Local/Smb/WebDav) are passed through untouched.
        var preservedConnections = _settings.SourceConnections
            .Where(c => c.Type is not (SourceType.Navidrome or SourceType.Jellyfin))
            .ToList();
        preservedConnections.AddRange(MediaServers.Select(e => e.Connection));
        _settings.SourceConnections = preservedConnections;

        // Volume rides the same save: the shutdown path calls SetVolume right before
        // SaveAsync, and without this re-apply the on-disk merge above reverted it to
        // the stale stored value — the session's volume never survived a restart.
        if (_volume is int volume) _settings.Volume = volume;

        // Playback-bar width follows the same rule: the bar pushes it straight into
        // _settings via SetPlaybackBarWidth, so without this re-apply the on-disk
        // merge above would silently revert every resize on the next save.
        if (_playbackBarWidth is double barWidth) _settings.PlaybackBarWidth = barWidth;
    }

    /// <summary>Returns the loaded settings object.</summary>
    public AppSettings GetSettings() => _settings;

    /// <summary>Last volume pushed via <see cref="SetVolume"/>; null until the shell
    /// pushes one, so saves before that leave the stored value alone.</summary>
    private int? _volume;

    /// <summary>Updates the volume setting in the internal settings object.</summary>
    public void SetVolume(int volume) => _volume = _settings.Volume = volume;

    /// <summary>Persists a user volume change through the debounced settings write, so a
    /// crash or kill can't revert it to the value saved at the last graceful exit.</summary>
    public void PersistVolume(int volume)
    {
        SetVolume(volume);
        QueueSettingsSave();
    }

    /// <summary>Last playback-bar width pushed via <see cref="SetPlaybackBarWidth"/>;
    /// null until the bar pushes one, so saves before that leave the stored value alone.</summary>
    private double? _playbackBarWidth;

    /// <summary>Persists a user resize of the playback bar (drag release / grip
    /// double-click reset). Debounced like every other settings write.</summary>
    public void SetPlaybackBarWidth(double width)
    {
        _playbackBarWidth = _settings.PlaybackBarWidth = width;
        // Keep the Player page slider in step with a grip drag.
        _syncingPlaybackBarWidth = true;
        try { PlaybackBarIslandWidth = width; }
        finally { _syncingPlaybackBarWidth = false; }
        QueueSettingsSave();
    }

    /// <summary>Slider path of the island width: clamp, persist through the same
    /// debounced write the grip drag uses, and push it to the bar live.</summary>
    partial void OnPlaybackBarIslandWidthChanged(double value)
    {
        var clamped = double.IsFinite(value)
            ? Math.Clamp(value, PlaybackBarMinWidth, PlaybackBarMaxWidth)
            : PlaybackBarDefaultWidth;
        if (clamped != value)
        {
            PlaybackBarIslandWidth = clamped;
            return;
        }
        // Raised here, before the width's own change notice: a slider whose Maximum is
        // still the old, smaller end would otherwise clamp the new width as it arrives.
        OnPropertyChanged(nameof(PlaybackBarIslandSliderMaximum));
        if (_suspendSettingPersistence || _syncingPlaybackBarWidth) return;
        _playbackBarWidth = _settings.PlaybackBarWidth = clamped;
        if (_player != null) _player.PlaybackBarIslandWidth = clamped;
        QueueSettingsSave();
    }

    /// <summary>
    /// Stores the mini player's current size (DIPs) and screen position (pixels) so the
    /// next open restores it. Called from the window's move/resize handlers rather than
    /// only on close: the mini player can be torn down by the main window shutting down,
    /// which saves before it gets there, and the debounce collapses a whole drag into one
    /// trailing write. See <see cref="ProcessOwnedPlacementKeys"/> for why these survive
    /// the on-disk merge.
    /// </summary>
    /// <summary>The mini player's pin, persisted like its placement (see
    /// <see cref="ProcessOwnedPlacementKeys"/>): the window owns it, no Settings page does.</summary>
    public bool MiniPlayerPinned => _settings.MiniPlayerPinned;

    public void SetMiniPlayerPinned(bool pinned)
    {
        if (_settings.MiniPlayerPinned == pinned) return;
        _settings.MiniPlayerPinned = pinned;
        QueueSettingsSave();
    }

    /// <summary>Where the mini player sits among other windows (GitHub #272), persisted like the
    /// pin. Written by the mini player's "…" menu and by Settings ▸ Mini Player.</summary>
    public MiniPlayerLayer MiniPlayerLayerMode => MiniPlayerLayerSettings.Parse(_settings.MiniPlayerLayer);

    public void SetMiniPlayerLayer(MiniPlayerLayer layer)
    {
        if (MiniPlayerLayerMode == layer && _settings.MiniPlayerLayer == layer.ToString()) return;
        _settings.MiniPlayerLayer = layer.ToString();
        OnPropertyChanged(nameof(SelectedMiniPlayerLayerOption));
        QueueSettingsSave();
    }

    /// <summary>Settings ▸ Mini Player ▸ Window: the layers this platform can do (no Desktop on
    /// macOS, see MiniPlayerLayers), labelled like the mini player's own menu.</summary>
    public IReadOnlyList<LyricsChoiceOption> MiniPlayerLayerOptions
    {
        get => _miniPlayerLayerOptions;
        private set => SetProperty(ref _miniPlayerLayerOptions, value);
    }
    private IReadOnlyList<LyricsChoiceOption> _miniPlayerLayerOptions = BuildMiniPlayerLayerOptions();

    private static IReadOnlyList<LyricsChoiceOption> BuildMiniPlayerLayerOptions() =>
        Enum.GetValues<MiniPlayerLayer>()
            .Where(Noctis.Helpers.MiniPlayerLayers.IsSupported)
            .Select(l => new LyricsChoiceOption(l.ToString(), Loc.T($"MiniPlayer.Layer{l}")))
            .ToList();

    public LyricsChoiceOption? SelectedMiniPlayerLayerOption
    {
        get
        {
            var current = Noctis.Helpers.MiniPlayerLayers.Effective(MiniPlayerLayerMode).ToString();
            return MiniPlayerLayerOptions.FirstOrDefault(o => o.Value == current);
        }
        set
        {
            // A ComboBox nulls its selection while items are rebuilt; ignore that, keep the state.
            if (value is null) return;
            var layer = MiniPlayerLayerSettings.Parse(value.Value);
            // Echoing the shown option back is no pick (a stored Desktop shown as Normal on a
            // platform without it stays stored).
            if (layer == Noctis.Helpers.MiniPlayerLayers.Effective(MiniPlayerLayerMode)) return;
            SetMiniPlayerLayer(layer);
        }
    }

    /// <summary>The mini player's Full Artwork mode, persisted with its size (the window owns
    /// it, like the pin).</summary>
    public bool MiniPlayerFullArtwork => _settings.MiniPlayerFullArtwork;

    public void SetMiniPlayerFullArtwork(bool on)
    {
        if (_settings.MiniPlayerFullArtwork == on) return;
        _settings.MiniPlayerFullArtwork = on;
        QueueSettingsSave();
    }

    /// <summary>Full Artwork's own size (the classic size stays what it was entered from).</summary>
    public (double Width, double Height)? StoredMiniPlayerFullArtworkSize
        => _settings.MiniPlayerFullArtworkWidth is { } w && _settings.MiniPlayerFullArtworkHeight is { } h
           && double.IsFinite(w) && double.IsFinite(h) && w > 0 && h > 0
            ? (w, h)
            : null;

    /// <summary>Full Artwork's size and the position (the classic size is left alone).</summary>
    public void SetMiniPlayerFullArtworkPlacement(double width, double height, double x, double y)
    {
        if (!double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0) return;
        _settings.MiniPlayerFullArtworkWidth = width;
        _settings.MiniPlayerFullArtworkHeight = height;
        SetMiniPlayerPosition(x, y);
    }

    /// <summary>The mini player's Lyrics below mode, persisted with its own size (the window owns
    /// it, like Full Artwork).</summary>
    public bool MiniPlayerLyricsBelow => _settings.MiniPlayerLyricsBelow;

    public void SetMiniPlayerLyricsBelow(bool on)
    {
        if (_settings.MiniPlayerLyricsBelow == on) return;
        _settings.MiniPlayerLyricsBelow = on;
        QueueSettingsSave();
    }

    /// <summary>Lyrics below's own size (the classic size stays what it was entered from).</summary>
    public (double Width, double Height)? StoredMiniPlayerLyricsBelowSize
        => _settings.MiniPlayerLyricsBelowWidth is { } w && _settings.MiniPlayerLyricsBelowHeight is { } h
           && double.IsFinite(w) && double.IsFinite(h) && w > 0 && h > 0
            ? (w, h)
            : null;

    /// <summary>Lyrics below's size and the position (the classic size is left alone).</summary>
    public void SetMiniPlayerLyricsBelowPlacement(double width, double height, double x, double y)
    {
        if (!double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0) return;
        _settings.MiniPlayerLyricsBelowWidth = width;
        _settings.MiniPlayerLyricsBelowHeight = height;
        SetMiniPlayerPosition(x, y);
    }

    /// <summary>The classic size only: the one Full Artwork goes back to.</summary>
    public void SetMiniPlayerClassicSize(double width, double height)
    {
        if (!double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0) return;
        _settings.MiniPlayerWidth = width;
        _settings.MiniPlayerHeight = height;
        QueueSettingsSave();
    }

    /// <summary>Position only: the mini player's stored SIZE is the classic card's and
    /// must survive a fixed design (whose canonical size is not the user's).</summary>
    public void SetMiniPlayerPosition(double x, double y)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y)) return;
        _settings.MiniPlayerX = x;
        _settings.MiniPlayerY = y;
        QueueSettingsSave();
    }

    /// <summary>The persisted classic-card size, if any.</summary>
    public (double Width, double Height)? StoredMiniPlayerSize
        => _settings.MiniPlayerWidth is { } w && _settings.MiniPlayerHeight is { } h
           && double.IsFinite(w) && double.IsFinite(h) && w > 0 && h > 0
            ? (w, h)
            : null;

    public void SetMiniPlayerPlacement(double width, double height, double x, double y)
    {
        if (!double.IsFinite(width) || !double.IsFinite(height) ||
            !double.IsFinite(x) || !double.IsFinite(y) ||
            width <= 0 || height <= 0)
            return;

        _settings.MiniPlayerWidth = width;
        _settings.MiniPlayerHeight = height;
        _settings.MiniPlayerX = x;
        _settings.MiniPlayerY = y;
        QueueSettingsSave();
    }

    private void ApplyAudioSettings()
    {
        _audioPlayer?.SetNormalization(SoundCheckEnabled);
        _audioPlayer?.SetPlayPauseFade(PlayPauseFadeEnabled, (int)Math.Round(PlayPauseFadeMs));
        _audioPlayer?.SetCrossfade(SongTransitionsActive && IsCrossfadeStyle, (int)Math.Round(CrossfadeDuration));
        ApplyAutoMixToPlayer();
        _audioPlayer?.SetGapless(GaplessPlaybackEnabled);
        // Before SetExclusiveMode: the exclusive rebuild must open the pinned endpoint.
        _audioPlayer?.SetOutputDevice(
            IsOutputDeviceSupported && _selectedOutputDeviceId.Length > 0 ? _selectedOutputDeviceId : null);
        _audioPlayer?.SetExclusiveMode(ExclusiveAudioEnabled);
        _audioPlayer?.SetUpmixMode(UpmixMode);
        ApplyChannelMix();
        _audioPlayer?.ApplyReplayGain(ReplayGainMode ?? "Off", ReplayGainPreampDb);
        ApplyEqualizer();
        _player?.RefreshSignalPath();
    }

    /// <summary>Pushes the AutoMix transition mode/strength/beat-match settings onto the player.</summary>
    private void ApplyAutoMixToPlayer()
    {
        if (_player == null) return;
        _player.AutoMixTransitionMode = MapTransitionMode(SongTransitionsActive, TransitionStyle);
        _player.AutoMixStrength = SongTransitionStrength switch
        {
            "Subtle" => Models.AutoMixStrength.Subtle,
            "Extended" => Models.AutoMixStrength.Extended,
            _ => Models.AutoMixStrength.Balanced,
        };
        _player.AutoMixBeatMatch = SongTransitionBeatMatch;
        _player.AutoMixAvoidAlbums = true; // albums in order stay gapless
    }

    private void ApplyPlayerSettings()
    {
        if (_player == null) return;
        // The Song Transitions toggle + style drive the player's transition machinery;
        // gapless covers natural track changes when transitions are off.
        ApplyAutoMixToPlayer();
        _player.GaplessEnabled = GaplessPlaybackEnabled;
        _player.AutoplayEnabled = AutoplayEnabled;
        _player.KeepPlayedInQueue = KeepPlayedInQueue;
        _player.KeepShuffleOn = KeepShuffleOn;
        _player.PreviousRestartsSong = PreviousRestartsSong;
        _player.SkipSilenceThresholdDb = SkipSilenceThresholdDb;
        _player.SkipSilenceEnabled = SkipSilenceEnabled;
        _player.ShowPlaySource = ShowPlaySource;
        _player.TitleOpensPlaySource = TitleOpensPlaySource;
        _player.RemoveMissingFromQueue = RemoveMissingFromQueue;
        _player.QueueRowLayout = CurrentQueueRowLayout;
        _player.QueuePanelWidth = QueuePanelWidth;
        _player.AllowExplicitContent = AllowExplicitContent;
        _player.TrackTitleMarqueeEnabled = TrackTitleMarqueeEnabled;
        _player.ArtistMarqueeEnabled = ArtistMarqueeEnabled;
        _player.IslandShowSkipButtons = PlaybackBarShowSkipButtons;
        _player.IslandSkipSeconds = PlaybackBarSkipSeconds;
        _player.IslandShowPlaybackSpeed = PlaybackBarShowPlaybackSpeed;
        _player.IslandShowSleepTimer = PlaybackBarShowSleepTimer;
        _player.SleepTimerFadeSeconds = SleepTimerFadeSeconds;
        _player.IslandShowShuffle = PlaybackBarShowShuffle;
        _player.IslandShowEqualizer = PlaybackBarShowEqualizer;
        _player.IslandShowRepeat = PlaybackBarShowRepeat;
        _player.IslandShowFavorite = PlaybackBarShowFavorite;
        _player.IslandShowMiniPlayer = PlaybackBarShowMiniPlayer && MiniPlayerEnabled;
        _player.IslandShowLyricsButton = PlaybackBarShowLyrics;
        _player.IslandArtworkClick = EffectiveArtworkClick.ToString();
        _player.IslandShowTrash = PlaybackBarShowTrash;
        _player.IslandTrashFolder = PlaybackBarTrashFolder ?? string.Empty;
        _player.IslandShowQuickPlaylist = PlaybackBarShowQuickPlaylist;
        _player.IslandShowChapters = PlaybackBarShowChapters;
        _player.IslandShowStop = PlaybackBarShowStop;
        // Exclusive Mode is Windows-only and so is this switch's row: a settings file from a
        // Windows install must not hide the Stop button for good on macOS / Linux.
        _player.IslandStopOnlyInExclusiveMode = PlaybackBarStopOnlyInExclusiveMode && IsExclusiveAudioSupported;
        _player.ExclusiveModeEnabled = ExclusiveAudioEnabled;
        _player.IslandQuickPlaylistIds = _quickPlaylistSlots;
        _player.IslandShowTime = PlaybackBarShowTime;
        _player.IslandTimeShowsTotal = PlaybackBarTimeShowsTotal;
        _player.IslandInlineVolume = PlaybackBarInlineVolume;
        _player.IslandSpreadControls = PlaybackBarSpreadControls;
        _player.WaveformSeekBarEnabled = WaveformSeekBarEnabled;
        _player.LyricsWaveformSeekBarEnabled = LyricsWaveformSeekBarEnabled;
        _player.IslandBackgroundOpacity = Math.Clamp(PlaybackBarBackgroundOpacity, 0, 1);
        _player.IslandTrackBoxOpacity = Math.Clamp(PlaybackBarTrackBoxOpacity, 0, 1);
        // Already clamped by AppSettings.ClampToValidRanges on load; a live
        // SetPlaybackBarWidth writes the same value into _settings first.
        _player.PlaybackBarIslandWidth = _settings.PlaybackBarWidth;
        _player.LyricsFlowingLightEnabled = LyricsFlowingLightEnabled;
        _player.LyricsFlowingStyle = LyricsFlowingStyle;
        _player.LyricsKawarpWarp = LyricsKawarpWarp;
        _player.LyricsKawarpBlur = LyricsKawarpBlur;
        _player.LyricsDriftMovement = LyricsDriftMovement;
        _player.LyricsDriftSaturation = LyricsDriftSaturation;
        _player.LyricsDriftBlur = LyricsDriftBlur;
        _player.LyricsVisualizerEnabled = LyricsVisualizerEnabled && VisualizerEnabled;
        _player.LyricsVisualizerStyle = LyricsVisualizerStyle;
        _player.LyricsVisualizerArtworkColor = LyricsVisualizerArtworkColor;
        _player.LyricsVisualizerFullSpectrum = LyricsVisualizerFullSpectrum;
        // Video mode off: the default clip stays chosen but the colour mode shows (songs and
        // albums with their own keep theirs).
        _player.SetLyricsBackgroundSources(LyricsBackgroundMediaOn ? LyricsBackgroundMediaPath ?? string.Empty : string.Empty,
            new Dictionary<string, string>(_lyricsBackgroundOverrides, StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, string>(_lyricsBackgroundSyncModes, StringComparer.OrdinalIgnoreCase));
        _player.SetLocalMusicVideoOffsets(_localMusicVideoOffsets);
        _player.LyricsBackgroundPausesWithPlayback = LyricsBackgroundPausesWithPlayback;
        _player.LyricsBackgroundPreloadsVideo = LyricsBackgroundPreloadsVideo;
        _player.MusicVideosEnabled = MusicVideosEnabled;
        _player.MusicVideoCornerRadius = MusicVideoRoundedCorners ? 18 : 0;
        _player.MusicVideoAudioEnabled = MusicVideoUseVideoAudio;
        _player.MusicVideoAsBackground = MusicVideoAsBackground;
        _player.MusicVideoAutoFindEnabled = MusicVideoAutoFind;
        _player.MusicVideoQuality = MusicVideoQualities.Normalize(MusicVideoQuality);
        _player.MusicVideoPauseInBackground = MusicVideoPauseInBackground;
        _player.MusicVideoOnlySaved = MusicVideoOnlySaved;
        _player.LyricsFullScreenFocusEnabled = LyricsFullScreenFocusEnabled;
        _player.LyricsFullScreenHideIsland = LyricsFullScreenHideIsland;
        _player.LyricsMinLineOpacity = LyricsMinLineOpacity;
        _player.LyricsJoinSplitWords = LyricsJoinSplitWords;
        _player.LyricsGlowAndLift = LyricsGlowAndLift;
        _player.LyricsCenterWhenNoLyrics = LyricsCenterWhenNoLyrics;
        _player.LyricsPageHideLyrics = LyricsPageHideLyrics;
        _player.LyricsBackgroundBehindSidebar = LyricsBackgroundBehindSidebar;
        _player.LyricsPageTintsWindow = AlbumPageTintWholeWindow && AlbumPageTintEnabled;
        _player.LyricsSaveTarget = LyricsSaveTarget;
        _player.LyricsAutoDownload = LyricsAutoDownload;
        _player.LyricsPreferredType = LyricsPreferredType;
        _player.LyricsUpgradePlain = LyricsUpgradePlain;
        _player.LyricsUpgradeLineSynced = LyricsUpgradeLineSynced;
        _player.LyricsShowTranslations = LyricsShowTranslations;
        _player.LyricsShowRomanization = LyricsShowRomanization;
        _player.LyricsShowBackgroundVocals = LyricsShowBackgroundVocals;
        ApplyMarqueeSwitches();
    }

    /// <summary>
    /// Writes the marquee switches and re-raises them only when one changed: the notification
    /// sends every attached marquee back to its start for another 7 s rest, and ApplyPlayerSettings
    /// runs for dozens of unrelated settings (10-18).
    /// </summary>
    private void ApplyMarqueeSwitches()
    {
        var changed = false;
        void Set(bool current, bool value, Action<bool> write)
        {
            if (current == value) return;
            write(value);
            changed = true;
        }
        Set(Controls.MarqueeTextBlock.GlobalCoverFlowScrollEnabled, CoverFlowMarqueeEnabled, v => Controls.MarqueeTextBlock.GlobalCoverFlowScrollEnabled = v);
        Set(Controls.MarqueeTextBlock.GlobalCoverFlowArtistScrollEnabled, CoverFlowArtistMarqueeEnabled, v => Controls.MarqueeTextBlock.GlobalCoverFlowArtistScrollEnabled = v);
        Set(Controls.MarqueeTextBlock.GlobalCoverFlowAlbumScrollEnabled, CoverFlowAlbumMarqueeEnabled, v => Controls.MarqueeTextBlock.GlobalCoverFlowAlbumScrollEnabled = v);
        Set(Controls.MarqueeTextBlock.GlobalLyricsTitleScrollEnabled, LyricsTitleMarqueeEnabled, v => Controls.MarqueeTextBlock.GlobalLyricsTitleScrollEnabled = v);
        Set(Controls.MarqueeTextBlock.GlobalLyricsArtistScrollEnabled, LyricsArtistMarqueeEnabled, v => Controls.MarqueeTextBlock.GlobalLyricsArtistScrollEnabled = v);
        Set(Controls.MarqueeTextBlock.GlobalMiniPlayerTitleScrollEnabled, MiniPlayerTitleMarqueeEnabled, v => Controls.MarqueeTextBlock.GlobalMiniPlayerTitleScrollEnabled = v);
        Set(Controls.MarqueeTextBlock.GlobalMiniPlayerAlbumScrollEnabled, MiniPlayerAlbumMarqueeEnabled, v => Controls.MarqueeTextBlock.GlobalMiniPlayerAlbumScrollEnabled = v);
        if (changed) Controls.MarqueeTextBlock.NotifyGlobalSettingsChanged();
    }

    private void ApplyEqualizer()
    {
        var (bands, preamp) = GetGraphicEqBands();
        _audioPlayer?.SetAdvancedEqualizer(EqualizerEnabled, bands, preamp);
        _player?.RefreshSignalPath();
    }

    /// <summary>
    /// The 10-band graphic curve + preamp currently in effect. Named presets keep
    /// LibVLC's exact preset bands and preamp; Custom maps the parametric bands
    /// onto the graphic frequencies via <see cref="ParametricEqMath"/>.
    /// </summary>
    private (float[] bands, float preamp) GetGraphicEqBands()
    {
        if (SelectedEqPresetIndex > 0 &&
            TryGetVlcPresetCurve(SelectedEqPresetIndex - 1, out var presetBands, out var presetPreamp))
            return (presetBands, ParametricEqMath.ApplyUserPreamp(presetPreamp, EqPreampDb));

        // Custom curves ride VLC's EQ filter, which attenuates its input by
        // EQZ_IN_FACTOR (−12 dB); the unity preamp cancels that so the overall
        // level stays at native and only the shaped bands move. A side effect:
        // an all-zero Custom curve no longer trips the flat-bypass (preamp is
        // non-zero) — it plays through the EQ at exact unity instead, which
        // also avoids a live filter-chain rebuild (audio dropout) every time a
        // drag crosses flat.
        return (ParametricEqMath.MapToGraphicBands(
            EqBands.Select(b => new ParametricEqBand { FrequencyHz = b.FrequencyHz, GainDb = b.GainDb, Q = b.Q })),
            ParametricEqMath.ApplyUserPreamp(ParametricEqMath.VlcEqUnityPreampDb, EqPreampDb));
    }

    /// <summary>Maps the Song Transitions master toggle + style to the player's transition mode.</summary>
    public static Models.AutoMixTransitionMode MapTransitionMode(bool enabled, string style)
    {
        if (!enabled) return Models.AutoMixTransitionMode.Off;
        return string.Equals(style, "AutoMix", StringComparison.OrdinalIgnoreCase)
            ? Models.AutoMixTransitionMode.AutoMix
            : Models.AutoMixTransitionMode.Crossfade;
    }

    /// <summary>One-time migration: legacy CrossfadeEnabled becomes SongTransitions + Crossfade style.</summary>
    public static void MigrateTransitionSettings(Models.AppSettings s)
    {
        if (s.CrossfadeEnabled && !s.SongTransitionsEnabled)
        {
            s.SongTransitionsEnabled = true;
            s.TransitionStyle = "Crossfade";
        }
    }

    private static bool TryGetVlcPresetCurve(int vlcPresetIndex, out float[] bands, out float preamp)
    {
        bands = new float[10];
        preamp = 0f;
        try
        {
            using var tempEq = new LibVLCSharp.Shared.Equalizer((uint)vlcPresetIndex);
            for (uint i = 0; i < 10; i++)
                bands[i] = Math.Clamp(tempEq.Amp(i), -12f, 12f);
            preamp = Math.Clamp(tempEq.Preamp, -20f, 20f);
            // VLC's presets carry ~+12 dB preamp because the EQ filter itself
            // attenuates by EQZ_IN_FACTOR (−12 dB) — preset preamps are unity
            // make-up, not a boost. Zeroing Flat's preamp makes the whole curve
            // register as flat so the player takes the true-bypass branch (no
            // filter in the chain) instead of running a unity-gain filter.
            if (vlcPresetIndex == 0) preamp = 0f;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Applies an EQ preset by name for per-track overrides.
    /// Pass empty/null to restore the global EQ setting.
    /// </summary>
    public void ApplyEqPresetByName(string? presetName)
    {
        _trackEqPresetOverride = string.IsNullOrEmpty(presetName) ? null : presetName;
        // The master switch wins over a per-track preset: off means off (GitHub #94).
        if (string.IsNullOrEmpty(presetName) || !EqualizerEnabled)
        {
            ApplyEqualizer();
            return;
        }

        if (FindUserEqPreset(presetName) is { } user)
        {
            // A user preset carries its own pre-amp, so the global one does not ride on top.
            _audioPlayer?.SetAdvancedEqualizer(true,
                ParametricEqMath.MapToGraphicBands(user.Bands),
                ParametricEqMath.ApplyUserPreamp(ParametricEqMath.VlcEqUnityPreampDb, user.PreampDb));
            return;
        }

        // Hidden (deleted) built-ins still resolve: hiding only tidies the dropdown, it must
        // not silently break a track tagged with that preset.
        var index = Array.IndexOf(EqPresetNames, presetName);
        // index 0 = "Custom", 1 = "Flat" = VLC preset 0
        if (index <= 0 || !TryGetVlcPresetCurve(index - 1, out var bands, out var preamp))
        {
            ApplyEqualizer();
            return;
        }

        _audioPlayer?.SetAdvancedEqualizer(true, bands, ParametricEqMath.ApplyUserPreamp(preamp, EqPreampDb));
    }

    /// <summary>Forget the per-track preset once nothing is playing (the next Play sets it again).</summary>
    public void ClearTrackEqPresetOverride() => _trackEqPresetOverride = null;

    private void QueueEqualizerSave()
    {
        _eqSaveDebounceCts?.Cancel();
        _eqSaveDebounceCts?.Dispose();
        var cts = new CancellationTokenSource();
        _eqSaveDebounceCts = cts;
        _ = SaveEqualizerDebouncedAsync(cts.Token);
    }

    // ── Debounced settings save ────────────────────────────────────────────
    // Everything driven by a continuous control (sliders, the accent colour picker,
    // text boxes) must persist on a trailing edge, not per input sample.
    //
    // Each SaveAsync is a full SyncToSettings + JsonSerializer.SerializeToNode + DPAPI
    // encrypt on the *calling* (UI) thread before SaveJsonAsync's Task.Run, plus a
    // temp-file write and rename. Sliders are driven straight off PointerMoved, so a
    // single drag produced dozens of those; the accent picker additionally rebuilt and
    // re-merged the whole accent ResourceDictionary per sample.
    private const int SettingsSaveDebounceMs = 250;
    private CancellationTokenSource? _settingsSaveDebounceCts;

    /// <summary>Persists settings on a trailing edge. Safe to call per input sample.</summary>
    private void QueueSettingsSave()
    {
        _settingsSaveDebounceCts?.Cancel();
        _settingsSaveDebounceCts?.Dispose();
        var cts = new CancellationTokenSource();
        _settingsSaveDebounceCts = cts;
        _ = SaveSettingsDebouncedAsync(cts.Token);
    }

    private async Task SaveSettingsDebouncedAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(SettingsSaveDebounceMs, token);
            if (token.IsCancellationRequested) return;
            await SaveAsync();
        }
        catch (OperationCanceledException) { /* superseded by a newer change */ }
    }

    /// <summary>
    /// Flushes any pending debounced save immediately. Called on window close so the
    /// last drag/keystroke can't be lost to a cancelled timer.
    /// </summary>
    public async Task FlushPendingSaveAsync()
    {
        _settingsSaveDebounceCts?.Cancel();
        _eqSaveDebounceCts?.Cancel();
        try { await SaveAsync(); }
        finally { _collectionSnapshot = null; }
    }

    // UI-thread snapshot of the ObservableCollections SyncToSettings reads, taken before
    // a save is handed to a worker thread. Null on every normal (UI-thread) save.
    private sealed record CollectionSnapshot(List<string> MusicFolders, List<FolderRule> FolderRules);
    private CollectionSnapshot? _collectionSnapshot;

    /// <summary>
    /// Captures the UI-bound collections so a background save can serialize them without
    /// enumerating a collection the UI thread may be mutating. Call on the UI thread
    /// immediately before an off-thread <see cref="FlushPendingSaveAsync"/>.
    /// </summary>
    public void SnapshotCollectionsForSave()
    {
        _collectionSnapshot = new CollectionSnapshot(
            MusicFolders.ToList(),
            FolderRules
                .Where(r => !string.IsNullOrWhiteSpace(r.Path))
                .Select(r => new FolderRule
                {
                    Path = r.Path.Trim(),
                    Include = r.Include,
                    Enabled = r.Enabled
                })
                .ToList());
    }

    private async Task SaveEqualizerDebouncedAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(EqSaveDebounceMs, token);
            if (token.IsCancellationRequested) return;
            await SaveAsync();
        }
        catch (OperationCanceledException)
        {
            // Newer EQ edits superseded this pending save.
        }
    }

    /// <summary>Replace the editable band list (count clamped to 5–10), without firing per-band edits.</summary>
    private void SetEqBands(IEnumerable<ParametricEqBand> bands)
    {
        var wasSuppressed = _suppressEqNotify;
        _suppressEqNotify = true;
        EqBands.Clear();
        foreach (var b in bands.Take(ParametricEqMath.MaxBands))
            EqBands.Add(new EqBandViewModel(b.FrequencyHz, b.GainDb, b.Q, OnEqBandEdited));
        while (EqBands.Count < ParametricEqMath.MinBands)
        {
            EqBands.Add(new EqBandViewModel(
                ParametricEqMath.GraphicBandFrequencies[EqBands.Count], 0, ParametricEqMath.DefaultQ, OnEqBandEdited));
        }
        _suppressEqNotify = wasSuppressed;
        OnPropertyChanged(nameof(CanAddEqBand));
        OnPropertyChanged(nameof(CanRemoveEqBand));
        RaiseEqCurveChanged();
    }

    // ── Theme commands ──

    [RelayCommand] private void SetGrayTheme() => ApplyTheme("Gray");
    [RelayCommand] private void SetDarkTheme() => ApplyTheme("Dark");
    [RelayCommand] private void SetLightTheme() => ApplyTheme("Light");
    [RelayCommand] private void SetMidnightTheme() => ApplyTheme("Midnight");
    [RelayCommand] private void SetInkTheme() => ApplyTheme("Ink");
    [RelayCommand] private void SetSmokeTheme() => ApplyTheme("Smoke");
    [RelayCommand] private void SetSystemTheme() => ApplyTheme("System");

    // AppSettings.AccentBeforeCustomTheme*: kept here and written by SyncToSettings, as a save
    // re-bases _settings on the file first.
    private string? _accentBeforeCustomThemeHex;
    private string? _accentBeforeCustomThemeName;

    /// <summary>The accent the user had before a custom or pack theme took over, for the theme's
    /// going (deleted, its pack switched off or removed) to put back. Switching between such
    /// themes keeps the first one.</summary>
    private void RememberAccentBeforeTheme()
    {
        if (!string.IsNullOrEmpty(ActiveCustomThemeId) || !string.IsNullOrEmpty(ActivePackThemeKey)) return;
        _accentBeforeCustomThemeHex = ActiveAccentHex;
        _accentBeforeCustomThemeName = ActiveAccentName;
    }

    /// <summary>A custom or pack theme went away: its accent goes with it, back to the one picked
    /// before the theme (else Crimson). An accent picked while the theme was on stays.</summary>
    private void PutBackAccentBeforeTheme(string? themeAccentHex)
    {
        if (themeAccentHex != null
            && string.Equals(ActiveAccentName, "Custom", StringComparison.OrdinalIgnoreCase)
            && string.Equals(ActiveAccentHex, themeAccentHex, StringComparison.OrdinalIgnoreCase))
        {
            var before = NormalizeAccentHex(_accentBeforeCustomThemeHex ?? string.Empty);
            if (before != null)
                ApplyAccent(before, string.IsNullOrWhiteSpace(_accentBeforeCustomThemeName) ? "Custom" : _accentBeforeCustomThemeName!);
            else
                ApplyAccent("#E74856", "Crimson");
        }
        _accentBeforeCustomThemeHex = null;
        _accentBeforeCustomThemeName = null;
    }

    [RelayCommand]
    private void ApplyCustomTheme(string id)
    {
        var tile = CustomThemes.FirstOrDefault(t => t.Id == id);
        if (tile == null) return;

        RememberAccentBeforeTheme();
        foreach (var t in CustomThemes) t.IsActive = t.Id == id;
        ActiveCustomThemeId = id;
        ActivePackThemeKey = null;
        foreach (var t in PackThemes) t.IsActive = false;
        SetActiveThemeFlags("__Custom");

        ApplyAccent(tile.AccentHex, "Custom");
        ThemeChanged?.Invoke(this, ResolveActiveThemeKey());

        if (_settingsLoaded) _ = SaveAsync();
    }

    [RelayCommand]
    private void DeleteCustomTheme(string id)
    {
        var tile = CustomThemes.FirstOrDefault(t => t.Id == id);
        if (tile == null) return;
        CustomThemes.Remove(tile);

        if (ActiveCustomThemeId == id)
        {
            ActiveCustomThemeId = null;
            SetActiveThemeFlags("Gray");
            PutBackAccentBeforeTheme(tile.AccentHex);
            ThemeChanged?.Invoke(this, ResolveActiveThemeKey());
        }

        if (_settingsLoaded) _ = SaveAsync();
    }

    [RelayCommand]
    private async Task OpenThemeEditorAsync(string? existingId)
    {
        var existingTile = string.IsNullOrEmpty(existingId)
            ? null
            : CustomThemes.FirstOrDefault(t => t.Id == existingId);

        CustomThemeDefinition? existingDef = null;
        if (existingTile != null)
        {
            existingDef = new CustomThemeDefinition
            {
                Id = existingTile.Id,
                Name = existingTile.Name,
                BaseMode = existingTile.BaseMode,
                MainBackgroundHex = existingTile.MainHex,
                SidebarBackgroundHex = existingTile.SidebarHex,
                AccentHex = existingTile.AccentHex,
            };
        }

        var nameBlocklist = CustomThemes
            .Where(t => existingTile == null || t.Id != existingTile.Id)
            .Select(t => t.Name);

        var vm = new ThemeEditorViewModel(existingDef, nameBlocklist);
        var dialog = new Views.ThemeEditorDialog(vm);

        var owner = (Avalonia.Application.Current?.ApplicationLifetime
                      as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (owner != null)
        {
            Helpers.DialogHelper.SizeToOwner(dialog, owner);
            await dialog.ShowDialog(owner);
        }
        else dialog.Show();

        if (dialog.Result == null) return;

        var result = dialog.Result;
        var wasActive = existingTile?.IsActive == true;
        if (existingTile != null)
        {
            existingTile.Name = result.Name;
            existingTile.BaseMode = result.BaseMode;
            existingTile.MainHex = result.MainBackgroundHex;
            existingTile.SidebarHex = result.SidebarBackgroundHex;
            existingTile.AccentHex = result.AccentHex;
        }
        else
        {
            CustomThemes.Add(new CustomThemeTile
            {
                Id = result.Id,
                Name = result.Name,
                BaseMode = result.BaseMode,
                MainHex = result.MainBackgroundHex,
                SidebarHex = result.SidebarBackgroundHex,
                AccentHex = result.AccentHex,
            });
        }

        // Activate new themes right away; re-apply an edited theme only if it was
        // already the active one — editing must not steal activation.
        if (existingTile == null || wasActive)
            ApplyCustomTheme(result.Id);
        else if (_settingsLoaded)
            _ = SaveAsync();
    }

    // ── Accent commands ──

    /// <summary>Re-build the swatches list from App.AccentPresets, marking the current pick as active.</summary>
    private void RebuildAccentSwatches()
    {
        AccentSwatches.Clear();
        foreach (var p in App.AccentPresets)
        {
            AccentSwatches.Add(new AccentSwatch
            {
                Name = p.Name,
                Hex = p.Hex,
                IsActive = IsAccentSwatch(p.Name, p.Hex, ActiveAccentName, ActiveAccentHex),
            });
        }
        IsCustomAccentSelected = !AccentSwatches.Any(s => s.IsActive);
    }

    /// <summary>Whether the accent (<paramref name="name"/>, <paramref name="hex"/>) is this swatch:
    /// its name and its colour both. The 08-31 palette dropped names ("Red") and recoloured kept ones
    /// ("Navy"), so a saved name alone ringed no swatch, or one showing another colour; such an
    /// accent is a custom colour.</summary>
    private static bool IsAccentSwatch(string swatchName, string swatchHex, string? name, string? hex) =>
        string.Equals(swatchName, name, StringComparison.OrdinalIgnoreCase)
        && string.Equals(swatchHex, hex, StringComparison.OrdinalIgnoreCase);

    [RelayCommand]
    private void ApplyAccentPreset(AccentSwatch? swatch)
    {
        if (swatch == null) return;
        ApplyAccent(swatch.Hex, swatch.Name);
    }

    [RelayCommand]
    private void ApplyCustomAccent()
    {
        var hex = NormalizeAccentHex(CustomAccentHex);
        if (hex == null) return;
        try { _ = Avalonia.Media.Color.Parse(hex); }
        catch { return; }
        ApplyAccent(hex, "Custom");
    }

    private bool _suppressPickerSync;
    private bool _suppressCustomHexHandler;

    private void ApplyAccent(string hex, string presetName)
    {
        ActiveAccentHex = hex;
        ActiveAccentName = presetName;
        _settings.AccentColorHex = hex;
        _settings.AccentPresetName = presetName;
        foreach (var s in AccentSwatches)
            s.IsActive = IsAccentSwatch(s.Name, s.Hex, presetName, hex);
        IsCustomAccentSelected = !AccentSwatches.Any(s => s.IsActive);

        // Keep the custom picker in sync when the change comes from a preset click,
        // without re-entering OnPickerColorChanged and stomping the preset name.
        if (!_suppressPickerSync)
        {
            try
            {
                var parsed = Avalonia.Media.Color.Parse(hex);
                if (parsed != PickerColor)
                {
                    _suppressPickerSync = true;
                    try { PickerColor = parsed; }
                    finally { _suppressPickerSync = false; }
                }
            }
            catch { /* invalid hex shouldn't reach here */ }
        }

        // Keep the custom picker's hex-row swatch in lockstep with the active accent,
        // even when the change came from a preset click. Suppress the custom-hex handler
        // so it doesn't re-enter ApplyAccent and stomp the just-set preset name.
        if (!string.Equals(CustomAccentHex, hex, StringComparison.OrdinalIgnoreCase))
        {
            _suppressCustomHexHandler = true;
            try { CustomAccentHex = hex; }
            finally { _suppressCustomHexHandler = false; }
        }

        AccentChanged?.Invoke(this, hex);
        // Debounced: the colour picker pushes a new hex on every pointer-move, and each
        // save is a full serialize + DPAPI encrypt on the UI thread. The live accent
        // (AccentChanged above) still applies immediately.
        QueueSettingsSave();
    }

    private static string? NormalizeAccentHex(string? value)
    {
        var hex = (value ?? string.Empty).Trim();
        if (!hex.StartsWith('#')) hex = "#" + hex;

        // 6 hex digits only. The old `Length is 7 or 9` accepted #AARRGGBB, so a pasted
        // "#40E74856" produced a 25%-opaque accent across the entire app; and with no
        // digit validation "#ZZZZZZ" passed here and failed later inside a swallowing try.
        if (hex.Length != 7) return null;
        for (var i = 1; i < hex.Length; i++)
            if (!Uri.IsHexDigit(hex[i])) return null;

        return hex;
    }

    private void ApplyTheme(string themeKey)
    {
        ActiveCustomThemeId = null;
        foreach (var t in CustomThemes)
            t.IsActive = false;
        ActivePackThemeKey = null;
        foreach (var t in PackThemes)
            t.IsActive = false;

        SetActiveThemeFlags(themeKey);
        ThemeChanged?.Invoke(this, ResolveActiveThemeKey());
        _ = SaveAsync();
    }

    private void SetActiveThemeFlags(string themeKey)
    {
        IsGrayTheme = themeKey == "Gray";
        IsDarkTheme = themeKey == "Dark";
        IsLightTheme = themeKey == "Light";
        IsMidnightTheme = themeKey == "Midnight";
        IsInkTheme = themeKey == "Ink";
        IsSmokeTheme = themeKey == "Smoke";
        IsSystemTheme = themeKey == "System";

        if (themeKey == "__Custom") return; // custom-theme active: all built-in flags stay false

        // Default-safety: if no flag matched, fall back to Gray.
        if (!IsGrayTheme && !IsDarkTheme && !IsLightTheme && !IsMidnightTheme
            && !IsInkTheme && !IsSmokeTheme && !IsSystemTheme)
            IsGrayTheme = true;
    }

    private static CustomThemeTile MapDefToTile(CustomThemeDefinition def) => new()
    {
        Id = def.Id,
        Name = def.Name,
        AccentHex = def.AccentHex,
        SidebarHex = def.SidebarBackgroundHex,
        MainHex = def.MainBackgroundHex,
        BaseMode = def.BaseMode,
    };

    /// <summary>Returns the theme key to apply now.</summary>
    private string ResolveActiveThemeKey()
    {
        if (!string.IsNullOrEmpty(ActiveCustomThemeId)) return "Custom:" + ActiveCustomThemeId;
        if (!string.IsNullOrEmpty(ActivePackThemeKey)) return App.PackThemePrefix + ActivePackThemeKey;
        if (IsSystemTheme) return _appliedSystemTheme = ResolveSystemTheme();
        if (IsLightTheme) return "Light";
        if (IsDarkTheme) return "Dark";
        if (IsMidnightTheme) return "Midnight";
        if (IsInkTheme) return "Ink";
        if (IsSmokeTheme) return "Smoke";
        return "Gray";
    }

    // ── Property change handlers ──

    partial void OnScanOnStartupChanged(bool value)
    {
        _settings.ScanOnStartup = value;
        _ = SaveAsync();
    }

    partial void OnWatchFoldersEnabledChanged(bool value)
    {
        _settings.WatchFoldersEnabled = value;
        _ = SaveAsync();
        // Start/stop the filesystem watchers to match the new preference.
        App.Services?.GetService<ILibraryWatcherService>()?.Refresh();
    }

    partial void OnHideSongsOnDisconnectedDrivesChanged(bool value)
    {
        _settings.HideSongsOnDisconnectedDrives = value;
        if (!_settingsLoaded) return;
        // Saved first, so a scan starting meanwhile reads the switch as it is now. The drive
        // check (OfflineFoldersCoordinator) follows the property change.
        _ = SaveAsync();
    }

    partial void OnSkipKnownSongsChanged(bool value)
    {
        _settings.SkipKnownSongs = value;
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnInboxEnabledChanged(bool value)
    {
        _settings.InboxEnabled = value;
        if (!_settingsLoaded) return;
        _ = ApplyInboxEnabledAsync(value);
    }

    /// <summary>Saves the Inbox switch; off moves every song waiting in the Inbox into the
    /// library, so nothing stays hidden once the feature is gone. Saved first, so a scan
    /// starting meanwhile reads "off".</summary>
    internal async Task ApplyInboxEnabledAsync(bool enabled)
    {
        try
        {
            await SaveAsync();
            if (enabled) return;
            var waiting = _library.AllTracks.Where(t => t.IsInInbox).Select(t => t.Id).ToList();
            if (waiting.Count > 0)
                await _library.AcceptInboxTracksAsync(waiting);
        }
        catch (Exception ex)
        {
            DebugLog.Write("Settings", $"Inbox switch failed: {ex.Message}");
        }
    }

    partial void OnUseEmbeddedArtworkChanged(bool value)
    {
        // Keep the extractor's static mirror current even during settings load, so
        // the first scan after startup honors a persisted "off" without a toggle flip.
        Services.MetadataService.UseEmbeddedArtwork = value;
        if (_suspendSettingPersistence) return;
        _settings.UseEmbeddedArtwork = value;
        _ = SaveAsync();
        // Turning it on can immediately heal albums that only carry tag art; turning
        // it off keeps covers already cached, matching the cache's fill-once design.
        if (value) _ = _library.BackfillMissingArtworkAsync();
    }

    partial void OnIncludePrereleaseUpdatesChanged(bool value)
    {
        _settings.IncludePrereleaseUpdates = value;
        _ = SaveAsync();

        // Back on the stable channel: a queued pre-release must not install at the next launch.
        if (!value && AutoStore.Load()?.Pending is { IsPrerelease: true })
        {
            ResetReadyInstallIfQueued();
            DiscardAutoInstall(cancelDownload: false, "pre-release updates turned off");
            if (!IsUpToDate) _ = CheckForUpdateSilentAsync(); // IsUpToDate re-asks just below
        }
        // Nor may one still downloading; DownloadUpdateCoreAsync then re-asks the stable channel.
        if (!value && _autoDownloadRunning && _autoDownloadPrerelease) _updateCts?.Cancel();

        // "Up to date" was answered for the other channel; re-ask for this one.
        if (IsUpToDate)
        {
            IsUpToDate = false;
            _ = CheckForUpdateSilentAsync();
        }
    }

    partial void OnAutoInstallUpdatesChanged(bool value)
    {
        // Off must never leave an install queued for the next launch, even during a settings reset.
        if (!value) DiscardAutoInstall(cancelDownload: true, "turned off");
        if (_suspendSettingPersistence) return;
        _settings.AutoInstallUpdates = value;
        _ = SaveAsync();
        DebugLog.Write("Updater", $"Auto-update turned {(value ? "on" : "off")}.");
        if (!value) return;
        _autoDownloadCancelled = false; // switching it on again is a fresh go-ahead
        _ = CheckForUpdateSilentAsync();
    }

    /// <summary>Command palette › Toggle crossfade: Song Transitions on in the Crossfade style,
    /// or off when that is what plays. It flipped a mirror property nothing read, so the
    /// command did nothing.</summary>
    public void ToggleCrossfade()
    {
        if (SongTransitionsEnabled && IsCrossfadeStyle)
        {
            SongTransitionsEnabled = false;
            return;
        }
        IsCrossfadeStyle = true;
        SongTransitionsEnabled = true;
    }

    partial void OnPlayPauseFadeEnabledChanged(bool value)
    {
        ApplyAudioSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnSkipSilenceEnabledChanged(bool value)
    {
        if (_player != null) _player.SkipSilenceEnabled = value;
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnSkipSilenceThresholdDbChanged(double value)
    {
        var clamped = Math.Clamp(Math.Round(value), AppSettings.SkipSilenceThresholdMin, AppSettings.SkipSilenceThresholdMax);
        if (clamped != value)
        {
            SkipSilenceThresholdDb = clamped;
            return;
        }
        if (_player != null) _player.SkipSilenceThresholdDb = value;
        if (_settingsLoaded) QueueSettingsSave();
    }

    partial void OnPlayPauseFadeMsChanged(double value)
    {
        var clamped = Math.Clamp(value, 100, 2000);
        if (clamped != value)
        {
            PlayPauseFadeMs = clamped;
            return;
        }
        // Slider-driven: only the fade length moved (see OnCrossfadeDurationChanged).
        _audioPlayer?.SetPlayPauseFade(PlayPauseFadeEnabled, (int)Math.Round(PlayPauseFadeMs));
        if (_settingsLoaded) QueueSettingsSave();
    }

    partial void OnUiScalePercentChanged(int value)
    {
        var snapped = AppSettings.SnapUiScale(value);
        if (snapped != value)
        {
            UiScalePercent = snapped;
            return;
        }
        OnPropertyChanged(nameof(SelectedUiScaleOption));
        // Live: every open window re-lays out at the new size (and so does the next one).
        Noctis.Helpers.UiScale.SetFactor(value / 100.0);
        if (_settingsLoaded && !_suspendSettingPersistence) QueueSettingsSave();
    }

    partial void OnPlayCountThresholdPercentChanged(int value)
    {
        var snapped = AppSettings.SnapPlayCountThreshold(value);
        if (snapped != value)
        {
            PlayCountThresholdPercent = snapped;
            return;
        }
        OnPropertyChanged(nameof(SelectedPlayCountThresholdOption));
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnImportDroppedMediaChanged(bool value)
    {
        _settings.ImportDroppedMedia = value;
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnPlaylistShowAlbumHeadersChanged(bool value) { _settings.PlaylistShowAlbumHeaders = value; if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnPlaylistShowNewBadgeChanged(bool value) { _settings.PlaylistShowNewBadge = value; if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnPlaylistShowAddedColumnChanged(bool value) { _settings.PlaylistShowAddedColumn = value; if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnPlaylistShowFavoriteColumnChanged(bool value) { _settings.PlaylistShowFavoriteColumn = value; if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnAlbumShowSongHeartsChanged(bool value) { _settings.AlbumShowSongHearts = value; if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnAlbumShowMissingSongsChanged(bool value) { _settings.AlbumShowMissingSongs = value; if (_settingsLoaded) _ = SaveAsync(); }

    partial void OnSongTransitionsEnabledChanged(bool value)
    {
        ApplyAudioSettings();
        ApplyPlayerSettings();
        _ = SaveAsync();
    }

    partial void OnTransitionStyleChanged(string value)
    {
        OnPropertyChanged(nameof(IsCrossfadeStyle));
        OnPropertyChanged(nameof(IsAutoMixStyle));
        ApplyAudioSettings();
        ApplyPlayerSettings();
        _ = SaveAsync();
    }

    partial void OnSongTransitionStrengthChanged(string value)
    {
        ApplyAudioSettings();
        ApplyPlayerSettings();
        _ = SaveAsync();
    }

    partial void OnSongTransitionBeatMatchChanged(bool value)
    {
        ApplyAudioSettings();
        ApplyPlayerSettings();
        _ = SaveAsync();
    }

    partial void OnCrossfadeDurationChanged(double value)
    {
        var clamped = Math.Clamp(value, 1, 12);
        if (clamped != value)
        {
            CrossfadeDuration = clamped;
            return;
        }

        // Slider-driven: only the crossfade length moved. The whole ApplyAudioSettings per drag
        // sample also rebuilt the EQ curve and re-applied it and ReplayGain (10-18).
        _audioPlayer?.SetCrossfade(SongTransitionsActive && IsCrossfadeStyle, (int)Math.Round(CrossfadeDuration));
        QueueSettingsSave();
    }

    partial void OnSoundCheckEnabledChanged(bool value)
    {
        ApplyAudioSettings();
        _ = SaveAsync();
    }

    /// <summary>The line under the Exclusive Mode toggle: hidden while it is off, the paused
    /// notice while this session fell back to shared output, else the player's status.</summary>
    private string ExclusiveStatusFor(string status) =>
        !ExclusiveAudioEnabled ? ""
        : _audioPlayer is { ExclusiveModePaused: true } ? Loc.T("Settings.ExclusiveModePaused")
        : status;

    partial void OnExclusiveAudioEnabledChanged(bool value)
    {
        _audioPlayer?.SetExclusiveMode(value);
        if (_player != null) _player.ExclusiveModeEnabled = value; // the island's Stop button
        // Transitions follow (SongTransitionsActive): off while exclusive, back on after.
        _audioPlayer?.SetCrossfade(CrossfadeEnabled, (int)Math.Round(CrossfadeDuration));
        ApplyAutoMixToPlayer();
        _player?.RefreshSignalPath();
        if (!value) ExclusiveAudioStatus = "";
        RefreshChannelMixAvailability();
        _ = SaveAsync();
    }

    partial void OnSidebarHoverExpandChanged(bool value)
    {
        _ = SaveAsync();
    }

    partial void OnSidebarAutoHideChanged(bool value)
    {
        if (_settingsLoaded) _ = SaveAsync();
    }

    /// <summary>
    /// Discord (Luwi 11-25): Ctrl/⌘+B and dragging the sidebar's edge flip "Keep sidebar
    /// expanded" without opening Settings. The same property the switch binds, so it lays out
    /// and saves the same way. Not while "Hide sidebar until hover" is on, where Settings greys
    /// the switch out too (GitHub #233). Returns whether it changed.
    /// </summary>
    public bool TrySetSidebarPinned(bool pinned)
    {
        if (SidebarAutoHide || SidebarAlwaysExpanded == pinned) return false;
        SidebarAlwaysExpanded = pinned;
        return true;
    }

    /// <summary>Persists a finished drag of the sidebar's edge (Discord 11-27). MainWindow
    /// lays the sidebar out at the new width.</summary>
    public void SetSidebarExpandedWidth(double width) => SidebarExpandedWidth = SidebarWidthMetrics.Clamp(width);

    partial void OnSidebarExpandedWidthChanged(double value)
    {
        var clamped = SidebarWidthMetrics.Clamp(value);
        if (clamped != value)
        {
            SidebarExpandedWidth = clamped;
            return;
        }
        if (_settingsLoaded && !_suspendSettingPersistence) QueueSettingsSave();
    }

    partial void OnSidebarAlwaysExpandedChanged(bool value)
    {
        // Raised even while settings are loading so a persisted "on" pins the sidebar
        // as soon as the value lands; the save itself stays gated on a finished load.
        SidebarAlwaysExpandedChanged?.Invoke(this, value);
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnLiquidGlassEnabledChanged(bool value)
    {
        // Raised even while settings are loading so a persisted "on" is applied as
        // soon as the value lands; the save itself stays gated on a finished load.
        LiquidGlassChanged?.Invoke(this, value);
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnPlaybackBarBackgroundOpacityChanged(double value)
    {
        var clamped = Math.Clamp(value, 0, 1);
        if (clamped != value)
        {
            PlaybackBarBackgroundOpacity = clamped;
            return;
        }

        // Slider-driven: push just this value. The whole ApplyPlayerSettings per drag sample
        // also re-raised the marquee switches, snapping every scrolling title back (10-18).
        if (_player != null) _player.IslandBackgroundOpacity = value;
        if (_settingsLoaded && !_suspendSettingPersistence) QueueSettingsSave();
    }

    partial void OnBackgroundBlurAmountChanged(double value)
    {
        var clamped = double.IsFinite(value) ? Math.Clamp(value, 0, 1) : AppSettings.BackgroundBlurAmountDefault;
        if (clamped != value)
        {
            BackgroundBlurAmount = clamped;
            return;
        }

        // Live: an open Settings sheet re-blurs its backdrop as the thumb moves, the next
        // pop-up uses the new strength.
        Noctis.Controls.BackdropSnapshot.BlurRadius = BackdropRadiusFor(value);
        if (_settingsLoaded && !_suspendSettingPersistence) QueueSettingsSave();
    }

    partial void OnPlaybackBarTrackBoxOpacityChanged(double value)
    {
        var clamped = Math.Clamp(value, 0, 1);
        if (clamped != value)
        {
            PlaybackBarTrackBoxOpacity = clamped;
            return;
        }

        // Slider-driven: push just this value (see OnPlaybackBarBackgroundOpacityChanged).
        if (_player != null) _player.IslandTrackBoxOpacity = value;
        if (_settingsLoaded && !_suspendSettingPersistence) QueueSettingsSave();
    }

    partial void OnMiniPlayerBackgroundOpacityChanged(double value)
    {
        var clamped = double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0.35;
        if (clamped != value)
        {
            MiniPlayerBackgroundOpacity = clamped;
            return;
        }

        // No Apply* step: the mini player's card binds this property directly, so the
        // change is live. Slider-driven, so the write is debounced like the bar's.
        if (_settingsLoaded && !_suspendSettingPersistence) QueueSettingsSave();
    }

    partial void OnMiniPlayerFrostedBackgroundChanged(bool value)
    {
        // MiniPlayerWindow listens to this property and re-applies its transparency hint.
        if (_suspendSettingPersistence) return;
        _ = SaveAsync();
    }

    partial void OnMiniPlayerScaleControlsChanged(bool value)
    {
        // MiniPlayerWindow listens to this property and rescales its controls.
        if (_suspendSettingPersistence) return;
        _ = SaveAsync();
    }

    partial void OnTaskbarProgressEnabledChanged(bool value)
    {
        // MainWindow listens to this property to paint/clear the taskbar overlay.
        if (_suspendSettingPersistence) return;
        _ = SaveAsync();
    }

    partial void OnTaskbarMediaControlsEnabledChanged(bool value)
    {
        // MainWindow listens to this property to show/hide the thumbnail buttons.
        if (_suspendSettingPersistence) return;
        _ = SaveAsync();
    }

    partial void OnCollapseAlbumEditionsChanged(bool value)
    {
        if (_suspendSettingPersistence) return;
        _ = SaveAsync();
    }

    // The library reads both album-grouping settings itself at load (before its first index
    // build), so only a real flip after load reaches it.
    partial void OnAlbumGroupingEnabledChanged(bool value)
    {
        if (_suspendSettingPersistence) return;
        _ = SaveAsync();
        _ = ApplyAlbumGroupingAsync(value);
    }

    partial void OnAlbumGroupingWriteTagsChanged(bool value)
    {
        if (_suspendSettingPersistence) return;
        _ = SaveAsync();
        _ = ApplyAlbumGroupingWriteTagsAsync(value);
    }

    // Guards the status line against a superseded flip finishing after a newer one.
    private int _albumGroupingApplyGeneration;

    /// <summary>
    /// Owner 12-18: the switch folds "Save Grouping to Files" in or out (CollapsibleContent's
    /// Glide), and the regroup waits for that fold to play out. Started with the flip, the
    /// library's rebuild allocated 3-21 MB on a 4,333-song library while the fold moved, with
    /// 5-40 ms of GC pauses in it (SettingsGroupingFold1218Tests's probe; Hide Small Artists'
    /// fold: 0.3 MB, none), so this one fold stuttered where every other glides.
    /// </summary>
    internal static TimeSpan AlbumGroupingFoldWait(bool opening) =>
        (opening ? Noctis.Controls.CollapsibleContent.GlideOpenDuration : Noctis.Controls.CollapsibleContent.GlideCloseDuration)
        + TimeSpan.FromMilliseconds(40);

    /// <summary>GitHub #193: regroups or splits the indexed library right away (a rescan reuses
    /// unchanged files, so it never would) and says how many songs moved. Right after the
    /// switch's fold (<see cref="AlbumGroupingFoldWait"/>); flipped again meanwhile, only the
    /// last flip runs.</summary>
    private async Task ApplyAlbumGroupingAsync(bool value)
    {
        var generation = ++_albumGroupingApplyGeneration;
        SetScanStatus(Loc.T(value ? "Settings.AlbumGroupingGrouping" : "Settings.AlbumGroupingSplitting"));
        await Task.Delay(AlbumGroupingFoldWait(opening: value));
        if (generation != _albumGroupingApplyGeneration) return;
        int changed;
        try
        {
            changed = await _library.SetAlbumGroupingAsync(value);
        }
        catch (Exception)
        {
            if (generation == _albumGroupingApplyGeneration)
                SetScanStatus(Loc.T("Settings.AlbumGroupingFailed"), autoClear: true);
            return;
        }
        if (generation != _albumGroupingApplyGeneration) return;
        SetScanStatus(changed == 0
            ? Loc.T("Settings.AlbumGroupingUpToDate")
            : Loc.T("Settings.AlbumGroupingMoved", changed), autoClear: true);
    }

    /// <summary>Shows the album-grouping file notice (test seam).</summary>
    internal Func<Views.ConfirmationRequest, Task<Views.ConfirmationResult>> ShowAlbumGroupingNotice { get; set; }
        = Views.ConfirmationDialog.ShowAsync;

    /// <summary>GitHub #190: switched on, writes the grouping into the files now and lists the
    /// files that could not be saved.</summary>
    private async Task ApplyAlbumGroupingWriteTagsAsync(bool value)
    {
        if (value) SetScanStatus(Loc.T("Settings.AlbumGroupingWriting"));
        AlbumGroupResult result;
        try
        {
            result = await _library.SetAlbumGroupingWriteTagsAsync(value);
        }
        catch (Exception)
        {
            if (value) SetScanStatus(Loc.T("Settings.AlbumGroupingFailed"), autoClear: true);
            return;
        }
        if (!value) return;
        ReportAlbumGroupingWrite(result);
        if (result.UnwrittenFiles.Count > 0)
            await ShowAlbumGroupingNotice(new Views.ConfirmationRequest(
                Loc.T("Settings.AlbumGroupingNotWritten", result.UnwrittenFiles.Count),
                Loc.T("Settings.AlbumGroupingWriteTags"),
                Details: result.UnwrittenFiles.Take(8).ToList(), InfoOnly: true));
    }

    /// <summary>GitHub #201: "Save to Files Now" writes every grouping the files do not carry yet
    /// (made while saving was off, or a file that could not be written then), once.</summary>
    [RelayCommand]
    private async Task SaveAlbumGroupingToFilesNow()
    {
        SetScanStatus(Loc.T("Settings.AlbumGroupingWriting"));
        AlbumGroupResult result;
        try
        {
            result = await _library.SaveAlbumGroupingToFilesAsync();
        }
        catch (Exception)
        {
            SetScanStatus(Loc.T("Settings.AlbumGroupingFailed"), autoClear: true);
            return;
        }
        if (result.Grouped == 0 && result.UnwrittenFiles.Count == 0)
        {
            SetScanStatus(Loc.T("Settings.AlbumGroupingFilesUpToDate"), autoClear: true);
            return;
        }
        ReportAlbumGroupingWrite(result);
        if (result.UnwrittenFiles.Count > 0)
            await ShowAlbumGroupingNotice(new Views.ConfirmationRequest(
                Loc.T("Settings.AlbumGroupingNotWritten", result.UnwrittenFiles.Count),
                Loc.T("Settings.AlbumGroupingSaveNow"),
                Details: result.UnwrittenFiles.Take(8).ToList(), InfoOnly: true));
    }

    private void ReportAlbumGroupingWrite(AlbumGroupResult result) =>
        SetScanStatus(result.UnwrittenFiles.Count > 0
            ? Loc.T("Settings.AlbumGroupingWrittenSome", result.Grouped, result.UnwrittenFiles.Count)
            : Loc.T("Settings.AlbumGroupingWritten", result.Grouped), autoClear: true);

    partial void OnAlbumTileSizeAutoChanged(bool value)
    {
        // No Apply* step: the album/favorites view models watch this property.
        if (_settingsLoaded && !_suspendSettingPersistence) _ = SaveAsync();
    }

    partial void OnAlbumHoverZoomChanged(bool value)
    {
        // The Albums view model watches this property.
        if (_settingsLoaded && !_suspendSettingPersistence) _ = SaveAsync();
    }

    partial void OnAlbumGridMasonryChanged(bool value)
    {
        // The Albums view model watches this property.
        if (_settingsLoaded && !_suspendSettingPersistence) _ = SaveAsync();
    }

    partial void OnAlbumGridWideSpacingChanged(bool value)
    {
        // The album grid view models watch this property.
        if (_settingsLoaded && !_suspendSettingPersistence) _ = SaveAsync();
    }

    partial void OnShowAlbumSongCountChanged(bool value)
    {
        // GitHub #258: the captions are plain Album properties reading this switch; the shown
        // cards are the library's Album objects, so re-raising theirs updates every grid at once.
        Album.ShowSongCountOnCards = value;
        RefreshAlbumCardCaptions();
        if (_settingsLoaded && !_suspendSettingPersistence) _ = SaveAsync();
    }

    /// <summary>Re-raises the album card captions (song count switch, language switch).</summary>
    public void RefreshAlbumCardCaptions()
    {
        foreach (var album in _library.Albums) album.NotifyCaptionChanged();
    }

    partial void OnAlbumTileTargetSizeChanged(double value)
    {
        var clamped = double.IsFinite(value)
            ? Math.Clamp(value, Helpers.AlbumGridMetrics.MinTargetSize, Helpers.AlbumGridMetrics.MaxTargetSize)
            : 220;
        if (clamped != value)
        {
            AlbumTileTargetSize = clamped;
            return;
        }

        // Slider-driven, so the write is debounced like the opacity sliders'.
        if (_settingsLoaded && !_suspendSettingPersistence) QueueSettingsSave();
    }

    partial void OnMergeFeaturedFromTitlesChanged(bool value)
    {
        // Keep the scanner's static mirror current even during settings load, so the
        // first scan after startup honors a persisted "off" without a toggle flip.
        Services.MetadataService.MergeFeaturedFromTitles = value;
        if (_suspendSettingPersistence) return;
        _ = SaveAsync();
        _ = ApplyMergeFeaturedToLibraryAsync(value);
    }

    partial void OnShowArtistsAsTaggedChanged(bool value)
    {
        // Mirrored even during settings load, so the first frame already shows the chosen form.
        ArtistCredit.ShowAsTagged = value;
        if (_suspendSettingPersistence) return;
        _ = SaveAsync();
        RefreshArtistLines();
        // Songs indexed before the tag's own credit was kept get it read once (GitHub #187).
        if (value) _ = ResolveArtistTagTextAsync();
    }

    /// <summary>
    /// Re-renders every artist line after the display form flips: the rows and now-playing
    /// lines bound to a track's ArtistDisplay (one change notification per track; only realized
    /// rows listen), and the album tiles, which the index rebuild re-creates.
    /// </summary>
    private void RefreshArtistLines()
    {
        NotifyArtistLines();
        _library.NotifyMetadataChanged();
    }

    private void NotifyArtistLines()
    {
        var seen = new HashSet<Track>(ReferenceEqualityComparer.Instance);
        foreach (var track in _library.AllTracks)
            if (seen.Add(track)) track.NotifyArtistDisplayChanged();
        if (_player != null)
        {
            // Queue entries can be files outside the library (opened from Explorer).
            if (_player.CurrentTrack is { } current && seen.Add(current)) current.NotifyArtistDisplayChanged();
            _player.NotifyArtistLineChanged();
            foreach (var track in _player.UpNext)
                if (seen.Add(track)) track.NotifyArtistDisplayChanged();
            foreach (var track in _player.History)
                if (seen.Add(track)) track.NotifyArtistDisplayChanged();
        }
    }

    private async Task ResolveArtistTagTextAsync()
    {
        try
        {
            // Album tiles show the album artist, which this pass does not touch.
            if (await _library.ResolveArtistTagTextAsync() > 0)
                Dispatcher.UIThread.Post(NotifyArtistLines);
        }
        catch (Exception)
        {
            // Non-fatal: the indexed credit shows until the next start repeats the pass.
        }
    }

    partial void OnArtistGroupModeChanged(string value)
    {
        OnPropertyChanged(nameof(IsArtistGroupByArtist));
        OnPropertyChanged(nameof(IsArtistGroupByAlbumArtist));
        ApplyArtistGrouping();
    }

    /// <summary>
    /// Swaps the separator chips without firing a regroup per item; one apply at the end.
    /// </summary>
    private void ReplaceArtistTagSeparators(IEnumerable<string>? separators)
    {
        var normalized = ArtistCredit.NormalizeSeparators(separators);
        if (normalized.SequenceEqual(ArtistTagSeparators, StringComparer.Ordinal))
            return;
        ArtistTagSeparators.Clear();
        foreach (var s in normalized)
            ArtistTagSeparators.Add(s);
        ApplyArtistGrouping();
    }

    [RelayCommand]
    private void AddArtistSeparator()
    {
        var value = NewArtistSeparator?.Trim() ?? string.Empty;
        NewArtistSeparator = string.Empty;
        if (value.Length == 0) return;
        if (ArtistTagSeparators.Any(s => string.Equals(s, value, StringComparison.OrdinalIgnoreCase)))
            return;
        ArtistTagSeparators.Add(value);
        ApplyArtistGrouping();
    }

    [RelayCommand]
    private void RemoveArtistSeparator(string separator)
    {
        if (!ArtistTagSeparators.Remove(separator)) return;
        // An empty list would tokenize nothing; ArtistCredit falls back to the defaults,
        // so mirror that in the chips rather than showing an empty card that lies.
        if (ArtistTagSeparators.Count == 0)
            foreach (var s in ArtistCredit.DefaultSeparators)
                ArtistTagSeparators.Add(s);
        ApplyArtistGrouping();
    }

    [RelayCommand]
    private void ResetArtistSeparators() => ReplaceArtistTagSeparators(ArtistCredit.DefaultSeparators);

    // ── Genre separators (GitHub #260) ──

    /// <summary>Swaps the genre separator chips with one regroup at the end.</summary>
    private void ReplaceGenreTagSeparators(IEnumerable<string>? separators)
    {
        var normalized = GenreSeparators.Normalize(separators);
        if (normalized.SequenceEqual(GenreTagSeparators, StringComparer.Ordinal))
        {
            ApplyGenreSeparators(); // the process-wide list may still differ (settings load)
            return;
        }
        GenreTagSeparators.Clear();
        foreach (var s in normalized)
            GenreTagSeparators.Add(s);
        ApplyGenreSeparators();
    }

    [RelayCommand]
    private void AddGenreSeparator()
    {
        var value = NewGenreSeparator?.Trim() ?? string.Empty;
        NewGenreSeparator = string.Empty;
        if (!GenreSeparators.IsAddable(value, GenreTagSeparators)) return;
        GenreTagSeparators.Add(value);
        ApplyGenreSeparators();
    }

    [RelayCommand]
    private void RemoveGenreSeparator(string separator)
    {
        // Unlike the artist separators an empty list is fine: ';' still splits.
        if (!GenreTagSeparators.Remove(separator)) return;
        ApplyGenreSeparators();
    }

    [RelayCommand]
    private void ResetGenreSeparators() => ReplaceGenreTagSeparators(GenreSeparators.Defaults);

    /// <summary>
    /// Pushes the genre separators into the process-wide splitter. They apply when genres are
    /// read (no rescan, files untouched), so a change only needs the library indexes rebuilt
    /// (every genre list listens to LibraryUpdated) and the visible genre lines raised.
    /// </summary>
    private void ApplyGenreSeparators()
    {
        var before = GenreSeparators.Version;
        GenreSeparators.Configure(GenreTagSeparators);
        OnPropertyChanged(nameof(CanAddSlashGenreSeparator));
        if (_suspendSettingPersistence) return;
        _ = SaveAsync();
        if (GenreSeparators.Version == before) return;
        _library.NotifyMetadataChanged();
        NotifyGenreLines();
        SetScanStatus(Loc.T("Settings.RegroupingGenres"), autoClear: true);
    }

    private void NotifyGenreLines()
    {
        var seen = new HashSet<Track>(ReferenceEqualityComparer.Instance);
        foreach (var track in _library.AllTracks)
            if (seen.Add(track)) track.NotifyGenreDisplayChanged();
        if (_player?.CurrentTrack is { } current && seen.Add(current)) current.NotifyGenreDisplayChanged();
    }

    /// <summary>Swaps the "keep together" chips with one regroup at the end.</summary>
    private void ReplaceArtistProtectedNames(IEnumerable<string>? names)
    {
        var normalized = ArtistCredit.NormalizeProtectedNames(names);
        if (normalized.SequenceEqual(ArtistProtectedNames, StringComparer.Ordinal))
            return;
        ArtistProtectedNames.Clear();
        foreach (var n in normalized)
            ArtistProtectedNames.Add(n);
        ApplyArtistGrouping();
    }

    [RelayCommand]
    private void AddArtistProtectedName()
    {
        var value = NewArtistProtectedName?.Trim() ?? string.Empty;
        NewArtistProtectedName = string.Empty;
        if (value.Length == 0) return;
        if (ArtistProtectedNames.Any(n => string.Equals(n, value, StringComparison.OrdinalIgnoreCase)))
            return;
        ArtistProtectedNames.Add(value);
        ApplyArtistGrouping();
    }

    [RelayCommand]
    private void RemoveArtistProtectedName(string name)
    {
        // Unlike the separators an empty list is fine: nothing is kept together.
        if (!ArtistProtectedNames.Remove(name)) return;
        ApplyArtistGrouping();
    }

    [RelayCommand]
    private void ResetArtistProtectedNames() => ReplaceArtistProtectedNames(ArtistCredit.DefaultProtectedNames);

    partial void OnIgnoreLeadingWordsInArtistSortChanged(bool value) => ApplyArtistSortIgnoredWords();

    /// <summary>
    /// Swaps the ignored-word chips with one re-sort at the end (same shape as the separators).
    /// </summary>
    private void ReplaceArtistSortIgnoredWords(IEnumerable<string>? words)
    {
        var normalized = ArtistSortWords.Normalize(words);
        if (normalized.SequenceEqual(ArtistSortIgnoredWords, StringComparer.Ordinal))
            return;
        ArtistSortIgnoredWords.Clear();
        foreach (var w in normalized)
            ArtistSortIgnoredWords.Add(w);
        ApplyArtistSortIgnoredWords();
    }

    [RelayCommand]
    private void AddArtistSortIgnoredWord()
    {
        var value = NewArtistSortIgnoredWord?.Trim() ?? string.Empty;
        NewArtistSortIgnoredWord = string.Empty;
        if (value.Length == 0) return;
        if (ArtistSortIgnoredWords.Any(w => string.Equals(w, value, StringComparison.OrdinalIgnoreCase)))
            return;
        ArtistSortIgnoredWords.Add(value);
        ApplyArtistSortIgnoredWords();
    }

    [RelayCommand]
    private void RemoveArtistSortIgnoredWord(string word)
    {
        if (!ArtistSortIgnoredWords.Remove(word)) return;
        ApplyArtistSortIgnoredWords();
    }

    [RelayCommand]
    private void ResetArtistSortIgnoredWords() => ReplaceArtistSortIgnoredWords(ArtistSortWords.DefaultWords);

    /// <summary>
    /// Announces the new <see cref="ActiveArtistSortIgnoredWords"/> (the Artists grid re-sorts
    /// from it) and saves. Runs during settings load and reset too, which skip the save.
    /// </summary>
    private void ApplyArtistSortIgnoredWords()
    {
        OnPropertyChanged(nameof(ActiveArtistSortIgnoredWords));
        if (_suspendSettingPersistence) return;
        _ = SaveAsync();
    }

    /// <summary>
    /// Pushes the grouping mode, separators and kept-together names into the process-wide tokenizer. Runs during
    /// settings load too (before LibraryService restores its index cache) so startup sees
    /// the persisted configuration; only a real change after load saves and regroups.
    /// </summary>
    private void ApplyArtistGrouping()
    {
        var before = ArtistCredit.Version;
        var joinBefore = ArtistCredit.JoinText;
        ArtistCredit.Configure(ArtistGroupModes.Parse(ArtistGroupMode), ArtistTagSeparators, ArtistProtectedNames);
        if (_suspendSettingPersistence) return;
        _ = SaveAsync();
        if (ArtistCredit.Version == before) return;
        // NotifyMetadataChanged rebuilds off-thread and raises LibraryUpdated itself,
        // which every grid already listens to; the status line just acknowledges.
        _library.NotifyMetadataChanged();
        SetScanStatus(Loc.T("Settings.RegroupingArtists"), autoClear: true);
        // GitHub #117: multi-value artist tags were stored joined with the old join text,
        // which may no longer split; re-read those tracks in the background.
        if (!string.Equals(joinBefore, ArtistCredit.JoinText, StringComparison.Ordinal))
            _ = ApplyArtistCreditJoinToLibraryAsync();
        // A kept name ("Leo/need") stored split by an earlier read ("Leo, need") only joins back
        // from the file; the pass reads just those songs (Discord, Riri 12-15).
        _ = RejoinProtectedNamesInLibraryAsync();
    }

    private async Task RejoinProtectedNamesInLibraryAsync()
    {
        try
        {
            var changed = await _library.RejoinProtectedNamesAsync();
            if (changed > 0)
                SetScanStatus(ArtistCreditsUpdatedText(changed), autoClear: true);
        }
        catch (Exception)
        {
            // Non-fatal: the next start repeats the pass.
        }
    }

    private async Task ApplyArtistCreditJoinToLibraryAsync()
    {
        try
        {
            var changed = await _library.ApplyArtistCreditJoinAsync();
            if (changed > 0)
                SetScanStatus(ArtistCreditsUpdatedText(changed), autoClear: true);
        }
        catch (Exception)
        {
            // Non-fatal: the next start repeats the pass.
        }
    }

    // Guards the status line against a superseded flip finishing after a newer one.
    private int _mergeFeatApplyGeneration;

    /// <summary>
    /// Applies a merge-featured toggle flip to the indexed library right away — a rescan
    /// reuses unchanged files, so it would never propagate this. Turning it off re-reads
    /// tags in the background (the pre-merge artist only exists in the files), so that
    /// direction announces itself in the scan status first.
    /// </summary>
    private async Task ApplyMergeFeaturedToLibraryAsync(bool value)
    {
        var generation = ++_mergeFeatApplyGeneration;
        if (!value)
            SetScanStatus(Loc.T("Settings.RestoringArtistCredits"));

        int changed;
        try
        {
            changed = await _library.ApplyMergeFeaturedFromTitlesAsync(value);
        }
        catch (Exception)
        {
            if (generation == _mergeFeatApplyGeneration)
                SetScanStatus(Loc.T("Settings.ArtistCreditsFailed"), autoClear: true);
            return;
        }

        if (generation != _mergeFeatApplyGeneration) return;
        SetScanStatus(changed == 0 ? Loc.T("Settings.ArtistCreditsUpToDate") : ArtistCreditsUpdatedText(changed), autoClear: true);
    }

    /// <summary>"Artist credits updated on 1 track." / "… on 12 tracks." Internal for tests.</summary>
    internal static string ArtistCreditsUpdatedText(int changed) => changed == 1
        ? Loc.T("Settings.ArtistCreditsUpdatedOne")
        : Loc.Plural("Settings.ArtistCreditsUpdated", changed);

    partial void OnTrackTitleMarqueeEnabledChanged(bool value)
    {
        ApplyPlayerSettings();
        _ = SaveAsync();
    }

    partial void OnArtistMarqueeEnabledChanged(bool value)
    {
        ApplyPlayerSettings();
        _ = SaveAsync();
    }

    partial void OnCoverFlowMarqueeEnabledChanged(bool value)
    {
        ApplyPlayerSettings();
        _ = SaveAsync();
    }

    partial void OnCoverFlowArtistMarqueeEnabledChanged(bool value)
    {
        ApplyPlayerSettings();
        _ = SaveAsync();
    }

    partial void OnCoverFlowAlbumMarqueeEnabledChanged(bool value)
    {
        ApplyPlayerSettings();
        _ = SaveAsync();
    }

    partial void OnLyricsTitleMarqueeEnabledChanged(bool value)
    {
        ApplyPlayerSettings();
        _ = SaveAsync();
    }

    partial void OnLyricsArtistMarqueeEnabledChanged(bool value)
    {
        ApplyPlayerSettings();
        _ = SaveAsync();
    }

    partial void OnMiniPlayerTitleMarqueeEnabledChanged(bool value)
    {
        ApplyPlayerSettings();
        _ = SaveAsync();
    }

    partial void OnMiniPlayerAlbumMarqueeEnabledChanged(bool value)
    {
        ApplyPlayerSettings();
        _ = SaveAsync();
    }

    partial void OnEnableAnimatedCoversChanged(bool value)
    {
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnArtworkViewerAnimatedChanged(bool value)
    {
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnAlbumPageTintEnabledChanged(bool value)
    {
        // No Apply* step: AlbumDetailViewModel subscribes to this VM's PropertyChanged.
        if (_player != null) _player.LyricsPageTintsWindow = AlbumPageTintWholeWindow && AlbumPageTintEnabled;
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnAlbumPageTintStrengthChanged(int value)
    {
        // Same as the toggle: open album pages watch this VM and re-blend their tint.
        // Slider-driven, so the write is debounced: a full save per step stalled the drag (10-18).
        if (_settingsLoaded) QueueSettingsSave();
    }

    partial void OnAlbumPageTintWholePageChanged(bool value)
    {
        // Open album pages watch this VM and re-lay out their tint.
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnAlbumPageTintWholeWindowChanged(bool value)
    {
        // MainWindowViewModel watches this VM and shows or hides the window tint.
        if (_player != null) _player.LyricsPageTintsWindow = AlbumPageTintWholeWindow && AlbumPageTintEnabled;
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnLyricsBackgroundMediaPathChanged(string value)
    {
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnLyricsBackgroundMediaOnChanged(bool value)
    {
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnLyricsBackgroundPausesWithPlaybackChanged(bool value)
    {
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnLyricsBackgroundPreloadsVideoChanged(bool value)
    {
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    public bool HasLyricsBackgroundOverride(string key)
        => _lyricsBackgroundOverrides.TryGetValue(key, out var path) && File.Exists(path);

    /// <summary>Keys ("track:{id}" / "album:{id}") whose own clip is still on disk; feeds the
    /// Settings › Lyrics Background Video › Modify picker.</summary>
    public IEnumerable<string> LyricsBackgroundOverrideKeys
        => _lyricsBackgroundOverrides.Where(kv => File.Exists(kv.Value)).Select(kv => kv.Key).ToList();

    /// <summary>The stored clip for a key, or null when it uses the default.</summary>
    public string? GetLyricsBackgroundOverridePath(string key)
        => _lyricsBackgroundOverrides.TryGetValue(key, out var path) && File.Exists(path) ? path : null;

    /// <summary>Stores a song's or album's own lyrics background clip: copied under the data
    /// root as lyrics_background/{key}.{ext} (a previous pick with another extension is
    /// dropped), recorded under the key, pushed to the player and saved.</summary>
    public async Task SetLyricsBackgroundOverrideAsync(string key, string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath)) return;
        var dir = Path.Combine(AppPaths.DataRoot, "lyrics_background");
        var ext = Path.GetExtension(sourcePath).ToLowerInvariant();
        var stem = key.Replace(':', '_');
        var target = Path.Combine(dir, stem + ext);
        await Task.Run(() =>
        {
            Directory.CreateDirectory(dir);
            foreach (var existing in Directory.EnumerateFiles(dir, stem + ".*"))
            {
                if (!string.Equals(existing, target, StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(existing); } catch { }
                }
            }
            File.Copy(sourcePath, target, overwrite: true);
            // Decided when chosen: the song's first play and its menus need no read (12-01).
            LyricsVideoSync.ReadLength(target);
        });
        _lyricsBackgroundOverrides[key] = target;
        // Another clip: in step or loop is decided by its length again, and it starts in sync.
        _lyricsBackgroundSyncModes.Remove(key);
        ForgetLocalMusicVideoOffset(key, target);
        // Same file picked again for the song that is playing: bounce through empty so the
        // backdrop restarts on the new copy (same trick as the default clip).
        if (_player != null && string.Equals(_player.LyricsBackgroundMediaPath, target, StringComparison.OrdinalIgnoreCase))
            _player.LyricsBackgroundMediaPath = string.Empty;
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    /// <summary>Drops a song's or album's own clip (and its copy) so it falls back to the default.</summary>
    public void ClearLyricsBackgroundOverride(string key)
    {
        if (!_lyricsBackgroundOverrides.Remove(key, out var path)) return;
        _lyricsBackgroundSyncModes.Remove(key);
        ForgetLocalMusicVideoOffset(key, path);
        _ = Task.Run(() => { try { File.Delete(path); } catch { } });
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    /// <summary>The song's own clip is replaced or dropped: an offset kept for that file goes.</summary>
    private void ForgetLocalMusicVideoOffset(string key, string clip)
    {
        if (_localMusicVideoOffsets.TryGetValue(key, out var local)
            && string.Equals(local.Clip, clip, StringComparison.OrdinalIgnoreCase))
            _localMusicVideoOffsets.Remove(key);
    }

    /// <summary>⋯ › Video offset on a local clip: kept for the song and that clip, and saved.</summary>
    private void OnLocalMusicVideoOffsetChanged(string key, string clip, int offsetMs)
    {
        if (offsetMs == 0) _localMusicVideoOffsets.Remove(key);
        else _localMusicVideoOffsets[key] = new LocalMusicVideoOffset { Clip = clip, OffsetMs = offsetMs };
        if (_settingsLoaded) _ = SaveAsync();
    }

    /// <summary>The song's own clip plays in step with it (true), loops (false), or follows its
    /// length (null: no choice made). Discord 11-29.</summary>
    public bool? GetLyricsBackgroundSyncMode(string key)
        => _lyricsBackgroundSyncModes.TryGetValue(key, out var mode) ? LyricsVideoSync.ParseMode(mode) : null;

    /// <summary>Records the song's own clip as playing in step or looping, and applies it at once.</summary>
    public void SetLyricsBackgroundSyncMode(string key, bool inStep)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        _lyricsBackgroundSyncModes[key] = LyricsVideoSync.ModeValue(inStep);
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    /// <summary>True when Last.fm or ListenBrainz scrobbling is on; the "don't scrobble"
    /// menu entries only show then.</summary>
    public bool IsAnyScrobblingEnabled => LastFmScrobblingEnabled || ListenBrainzScrobblingEnabled;

    public bool IsScrobbleExcluded(string key) => _scrobbleExclusions.Contains(key);

    /// <summary>True when the track, its album or one of its artists is set to not scrobble.</summary>
    public bool IsScrobbleExcluded(Track track) => ScrobbleExclusionKeys.IsExcluded(_scrobbleExclusions, track);

    public void SetScrobbleExcluded(string key, bool excluded)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        var changed = excluded ? _scrobbleExclusions.Add(key) : _scrobbleExclusions.Remove(key);
        if (!changed) return;
        OnScrobbleExclusionsChanged();
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnDiscScratchingChanged(bool value)
    {
        // No Apply* step: the discs bind DiscScratching directly.
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnNowPlayingArtworkStyleChanged(string value)
    {
        // No Apply* step: the lyrics page binds NowPlayingArtworkMedium directly.
        OnPropertyChanged(nameof(NowPlayingArtworkMedium));
        OnPropertyChanged(nameof(IsArtworkStyleCover));
        OnPropertyChanged(nameof(IsArtworkStyleCompactDisc));
        OnPropertyChanged(nameof(IsArtworkStyleVinyl));
        OnPropertyChanged(nameof(IsArtworkStyleCassette));
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnAllowExplicitContentChanged(bool value)
    {
        // Push straight to the player: turning it off prunes explicit tracks from the
        // live queue immediately, not at the next track change.
        if (_player != null) _player.AllowExplicitContent = value;
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnCoverFlowSourceChanged(string value)
    {
        OnPropertyChanged(nameof(CoverFlowSourceMode));
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnCoverFlowLayoutChanged(string value)
    {
        OnPropertyChanged(nameof(CoverFlowLayoutMode));
        OnPropertyChanged(nameof(IsCoverFlowCarousel));
        OnPropertyChanged(nameof(IsCoverFlowCascade));
        OnPropertyChanged(nameof(IsCoverFlowCollage));
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnPlaybackBarShowSkipButtonsChanged(bool value)
    {
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnPlaybackBarSkipSecondsChanged(int value)
    {
        OnPropertyChanged(nameof(IsSkipSeconds10));
        OnPropertyChanged(nameof(IsSkipSeconds15));
        OnPropertyChanged(nameof(IsSkipSeconds30));
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnPlaybackBarShowPlaybackSpeedChanged(bool value)
    {
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnPlaybackBarShowSleepTimerChanged(bool value)
    {
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnPlaybackBarShowShuffleChanged(bool value)
    {
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnPlaybackBarShowEqualizerChanged(bool value)
    {
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnPlaybackBarShowTimeChanged(bool value)
    {
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnPlaybackBarInlineVolumeChanged(bool value)
    {
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnPlaybackBarSpreadControlsChanged(bool value)
    {
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnPlaybackBarTimeShowsTotalChanged(bool value)
    {
        if (_player != null) _player.IslandTimeShowsTotal = value;
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnWaveformSeekBarEnabledChanged(bool value)
    {
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnLyricsWaveformSeekBarEnabledChanged(bool value)
    {
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnPlaybackBarShowRepeatChanged(bool value)
    {
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnPlaybackBarShowFavoriteChanged(bool value)
    {
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnPlaybackBarShowMiniPlayerChanged(bool value)
    {
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnPlaybackBarShowTrashChanged(bool value)
    {
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnPlaybackBarTrashFolderChanged(string value)
    {
        OnPropertyChanged(nameof(ShowTrashFolderMissingHint));
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnPlaybackBarShowChaptersChanged(bool value)
    {
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnPlaybackBarShowStopChanged(bool value)
    {
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnPlaybackBarStopOnlyInExclusiveModeChanged(bool value)
    {
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnPlaybackBarShowQuickPlaylistChanged(bool value)
    {
        if (value) RefreshQuickPlaylistOptions();
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnPlaybackBarShowLyricsChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowArtworkLyricsHint));
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnPlaybackBarArtworkClickChanged(string value)
    {
        OnPropertyChanged(nameof(SelectedArtworkClickOption));
        OnPropertyChanged(nameof(ShowArtworkLyricsHint));
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnPlaybackBarShowIdlePillChanged(bool value)
    {
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnMiniPlayerStyleChanged(string value)
    {
        OnPropertyChanged(nameof(MiniPlayerStyleMode));
        OnPropertyChanged(nameof(IsMiniStyleClassic));
        OnPropertyChanged(nameof(IsMiniStylePill));
        OnPropertyChanged(nameof(IsMiniStyleSleeve));
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnLyricsFlowingLightEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(SelectedFlowingOption));
        OnPropertyChanged(nameof(IsKawarpStyle));
        OnPropertyChanged(nameof(IsDriftStyle));
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    // ── Flowing background (Off / Drift / plugin visual layers) ──
    // One picker replaces the old on/off toggle + style pair: "off" and "on with Drift" looked
    // near-identical to users, so the choice is now explicit. Storage stays the two fields
    // (LyricsFlowingLightEnabled + LyricsFlowingStyle) so older settings files still load.

    /// <summary>Selected style: "Drift" or a plugin layer name (kept even while Off).</summary>
    [ObservableProperty] private string _lyricsFlowingStyle = FlowingStyles.Drift;

    /// <summary>One row of the flowing-background picker. Key is what is stored; Label is what is shown.</summary>
    public sealed record FlowingOption(string Key, string Label)
    {
        public override string ToString() => Label;
    }

    /// <summary>Key of the "Off" row — not a style, it clears <see cref="LyricsFlowingLightEnabled"/>.</summary>
    public const string FlowingOff = "__off";

    /// <summary>Off, Drift, then every visual layer the loaded, enabled plugins offer.</summary>
    public ObservableCollection<FlowingOption> FlowingOptions { get; } = new();

    /// <summary>The picker's selection: Off, or the active style. Setting it writes both stored fields.</summary>
    public FlowingOption? SelectedFlowingOption
    {
        get
        {
            var key = LyricsFlowingLightEnabled ? LyricsFlowingStyle : FlowingOff;
            return FlowingOptions.FirstOrDefault(o => o.Key == key) ?? FlowingOptions.FirstOrDefault();
        }
        set
        {
            // A ComboBox nulls its selection while items are rebuilt; ignore that, keep the state.
            if (value is null) return;
            if (value.Key == FlowingOff) LyricsFlowingLightEnabled = false;
            else
            {
                LyricsFlowingStyle = value.Key;
                LyricsFlowingLightEnabled = true;
            }
            OnPropertyChanged();
        }
    }

    partial void OnLyricsFlowingStyleChanged(string value)
    {
        if (value is null) { LyricsFlowingStyle = FlowingStyles.Drift; return; }
        OnPropertyChanged(nameof(SelectedFlowingOption));
        OnPropertyChanged(nameof(IsKawarpStyle));
        OnPropertyChanged(nameof(IsDriftStyle));
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    /// <summary>Kawarp knobs (warp strength, blur) — only meaningful while a Kawarp style is active.</summary>
    [ObservableProperty] private double _lyricsKawarpWarp = 1.0;
    [ObservableProperty] private int _lyricsKawarpBlur = 6;
    public bool IsKawarpStyle => LyricsFlowingLightEnabled && FlowingStyles.IsKawarp(LyricsFlowingStyle);

    // Slider-driven: push just this value live and persist on the trailing edge
    // (QueueSettingsSave). A full ApplyPlayerSettings + SaveAsync per drag sample made
    // the thumb stutter.
    partial void OnLyricsKawarpWarpChanged(double value)
    {
        if (_player != null) _player.LyricsKawarpWarp = value;
        if (_settingsLoaded) QueueSettingsSave();
    }

    partial void OnLyricsKawarpBlurChanged(int value)
    {
        if (_player != null) _player.LyricsKawarpBlur = value;
        if (_settingsLoaded) QueueSettingsSave();
    }

    /// <summary>Drift knobs (GitHub #111), percent of the stock look — shown while a Drift style is active.</summary>
    [ObservableProperty] private int _lyricsDriftMovement = AppSettings.LyricsDriftKnobDefault;
    [ObservableProperty] private int _lyricsDriftSaturation = AppSettings.LyricsDriftKnobDefault;
    [ObservableProperty] private int _lyricsDriftBlur = AppSettings.LyricsDriftKnobDefault;
    public bool IsDriftStyle => LyricsFlowingLightEnabled && FlowingStyles.IsDrift(LyricsFlowingStyle);

    partial void OnLyricsDriftMovementChanged(int value)
    {
        if (_player != null) _player.LyricsDriftMovement = value;
        if (_settingsLoaded) QueueSettingsSave();
    }

    partial void OnLyricsDriftSaturationChanged(int value)
    {
        if (_player != null) _player.LyricsDriftSaturation = value;
        if (_settingsLoaded) QueueSettingsSave();
    }

    partial void OnLyricsDriftBlurChanged(int value)
    {
        if (_player != null) _player.LyricsDriftBlur = value;
        if (_settingsLoaded) QueueSettingsSave();
    }

    partial void OnPluginsChanged(PluginHost? oldValue, PluginHost? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.VisualLayersChanged -= OnPluginVisualLayersChanged;
            oldValue.LyricsRenderersChanged -= OnPluginLyricsRenderersChanged;
            oldValue.CommunityPluginsChanged -= OnCommunityPluginsChanged;
            oldValue.Content.Changed -= OnPluginContentChanged;
            oldValue.Plugins.CollectionChanged -= OnInstalledPluginsChanged;
            oldValue.ConfirmEnable = null;
        }
        if (newValue is not null)
        {
            newValue.VisualLayersChanged += OnPluginVisualLayersChanged;
            newValue.LyricsRenderersChanged += OnPluginLyricsRenderersChanged;
            newValue.CommunityPluginsChanged += OnCommunityPluginsChanged;
            newValue.Content.Changed += OnPluginContentChanged;
            newValue.Plugins.CollectionChanged += OnInstalledPluginsChanged;
            newValue.ConfirmEnable = ConfirmEnablePluginAsync;
        }
        SyncCommunityPluginsSwitch();
        RefreshFlowingStyleOptions();
        RefreshLyricsRendererOptions();
        RefreshOfficialPluginStates();
        OnPropertyChanged(nameof(PluginsFolderTip));
    }

    // ── Lyrics renderer (plugin API 1.8) ──
    // Noctis's own lines, then every renderer the running plugins offer. A choice whose plugin is
    // off stays listed and stored (Noctis draws its own lines meanwhile); nothing picks a renderer
    // but the user.

    /// <summary>Noctis's own renderer, then the plugins' (Key = what is stored).</summary>
    public ObservableCollection<FlowingOption> LyricsRendererOptions { get; } = new();

    /// <summary>The row shows only when there is something to choose (a renderer plugin, or a
    /// stored choice whose plugin is off): without renderer plugins Settings looks as it always did.</summary>
    public bool HasLyricsRendererChoice => LyricsRendererOptions.Count > 1;

    public FlowingOption? SelectedLyricsRendererOption
    {
        get => LyricsRendererOptions.FirstOrDefault(o => o.Key == (LyricsRenderer ?? "")) ?? LyricsRendererOptions.FirstOrDefault();
        set
        {
            // A ComboBox nulls its selection while items are rebuilt; ignore that, keep the state.
            if (value is null) return;
            LyricsRenderer = value.Key;
            OnPropertyChanged();
        }
    }

    private void OnPluginLyricsRenderersChanged(object? sender, EventArgs e)
        => Dispatcher.UIThread.Post(RefreshLyricsRendererOptions);

    private void RefreshLyricsRendererOptions()
    {
        var options = new List<FlowingOption> { new("", Loc.T("Settings.LyricsRendererBuiltIn")) };
        if (Plugins is not null)
            foreach (var r in Plugins.LyricsRenderers)
                if (!r.Failed && options.All(o => !string.Equals(o.Key, r.Key, StringComparison.OrdinalIgnoreCase)))
                {
                    // A renderer never reads as Noctis's own or as another one: a label already in
                    // the list is told apart by its plugin's id.
                    var label = r.Label;
                    if (options.Any(o => string.Equals(o.Label, label, StringComparison.OrdinalIgnoreCase)))
                        label = $"{label} ({r.Plugin.Id})";
                    options.Add(new FlowingOption(r.Key, label));
                }
        var stored = LyricsRenderer ?? "";
        if (options.All(o => !string.Equals(o.Key, stored, StringComparison.OrdinalIgnoreCase)))
            options.Add(new FlowingOption(stored, Loc.T("Settings.LyricsRendererOff", StoredRendererName(stored))));

        if (!options.SequenceEqual(LyricsRendererOptions))
        {
            LyricsRendererOptions.Clear();
            foreach (var o in options) LyricsRendererOptions.Add(o);
        }
        OnPropertyChanged(nameof(SelectedLyricsRendererOption));
        OnPropertyChanged(nameof(HasLyricsRendererChoice));
    }

    /// <summary>"dev.example.lines/Lines" → "Lines".</summary>
    private static string StoredRendererName(string key)
    {
        var slash = key.IndexOf('/');
        return slash >= 0 && slash < key.Length - 1 ? key[(slash + 1)..] : key;
    }

    partial void OnLyricsRendererChanged(string value)
    {
        // Only a well-formed key is kept (the settings file is just text): anything else is Noctis's own.
        var key = PluginHost.NormalizeLyricsRendererKey(value);
        if (!string.Equals(key, value, StringComparison.Ordinal)) { LyricsRenderer = key; return; }
        Plugins?.SelectLyricsRenderer(value);
        RefreshLyricsRendererOptions();
        if (_settingsLoaded) _ = SaveAsync();
    }

    private void OnCommunityPluginsChanged(object? sender, EventArgs e) => SyncCommunityPluginsSwitch();

    private void OnPluginVisualLayersChanged(object? sender, EventArgs e)
        => Dispatcher.UIThread.Post(() =>
        {
            RefreshFlowingStyleOptions();
            // LoadAll also settles the community-plugins default on first run.
            SyncCommunityPluginsSwitch();
        });

    private void RefreshFlowingStyleOptions()
    {
        // Keep the current selection even when its plugin is off right now: the lyrics page
        // falls back to Drift on its own, and the choice comes back with the plugin.
        var options = new List<FlowingOption>
        {
            // "Still": the Lyrics Background pop-up lists this under Artwork › Motion.
            new(FlowingOff, Loc.T("LyricsBg.Still")),
            new(FlowingStyles.Drift, Loc.T("Settings.FlowingDrift")),
            new(FlowingStyles.DriftCalm, Loc.T("Settings.FlowingDriftCalm")),
            new(FlowingStyles.Kawarp, Loc.T("Settings.FlowingKawarp")),
            new(FlowingStyles.KawarpCalm, Loc.T("Settings.FlowingKawarpCalm")),
        };
        if (Plugins is not null)
            foreach (var layer in Plugins.VisualLayers)
                if (!string.IsNullOrWhiteSpace(layer.Name) && options.All(o => o.Key != layer.Name))
                    options.Add(new FlowingOption(layer.Name, layer.Name));
        if (options.All(o => o.Key != LyricsFlowingStyle))
            options.Add(new FlowingOption(LyricsFlowingStyle, LyricsFlowingStyle));

        if (!options.SequenceEqual(FlowingOptions))
        {
            FlowingOptions.Clear();
            foreach (var o in options) FlowingOptions.Add(o);
        }
        OnPropertyChanged(nameof(SelectedFlowingOption));
    }

    partial void OnLyricsVisualizerEnabledChanged(bool value)
    {
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnLyricsVisualizerArtworkColorChanged(bool value)
    {
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnLyricsVisualizerFullSpectrumChanged(bool value)
    {
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnLyricsVisualizerStyleChanged(string value)
    {
        OnPropertyChanged(nameof(LyricsVisualizerStyleMode));
        OnPropertyChanged(nameof(IsVisualizerStyleBars));
        OnPropertyChanged(nameof(IsVisualizerStyleMirror));
        OnPropertyChanged(nameof(IsVisualizerStyleWave));
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnLyricsFullScreenFocusEnabledChanged(bool value)
    {
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnLyricsFullScreenHideIslandChanged(bool value)
    {
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnFullScreenHideIdlePointerChanged(bool value)
    {
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnLyricsMinLineOpacityChanged(int value)
    {
        // Slider-driven: push just this value and persist on the trailing edge (10-18).
        if (_player != null) _player.LyricsMinLineOpacity = value;
        if (_settingsLoaded) QueueSettingsSave();
    }

    partial void OnLyricsJoinSplitWordsChanged(bool value)
    {
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnLyricsGlowAndLiftChanged(bool value)
    {
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnLyricsCenterWhenNoLyricsChanged(bool value)
    {
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    // The lyrics page reads it through MainWindowViewModel (LyricsViewModel.AutoReturnToCurrentLine).
    partial void OnLyricsAutoReturnToLineChanged(bool value)
    {
        if (_settingsLoaded) _ = SaveAsync();
    }

    // Discord 12-08. Turning "Keep the Lyrics Panel Open" on opens the panel, so the switch shows
    // what it does; not on a load or a reset (those restore what was saved).
    partial void OnLyricsPanelDockedChanged(bool value)
    {
        if (!_settingsLoaded || _suspendSettingPersistence) return;
        if (value) LyricsPanelOpen = true;
        QueueSettingsSave();
    }

    partial void OnLyricsPanelOpenChanged(bool value)
    {
        if (_settingsLoaded && !_suspendSettingPersistence) QueueSettingsSave();
    }

    /// <summary>Persists a finished drag of the lyrics panel's edge (Discord 12-08).</summary>
    public void SetLyricsPanelWidth(double width) => LyricsPanelWidth = LyricsPanelMetrics.Clamp(width);

    partial void OnLyricsPanelWidthChanged(double value)
    {
        var clamped = LyricsPanelMetrics.Clamp(value);
        if (clamped != value)
        {
            LyricsPanelWidth = clamped;
            return;
        }
        if (_settingsLoaded && !_suspendSettingPersistence) QueueSettingsSave();
    }

    partial void OnLyricsPanelPlainBackgroundChanged(bool value)
    {
        if (_settingsLoaded && !_suspendSettingPersistence) QueueSettingsSave();
    }

    partial void OnLyricsPageHideLyricsChanged(bool value)
    {
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnLyricsBackgroundBehindSidebarChanged(bool value)
    {
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnLyricsShowTranslationsChanged(bool value)
    {
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnLyricsShowRomanizationChanged(bool value)
    {
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnLyricsShowBackgroundVocalsChanged(bool value)
    {
        ApplyPlayerSettings();
        if (_settingsLoaded) _ = SaveAsync();
    }

    partial void OnLrcLibEnabledChanged(bool value)
    {
        if (_suspendSettingPersistence) return;
        _ = SaveAsync();
    }

    partial void OnNetEaseEnabledChanged(bool value)
    {
        if (_suspendSettingPersistence) return;
        _ = SaveAsync();
    }

    partial void OnMusixmatchEnabledChanged(bool value)
    {
        if (_suspendSettingPersistence) return;
        _ = SaveAsync();
    }

    partial void OnKugouEnabledChanged(bool value)
    {
        if (_suspendSettingPersistence) return;
        _ = SaveAsync();
    }

    partial void OnLrcRedEnabledChanged(bool value)
    {
        if (_suspendSettingPersistence) return;
        _ = SaveAsync();
    }

    partial void OnUnisonEnabledChanged(bool value)
    {
        if (_suspendSettingPersistence) return;
        _ = SaveAsync();
    }

    partial void OnLrcMuxEnabledChanged(bool value)
    {
        if (_suspendSettingPersistence) return;
        _ = SaveAsync();
    }

    partial void OnGeniusEnabledChanged(bool value)
    {
        if (_suspendSettingPersistence) return;
        _ = SaveAsync();
    }

    partial void OnYouTubeMusicLyricsEnabledChanged(bool value)
    {
        if (_suspendSettingPersistence) return;
        _ = SaveAsync();
    }

    partial void OnMusicBrainzEnabledChanged(bool value)
    {
        if (_suspendSettingPersistence) return;
        _ = SaveAsync();
    }

    partial void OnDeezerEnabledChanged(bool value)
    {
        if (_suspendSettingPersistence) return;
        _ = SaveAsync();
    }

    partial void OnFfmpegPathChanged(string value)
    {
        // Reflect the new path into the live settings object *before* probing so the
        // status label and the converter see it immediately. RefreshFfmpegStatus()
        // resolves through GetFfmpegPath(), which reads _settings.FfmpegPath; without
        // this the label lags one edit behind (stays "Not found" after a valid paste).
        // SaveAsync() re-syncs + persists below.
        _settings.FfmpegPath = value ?? string.Empty;
        // The probe spawns `ffmpeg -version`, and TextBox.Text updates per keystroke —
        // typing a path was one process launch per character. Trailing edge only; the
        // Enter handler in the view still probes immediately.
        QueueFfmpegProbe();
        if (_suspendSettingPersistence) return;
        QueueSettingsSave();
    }

    private CancellationTokenSource? _ffmpegProbeDebounceCts;

    private void QueueFfmpegProbe()
    {
        _ffmpegProbeDebounceCts?.Cancel();
        _ffmpegProbeDebounceCts?.Dispose();
        var cts = new CancellationTokenSource();
        _ffmpegProbeDebounceCts = cts;
        _ = ProbeFfmpegDebouncedAsync(cts.Token);
    }

    private async Task ProbeFfmpegDebouncedAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(SettingsSaveDebounceMs, token);
            if (token.IsCancellationRequested) return;
            RefreshFfmpegStatus();
        }
        catch (OperationCanceledException) { /* superseded by a newer keystroke */ }
    }

    partial void OnReplayGainModeChanged(string value)
    {
        // Keep the on/off toggle mirrored to the mode and remember the last
        // active mode so re-enabling restores it.
        var isOff = string.Equals(value, "Off", StringComparison.OrdinalIgnoreCase);
        if (!isOff && !string.IsNullOrEmpty(value))
            _lastActiveReplayGainMode = value;
        _suppressRgNotify = true;
        ReplayGainEnabled = !isOff;
        _suppressRgNotify = false;

        if (_suspendSettingPersistence) return;
        _audioPlayer?.ApplyReplayGain(value, ReplayGainPreampDb);
        _ = SaveAsync();
    }

    partial void OnReplayGainEnabledChanged(bool value)
    {
        if (_suppressRgNotify) return;
        ReplayGainMode = value ? _lastActiveReplayGainMode : "Off";
    }

    partial void OnGaplessPlaybackEnabledChanged(bool value)
    {
        _audioPlayer?.SetGapless(value);
        if (_player != null) _player.GaplessEnabled = value;
        _ = SaveAsync();
    }

    partial void OnKeepPlayedInQueueChanged(bool value)
    {
        if (_player != null) _player.KeepPlayedInQueue = value;
        if (_suspendSettingPersistence) return;
        _ = SaveAsync();
    }

    partial void OnNewPlaylistsAtTopChanged(bool value)
    {
        OnPropertyChanged(nameof(SelectedNewPlaylistPositionOption));
        if (_suspendSettingPersistence) return;
        _ = SaveAsync();
    }

    partial void OnRemoveEmptyPlaylistFoldersChanged(bool value)
    {
        if (_suspendSettingPersistence) return;
        _ = SaveAsync();
    }

    partial void OnKeepShuffleOnChanged(bool value)
    {
        if (_player != null) _player.KeepShuffleOn = value;
        if (_suspendSettingPersistence) return;
        _ = SaveAsync();
    }

    partial void OnPreviousRestartsSongChanged(bool value)
    {
        if (_player != null) _player.PreviousRestartsSong = value;
        if (_suspendSettingPersistence) return;
        _ = SaveAsync();
    }

    partial void OnShowPlaySourceChanged(bool value)
    {
        if (_player != null) _player.ShowPlaySource = value;
        if (_suspendSettingPersistence) return;
        _ = SaveAsync();
    }

    partial void OnTitleOpensPlaySourceChanged(bool value)
    {
        if (_player != null) _player.TitleOpensPlaySource = value;
        if (_suspendSettingPersistence) return;
        _ = SaveAsync();
    }

    partial void OnRemoveMissingFromQueueChanged(bool value)
    {
        OnPropertyChanged(nameof(SelectedMissingSongsOption));
        if (_player != null) _player.RemoveMissingFromQueue = value;
        if (_suspendSettingPersistence) return;
        _ = SaveAsync();
    }

    partial void OnAutoplayEnabledChanged(bool value)
    {
        // Live apply: the player reads this at each queue exhaustion, so flipping it
        // mid-session arms (or disarms) the very next one — no restart needed.
        if (_player != null) _player.AutoplayEnabled = value;
        if (_suspendSettingPersistence) return;
        _ = SaveAsync();
    }

    partial void OnBpmKeyAnalysisEnabledChanged(bool value)
    {
        if (_suspendSettingPersistence) return;
        if (value)
        {
            // The only other StartBackfill trigger is LibraryUpdated, so enabling
            // this mid-session on a static library did nothing until the next scan
            // or restart. StartBackfill reads the persisted settings object, so the
            // save (which syncs the flag into it) must complete first.
            _ = SaveThenStartAnalysisAsync();
        }
        else
        {
            App.Services?.GetService<Noctis.Services.AudioAnalysis.AudioAnalysisCoordinator>()?.Stop();
            _ = SaveAsync();
        }
    }

    private async Task SaveThenStartAnalysisAsync()
    {
        await SaveAsync();
        App.Services?.GetService<Noctis.Services.AudioAnalysis.AudioAnalysisCoordinator>()?.StartBackfill();
    }

    partial void OnWriteAnalysisToTagsChanged(bool value)
    {
        if (_suspendSettingPersistence) return;
        _ = SaveAsync();
    }

    partial void OnAutoReplayGainScanEnabledChanged(bool value)
    {
        if (_suspendSettingPersistence) return;
        // Turning it off also drops the albums still waiting to settle; a scan already
        // measuring stops before its next file.
        if (!value)
            App.Services?.GetService<ReplayGainAutoScanService>()?.Clear();
        _ = SaveAsync();
    }

    partial void OnReplayGainPreampDbChanged(double value)
    {
        if (_suspendSettingPersistence) return;
        _audioPlayer?.ApplyReplayGain(ReplayGainMode, value);
        QueueSettingsSave();
    }

    private int _ffmpegProbeGeneration;

    /// <summary>Probes the configured or auto-detected ffmpeg path and updates
    /// <see cref="FfmpegStatus"/> so the Settings view can show whether the
    /// converter will work without the user having to open the dialog.
    /// Existence is not enough — the resolved binary is run with <c>-version</c>
    /// to confirm it is genuinely ffmpeg (so e.g. a README file is rejected).</summary>
    public void RefreshFfmpegStatus()
    {
        var svc = App.Services?.GetService<IAudioConverterService>();
        if (svc == null) { FfmpegStatus = string.Empty; return; }

        var path = svc.GetFfmpegPath();
        // Bump the generation so a slow probe from an earlier edit can't overwrite
        // the status of a newer one.
        var generation = ++_ffmpegProbeGeneration;

        if (path == null)
        {
            FfmpegStatus = Loc.T("Settings.FfmpegNotFound");
            return;
        }

        FfmpegStatus = Loc.T("Settings.FfmpegChecking", path);

        _ = Task.Run(async () =>
        {
            var version = await svc.ValidateFfmpegAsync(path);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (generation != _ffmpegProbeGeneration) return; // superseded by a newer edit
                FfmpegStatus = version != null
                    ? Loc.T("Settings.FfmpegFound", version)
                    : Loc.T("Settings.FfmpegInvalid", path);
            });
        });
    }

    [RelayCommand]
    private async Task BrowseFfmpegAsync()
    {
        if (Avalonia.Application.Current?.ApplicationLifetime is not
            Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop) return;
        if (desktop.MainWindow is not Avalonia.Controls.Window owner) return;

        var top = Avalonia.Controls.TopLevel.GetTopLevel(owner);
        if (top == null) return;

        var picks = await top.StorageProvider.OpenFilePickerAsync(new Avalonia.Platform.Storage.FilePickerOpenOptions
        {
            Title = Noctis.Localization.Loc.T("Picker.LocateFfmpeg"),
            AllowMultiple = false,
        });
        if (picks.Count > 0)
            FfmpegPath = picks[0].Path.LocalPath;
    }

    partial void OnExternalOpenAppPathChanged(string value)
    {
        // Sync the live settings object immediately: the track context menu reads the
        // path through GetSettings() on every open, so it must not lag behind the save.
        _settings.ExternalOpenAppPath = value ?? string.Empty;
        if (_suspendSettingPersistence) return;
        QueueSettingsSave();
    }

    [RelayCommand]
    private async Task BrowseExternalOpenAppAsync()
    {
        if (Avalonia.Application.Current?.ApplicationLifetime is not
            Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop) return;
        if (desktop.MainWindow is not Avalonia.Controls.Window owner) return;

        var top = Avalonia.Controls.TopLevel.GetTopLevel(owner);
        if (top == null) return;

        if (OperatingSystem.IsMacOS())
        {
            // A macOS program is a .app bundle — a folder — which the file picker cannot
            // return (picking TextEdit.app left the path empty). The folder picker can.
            var folders = await top.StorageProvider.OpenFolderPickerAsync(new Avalonia.Platform.Storage.FolderPickerOpenOptions
            {
                Title = Noctis.Localization.Loc.T("Picker.ChooseProgram"),
                AllowMultiple = false,
                SuggestedStartLocation = await top.StorageProvider.TryGetFolderFromPathAsync(new Uri("file:///Applications/")),
            });
            var app = folders.Count > 0 ? folders[0].Path.LocalPath.TrimEnd('/') : null;
            if (app != null && app.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
                ExternalOpenAppPath = app;
            return;
        }

        var picks = await top.StorageProvider.OpenFilePickerAsync(new Avalonia.Platform.Storage.FilePickerOpenOptions
        {
            Title = Noctis.Localization.Loc.T("Picker.ChooseProgram"),
            AllowMultiple = false,
        });
        if (picks.Count > 0)
            ExternalOpenAppPath = picks[0].Path.LocalPath;
    }

    // ── Integration handlers ──

    partial void OnDiscordRichPresenceEnabledChanged(bool value)
    {
        if (_suspendSettingPersistence) return;
        if (_discord != null)
        {
            _ = HandleDiscordToggleAsync(value);
        }
        else
        {
            _ = SaveAsync();
        }
    }

    private async Task HandleDiscordToggleAsync(bool enabled)
    {
        if (enabled)
        {
            var ok = await _discord!.ConnectAsync();
            if (!ok)
            {
                // Revert toggle — connection failed (Discord not running, etc.)
                _suspendSettingPersistence = true;
                DiscordRichPresenceEnabled = false;
                _suspendSettingPersistence = false;
                Debug.WriteLine("[Settings] Discord connect failed — reverted toggle.");
            }
            else
            {
                // Loon first so the artwork URL resolves for the republish below.
                await ConnectLoonAsync();
                // Republish current playback state so the track appears immediately.
                await RepublishDiscordPresenceAsync(clearWhenIdle: true);
            }
        }
        else
        {
            await _discord!.ClearAsync();
            await _discord.DisconnectAsync();
            await DisconnectLoonAsync();
        }

        await SaveAsync();
    }

    // Loon rides the Discord presence lifecycle (see the startup connect note).
    private async Task ConnectLoonAsync()
    {
        if (_loon == null || _loon.IsConnected) return;
        var url = _settings.LoonServerUrl;
        if (string.IsNullOrWhiteSpace(url))
            url = "https://noctis-loon.duckdns.org";
        // Upgrade a persisted plaintext default from before TLS was enabled on
        // the relay (the server now serves wss:// via Caddy). Custom user-set
        // hosts are left untouched.
        else if (url.Equals("http://noctis-loon.duckdns.org", StringComparison.OrdinalIgnoreCase))
            url = "https://noctis-loon.duckdns.org";
        try
        {
            await _loon.ConnectAsync(url);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Loon] Connection failed: {ex.Message}");
        }
    }

    private async Task DisconnectLoonAsync()
    {
        if (_loon == null) return;
        try
        {
            await _loon.DisconnectAsync();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Loon] Disconnect failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Pushes the current playback state to Discord after a reconnect (<paramref name="clearWhenIdle"/>)
    /// or an option change, so the user doesn't have to wait for the next track/state event.
    /// A stopped player has no card. A paused one has it only with "Show paused songs" on
    /// (GitHub #294); with it off an option changed while paused sends nothing, as it used to
    /// put the card back on Discord while nothing played.
    /// </summary>
    private async Task RepublishDiscordPresenceAsync(bool clearWhenIdle = false)
    {
        if (_discord == null || !_discord.IsConnected || _player == null)
            return;

        var track = _player.CurrentTrack;
        if (track == null || !DiscordPresenceOptions.ShowsCard(_player.State, DiscordShowWhenPaused))
        {
            if (clearWhenIdle) await _discord.ClearAsync();
            return;
        }

        var artworkUrl = _discordArtwork != null ? _discordArtwork.UrlFor(track) : _loon?.GetArtworkUrl(track.AlbumArtworkPath);
        var dto = new DiscordPresenceTrack(
            Title: track.Title ?? "Unknown",
            Artist: track.ArtistCreditDisplay,
            Album: track.Album,
            ArtworkUrl: artworkUrl,
            ShowAlbum: DiscordShowAlbum,
            StatusDisplay: DiscordPresenceOptions.ParseStatusDisplay(DiscordStatusDisplay),
            SongInfoAsCardTitle: DiscordSongInfoAsCardTitle);

        // The length the window's own publish uses (MainWindowViewModel.UpdateDiscordPresenceAsync),
        // so the re-sent bar ends where the shown one does.
        var duration = _player.IsPlayingMusicVideoAudio ? _player.Duration : track.Duration;
        await _discord.UpdateAsync(dto, _player.Position, duration, isPlaying: _player.State == PlaybackState.Playing);
    }

    partial void OnDiscordShowAlbumChanged(bool value)
    {
        if (_suspendSettingPersistence) return;
        _ = SaveAsync();
        // Re-send the current track so the card reflects the flip without a song change.
        _ = RepublishDiscordPresenceAsync();
    }

    partial void OnDiscordSongInfoAsCardTitleChanged(bool value)
    {
        if (_suspendSettingPersistence) return;
        _ = SaveAsync();
        // The card's title changes now, not at the next song.
        _ = RepublishDiscordPresenceAsync();
    }

    partial void OnDiscordShowWhenPausedChanged(bool value)
    {
        if (_suspendSettingPersistence) return;
        _ = SaveAsync();
        // Flipped while paused: the card goes up, or comes down, now and not at the next play.
        if (_player?.State == PlaybackState.Paused)
            _ = RepublishDiscordPresenceAsync(clearWhenIdle: true);
    }

    partial void OnDiscordAnimatedArtworkChanged(bool value)
    {
        if (_suspendSettingPersistence) return;
        // In the log: a card that went back to the still cover is then told apart from a switch-off.
        DebugLog.Write("Discord", value ? "Animated Artwork on Discord switched on." : "Animated Artwork on Discord switched off.");
        _ = SaveAsync();
        // The card's picture changes now: the moving cover (once made), or back to the still one.
        _ = RepublishDiscordPresenceAsync();
    }

    partial void OnDiscordStatusDisplayChanged(string value)
    {
        OnPropertyChanged(nameof(SelectedDiscordStatusDisplayOption));
        if (_suspendSettingPersistence) return;
        _ = SaveAsync();
        // Same as the album toggle: the status line changes now, not at the next song.
        _ = RepublishDiscordPresenceAsync();
    }

    partial void OnLastFmScrobblingEnabledChanged(bool value)
    {
        _ = SaveAsync();
    }

    partial void OnLastFmTasteEnabledChanged(bool value) { if (_settingsLoaded) _ = SaveAsync(); }
    partial void OnStatisticsSourceChanged(string value) { if (_settingsLoaded) _ = SaveAsync(); }

    [RelayCommand]
    private async Task LoginLastFm()
    {
        if (_lastFm == null) return;

        // Root cause fix: a prior poll held the "in progress" guard for the full 2-minute
        // window, so if the user declined in the browser and clicked Connect again the
        // command silently no-op'd (dead button). Cancel any in-flight poll and start a
        // fresh attempt instead of blocking re-initiation.
        _lastFmAuthCts?.Cancel();
        var cts = new CancellationTokenSource();
        _lastFmAuthCts = cts;

        LastFmError = "";
        IsLastFmAuthWaiting = true;
        var authUrl = await _lastFm.GetAuthUrlAsync();
        if (cts.IsCancellationRequested) return; // Cancel while the page was being asked for
        if (string.IsNullOrEmpty(authUrl))
        {
            IsLastFmAuthWaiting = false;
            LastFmError = Loc.T("Settings.LastFmAuthUrlFailed");
            return;
        }

        try
        {
            Helpers.PlatformHelper.OpenUrl(authUrl);
        }
        catch
        {
            IsLastFmAuthWaiting = false;
            LastFmError = Loc.T("Settings.OpenBrowserFailed");
            return;
        }

        _ = PollLastFmAuthAsync(cts);
    }

    private async Task PollLastFmAuthAsync(CancellationTokenSource cts)
    {
        if (_lastFm == null) return;
        var token = cts.Token;
        try
        {
            var deadline = DateTime.UtcNow.AddMinutes(2);
            while (DateTime.UtcNow < deadline && !token.IsCancellationRequested)
            {
                var success = await _lastFm.CompleteAuthAsync();
                if (success)
                {
                    IsLastFmConnected = true;
                    LastFmScrobblingEnabled = true;
                    LastFmUsername = _lastFm.Username ?? "";
                    _settings.LastFmSessionKey = _lastFm.GetSessionKey() ?? "";
                    await SaveAsync();
                    // GitHub #197: plays that waited for this sign-in go out now.
                    _ = _scrobbleQueue?.FlushAsync(now: true);
                    // GitHub #160: "Keep play counts in sync" left on from an earlier sign-in.
                    _ = SyncPlayCountsInBackgroundAsync(PlayCountImportSource.LastFm, "connected");
                    return;
                }

                try
                {
                    await Task.Delay(2000, token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
        finally
        {
            // Only clear the shared handle if a newer attempt hasn't already replaced it.
            if (ReferenceEquals(_lastFmAuthCts, cts))
            {
                _lastFmAuthCts = null;
                IsLastFmAuthWaiting = false;
            }
            cts.Dispose();
        }
    }

    [RelayCommand]
    private void LogoutLastFm()
    {
        _lastFm?.Logout();
        // GitHub #197: signed out on purpose, so plays waiting for Last.fm are no longer owed to it.
        _scrobbleQueue?.Forget(ScrobbleService.LastFm);
        IsLastFmConnected = false;
        // As ListenBrainz's Log Out: left on, the hidden switch kept Plugins › Built-in Features ›
        // Scrobbling reading on with no account. Connecting turns it on again.
        LastFmScrobblingEnabled = false;
        LastFmUsername = "";
        LastFmError = "";
        _ = SaveAsync();
        // The account's charts behind Home's Last.fm mixes (GitHub #177) go with it.
        _ = App.Services?.GetService<LastFmTasteService>()?.ClearAsync();
        // And the Statistics page's Last.fm figures (GitHub #222).
        _ = App.Services?.GetService<LastFmStatsService>()?.ClearAsync();
    }

    // ── ListenBrainz handlers ──

    partial void OnListenBrainzScrobblingEnabledChanged(bool value)
    {
        _ = SaveAsync();
    }

    partial void OnListenBrainzTokenChanged(string value)
    {
        // Clear any stale validation error as soon as the user edits the token.
        ListenBrainzError = "";
        // Just keep the in-memory service in sync; the user must hit "Connect"
        // to validate and persist. Don't autosave keystroke-by-keystroke.
        _listenBrainz?.Configure(value);
    }

    partial void OnListenBrainzApiUrlChanged(string value)
    {
        // Applied to the service on Connect, which validates it first.
        ListenBrainzError = "";
    }

    [RelayCommand]
    private async Task TestListenBrainz()
    {
        if (_listenBrainz == null) return;
        if (string.IsNullOrWhiteSpace(ListenBrainzToken))
        {
            ListenBrainzError = Loc.T("Settings.TokenRequired");
            return;
        }

        // GitHub #118: validate against the configured server (blank = official).
        var apiUrl = ListenBrainzService.NormalizeApiUrl(ListenBrainzApiUrl);
        if (apiUrl == null)
        {
            ListenBrainzError = Loc.T("Settings.ListenBrainzUrlInvalid");
            return;
        }
        // Show the URL that is actually used; the official one goes back to blank.
        ListenBrainzApiUrl = apiUrl == ListenBrainzService.DefaultApiUrl ? "" : apiUrl;

        ListenBrainzError = "";
        _listenBrainz.Configure(ListenBrainzToken);
        _listenBrainz.SetApiUrl(apiUrl);
        string? username;
        IsListenBrainzChecking = true;
        try { username = await _listenBrainz.ValidateTokenAsync(); }
        finally { IsListenBrainzChecking = false; }
        if (!string.IsNullOrEmpty(username))
        {
            ListenBrainzUsername = username!;
            IsListenBrainzConnected = true;
            // Mirrors the Last.fm auth path: connecting an account is the user asking to
            // scrobble. Without this, the now-default-off toggle would leave a freshly
            // connected account silently not scrobbling.
            ListenBrainzScrobblingEnabled = true;
            await SaveAsync();
            // GitHub #197: listens that waited for this connection go out now.
            _ = _scrobbleQueue?.FlushAsync(now: true);
            // GitHub #160: "Keep play counts in sync" left on from an earlier connection.
            _ = SyncPlayCountsInBackgroundAsync(PlayCountImportSource.ListenBrainz, "connected");
        }
        else
        {
            IsListenBrainzConnected = false;
            ListenBrainzUsername = "";
            ListenBrainzError = _listenBrainz.LastValidationError switch
            {
                ListenBrainzValidationError.InvalidToken => Loc.T("Settings.ListenBrainzTokenRejected"),
                ListenBrainzValidationError.Unreachable => Loc.T("Settings.ListenBrainzUnreachable"),
                ListenBrainzValidationError.NotCompatible => Loc.T("Settings.ListenBrainzNotCompatible"),
                _ => Loc.T("Settings.ListenBrainzTokenOrNetwork"),
            };
        }
    }

    [RelayCommand]
    private void LogoutListenBrainz()
    {
        _listenBrainz?.Logout();
        _scrobbleQueue?.Forget(ScrobbleService.ListenBrainz);
        IsListenBrainzConnected = false;
        // Mirror the connect path (which sets this true): leaving the hidden toggle
        // armed meant any token typed after logout scrobbled without validation.
        ListenBrainzScrobblingEnabled = false;
        ListenBrainzToken = "";
        ListenBrainzUsername = "";
        ListenBrainzError = "";
        _ = SaveAsync();
    }

    // ── Media server ──

    private DispatcherTimer? _serverErrorDismissTimer;

    /// <summary>
    /// Shows a failure on the status line and schedules it to dissolve back to
    /// "Not connected" after 3 seconds — error nags are tied to the Connect click
    /// that caused them, not to state, so they must not linger (or survive a tab
    /// switch, see OnSelectedSettingsTabChanged).
    /// </summary>
    private void ShowTransientServerError(string message)
    {
        MediaServerStatusText = message;
        HasMediaServerError = true;
        if (_serverErrorDismissTimer == null)
        {
            _serverErrorDismissTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            _serverErrorDismissTimer.Tick += (_, _) => ClearTransientServerError();
        }
        _serverErrorDismissTimer.Stop();
        _serverErrorDismissTimer.Start();
    }

    /// <summary>
    /// Reverts an error status to the idle baseline. Safe to call in any state:
    /// no-op unless an error is actually showing, and it never overwrites the
    /// busy/connected status lines. Internal for tests (InternalsVisibleTo Noctis.Tests).
    /// </summary>
    internal void ClearTransientServerError()
    {
        _serverErrorDismissTimer?.Stop();
        if (!HasMediaServerError) return;
        HasMediaServerError = false;
        if (IsMediaServerBusy) return;
        // A failed "Add server" under connected servers falls back to their status.
        MediaServerStatusText = IsMediaServerConnected
            ? Loc.T("Settings.Server.Connected")
            : Loc.T("Settings.NotConnected");
    }

    /// <summary>
    /// Maps a picker preset to the protocol client. Jellyfin speaks its own API;
    /// Navidrome, Airsonic, Gonic and "Subsonic (other)" all speak the Subsonic
    /// protocol (SourceType.Navidrome internally). Null falls back to Jellyfin to
    /// mirror the field's default selection.
    /// Internal for tests (InternalsVisibleTo Noctis.Tests).
    /// </summary>
    internal static SourceType MediaServerOptionToSourceType(string? option) =>
        option is null or "Jellyfin" ? SourceType.Jellyfin : SourceType.Navidrome;

    /// <summary>The picker preset for a stored connection: its stored flavor ("Gonic",
    /// "Airsonic", …); connections saved before flavors existed carry the client's generic
    /// protocol name, so they fall back to the protocol's default preset.</summary>
    internal string MediaServerFlavorOf(SourceConnection connection) =>
        MediaServerTypeOptions.Contains(connection.Name)
            ? connection.Name
            : connection.Type == SourceType.Jellyfin
                ? MediaServerTypeOptions[0]
                : MediaServerTypeOptions[^1];

    private MediaServerEntryViewModel CreateMediaServerEntry(SourceConnection connection) =>
        new(connection, MediaServerFlavorOf(connection), _ =>
        {
            ApplyMediaServers();
            QueueSettingsSave();
        });

    /// <summary>Hands the enabled servers to the service and refreshes the connected state.</summary>
    private void ApplyMediaServers()
    {
        IsMediaServerConnected = MediaServers.Count > 0;
        if (!IsMediaServerConnected) IsAddingMediaServer = false;
        _mediaServer?.SetConnections(MediaServers.Select(e => e.Connection).ToArray());
        MediaServerConnectionChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The same server again (type, address and account): reconnecting it replaces
    /// the entry and keeps its id (stable Jellyfin DeviceId and track ids).</summary>
    private MediaServerEntryViewModel? FindSameMediaServer(SourceType type, string url, string username)
    {
        var normalized = NormalizeServerUrl(url);
        return MediaServers.FirstOrDefault(e =>
            e.Connection.Type == type
            && string.Equals(NormalizeServerUrl(e.Url), normalized, StringComparison.OrdinalIgnoreCase)
            && string.Equals(e.Username, username.Trim(), StringComparison.OrdinalIgnoreCase));

        static string NormalizeServerUrl(string value) =>
            Noctis.Services.MediaServer.MediaServerUrl.TryNormalizeBase(value, out _, out _) ?? value.Trim().TrimEnd('/');
    }

    /// <summary>"Add server": opens the empty form under the connected servers.</summary>
    [RelayCommand]
    private void AddMediaServer()
    {
        MediaServerUrl = string.Empty;
        MediaServerUsername = string.Empty;
        MediaServerPassword = string.Empty;
        MediaServerName = string.Empty;
        HasMediaServerError = false;
        IsAddingMediaServer = true;
    }

    [RelayCommand]
    private void CancelAddMediaServer()
    {
        MediaServerPassword = string.Empty;
        IsAddingMediaServer = false;
        ClearTransientServerError();
    }

    /// <summary>Removes one server (its albums leave the Server section) and saves.</summary>
    [RelayCommand]
    private async Task RemoveMediaServer(MediaServerEntryViewModel? entry)
    {
        if (entry == null || !MediaServers.Remove(entry)) return;
        HasMediaServerError = false;
        MediaServerStatusText = MediaServers.Count == 0
            ? Loc.T("Settings.NotConnected")
            : Loc.T("Settings.Server.Connected");
        ApplyMediaServers();
        await SaveAsync();
    }

    /// <summary>Validates the typed server details and, on success, adds (or updates) the server and persists it.</summary>
    [RelayCommand]
    private async Task ConnectMediaServer()
    {
        if (_mediaServer == null || IsMediaServerBusy) return;

        var type = MediaServerOptionToSourceType(MediaServerType);
        if (string.IsNullOrWhiteSpace(MediaServerUrl))
        {
            ShowTransientServerError(Loc.T("Settings.EnterServerAddress"));
            return;
        }
        if (string.IsNullOrWhiteSpace(MediaServerUsername) || string.IsNullOrWhiteSpace(MediaServerPassword))
        {
            ShowTransientServerError(Loc.T("Settings.EnterUsernamePassword"));
            return;
        }

        IsMediaServerBusy = true;
        HasMediaServerError = false;
        MediaServerStatusText = Loc.T("Settings.Connecting");
        try
        {
            var existing = FindSameMediaServer(type, MediaServerUrl, MediaServerUsername);
            var (result, connection) = await _mediaServer.ConnectAsync(
                type, MediaServerUrl, MediaServerUsername, MediaServerPassword, existing?.Connection.Id);
            if (!result.Success)
            {
                ShowTransientServerError(result.Message);
                return;
            }

            // Keep the picked flavor ("Navidrome", "Gonic", …) rather than the client's
            // generic protocol name, so the connected summary echoes what the user chose.
            connection.Name = MediaServerType ?? connection.Name;
            connection.Label = MediaServerName?.Trim() ?? string.Empty;
            var entry = CreateMediaServerEntry(connection);
            var index = existing != null ? MediaServers.IndexOf(existing) : -1;
            if (index >= 0) MediaServers[index] = entry;
            else MediaServers.Add(entry);

            // The form empties for the next server; never keep the password in a bound field.
            MediaServerUrl = string.Empty;
            MediaServerUsername = string.Empty;
            MediaServerPassword = string.Empty;
            MediaServerName = string.Empty;
            IsAddingMediaServer = false;
            MediaServerStatusText = result.Message;
            ApplyMediaServers();
            await SaveAsync();
        }
        finally
        {
            IsMediaServerBusy = false;
        }
    }

    /// <summary>Removes every server (Reset and older callers).</summary>
    [RelayCommand]
    private async Task DisconnectMediaServer()
    {
        MediaServers.Clear();
        MediaServerPassword = string.Empty;
        MediaServerStatusText = Loc.T("Settings.NotConnected");
        HasMediaServerError = false;
        ApplyMediaServers();
        await SaveAsync();
    }

    // ── Equalizer handlers ──

    partial void OnEqualizerEnabledChanged(bool value)
    {
        if (_suppressEqNotify) return;
        // Back on mid-track: the playing track's own preset, not just the global curve.
        ApplyEqPresetByName(_trackEqPresetOverride);
        _player?.RefreshSignalPath();
        QueueEqualizerSave();
    }

    /// <summary>Player bar / mini player EQ button: flips the master switch.</summary>
    [RelayCommand]
    private void ToggleEqualizer() => EqualizerEnabled = !EqualizerEnabled;

    partial void OnEqPreampDbChanged(double value)
    {
        OnPropertyChanged(nameof(HasUnsavedEqCurve));
        if (_suppressEqNotify) return;
        // A user preset stores its pre-amp, so moving it edits the preset's curve → Custom.
        // Built-ins don't: their pre-amp rides on top, as before.
        if (FindUserEqPreset(SelectedEqPresetName) != null)
            SelectCustomEqPresetSilently();
        ApplyEqualizer();
        QueueEqualizerSave();
    }

    partial void OnSelectedEqPresetIndexChanged(int value)
    {
        if (_suppressEqNotify) return;

        ApplyEqualizer();

        if (value > 0)
            LoadPresetBands(value - 1);

        QueueEqualizerSave();
    }

    partial void OnSelectedEqPresetNameChanged(string value)
    {
        OnPropertyChanged(nameof(HasUnsavedEqCurve));
        if (_suppressEqNotify) return;
        if (string.IsNullOrEmpty(value)) return;

        if (FindUserEqPreset(value) is { } user)
        {
            ApplyUserEqPreset(user);
            return;
        }

        int idx = System.Array.IndexOf(EqPresetNames, value);
        if (idx < 0) return;

        _suppressEqNotify = true;
        // "Custom" picked over a built-in plays its bands on the Custom path: fold the
        // built-in's pre-amp in first, as a band edit does, or the level jumps (+7 dB on Rock).
        if (idx == 0) FoldBuiltInPreampIntoUserPreamp();
        SelectedEqPresetIndex = idx;
        _suppressEqNotify = false;

        ApplyEqualizer();

        if (idx > 0)
        {
            LoadPresetBands(idx - 1);
            SyncCustomInVisiblePresets(false);
        }

        QueueEqualizerSave();
    }

    private void SyncCustomInVisiblePresets(bool shouldShowCustom)
    {
        // Keep the ComboBox ItemsSource stable while its popup is open.
        // Mutating this collection on selection makes the popup re-layout and visibly shift.
    }

    /// <summary>Populate the band editor from a VLC preset curve (one parametric band per graphic frequency).</summary>
    private void LoadPresetBands(int vlcPresetIndex)
    {
        TryGetVlcPresetCurve(vlcPresetIndex, out var bands, out _);
        SetEqBands(ParametricEqMath.FromGraphicBands(bands));
    }

    /// <summary>A band's frequency / gain / Q was edited: switch to Custom, apply, save.</summary>
    private void OnEqBandEdited()
    {
        RaiseEqCurveChanged();
        if (_suppressEqNotify) return;

        // A built-in or a user preset (index 0 with its own name) becomes Custom once edited.
        if (SelectedEqPresetIndex != 0 || SelectedEqPresetName != EqPresetNames[0])
            SelectCustomEqPresetSilently();

        ApplyEqualizer();
        QueueEqualizerSave();
    }

    /// <summary>Switch the selection to Custom without re-applying or reloading bands.</summary>
    private void SelectCustomEqPresetSilently()
    {
        var was = _suppressEqNotify;
        _suppressEqNotify = true;
        FoldBuiltInPreampIntoUserPreamp();
        SyncCustomInVisiblePresets(true);
        SelectedEqPresetIndex = 0;
        SelectedEqPresetName = EqPresetNames[0];
        _suppressEqNotify = was;
    }

    /// <summary>
    /// Leaving a built-in for the Custom path (band edit, Delete, Save as preset) keeps the level.
    /// A built-in plays at its own VLC preamp P (+ the user pre-amp U); Custom plays at
    /// VlcEqUnityPreampDb + U'. U' = U + P − unity keeps the effective preamp identical — without
    /// it the level jumped by (unity − P), about +6 dB for most presets. Flat's zeroed preamp
    /// means "bypass, else unity" (see ParametricEqMath.ApplyUserPreamp), so it folds as unity:
    /// no change. A result below EqPreampMinDb is clamped, which leaves that remainder as a
    /// (smaller) jump. Call with notifications suppressed; no-op on the Custom path.
    /// </summary>
    private void FoldBuiltInPreampIntoUserPreamp()
    {
        if (SelectedEqPresetIndex <= 1) return; // Custom / user preset, or Flat
        if (!TryGetVlcPresetCurve(SelectedEqPresetIndex - 1, out _, out var presetPreamp)) return; // played as Custom already
        EqPreampDb = Math.Clamp(EqPreampDb + presetPreamp - ParametricEqMath.VlcEqUnityPreampDb,
            ParametricEqMath.EqPreampMinDb, ParametricEqMath.EqPreampMaxDb);
    }

    // ── User EQ presets (GitHub #95) ──

    private UserEqPreset? FindUserEqPreset(string? name) =>
        string.IsNullOrWhiteSpace(name)
            ? null
            : _userEqPresets.FirstOrDefault(p => string.Equals(p.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));

    private static UserEqPreset CloneUserEqPreset(UserEqPreset p) => new()
    {
        Name = p.Name,
        PreampDb = p.PreampDb,
        Bands = p.Bands.Select(b => new ParametricEqBand { FrequencyHz = b.FrequencyHz, GainDb = b.GainDb, Q = b.Q, ExtensionData = b.ExtensionData }).ToList(),
        ExtensionData = p.ExtensionData,
    };

    /// <summary>Built-in names (Custom and Flat included) and "None" — the metadata editor's
    /// "no per-track preset" sentinel — can't name a user preset.</summary>
    private static bool IsReservedEqPresetName(string name) =>
        EqPresetNames.Contains(name, StringComparer.OrdinalIgnoreCase)
        || string.Equals(name, "None", StringComparison.OrdinalIgnoreCase);

    private bool IsDeletableEqPreset(string? name)
    {
        if (FindUserEqPreset(name) != null) return true;
        var idx = Array.IndexOf(EqPresetNames, name);
        // 0 = Custom (the live curve, not a preset), 1 = Flat (Reset's target): not deletable.
        return idx >= 2 && !_hiddenEqPresets.Contains(EqPresetNames[idx]);
    }

    /// <summary>Null when <paramref name="name"/> can be saved, else the (localized) reason.</summary>
    public static string? ValidateEqPresetName(string? name)
    {
        var trimmed = (name ?? "").Trim();
        if (trimmed.Length == 0) return Loc.T("Settings.EqPresetNameEmpty");
        if (trimmed.Length > MaxEqPresetNameLength) return Loc.T("Settings.EqPresetNameTooLong");
        if (IsReservedEqPresetName(trimmed)) return Loc.T("Settings.EqPresetNameReserved");
        return null;
    }

    /// <summary>Reads the user presets and hidden built-ins from settings, dropping anything
    /// a hand-edited file could make invalid, and rebuilds the dropdown list.</summary>
    private void LoadEqPresetLists(AppSettings settings)
    {
        _userEqPresets.Clear();
        foreach (var p in settings.UserEqPresets ?? new List<UserEqPreset>())
        {
            if (p == null || ValidateEqPresetName(p.Name) != null) continue;
            var name = p.Name.Trim();
            if (FindUserEqPreset(name) != null) continue;
            var clone = CloneUserEqPreset(new UserEqPreset
            {
                Name = name,
                PreampDb = Math.Clamp(double.IsFinite(p.PreampDb) ? p.PreampDb : 0,
                    ParametricEqMath.EqPreampMinDb, ParametricEqMath.EqPreampMaxDb),
                Bands = p.Bands?.Where(b => b != null).ToList() ?? new List<ParametricEqBand>(),
            });
            _userEqPresets.Add(clone);
        }

        _hiddenEqPresets.Clear();
        foreach (var name in settings.HiddenEqPresets ?? new List<string>())
        {
            var idx = Array.FindIndex(EqPresetNames, n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
            if (idx >= 2) _hiddenEqPresets.Add(EqPresetNames[idx]); // never Custom / Flat
        }

        RebuildVisibleEqPresets();
    }

    /// <summary>
    /// Brings <see cref="VisibleEqPresets"/> in line with Custom + visible built-ins + user
    /// presets. Only called on save / delete / restore / load — never while the dropdown is
    /// open. Edits in place (remove, then insert) so the selected item is never
    /// removed-and-re-added, and re-asserts the selection a ComboBox may have nulled.
    /// </summary>
    private void RebuildVisibleEqPresets()
    {
        var target = EqPresetNames.Where(n => !_hiddenEqPresets.Contains(n))
            .Concat(_userEqPresets.Select(p => p.Name))
            .ToList();
        var keep = SelectedEqPresetName;
        var was = _suppressEqNotify;
        _suppressEqNotify = true;
        try
        {
            for (int i = VisibleEqPresets.Count - 1; i >= 0; i--)
                if (!target.Contains(VisibleEqPresets[i])) VisibleEqPresets.RemoveAt(i);
            for (int i = 0; i < target.Count; i++)
            {
                if (i < VisibleEqPresets.Count && VisibleEqPresets[i] == target[i]) continue;
                var at = VisibleEqPresets.IndexOf(target[i]);
                if (at >= 0) VisibleEqPresets.Move(at, i);
                else VisibleEqPresets.Insert(i, target[i]);
            }
            if (SelectedEqPresetName != keep) SelectedEqPresetName = keep;
        }
        finally
        {
            _suppressEqNotify = was;
        }
        OnPropertyChanged(nameof(HasHiddenEqPresets));
        OnPropertyChanged(nameof(CanDeleteSelectedEqPreset));
    }

    /// <summary>Recall a user preset exactly: its bands and its pre-amp, on the Custom path.</summary>
    private void ApplyUserEqPreset(UserEqPreset preset)
    {
        _suppressEqNotify = true;
        SelectedEqPresetIndex = 0;
        EqPreampDb = Math.Clamp(preset.PreampDb, ParametricEqMath.EqPreampMinDb, ParametricEqMath.EqPreampMaxDb);
        SetEqBands(preset.Bands);
        _suppressEqNotify = false;

        ApplyEqualizer();
        QueueEqualizerSave();
    }

    /// <summary>
    /// Saves the current curve (bands + pre-amp) as a user preset and selects it. An existing
    /// user preset with the same name (any case) is overwritten. Returns false — with
    /// <see cref="EqPresetSaveError"/> set — for an empty, too long or reserved name.
    /// </summary>
    public bool SaveUserEqPreset(string? name)
    {
        var error = ValidateEqPresetName(name);
        EqPresetSaveError = error ?? "";
        if (error != null) return false;

        // Saved from a built-in: capture the pre-amp that keeps its level on the Custom path.
        var was = _suppressEqNotify;
        _suppressEqNotify = true;
        FoldBuiltInPreampIntoUserPreamp();
        _suppressEqNotify = was;

        var preset = new UserEqPreset
        {
            Name = name!.Trim(),
            PreampDb = EqPreampDb,
            Bands = EqBands.Select(b => new ParametricEqBand { FrequencyHz = b.FrequencyHz, GainDb = b.GainDb, Q = b.Q }).ToList(),
        };
        var existing = _userEqPresets.FindIndex(p => string.Equals(p.Name, preset.Name, StringComparison.OrdinalIgnoreCase));
        if (existing >= 0) _userEqPresets[existing] = preset;
        else _userEqPresets.Add(preset);

        RebuildVisibleEqPresets();
        _suppressEqNotify = true;
        SelectedEqPresetIndex = 0;
        SelectedEqPresetName = preset.Name;
        _suppressEqNotify = was;
        NewEqPresetName = "";

        // Saving from a built-in moves playback onto the Custom path, i.e. onto exactly what
        // recalling this preset will play.
        ApplyEqualizer();
        QueueEqualizerSave();
        return true;
    }

    [RelayCommand]
    private void SaveEqPreset() => SaveUserEqPreset(NewEqPresetName);

    /// <summary>
    /// Deletes the selected preset: a user preset is removed, a built-in is hidden (see
    /// <see cref="RestoreBuiltInEqPresets"/>). The curve in effect is kept, now as Custom, so
    /// deleting never changes the sound. Custom and Flat can't be deleted.
    /// </summary>
    [RelayCommand]
    private void DeleteSelectedEqPreset()
    {
        var name = SelectedEqPresetName;
        if (!IsDeletableEqPreset(name)) return;
        if (FindUserEqPreset(name) is { } user) _userEqPresets.Remove(user);
        else _hiddenEqPresets.Add(name);

        SelectCustomEqPresetSilently();
        RebuildVisibleEqPresets();
        ApplyEqualizer();
        QueueEqualizerSave();
    }

    /// <summary>Un-hides every deleted built-in preset.</summary>
    [RelayCommand]
    private void RestoreBuiltInEqPresets()
    {
        if (_hiddenEqPresets.Count == 0) return;
        _hiddenEqPresets.Clear();
        RebuildVisibleEqPresets();
        QueueEqualizerSave();
    }

    partial void OnNewEqPresetNameChanged(string value)
    {
        // Typing again clears the last refusal.
        if (EqPresetSaveError.Length > 0) EqPresetSaveError = "";
    }

    [RelayCommand]
    private void AddEqBand()
    {
        if (!CanAddEqBand) return;
        // New band starts neutral at 1 kHz so adding never changes the sound.
        EqBands.Add(new EqBandViewModel(1000, 0, ParametricEqMath.DefaultQ, OnEqBandEdited));
        OnPropertyChanged(nameof(CanAddEqBand));
        OnPropertyChanged(nameof(CanRemoveEqBand));
        OnEqBandEdited();
    }

    [RelayCommand]
    private void RemoveEqBand(EqBandViewModel? band)
    {
        if (band == null || !CanRemoveEqBand || !EqBands.Remove(band)) return;
        OnPropertyChanged(nameof(CanAddEqBand));
        OnPropertyChanged(nameof(CanRemoveEqBand));
        OnEqBandEdited();
    }

    [RelayCommand]
    private void ResetEqualizer()
    {
        _suppressEqNotify = true;
        SelectedEqPresetIndex = 1; // "Flat"
        SelectedEqPresetName = "Flat";
        EqPreampDb = 0;
        SyncCustomInVisiblePresets(false);
        SetEqBands(ParametricEqMath.FromGraphicBands(null));
        _suppressEqNotify = false;

        ApplyEqualizer();
        QueueEqualizerSave();
    }

    // ── Snoozed tracks (hidden from shuffle + radio for a period) ──

    /// <summary>Tracks currently snoozed, shown in a reversible Settings list.</summary>
    public ObservableCollection<Track> SnoozedTracks { get; } = new();

    /// <summary>True when at least one track is snoozed (drives the empty-state placeholder).</summary>
    [ObservableProperty] private bool _hasSnoozedTracks;

    public void RefreshSnoozedTracks()
    {
        SnoozedTracks.Clear();
        foreach (var t in _library.Tracks.Where(t => t.IsSnoozed).OrderBy(t => t.SnoozedUntil))
            SnoozedTracks.Add(t);
        HasSnoozedTracks = SnoozedTracks.Count > 0;
    }

    [RelayCommand]
    private async Task Unsnooze(Track? track)
    {
        if (track == null) return;
        await _library.SetTracksSnoozedAsync(new[] { track }, null);
        RefreshSnoozedTracks();
    }

    // ── Removed tracks (removed from the library with "Keep Files") ──

    /// <summary>Removed-but-kept-on-disk files, shown in a reversible Settings list.</summary>
    public ObservableCollection<RemovedTrackEntry> RemovedTracks { get; } = new();

    /// <summary>True when at least one removed file can be restored (drives the empty-state placeholder).</summary>
    [ObservableProperty] private bool _hasRemovedTracks;

    /// <summary>
    /// Reloads the removed-tracks list from the settings on disk. LibraryService owns
    /// ExcludedFilePaths and writes it on its own AppSettings instance, so the
    /// session-long <see cref="_settings"/> copy here can be stale — always re-read.
    /// </summary>
    public async Task RefreshRemovedTracksAsync()
    {
        IReadOnlyList<RemovedTrackEntry> entries;
        try
        {
            entries = await LibraryRemovalHelper.GetRemovedEntriesAsync(_persistence);
        }
        catch
        {
            // Settings unreadable — keep the current list rather than showing a
            // false "No removed tracks" empty state.
            return;
        }
        RemovedTracks.Clear();
        foreach (var e in entries)
            RemovedTracks.Add(e);
        HasRemovedTracks = RemovedTracks.Count > 0;
    }

    [RelayCommand]
    private async Task RestoreRemovedTrack(RemovedTrackEntry? entry)
    {
        if (entry == null) return;
        // ImportFilesAsync drops the ExcludedFilePaths tombstone for explicitly
        // re-imported paths and adds the track back to the library.
        await _library.ImportFilesAsync(new[] { entry.FilePath });
        await RefreshRemovedTracksAsync();
    }

    // ── Library overview + Storage ──

    /// <summary>
    /// Recomputes the Statistics tab. Fire-and-forget wrapper for the click paths that
    /// can't await (settings reset, scan completion).
    /// </summary>
    public void RefreshLibraryStats() => _ = RefreshLibraryStatsAsync();

    /// <summary>
    /// Recomputes the Statistics tab off the UI thread.
    ///
    /// This was inline work on every Settings open and every click of the Statistics
    /// tab, commented as "cheap": it builds a Dictionary of the entire library, folds
    /// the whole play-history log over it, then runs two GroupBy+OrderBy+Sum passes for
    /// the top-five lists. On a large library that is a visible stall on the click it is
    /// reacting to. Only the snapshot and the property writes stay on the UI thread.
    /// </summary>
    public async Task RefreshLibraryStatsAsync()
    {
        var generation = ++_statsGeneration;
        // Snapshot on the caller's (UI) thread: the library collections are mutated by
        // scans and watcher batches, so the background pass must not enumerate them live.
        var tracks = _library.Tracks.ToArray();
        var albums = _library.Albums.ToArray();
        var artists = _library.Artists.ToArray();
        var events = _playHistory.Events; // already an immutable published snapshot
        _statsEventsSeen = events;
        var period = StatsPeriod;
        // Portraits the Artists page already cached (never a download), like the Statistics page.
        var images = App.Services?.GetService<ArtistImageService>();

        var now = StatsNow();
        var stats = await Task.Run(() => ComputeLibraryStats(tracks, albums, artists, events, period, now, images))
            .ConfigureAwait(false);

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            // A newer pass (another period picked, a play logged) started meanwhile: its numbers win.
            if (generation == _statsGeneration) ApplyLibraryStats(stats);
        });
    }

    /// <summary>Bumped by every refresh of the tab: a pass that finishes after a newer one started is dropped.</summary>
    private int _statsGeneration;

    /// <summary>Everything the Statistics tab shows, computed without touching the UI.</summary>
    private sealed record LibraryStatsResult(
        int TotalSongs, int TotalArtists, int TotalAlbums,
        string TotalFileSize, string TotalListeningTime,
        int LikedTracks, int LosslessCount, int LossyCount, int HiResCount,
        StatisticsViewModel.StatisticsResult Stats);

    /// <summary>The tab's top lists are the page's first five, built the same way (with covers
    /// and portraits).</summary>
    internal const int TopPlayedCount = StatisticsViewModel.SettingsTopCount;

    private static LibraryStatsResult ComputeLibraryStats(
        IReadOnlyList<Track> tracks,
        IReadOnlyList<Album> albums,
        IReadOnlyList<Artist> artists,
        IReadOnlyList<PlayHistoryEvent> events,
        ListeningPeriod period,
        DateTime nowLocal,
        ArtistImageService? images)
    {
        long totalBytes = 0;
        int losslessCount = 0;
        int hiResCount = 0;
        int likedCount = 0;
        foreach (var t in tracks)
        {
            totalBytes += t.FileSize;
            if (t.IsLossless) losslessCount++;
            if (t.IsHiResLossless) hiResCount++;
            if (t.IsFavorite) likedCount++;
        }

        // Every figure the tab shows (owner 12-20, layout B: "make sure the information is
        // accurate") is the Statistics page's own, for the same period, by the page's own code
        // (StatisticsViewModel.ComputeForSettingsTab): the play log, each play placed on its
        // library track, plays cut off within seconds left out. The tab used to add up each
        // track's PlayCount, which a re-added library resets (60 plays beside the page's 2,081, 10-09).
        var stats = StatisticsViewModel.ComputeForSettingsTab(tracks, albums, artists, events, period, nowLocal, images);

        return new LibraryStatsResult(
            TotalSongs: tracks.Count,
            TotalArtists: artists.Count,
            TotalAlbums: albums.Count,
            TotalFileSize: FormatLibrarySize(totalBytes),
            TotalListeningTime: stats.Library.DurationText,
            LikedTracks: likedCount,
            LosslessCount: losslessCount,
            LossyCount: tracks.Count - losslessCount,
            HiResCount: hiResCount,
            Stats: stats);
    }

    private void ApplyLibraryStats(LibraryStatsResult s)
    {
        var r = s.Stats;
        TotalSongs = s.TotalSongs;
        TotalArtists = s.TotalArtists;
        TotalAlbums = s.TotalAlbums;
        TotalFileSize = s.TotalFileSize;
        TotalListeningTime = s.TotalListeningTime;
        TotalPlays = r.PlaysText;
        TimeListened = r.ListeningTimeText;
        AvgTrackLength = r.Library.AvgLengthText;
        LikedTracks = s.LikedTracks;
        HasPlays = r.HasPeriodPlays;
        LibrarySummary = r.Library with { Playlists = TotalPlaylists };
        TopArtists.ReplaceAll(r.TopArtists);
        TopAlbums.ReplaceAll(r.TopAlbums);
        LosslessCount = s.LosslessCount;
        LossyCount = s.LossyCount;
        HiResCount = s.HiResCount;
        ApplyStatsTab(r);
        RefreshSnoozedTracks();
        _ = RefreshRemovedTracksAsync();
    }

    // The playlist count is read on its own (RefreshPlaylistCountAsync): it joins the summary
    // whenever it lands, before or after the library pass.
    partial void OnTotalPlaylistsChanged(int value) =>
        LibrarySummary = LibrarySummary with { Playlists = value };

    private static string FormatLibrarySize(long bytes)
    {
        if (bytes >= 1L << 40) return $"{bytes / (double)(1L << 40):F1} TB";
        if (bytes >= 1L << 30) return $"{bytes / (double)(1L << 30):F1} GB";
        if (bytes >= 1L << 20) return $"{bytes / (double)(1L << 20):F0} MB";
        return $"{bytes / (double)(1L << 10):F0} KB";
    }

    public async Task RefreshPlaylistCountAsync()
    {
        try
        {
            var playlists = await _persistence.LoadPlaylistsAsync();
            TotalPlaylists = playlists.Count;
        }
        catch
        {
            TotalPlaylists = 0;
        }
    }

    public void RefreshStorageInfo(bool forceRefresh = false)
    {
        CancelStorageRefresh();
        StorageLibrarySize = FormatLibrarySize(LibraryFileBytes(_library.Tracks));
        var dataDir = _persistence.DataDirectory;
        if (!Directory.Exists(dataDir))
        {
            StorageLibraryData = StorageArtwork = StoragePlaylists = StorageSettings = StorageTotal = FormatBytes(0);
            return;
        }

        var data = AddSizes(GetFileSize(Path.Combine(dataDir, "library.json")), GetFileSize(Path.Combine(dataDir, "queue.json")));
        var playlists = GetFileSize(Path.Combine(dataDir, "playlists.json"));
        var settings = GetFileSize(Path.Combine(dataDir, "settings.json"));
        var artwork = GetDirectorySize(Path.Combine(dataDir, "artwork"), forceRefresh, CancellationToken.None);

        StorageLibraryData = FormatSize(data);
        StorageArtwork = FormatSize(artwork);
        StoragePlaylists = FormatSize(playlists);
        StorageSettings = FormatSize(settings);
        StorageTotal = FormatSize(AddSizes(data, playlists, settings, artwork));
    }

    /// <summary>The count in flight (<see cref="RefreshStorageInfoAsync"/>); cancelled on leaving the tab or Settings.</summary>
    private CancellationTokenSource? _storageCts;

    /// <summary>Stops a running storage count (Advanced tab or Settings left): its rows keep what
    /// they had, and no loading circle is left turning.</summary>
    public void CancelStorageRefresh()
    {
        _storageCts?.Cancel();
        _storageCts = null;
        IsStorageCounting = false;
    }

    /// <summary>
    /// Async variant of <see cref="RefreshStorageInfo"/> for click paths (e.g. opening Settings).
    /// Each figure is counted off the UI thread and shown as soon as it is known: the music
    /// files' size and the data files first, the artwork folder (a walk of every cached cover)
    /// next, the total last.
    /// </summary>
    public async Task RefreshStorageInfoAsync(bool forceRefresh = false)
    {
        _storageCts?.Cancel();
        var cts = new CancellationTokenSource();
        _storageCts = cts;
        var ct = cts.Token;
        var dataDir = _persistence.DataDirectory;
        // Snapshot here: scans replace the list while the count runs.
        var tracks = _library.Tracks.ToArray();

        void Show(Action set) => Dispatcher.UIThread.Post(() => { if (!ct.IsCancellationRequested) set(); });

        if (Dispatcher.UIThread.CheckAccess()) IsStorageCounting = true;
        else await Dispatcher.UIThread.InvokeAsync(() => IsStorageCounting = true);
        try
        {
            var musicBytes = await Task.Run(() => LibraryFileBytes(tracks), ct).ConfigureAwait(false);
            Show(() => StorageLibrarySize = FormatLibrarySize(musicBytes));

            if (!await Task.Run(() => Directory.Exists(dataDir), ct).ConfigureAwait(false))
            {
                Show(() => StorageLibraryData = StorageArtwork = StoragePlaylists = StorageSettings = StorageTotal = FormatBytes(0));
                return;
            }

            var (data, playlists, settings) = await Task.Run(() => (
                AddSizes(GetFileSize(Path.Combine(dataDir, "library.json")), GetFileSize(Path.Combine(dataDir, "queue.json"))),
                GetFileSize(Path.Combine(dataDir, "playlists.json")),
                GetFileSize(Path.Combine(dataDir, "settings.json"))), ct).ConfigureAwait(false);
            Show(() =>
            {
                StorageLibraryData = FormatSize(data);
                StoragePlaylists = FormatSize(playlists);
                StorageSettings = FormatSize(settings);
            });

            var artwork = await Task.Run(() => GetDirectorySize(Path.Combine(dataDir, "artwork"), forceRefresh, ct), ct)
                .ConfigureAwait(false);
            Show(() =>
            {
                StorageArtwork = FormatSize(artwork);
                StorageTotal = FormatSize(AddSizes(data, playlists, settings, artwork));
            });
        }
        catch (OperationCanceledException)
        {
            // Left the tab or Settings, or a newer count took over.
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!ReferenceEquals(_storageCts, cts)) return;
                _storageCts = null;
                IsStorageCounting = false;
            });
            cts.Dispose();
        }
    }

    /// <summary>The music files' size on disk, as the Statistics tab adds it up.</summary>
    private static long LibraryFileBytes(IEnumerable<Track> tracks)
    {
        long total = 0;
        foreach (var t in tracks) total += t.FileSize;
        return total;
    }

    /// <summary>The sum, or null when any part could not be read.</summary>
    private static long? AddSizes(params long?[] sizes)
    {
        long total = 0;
        foreach (var size in sizes)
        {
            if (size is not { } bytes) return null;
            total += bytes;
        }
        return total;
    }

    /// <summary>A figure, or "Couldn't read" when it could not be read (never a made-up 0 B).</summary>
    internal static string FormatSize(long? bytes) => bytes is { } b ? FormatBytes(b) : Loc.T("Settings.StorageSizeUnreadable");

    /// <summary>The file's size; 0 when there is no such file; null when it could not be read.</summary>
    private static long? GetFileSize(string path)
    {
        try { return File.Exists(path) ? new FileInfo(path).Length : 0; }
        catch (Exception ex) { Debug.WriteLine($"[Settings] GetFileSize failed for '{path}': {ex.Message}"); return null; }
    }

    // Cache the recursive artwork-folder walk for a few seconds so repeated
    // RefreshStorageInfo calls (e.g. open Settings, close, open again) don't
    // re-walk the whole tree. Cache is invalidated on cache-clear / scan /
    // settings-reset paths because they call RefreshStorageInfo with the
    // expectation of a fresh number — those paths bypass the cache via the
    // forceRefresh flag below.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime Stamp, long Bytes)>
        _dirSizeCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan _dirSizeCacheTtl = TimeSpan.FromSeconds(5);

    /// <summary>The folder's size on disk; 0 when there is no such folder; null when it could not
    /// be read. Stops (throws) when <paramref name="ct"/> is cancelled.</summary>
    internal static long? GetDirectorySize(string path, bool forceRefresh, CancellationToken ct)
    {
        try
        {
            if (!Directory.Exists(path)) return 0;

            if (!forceRefresh
                && _dirSizeCache.TryGetValue(path, out var cached)
                && DateTime.UtcNow - cached.Stamp < _dirSizeCacheTtl)
            {
                return cached.Bytes;
            }

            // Shared per-song covers (one file, several names) count once.
            long size = Noctis.Helpers.HardLinks.DiskBytes(Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)
                .Select(f => { ct.ThrowIfCancellationRequested(); return f; }));
            _dirSizeCache[path] = (DateTime.UtcNow, size);
            return size;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Debug.WriteLine($"[Settings] GetDirectorySize failed for '{path}': {ex.Message}");
            return null;
        }
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024 * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F1} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
    }

    // ── Files / folder commands ──

    /// <summary>
    /// The folder picker behind <see cref="AddMusicFolderCommand"/>: the main window's native
    /// folder dialog, returning the picked paths (none when cancelled). Several at once with
    /// Ctrl or Shift (owner 12-11: one by one was annoying). Internal for tests
    /// (InternalsVisibleTo Noctis.Tests).
    /// </summary>
    internal Func<Task<IReadOnlyList<string>>> PickMusicFolders { get; set; } = PickMusicFoldersFromMainWindowAsync;

    private static async Task<IReadOnlyList<string>> PickMusicFoldersFromMainWindowAsync()
    {
        var owner = (Avalonia.Application.Current?.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        var top = owner is null ? null : Avalonia.Controls.TopLevel.GetTopLevel(owner);
        if (top is null) return Array.Empty<string>();
        var folders = await top.StorageProvider.OpenFolderPickerAsync(new Avalonia.Platform.Storage.FolderPickerOpenOptions
        {
            Title = Noctis.Localization.Loc.T("Picker.SelectMusicFolder"),
            AllowMultiple = true
        });
        return folders.Select(f => f.Path.LocalPath).ToList();
    }

    /// <summary>
    /// Add Folder: pick one folder or several, register each (<see cref="AddFolderPath"/>, which
    /// skips one already in the list or inside another), then scan once for all of them.
    /// The one flow behind Settings › Library › Add Folder and Home's empty-library button.
    /// </summary>
    [RelayCommand]
    private async Task AddMusicFolder()
    {
        try
        {
            var added = false;
            foreach (var path in await PickMusicFolders())
                added |= await AddFolderPath(path, autoScan: false);
            // One scan for the lot: a scan per folder would start while the last one ran.
            if (added)
                _ = RunLibraryScanAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Settings] Failed to add folder: {ex.Message}");
        }
    }

    /// <summary>Called from the View after the folder picker dialog returns a path.</summary>
    /// <param name="autoScan">
    /// When false the root is registered without kicking off a library scan. The
    /// drag-and-drop import needs this: it imports the dropped files itself right after,
    /// and a scan running in parallel republishes its own authoritative track list, which
    /// overwrote the freshly imported tracks.
    /// </param>
    /// <returns>True when the folder was added (not already listed, inside or around another).</returns>
    public async Task<bool> AddFolderPath(string path, bool autoScan = true)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;

        // The old guard was `MusicFolders.Contains(path)` — ordinal and case-sensitive.
        // On Windows that accepted C:\Music and c:\music\ as two separate scan roots for
        // the same tree, and nothing stopped adding a folder already inside an existing
        // root, so the same files were scanned (and watched) twice.
        path = NormalizeFolderPath(path);

        if (!Directory.Exists(path))
        {
            SetScanStatus(Loc.T("Settings.FolderMissing"), autoClear: true);
            return false;
        }

        foreach (var existing in MusicFolders)
        {
            var norm = NormalizeFolderPath(existing);
            if (string.Equals(norm, path, StringComparison.OrdinalIgnoreCase))
                return false; // already a root — silent, the user just re-picked it

            if (IsUnder(path, norm))
            {
                SetScanStatus(Loc.T("Settings.FolderAlreadyCovered", existing), autoClear: true);
                return false;
            }

            if (IsUnder(norm, path))
            {
                SetScanStatus(Loc.T("Settings.FolderContainsExisting", existing), autoClear: true);
                return false;
            }
        }

        MusicFolders.Add(path);
        _settings.MusicFolders = MusicFolders.ToList();
        OnPropertyChanged(nameof(MediaFolderDisplay));
        await SaveAsync();
        MusicFoldersChanged?.Invoke(this, EventArgs.Empty);

        // Auto-scan so the user doesn't have to press "Scan". Routed through the
        // shared flow so the spinner shows and the Scan button disables while it
        // runs. The unchanged-file fast path means only the new folder is read.
        if (autoScan)
            _ = RunLibraryScanAsync();
        return true;
    }

    /// <summary>Absolute, separator-normalized, no trailing separator. Falls back to the
    /// trimmed input when the path can't be resolved (a UNC host that's offline, say).</summary>
    private static string NormalizeFolderPath(string path)
    {
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim())); }
        catch { return path.Trim(); }
    }

    /// <summary>True when <paramref name="candidate"/> is a descendant of <paramref name="root"/>.
    /// Both must already be normalized. The separator check stops "C:\MusicVideos" from
    /// matching the root "C:\Music". A drive root keeps its separator ("W:\"): every folder on the
    /// drive is under it.</summary>
    internal static bool IsUnder(string candidate, string root)
        => candidate.Length > root.Length
           && candidate.StartsWith(root, StringComparison.OrdinalIgnoreCase)
           && (Path.EndsInDirectorySeparator(root)
               || candidate[root.Length] == Path.DirectorySeparatorChar
               || candidate[root.Length] == Path.AltDirectorySeparatorChar);

    /// <summary>The songs removing <paramref name="folder"/> takes out of the library: those under
    /// it, except songs added on their own (a scan keeps those, GitHub #108) and songs another
    /// music folder in the list still holds (a folder inside another one).</summary>
    internal static int SongsLeavingWithFolder(IEnumerable<Track> tracks, string folder, IEnumerable<string>? otherFolders = null)
    {
        var others = (otherFolders ?? Array.Empty<string>()).ToList();
        return tracks.Count(t => LibraryService.LeavesWithFolder(t, folder, others));
    }

    [RelayCommand]
    private async Task RemoveFolder(string folder)
    {
        // One click on the ✕ used to take the folder's songs out of the library at once.
        var songs = SongsLeavingWithFolder(_library.AllTracks, folder, MusicFolders.Where(f => f != folder));
        var answer = await ShowPluginDialog(new Views.ConfirmationRequest(
            Loc.T("Settings.RemoveFolderBody", Loc.Plural("Count.Songs", songs), folder),
            Title: Loc.T("Settings.RemoveFolderTitle"),
            Note: Loc.T("Settings.RemoveFolderNote"),
            ConfirmText: Loc.T("Settings.Remove"),
            Width: 440));
        if (!answer.Confirmed) return;

        MusicFolders.Remove(folder);
        _settings.MusicFolders = MusicFolders.ToList();
        OnPropertyChanged(nameof(MediaFolderDisplay));
        await SaveAsync();
        MusicFoldersChanged?.Invoke(this, EventArgs.Empty);

        _ = DropFolderSongsThenRescanAsync(folder, MusicFolders.ToList());
    }

    /// <summary>The removed folder's songs leave the library at once (they used to wait for the
    /// whole rescan, which a quit, or an unreachable drive, could stop: the songs then stayed),
    /// then the usual rescan runs.</summary>
    private async Task DropFolderSongsThenRescanAsync(string folder, IReadOnlyCollection<string> remaining)
    {
        // A Settings scan in flight walked the old folder list and would publish the songs again
        // when it ends; RunLibraryScanAsync below cancels it anyway, so free the library now.
        _scanCts?.Cancel();
        try { await _library.RemoveFolderTracksAsync(folder, remaining); }
        catch (Exception ex) { DebugLog.Write("Settings", $"Removing the folder's songs failed: {ex.Message}"); }
        await RunLibraryScanAsync();
    }

    private void SetScanStatus(string text, bool autoClear = false)
    {
        ScanStatusText = text;
        _scanStatusClearCts?.Cancel();
        _scanStatusClearCts?.Dispose();
        _scanStatusClearCts = null;

        if (autoClear && !string.IsNullOrEmpty(text))
        {
            var cts = new CancellationTokenSource();
            _scanStatusClearCts = cts;
            _ = ClearScanStatusAfterDelay(cts.Token);
        }
    }

    /// <summary>True while a wait for a scan Settings didn't start is already running.</summary>
    private bool _externalScanClearArmed;

    /// <summary>
    /// Clears the progress line of a scan Settings didn't start once the library stops
    /// scanning. One wait per scan; a scan Settings starts in the meantime owns the line.
    /// </summary>
    private async Task ClearExternalScanStatusWhenDoneAsync()
    {
        if (_externalScanClearArmed) return;
        _externalScanClearArmed = true;
        try
        {
            do await Task.Delay(1000);
            while (_library.IsScanning && !IsScanning);

            if (!IsScanning && ScanStatusText.StartsWith(Loc.T("Settings.ScanningLibrary"), StringComparison.Ordinal))
                ScanStatusText = "";
        }
        finally
        {
            _externalScanClearArmed = false;
        }
    }

    private async Task ClearScanStatusAfterDelay(CancellationToken ct)
    {
        try
        {
            await Task.Delay(3000, ct);
            ScanStatusText = "";
        }
        catch (OperationCanceledException) { }
    }

    [RelayCommand]
    private async Task OpenOrganizeFiles()
        => await MetadataHelper.OpenOrganizeFilesDialog(this);

    [RelayCommand]
    private async Task OpenDuplicateFinder()
        => await MetadataHelper.OpenDuplicateFinderDialog();

    /// <summary>Tools ▸ Find Lyrics: the whole library through the bulk lyrics fetch.</summary>
    [RelayCommand]
    private Task OpenLibraryLyrics() => MetadataHelper.OpenLibraryLyricsDialog();

    /// <summary>Tools ▸ Find Animated Artwork: every album without a loop.</summary>
    [RelayCommand]
    private Task OpenLibraryAnimatedArtwork() => MetadataHelper.OpenLibraryAnimatedArtworkDialog();

    /// <summary>GitHub #267: Tools ▸ Get Genres from Discogs: every album, reviewed before saving.</summary>
    [RelayCommand]
    private Task OpenLibraryDiscogsGenres() => MetadataHelper.OpenLibraryDiscogsGenresDialog();

    [RelayCommand]
    private async Task OpenMetadataFinder()
        => await MetadataHelper.OpenMetadataFinderDialog();

    [RelayCommand]
    private async Task OpenPlaylistImport()
        => await MetadataHelper.OpenPlaylistImportDialog();

    [RelayCommand]
    private Task Rescan() => RunLibraryScanAsync();

    /// <summary>
    /// Shared library-scan flow used by the Scan button and by automatic scans
    /// after a media folder is added or removed. Drives <see cref="IsScanning"/>
    /// and <see cref="ScanStatusText"/> so the UI (spinner + disabled button)
    /// reflects every scan, however it was triggered.
    /// </summary>
    private Task RunLibraryScanAsync()
    {
        // Supersede any in-flight scan so an add/remove always re-scans against the
        // current folder set. Without this the old "if (IsScanning) return" dropped
        // the re-scan triggered by removing a folder mid-scan, so its tracks never
        // left the library. Cancel the running scan (it rolls back to "no change")
        // and chain a fresh scan after it unwinds — the two never mutate concurrently.
        _scanCts?.Cancel();
        var cts = new CancellationTokenSource();
        _scanCts = cts;
        var prior = _scanInFlight;
        var task = RunScanCoreAsync(prior, cts);
        _scanInFlight = task;
        return task;
    }

    /// <summary>Roots the library reported unreachable during the scan in flight (see ctor).</summary>
    private string[]? _scanAbortedRoots;
    // Music folders a scan kept away as another card (Hide Songs on Disconnected Drives).
    private string[]? _scanHeldBackRoots;

    /// <summary>Files Skip songs you already have left out since the status line last said so (see ctor).</summary>
    private int _skippedKnownSongs;

    /// <summary>"12 songs you already have were skipped."</summary>
    internal static string SkippedKnownSongsText(int count) => Loc.Plural("Library.SkippedKnownSongs", count);

    /// <summary>Status line for a scan the library abandoned because these folders were unreachable.</summary>
    internal static string ScanHeldBackStatus(IReadOnlyList<string> roots) =>
        Loc.T("Settings.ScanHeldBackOtherMusic", string.Join(", ", roots));

    internal static string ScanAbortedStatus(IReadOnlyList<string> roots) =>
        Loc.T("Settings.ScanAbortedUnreachable", string.Join(", ", roots));

    private async Task RunScanCoreAsync(Task prior, CancellationTokenSource cts)
    {
        // Wait for the superseded scan to finish unwinding before mutating the
        // library, so ScanAsync never runs twice concurrently.
        try { await prior.ConfigureAwait(true); } catch { /* prior was cancelled */ }

        if (cts.IsCancellationRequested) return; // superseded again before we started

        IsScanning = true;
        ScanStatusText = Loc.T("Settings.ScanningLibrary");
        ScanProgress = 0;

        try
        {
            _scanAbortedRoots = null;
            _scanHeldBackRoots = null;
            Interlocked.Exchange(ref _skippedKnownSongs, 0);
            await _library.ScanAsync(MusicFolders, cts.Token);
            if (cts.IsCancellationRequested) return;

            if (_scanHeldBackRoots is { Length: > 0 } heldBack)
            {
                // The one way out must be said in words: nothing else tells why the songs stay hidden.
                SetScanStatus(ScanHeldBackStatus(heldBack));
                RefreshLibraryStats();
                return;
            }
            if (_scanAbortedRoots is { Length: > 0 } unreachable)
            {
                // Stays up (no autoClear): this is the one thing the user must read.
                SetScanStatus(HideSongsOnDisconnectedDrives
                    ? Loc.T("Settings.ScanSkippedAway", string.Join(", ", unreachable))
                    : ScanAbortedStatus(unreachable));
                RefreshLibraryStats();
                return;
            }

            // The skipped count stays up (no autoClear): it is the one thing the scan did not do.
            var skippedKnown = Interlocked.Exchange(ref _skippedKnownSongs, 0);
            var found = _library.Tracks.Count == 0
                ? Loc.T("Settings.NoTracksFound")
                : Loc.Plural("Settings.SongsFound", _library.Tracks.Count);
            SetScanStatus(skippedKnown > 0 ? found + " " + SkippedKnownSongsText(skippedKnown) : found,
                autoClear: skippedKnown == 0);
            RefreshLibraryStats();
            // Fire-and-forget async variant: the forced artwork-cache walk scales
            // with library size and froze the UI right as the scan finished.
            _ = RefreshStorageInfoAsync(forceRefresh: true);
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer scan — leave its status/state to that scan.
        }
        catch (Exception ex)
        {
            SetScanStatus(Loc.T("Settings.ScanError", ex.Message), autoClear: true);
        }
        finally
        {
            // Only the most recent scan owns IsScanning; an older superseded scan
            // must not flip it off while the new one is still running.
            if (ReferenceEquals(_scanCts, cts))
            {
                IsScanning = false;
                _scanCts = null;
            }
            cts.Dispose();
        }
    }

    [RelayCommand]
    private async Task RebuildIndex()
    {
        if (IsScanning) return;
        IsScanning = true;
        ScanStatusText = Loc.T("Settings.RebuildingIndex");
        ScanProgress = 0;

        try
        {
            await _library.RebuildIndexAsync();
            SetScanStatus(_library.Tracks.Count == 0
                ? Loc.T("Settings.NoTracksFound")
                : Loc.T("Settings.IndexedLibrary"), autoClear: true);
            RefreshLibraryStats();
            _ = RefreshStorageInfoAsync(forceRefresh: true);
        }
        catch (Exception ex)
        {
            SetScanStatus(Loc.T("Settings.IndexRebuildError", ex.Message), autoClear: true);
        }
        finally
        {
            IsScanning = false;
        }
    }

    // ── Reset / Clear commands ──

    [RelayCommand]
    private async Task ShowResetConfirm()
    {
        // The card only said "Restore defaults and clear saved library data" and the
        // confirm step only added "cannot be undone" — but the reset also wipes
        // playlists.json, and playlists are hand-authored content that no rescan brings
        // back. Name what actually gets destroyed, with the real playlist count.
        await RefreshPlaylistCountAsync();
        ResetConfirmDetail = BuildResetConfirmDetail(TotalPlaylists);
        IsResetConfirmVisible = true;
    }

    /// <summary>
    /// The reset confirm's text: the playlists it deletes, what it clears and what it keeps
    /// (<see cref="ResetKeptSettings"/>, plus the plugins, the phone pairing and the data folder
    /// location, which live outside settings.json). Internal for tests.
    /// </summary>
    internal static string BuildResetConfirmDetail(int playlists)
    {
        var parts = new List<string>(3);
        if (playlists == 1) parts.Add(Loc.T("Settings.ResetConfirmOnePlaylist"));
        else if (playlists > 1) parts.Add(Loc.T("Settings.ResetConfirmPlaylists", playlists));
        parts.Add(Loc.T("Settings.ResetConfirmClears"));
        parts.Add(Loc.T("Settings.ResetConfirmKeeps"));
        return string.Join(" ", parts);
    }

    /// <summary>Spelled-out consequences shown above the reset confirm buttons.</summary>
    [ObservableProperty] private string _resetConfirmDetail = string.Empty;

    [RelayCommand]
    private void CancelReset() => IsResetConfirmVisible = false;

    [RelayCommand]
    private async Task ConfirmResetLibrary()
    {
        IsResetConfirmVisible = false;

        // Library, playlists, queue, listening history, caches and ledgers: see SettingsViewModel.Reset.cs.
        await ClearSavedDataAsync();

        // Reset settings to defaults and save (CreateResetSettings: what a fresh install has,
        // plus the few fields a reset keeps).
        var defaultSettings = CreateResetSettings();
        await WriteDefaultSettingsAsync(defaultSettings);

        // Launch-at-login is an OS-level registration, not a settings field — a reset
        // that leaves it enabled means the app keeps starting itself after the user
        // asked for defaults. The toggle only reads the OS at load, so re-read it here:
        // it kept showing ON, and flipping Start-minimized then re-registered the entry.
        try { Helpers.StartupHelper.SetEnabled(false); } catch { }
        _suppressLaunchAtStartupHandler = true;
        try { LaunchAtStartup = Helpers.StartupHelper.IsEnabled(); }
        finally { _suppressLaunchAtStartupHandler = false; }

        ResetSettingsToDefaults(defaultSettings);
        await ClearSavedDataAfterSettingsResetAsync();

        SetStorageStatus(Loc.T("Settings.ResetDone"));
        RefreshLibraryStats();
        TotalPlaylists = 0;
        RefreshStorageInfo();

        SettingsReset?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// The settings.json fields a reset keeps; every other field goes back to a fresh install's
    /// value (<see cref="CreateResetSettings"/>). SettingsResetTests fails when a setting is
    /// neither reset nor listed here.
    /// </summary>
    internal static readonly IReadOnlyList<string> ResetKeptSettings = new[]
    {
        // This computer's id in the sync ledger: server/ and sync/ stay (Reset.cs), and a new id
        // made the paired phones see a new computer.
        nameof(AppSettings.SyncDeviceId),
        // The plugins stay installed and loaded (Reset.cs). The verified-official record is a
        // check of the installed zip, not a choice: without it the official plugins counted as
        // community plugins (restricted) from the next launch until reinstalled. The approvals,
        // on/off choices and sidebar entries are kept with them: dropped, every plugin still
        // running switched itself off only at the next launch. The community switch and the
        // plugins' own settings do reset (ResetSettingsToDefaults applies both live).
        nameof(AppSettings.VerifiedOfficialPlugins),
        nameof(AppSettings.PluginPermissionGrants),
        nameof(AppSettings.DisabledPlugins),
        nameof(AppSettings.SidebarHiddenPlugins),
        // Where the windows are and the player's volume: live state that a reset does not move
        // (the windows write their placement back on close anyway).
        nameof(AppSettings.WindowWidth), nameof(AppSettings.WindowHeight),
        nameof(AppSettings.WindowX), nameof(AppSettings.WindowY), nameof(AppSettings.MainWindowState),
        nameof(AppSettings.MiniPlayerWidth), nameof(AppSettings.MiniPlayerHeight),
        nameof(AppSettings.MiniPlayerX), nameof(AppSettings.MiniPlayerY), nameof(AppSettings.MiniPlayerPinned),
        nameof(AppSettings.MiniPlayerLayer),
        nameof(AppSettings.MiniPlayerFullArtwork),
        nameof(AppSettings.MiniPlayerFullArtworkWidth), nameof(AppSettings.MiniPlayerFullArtworkHeight),
        nameof(AppSettings.MiniPlayerLyricsBelow),
        nameof(AppSettings.MiniPlayerLyricsBelowWidth), nameof(AppSettings.MiniPlayerLyricsBelowHeight),
        nameof(AppSettings.Volume),
    };

    /// <summary>
    /// A fresh install's settings with <see cref="ResetKeptSettings"/> copied over from the
    /// current ones. The plugins folder survives the reset, so the community-plugins switch is
    /// decided (restricted) rather than left null, which the plugin host treats as a pre-switch
    /// install and approves every plugin it finds. Internal for tests.
    /// </summary>
    internal AppSettings CreateResetSettings()
    {
        var defaults = new AppSettings { CommunityPluginsEnabled = false };
        foreach (var name in ResetKeptSettings)
        {
            var prop = typeof(AppSettings).GetProperty(name)!;
            // A copy, so the kept lists are not shared with the settings being replaced.
            var json = System.Text.Json.JsonSerializer.Serialize(prop.GetValue(_settings), prop.PropertyType);
            prop.SetValue(defaults, System.Text.Json.JsonSerializer.Deserialize(json, prop.PropertyType));
        }
        // As a fresh install's first load sets it (SettingsViewModel.WhatsNew.cs): no "new" dot.
        defaults.WhatsNewSeenVersion = RunningVersion;
        return defaults;
    }

    /// <summary>
    /// Writes the reset's defaults under the save lock. A save already running (a toggle's
    /// fire-and-forget SaveAsync) merged the old file and would otherwise land after the
    /// defaults, so every field this view-model does not own (phone appearance, lyrics
    /// background, ...) came back from before the reset.
    /// </summary>
    internal async Task WriteDefaultSettingsAsync(AppSettings defaultSettings)
    {
        await _saveLock.WaitAsync();
        try
        {
            await _persistence.SaveSettingsAsync(defaultSettings);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Settings] Failed to save default settings: {ex.Message}");
        }
        finally
        {
            _saveLock.Release();
        }
    }

    /// <summary>
    /// Puts every view-model-owned setting back to <paramref name="defaultSettings"/>.
    /// SaveAsync re-bases on the defaulted file and then SyncToSettings writes these
    /// properties over it, so any one left out here silently survives the reset.
    /// </summary>
    internal void ResetSettingsToDefaults(AppSettings defaultSettings)
    {
        // Update ViewModel with defaults (suspend persistence during update)
        var albumGroupingBefore = AlbumGroupingEnabled;
        var albumGroupingWriteTagsBefore = AlbumGroupingWriteTags;
        var genresBefore = (GenreSeparators.Version, GenreRules.Version);
        _suspendSettingPersistence = true;
        try
        {
            // Restricted mode, live: the defaults already say off, so once they are in place the
            // host's own switch is a no-op and the community plugins kept running until a restart.
            Plugins?.SetCommunityPluginsEnabled(false);
            _settings = defaultSettings;
            ShowWhatsNew = IsNewer(RunningVersion, _settings.WhatsNewSeenVersion);
            // Each plugin's own settings back to its plugin.json defaults, telling the plugin.
            Plugins?.ResetSettingValues();
            SyncCommunityPluginsSwitch();

            // Theme — reset to default (Gray).
            // SetActiveThemeFlags alone left ActiveCustomThemeId and the CustomThemes
            // collection intact, so ResolveActiveThemeKey() still returned "Custom:<id>"
            // and SyncToSettings wrote it straight back — the reset visibly undid itself.
            ActiveCustomThemeId = null;
            CustomThemes.Clear();
            ActivePackThemeKey = null;
            foreach (var t in PackThemes) t.IsActive = false;
            SetActiveThemeFlags("Gray");
            SystemDarkTheme = defaultSettings.SystemDarkTheme;

            // Accent colour — reset to default (Crimson)
            ActiveAccentHex = defaultSettings.AccentColorHex;
            ActiveAccentName = defaultSettings.AccentPresetName;
            _accentBeforeCustomThemeHex = null;
            _accentBeforeCustomThemeName = null;
            CustomAccentHex = ActiveAccentHex;
            AccentFollowsArtwork = defaultSettings.AccentFollowsArtwork;
            AccentTrackLinks = defaultSettings.AccentTrackLinks;
            HighlightClickedSong = defaultSettings.HighlightClickedSong;
            PlayingSongHighlight = NormalizePlayingHighlight(defaultSettings.PlayingSongHighlight);
            TintWindowWithAccent = defaultSettings.TintWindowWithAccent;
            Borders = BorderStrength.Normalize(defaultSettings.Borders);
            AppIcon = AppIconService.Normalize(defaultSettings.AppIcon);
            try
            {
                _suppressPickerSync = true;
                PickerColor = Avalonia.Media.Color.Parse(ActiveAccentHex);
            }
            catch { }
            finally { _suppressPickerSync = false; }
            RebuildAccentSwatches();

            // Keyboard shortcuts: SyncToSettings writes the service's overrides back.
            ShortcutService.Load(defaultSettings);

            // Preferences
            ScanOnStartup = true;
            WatchFoldersEnabled = true;
            HideSongsOnDisconnectedDrives = defaultSettings.HideSongsOnDisconnectedDrives;
            SkipKnownSongs = defaultSettings.SkipKnownSongs;
            InboxEnabled = defaultSettings.InboxEnabled;
            UseEmbeddedArtwork = defaultSettings.UseEmbeddedArtwork;
            OrganizePattern = "{AlbumArtist}/{Album}/{TrackNo} {Title}";
            OrganizeTargetRoot = string.Empty;
            IncludePrereleaseUpdates = false;
            AutoInstallUpdates = false;
            DeveloperMode = false;

            // Everything below was previously left at its pre-reset value, and because
            // SyncToSettings then wrote the stale VM state back over the freshly-defaulted
            // file, none of it actually reset.
            MinimizeToTray = defaultSettings.MinimizeToTray;
            CloseToTray = defaultSettings.CloseToTray;
            StartMinimizedToTray = defaultSettings.StartMinimizedToTray;
            OpenInFullScreen = defaultSettings.OpenInFullScreen;
            RestoreLastTrackOnStartup = defaultSettings.RestoreLastTrackOnStartup;
            WebRemoteEnabled = defaultSettings.WebRemoteEnabled;
            LocalApiEnabled = defaultSettings.LocalApiEnabled;
            // Enabled first: a port change while the server still runs restarts it.
            NoctisServerEnabled = defaultSettings.NoctisServerEnabled;
            NoctisServerPort = defaultSettings.NoctisServerPort;
            NoctisServerPublicAddress = defaultSettings.NoctisServerPublicUrl;
            CollapseAlbumEditions = defaultSettings.CollapseAlbumEditions;
            AlbumGroupingEnabled = defaultSettings.AlbumGroupingEnabled;
            AlbumGroupingWriteTags = defaultSettings.AlbumGroupingWriteTags;
            MergeFeaturedFromTitles = defaultSettings.MergeFeaturedFromTitles;
            ShowArtistsAsTagged = defaultSettings.ShowArtistsAsTagged;
            ArtistGroupMode = defaultSettings.ArtistGroupMode;
            ReplaceArtistTagSeparators(defaultSettings.ArtistTagSeparators);
            ReplaceArtistProtectedNames(defaultSettings.ArtistProtectedNames);
            ReplaceGenreTagSeparators(defaultSettings.GenreTagSeparators);
            LoadGenreRules(defaultSettings);
            IgnoreLeadingWordsInArtistSort = defaultSettings.IgnoreLeadingWordsInArtistSort;
            ReplaceArtistSortIgnoredWords(defaultSettings.ArtistSortIgnoredWords);
            EnableAnimatedCovers = defaultSettings.EnableAnimatedCovers;
            ArtworkViewerAnimated = defaultSettings.ArtworkViewerAnimated;
            AlbumPageTintEnabled = defaultSettings.AlbumPageTintEnabled;
            AlbumPageTintStrength = defaultSettings.AlbumPageTintStrength;
            AlbumPageTintWholePage = defaultSettings.AlbumPageTintWholePage;
            AlbumPageTintWholeWindow = defaultSettings.AlbumPageTintWholeWindow;
            HomeShowHeavyRotation = defaultSettings.HomeShowHeavyRotation;
            HomeSectionOrder = HomeSections.NormalizeOrder(defaultSettings.HomeSectionOrder);
            HomeHiddenSections = HomeSections.NormalizeHidden(defaultSettings.HomeHiddenSections);
            HomeMostPlayedCount = defaultSettings.HomeMostPlayedCount;
            NowPlayingArtworkStyle = defaultSettings.NowPlayingArtworkStyle;
            DiscScratching = defaultSettings.DiscScratching;
            CoverFlowLayout = defaultSettings.CoverFlowLayout;
            CoverFlowSource = defaultSettings.CoverFlowSource;
            MiniPlayerStyle = defaultSettings.MiniPlayerStyle;
            PlaybackBarShowSkipButtons = defaultSettings.PlaybackBarShowSkipButtons;
            PlaybackBarSkipSeconds = defaultSettings.PlaybackBarSkipSeconds;
            PlaybackBarShowPlaybackSpeed = defaultSettings.PlaybackBarShowPlaybackSpeed;
            PlaybackBarShowSleepTimer = defaultSettings.PlaybackBarShowSleepTimer;
            PlaybackBarShowShuffle = defaultSettings.PlaybackBarShowShuffle;
            PlaybackBarShowEqualizer = defaultSettings.PlaybackBarShowEqualizer;
            PlaybackBarShowRepeat = defaultSettings.PlaybackBarShowRepeat;
            PlaybackBarShowFavorite = defaultSettings.PlaybackBarShowFavorite;
            PlaybackBarShowMiniPlayer = defaultSettings.PlaybackBarShowMiniPlayer;
            PlaybackBarShowLyrics = defaultSettings.PlaybackBarShowLyrics;
            PlaybackBarArtworkClick = defaultSettings.PlaybackBarArtworkClick;
            PlaybackBarShowTrash = defaultSettings.PlaybackBarShowTrash;
            PlaybackBarTrashFolder = defaultSettings.PlaybackBarTrashFolder;
            PlaybackBarShowQuickPlaylist = defaultSettings.PlaybackBarShowQuickPlaylist;
            PlaybackBarShowChapters = defaultSettings.PlaybackBarShowChapters;
            PlaybackBarShowStop = defaultSettings.PlaybackBarShowStop;
            PlaybackBarStopOnlyInExclusiveMode = defaultSettings.PlaybackBarStopOnlyInExclusiveMode;
            SetQuickPlaylistSlots(defaultSettings.PlaybackBarQuickPlaylistIds);
            PlaybackBarShowIdlePill = defaultSettings.PlaybackBarShowIdlePill;
            PlaybackBarShowTime = defaultSettings.PlaybackBarShowTime;
            PlaybackBarTimeShowsTotal = defaultSettings.PlaybackBarTimeShowsTotal;
            PlaybackBarInlineVolume = defaultSettings.PlaybackBarInlineVolume;
            PlaybackBarSpreadControls = defaultSettings.PlaybackBarSpreadControls;
            WaveformSeekBarEnabled = defaultSettings.WaveformSeekBarEnabled;
            LyricsWaveformSeekBarEnabled = defaultSettings.LyricsWaveformSeekBarEnabled;
            PlaybackBarIslandWidth = defaultSettings.PlaybackBarWidth;
            LyricsFlowingLightEnabled = defaultSettings.LyricsFlowingLightEnabled;
            LyricsFlowingStyle = defaultSettings.LyricsFlowingStyle;
            LyricsKawarpWarp = defaultSettings.LyricsKawarpWarp;
            LyricsKawarpBlur = defaultSettings.LyricsKawarpBlur;
            LyricsDriftMovement = defaultSettings.LyricsDriftMovement;
            LyricsDriftSaturation = defaultSettings.LyricsDriftSaturation;
            LyricsDriftBlur = defaultSettings.LyricsDriftBlur;
            LyricsVisualizerEnabled = defaultSettings.LyricsVisualizerEnabled;
            LyricsVisualizerStyle = defaultSettings.LyricsVisualizerStyle;
            LyricsVisualizerArtworkColor = defaultSettings.LyricsVisualizerArtworkColor;
            LyricsVisualizerFullSpectrum = defaultSettings.LyricsVisualizerFullSpectrum;
            LanguageChoice = LanguageOptions[0];
            LyricsBackgroundMediaPath = defaultSettings.LyricsBackgroundMediaPath;
            LyricsBackgroundMediaOn = defaultSettings.LyricsBackgroundMediaOn;
            _lyricsBackgroundOverrides.Clear(); // ApplyPlayerSettings below pushes the empty map
            _lyricsBackgroundSyncModes.Clear();
            _localMusicVideoOffsets.Clear();
            // "Don't scrobble" choices: SyncToSettings writes the set back, so it survived the reset.
            _scrobbleExclusions.Clear();
            LyricsBackgroundPausesWithPlayback = defaultSettings.LyricsBackgroundPausesWithPlayback;
            LyricsBackgroundPreloadsVideo = defaultSettings.LyricsBackgroundPreloadsVideo;
            MusicVideosEnabled = defaultSettings.MusicVideosEnabled;
            MusicVideoRoundedCorners = defaultSettings.MusicVideoRoundedCorners;
            MusicVideoUseVideoAudio = defaultSettings.MusicVideoUseVideoAudio;
            MusicVideoAsBackground = defaultSettings.MusicVideoAsBackground;
            MusicVideoAutoFind = defaultSettings.MusicVideoAutoFind;
            MusicVideoUseBrowserCookies = defaultSettings.MusicVideoUseBrowserCookies;
            MusicVideoCookieBrowserName = CookieBrowserNameFor(defaultSettings.MusicVideoCookiesBrowser);
            MusicVideoQuality = defaultSettings.MusicVideoQuality;
            MusicVideoCookiesProfile = defaultSettings.MusicVideoCookiesProfile;
            MusicVideoPauseInBackground = defaultSettings.MusicVideoPauseInBackground;
            MusicVideoOnlySaved = defaultSettings.MusicVideoOnlySaved;
            LyricsFullScreenFocusEnabled = defaultSettings.LyricsFullScreenFocusEnabled;
            LyricsFullScreenHideIsland = defaultSettings.LyricsFullScreenHideIsland;
            FullScreenHideIdlePointer = defaultSettings.FullScreenHideIdlePointer;
            LyricsMinLineOpacity = defaultSettings.LyricsMinLineOpacity;
            LyricsJoinSplitWords = defaultSettings.LyricsJoinSplitWords;
            LyricsGlowAndLift = defaultSettings.LyricsGlowAndLift;
            LyricsRenderer = defaultSettings.LyricsRenderer;
            LyricsCenterWhenNoLyrics = defaultSettings.LyricsCenterWhenNoLyrics;
            LyricsAutoReturnToLine = defaultSettings.LyricsAutoReturnToLine;
            LyricsPanelOpen = defaultSettings.LyricsPanelOpen;
            LyricsPanelDocked = defaultSettings.LyricsPanelDocked;
            LyricsPanelWidth = defaultSettings.LyricsPanelWidth;
            LyricsPageHideLyrics = defaultSettings.LyricsPageHideLyrics;
            LyricsBackgroundBehindSidebar = defaultSettings.LyricsBackgroundBehindSidebar;
            LyricsPanelPlainBackground = defaultSettings.LyricsPanelPlainBackground;
            LyricsSaveTarget = defaultSettings.LyricsSaveTarget;
            LyricsFolder = defaultSettings.LyricsFolder;
            LyricsLocationMode = defaultSettings.LyricsLocationMode;
            LyricsSubfolderName = defaultSettings.LyricsSubfolderName;
            LyricsAutoDownload = defaultSettings.LyricsAutoDownload;
            LyricsPreferredType = defaultSettings.LyricsPreferredType;
            LyricsUpgradePlain = defaultSettings.LyricsUpgradePlain;
            LyricsUpgradeLineSynced = defaultSettings.LyricsUpgradeLineSynced;
            LyricsAutoFindNew = defaultSettings.LyricsAutoFindNew;
            LyricsAutoFindLibrary = defaultSettings.LyricsAutoFindLibrary;
            LyricsShowTranslations = defaultSettings.LyricsShowTranslations;
            LyricsShowRomanization = defaultSettings.LyricsShowRomanization;
            LyricsShowBackgroundVocals = defaultSettings.LyricsShowBackgroundVocals;
            FfmpegPath = defaultSettings.FfmpegPath;
            ExternalOpenAppPath = defaultSettings.ExternalOpenAppPath;
            ReplayGainPreampDb = defaultSettings.ReplayGainPreampDb;
            PlaybackBarBackgroundOpacity = defaultSettings.PlaybackBarBackgroundOpacity;
            BackgroundBlurAmount = defaultSettings.BackgroundBlurAmount;
            UiScalePercent = defaultSettings.UiScalePercent;
            TitleBarStyle = defaultSettings.TitleBarStyle;
            PlaybackBarTrackBoxOpacity = defaultSettings.PlaybackBarTrackBoxOpacity;
            MiniPlayerBackgroundOpacity = defaultSettings.MiniPlayerBackgroundOpacity;
            MiniPlayerFrostedBackground = defaultSettings.MiniPlayerFrostedBackground;
            MiniPlayerScaleControls = defaultSettings.MiniPlayerScaleControls;
            AlbumTileSizeAuto = defaultSettings.AlbumTileSizeAuto;
            AlbumGridMasonry = defaultSettings.AlbumGridMasonry;
            AlbumGridWideSpacing = defaultSettings.AlbumGridWideSpacing;
            ShowAlbumSongCount = defaultSettings.ShowAlbumSongCount;
            AlbumHoverZoom = defaultSettings.AlbumHoverZoom;
            AlbumTileTargetSize = defaultSettings.AlbumTileTargetSize;
            // Playback-bar width: clear the pending session value, or SyncToSettings
            // would re-persist the pre-reset width over the freshly defaulted file
            // (the ApplyPlayerSettings call below pushes the default to the bar).
            _playbackBarWidth = null;
            PlayPauseFadeEnabled = defaultSettings.PlayPauseFadeEnabled;
            PlayPauseFadeMs = defaultSettings.PlayPauseFadeMs;
            SkipSilenceEnabled = defaultSettings.SkipSilenceEnabled;
            SkipSilenceThresholdDb = defaultSettings.SkipSilenceThresholdDb;
            PlayCountThresholdPercent = defaultSettings.PlayCountThresholdPercent;
            ImportDroppedMedia = defaultSettings.ImportDroppedMedia;
            PlaylistShowAlbumHeaders = defaultSettings.PlaylistShowAlbumHeaders;
            PlaylistShowNewBadge = defaultSettings.PlaylistShowNewBadge;
            PlaylistNewBadgeDays = defaultSettings.PlaylistNewBadgeDays;
            PlaylistShowAddedColumn = defaultSettings.PlaylistShowAddedColumn;
            PlaylistShowFavoriteColumn = defaultSettings.PlaylistShowFavoriteColumn;
            AlbumShowSongHearts = defaultSettings.AlbumShowSongHearts;
            AlbumShowMissingSongs = defaultSettings.AlbumShowMissingSongs;
            ShowArtworkColumn = defaultSettings.ShowArtworkColumn;
            ShowGenreColumn = defaultSettings.ShowGenreColumn;
            ShowRatingColumn = defaultSettings.ShowRatingColumn;
            ShowStarRatings = defaultSettings.ShowStarRatings;
            ShowBpmColumn = defaultSettings.ShowBpmColumn;
            ShowBitrateColumn = defaultSettings.ShowBitrateColumn;
            ShowSampleRateColumn = defaultSettings.ShowSampleRateColumn;
            ShowTimeColumn = defaultSettings.ShowTimeColumn;
            ShowArtistColumn = defaultSettings.ShowArtistColumn;
            ShowAlbumColumn = defaultSettings.ShowAlbumColumn;
            ShowFavoritesColumn = defaultSettings.ShowFavoritesColumn;
            ShowPlaysColumn = defaultSettings.ShowPlaysColumn;
            ShowYearColumn = defaultSettings.ShowYearColumn;
            ShowAlbumArtistColumn = defaultSettings.ShowAlbumArtistColumn;
            ShowComposerColumn = defaultSettings.ShowComposerColumn;
            ShowFormatColumn = defaultSettings.ShowFormatColumn;
            ShowDateAddedColumn = defaultSettings.ShowDateAddedColumn;
            ShowReplayGainColumn = defaultSettings.ShowReplayGainColumn;
            SongsColumnOrder = defaultSettings.SongsColumnOrder;
            SongsColumnWidths = defaultSettings.SongsColumnWidths;
            ArtistListColumnOrder = defaultSettings.ArtistListColumnOrder;
            ArtistListColumnWidths = defaultSettings.ArtistListColumnWidths;
            ArtistListHiddenColumns = defaultSettings.ArtistListHiddenColumns;
            // Page view state (sorts, layouts, folded sections): SyncToSettings writes these
            // back too, so a reset left them as they were. ViewStateLoaded below hands the
            // defaults to the pages, as at launch.
            SongsSortColumn = defaultSettings.SongsSortColumn;
            SongsSortAscending = defaultSettings.SongsSortAscending;
            SongsShowOnlyFavorites = defaultSettings.SongsShowOnlyFavorites;
            AlbumSortMode = defaultSettings.AlbumSortMode;
            AlbumViewMode = defaultSettings.AlbumViewMode;
            ArtistAlbumsViewMode = defaultSettings.ArtistAlbumsViewMode;
            ArtistSinglesViewMode = defaultSettings.ArtistSinglesViewMode;
            ArtistLiveViewMode = defaultSettings.ArtistLiveViewMode;
            AlbumCarouselStyle = defaultSettings.AlbumCarouselStyle;
            AlbumCarouselGlow = defaultSettings.AlbumCarouselGlow;
            // GitHub #233 per-album carousel styles: written back by SyncToSettings like the rest.
            _albumCarouselStyleOverrides.Clear();
            AlbumCarouselStyleOverrides.RaiseChanged();
            AlbumSortAscending = defaultSettings.AlbumSortAscending;
            AlbumSortNewestFirst = defaultSettings.AlbumSortNewestFirst;
            AlbumReleaseTypeFilter = defaultSettings.AlbumReleaseTypeFilter;
            ArtistSortMode = defaultSettings.ArtistSortMode;
            ArtistSortAscending = defaultSettings.ArtistSortAscending;
            ArtistViewMode = defaultSettings.ArtistViewMode;
            GenreSortMode = defaultSettings.GenreSortMode;
            GenreSortAscending = defaultSettings.GenreSortAscending;
            GenreViewMode = defaultSettings.GenreViewMode;
            HideSmallArtists = defaultSettings.HideSmallArtists;
            SmallArtistMinSongs = defaultSettings.SmallArtistMinSongs;
            FoldersSortMode = defaultSettings.FoldersSortMode;
            PlaylistsSortMode = defaultSettings.PlaylistsSortMode;
            ArtistReleaseSortMode = defaultSettings.ArtistReleaseSortMode;
            ArtistSongSortMode = defaultSettings.ArtistSongSortMode;
            ArtistSimilarExpanded = defaultSettings.ArtistSimilarExpanded;
            ArtistOverviewShowAllReleases = defaultSettings.ArtistOverviewShowAllReleases;
            AlbumOtherVersionsExpanded = defaultSettings.AlbumOtherVersionsExpanded;
            AlbumMoreByExpanded = defaultSettings.AlbumMoreByExpanded;
            ProfileName = defaultSettings.ProfileName;
            ProfileAvatarPath = defaultSettings.ProfileAvatarPath;

            // Playback
            CrossfadeDuration = 6;
            SongTransitionsEnabled = false;
            TransitionStyle = "Crossfade";
            SongTransitionStrength = "Balanced";
            SongTransitionBeatMatch = true;
            SoundCheckEnabled = false;
            ExclusiveAudioEnabled = false;
            SelectedOutputDevice = OutputDeviceOptions.FirstOrDefault(o => o.Id.Length == 0);
            GaplessPlaybackEnabled = true;
            // Read from defaultSettings, not literals: these drifted from AppSettings the
            // moment a default changed, so "Reset to Defaults" stopped matching a fresh install.
            AutoplayEnabled = defaultSettings.AutoplayEnabled;
            KeepPlayedInQueue = defaultSettings.KeepPlayedInQueue;
            KeepShuffleOn = defaultSettings.KeepShuffleOn;
            PreviousRestartsSong = defaultSettings.PreviousRestartsSong;
            ShowPlaySource = defaultSettings.ShowPlaySource;
            TitleOpensPlaySource = defaultSettings.TitleOpensPlaySource;
            RemoveMissingFromQueue = defaultSettings.RemoveMissingFromQueue;
            QueueRowLine1 = defaultSettings.QueueRowLine1;
            QueueRowLine1Extra = defaultSettings.QueueRowLine1Extra;
            QueueRowLine2 = defaultSettings.QueueRowLine2;
            QueueRowLine2Extra = defaultSettings.QueueRowLine2Extra;
            QueueRowRight = defaultSettings.QueueRowRight;
            QueuePanelWidth = defaultSettings.QueuePanelWidth;
            AllowExplicitContent = defaultSettings.AllowExplicitContent;
            BpmKeyAnalysisEnabled = defaultSettings.BpmKeyAnalysisEnabled;
            WriteAnalysisToTags = defaultSettings.WriteAnalysisToTags;
            AutoReplayGainScanEnabled = defaultSettings.AutoReplayGainScanEnabled;
            // The mode the switch brings back, as on a fresh install (it kept the last one used).
            _lastActiveReplayGainMode = FirstReplayGainMode;
            ReplayGainMode = defaultSettings.ReplayGainMode;
            TrackTitleMarqueeEnabled = true;
            ArtistMarqueeEnabled = true;
            CoverFlowMarqueeEnabled = true;
            CoverFlowArtistMarqueeEnabled = true;
            CoverFlowAlbumMarqueeEnabled = true;
            LyricsTitleMarqueeEnabled = true;
            LyricsArtistMarqueeEnabled = true;
            MiniPlayerTitleMarqueeEnabled = true;
            MiniPlayerAlbumMarqueeEnabled = true;
            SidebarHoverExpand = defaultSettings.SidebarHoverExpand;
            SidebarAlwaysExpanded = defaultSettings.SidebarAlwaysExpanded;
            SidebarExpandedWidth = defaultSettings.SidebarExpandedWidth;
            SidebarAutoHide = defaultSettings.SidebarAutoHide;
            NewPlaylistsAtTop = defaultSettings.NewPlaylistsAtTop;
            RemoveEmptyPlaylistFolders = defaultSettings.RemoveEmptyPlaylistFolders;
            LoadSidebarLayout(defaultSettings);
            LiquidGlassEnabled = defaultSettings.LiquidGlassEnabled;
            TaskbarProgressEnabled = defaultSettings.TaskbarProgressEnabled;
            TaskbarMediaControlsEnabled = defaultSettings.TaskbarMediaControlsEnabled;
            // Upmix, sync and Lyrics Studio: re-read from the defaulted
            // _settings the same way LoadAsync does (ApplyAudioSettings below pushes upmix).
            LoadFeatureSettings();
            LoadBuiltInFeatureSettings();

            // Lyrics providers
            LrcLibEnabled = true;
            NetEaseEnabled = true;
            MusixmatchEnabled = defaultSettings.MusixmatchEnabled;
            KugouEnabled = defaultSettings.KugouEnabled;
            LrcRedEnabled = defaultSettings.LrcRedEnabled;
            UnisonEnabled = defaultSettings.UnisonEnabled;
            LrcMuxEnabled = defaultSettings.LrcMuxEnabled;
            GeniusEnabled = defaultSettings.GeniusEnabled;
            YouTubeMusicLyricsEnabled = defaultSettings.YouTubeMusicLyricsEnabled;

            // Metadata providers
            DeezerEnabled = true;
            MusicBrainzEnabled = true;

            // Equalizer
            _suppressEqNotify = true;
            EqualizerEnabled = true;
            SelectedEqPresetIndex = 1; // Flat
            SelectedEqPresetName = "Flat";
            EqPreampDb = defaultSettings.EqPreampDb;
            SyncCustomInVisiblePresets(false);
            SetEqBands(ParametricEqMath.FromGraphicBands(null));
            LoadEqPresetLists(defaultSettings); // no user presets, every built-in visible
            _suppressEqNotify = false;

            // Music folders
            MusicFolders.Clear();
            FolderRules.Clear();
            OnPropertyChanged(nameof(MediaFolderDisplay));

            // Integrations
            DiscordRichPresenceEnabled = false;
            DiscordShowAlbum = defaultSettings.DiscordShowAlbum;
            DiscordShowWhenPaused = defaultSettings.DiscordShowWhenPaused;
            DiscordAnimatedArtwork = defaultSettings.DiscordAnimatedArtwork;
            DiscordSongInfoAsCardTitle = defaultSettings.DiscordSongInfoAsCardTitle;
            DiscordStatusDisplay = DiscordPresenceOptions.ParseStatusDisplay(defaultSettings.DiscordStatusDisplay).ToString();
            LastFmScrobblingEnabled = defaultSettings.LastFmScrobblingEnabled;
            LastFmUsername = "";
            LastFmTasteEnabled = defaultSettings.LastFmTasteEnabled;
            StatisticsSource = defaultSettings.StatisticsSource;
            ResetPlayCountImportSettings(defaultSettings);
            ResetBackupSettings(defaultSettings);
            ResetScrobbleRuleSettings(defaultSettings);
            IsLastFmConnected = false;
            LastFmError = "";
            // Without this the session key survived in the service and SyncToSettings
            // re-persisted it (`_settings.LastFmSessionKey = lfm.GetSessionKey()`), so the
            // account stayed connected while the UI read "Not connected".
            _lastFm?.Logout();
            _scrobbleQueue?.Forget(ScrobbleService.LastFm);
            _scrobbleQueue?.Forget(ScrobbleService.ListenBrainz);

            ListenBrainzScrobblingEnabled = defaultSettings.ListenBrainzScrobblingEnabled;
            ListenBrainzToken = "";
            ListenBrainzUsername = "";
            IsListenBrainzConnected = false;
            ListenBrainzApiUrl = "";
            _listenBrainz?.Logout();
            _listenBrainz?.SetApiUrl(null);

            // Media servers — drop them all (SyncToSettings would otherwise
            // re-persist the stale ones over the freshly defaulted file).
            MediaServers.Clear();
            MediaServerType = MediaServerTypeOptions[0];
            MediaServerUrl = "";
            MediaServerUsername = "";
            MediaServerPassword = "";
            MediaServerName = "";
            IsAddingMediaServer = false;
            MediaServerStatusText = Loc.T("Settings.NotConnected");
            HasMediaServerError = false;
            ApplyMediaServers();

            // Disconnect Discord if connected (Loon rides its lifecycle)
            if (_discord != null)
            {
                _ = _discord.DisconnectAsync();
            }
            _ = DisconnectLoonAsync();

            // Apply audio settings
            ApplyAudioSettings();
            // Push the defaulted playback UI settings (incl. the bar width, which has
            // no OnChanged partial to fire) onto the player.
            ApplyPlayerSettings();

            // GitHub #193 / #190: the change handlers are suspended here, and the library only
            // hears of a grouping flip from them, so a reset that flips one applies it itself.
            if (AlbumGroupingEnabled != albumGroupingBefore)
                _ = ApplyAlbumGroupingAsync(AlbumGroupingEnabled);
            if (AlbumGroupingWriteTags != albumGroupingWriteTagsBefore)
                _ = ApplyAlbumGroupingWriteTagsAsync(AlbumGroupingWriteTags);
            // The genre separators and renames went back too: regroup as their own changes do.
            if ((GenreSeparators.Version, GenreRules.Version) != genresBefore)
            {
                _library.NotifyMetadataChanged();
                NotifyGenreLines();
            }

            // Apply theme
            ThemeChanged?.Invoke(this, ResolveActiveThemeKey());

            // Apply accent
            AccentChanged?.Invoke(this, ActiveAccentHex);

            // The pages adopt the defaulted sorts and layouts the way they do after LoadAsync.
            ViewStateLoaded?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            _suspendSettingPersistence = false;
        }
    }

    /// <summary>Clear Cache asks first, as Reset Settings does: the picked artist photos and the
    /// covers only Noctis had are gone for good (its own note says so in red).</summary>
    [ObservableProperty] private bool _isClearArtworkCacheConfirmVisible;

    /// <summary>"Are you sure?" under Clear Artwork Cache and Reset Settings goes with its page:
    /// left open when Settings closed or the tab changed, the next visit found it already armed
    /// (seen live 12-19).</summary>
    private void CloseDestructiveConfirms()
    {
        IsClearArtworkCacheConfirmVisible = false;
        IsResetConfirmVisible = false;
    }

    [RelayCommand]
    private void ShowClearArtworkCacheConfirm() => IsClearArtworkCacheConfirmVisible = true;

    [RelayCommand]
    private void CancelClearArtworkCache() => IsClearArtworkCacheConfirmVisible = false;

    [RelayCommand]
    private async Task ClearArtworkCache()
    {
        IsClearArtworkCacheConfirmVisible = false;
        try
        {
            // What it deletes and what follows: SettingsViewModel.Reset.cs (ClearArtworkCacheAsync).
            await ClearArtworkCacheAsync();
            RefreshStorageInfo();
            SetStorageStatus(Loc.T("Settings.ArtworkCacheCleared"));
        }
        catch (Exception ex)
        {
            SetStorageStatus(Loc.T("Settings.ClearCacheFailed", ex.Message));
        }
    }

    /// <summary>Result line under Reset Settings / Clear Cache (Advanced). Both reported on
    /// the Library page's scan line, a page away, which cleared itself before anyone looked.</summary>
    [ObservableProperty] private string _storageStatusText = "";
    private CancellationTokenSource? _storageStatusClearCts;

    private void SetStorageStatus(string text)
    {
        StorageStatusText = text;
        _storageStatusClearCts?.Cancel();
        _storageStatusClearCts?.Dispose();
        var cts = new CancellationTokenSource();
        _storageStatusClearCts = cts;
        _ = ClearStorageStatusAfterDelayAsync(cts.Token);
    }

    private async Task ClearStorageStatusAfterDelayAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(5000, ct);
            StorageStatusText = "";
        }
        catch (OperationCanceledException) { }
    }

    [RelayCommand]
    private void OpenDataFolder()
    {
        try
        {
            var dataDir = _persistence.DataDirectory;
            if (Directory.Exists(dataDir))
            {
                Helpers.PlatformHelper.OpenFolder(dataDir);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Settings] Failed to open data folder: {ex.Message}");
        }
    }

    /// <summary>
    /// Silently checks for an update on startup. On success, sets IsUpdateAvailable
    /// + LatestVersionTag so the UI can surface a passive "Update available" badge
    /// without any user action. Errors are swallowed so startup is never noisy.
    /// </summary>
    public async Task CheckForUpdateSilentAsync()
    {
        if (_updateService is null) return;
        if (IsCheckingForUpdate || IsDownloadingUpdate) return;
        // Auto-update re-asks while a release is merely known (the soak or backoff may have ended) or was
        // queued in an earlier session (a newer release may replace it); manual mode keeps the old rule.
        if (!AutoUpdateActive && (IsUpdateAvailable || IsReadyToInstall)) return;
        if (AutoUpdateActive && IsReadyToInstall && !IsAutoInstallPending) return;
        AutoUpdateRetryAtUtc = null; // this check settles it; set again below when waiting helps

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var update = await _updateService.CheckForUpdateAsync(IncludePrereleaseUpdates, cts.Token);
            if (update is null)
            {
                // Nothing newer: About shows "Up to date" without a manual click.
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    // A queued release GitHub no longer lists (pulled, or back to draft) must not install.
                    if (AutoUpdateActive && AutoStore.Load()?.Pending is not null)
                    {
                        ResetReadyInstallIfQueued();
                        DiscardAutoInstall(cancelDownload: false, "no longer offered on GitHub");
                    }
                    IsUpToDate = true;
                });
                return;
            }
            if (update.InstallerApiUrl is null) return;

            // This runs inside Task.Run at startup, so continuations are on a
            // thread-pool thread. PropertyChanged must be raised on the UI thread
            // or the About page update UI won't refresh.
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (AutoUpdateActive)
                {
                    var state = AutoStore.Load();
                    if (state?.Pending is { } p && Version.TryParse(p.ToVersion, out var pv))
                    {
                        var queued = AutoUpdatePolicy.Normalize(pv);
                        var offered = AutoUpdatePolicy.Normalize(update.Version);
                        var fileOk = UpdateService.IsOwnedInstallerFile(p.InstallerPath);
                        if (queued == offered && fileOk) return; // already queued
                        if (queued > offered || !fileOk)
                        {
                            // Pulled from GitHub, or its file vanished (temp cleanup): never install it.
                            // A vanished file counts as a failed download, like at launch.
                            ResetReadyInstallIfQueued();
                            DiscardAutoInstall(cancelDownload: false, fileOk ? "no longer offered on GitHub" : "installer file missing");
                            if (!fileOk)
                                AutoStore.Save(AutoUpdatePolicy.RecordDownloadFailure(AutoStore.Load(), p.Tag, DateTimeOffset.UtcNow, hard: false));
                            state = AutoStore.Load();
                        }
                    }
                    string why;
                    var now = DateTimeOffset.UtcNow;
                    if (_autoDownloadCancelled) why = "cancelled this session";
                    else if (AutoUpdatePolicy.ShouldAutoDownload(state, update, now, out why))
                    {
                        if (state?.Pending is not null)
                        {
                            ResetReadyInstallIfQueued();
                            DiscardAutoInstall(cancelDownload: false, $"replaced by {update.TagName}");
                        }
                        _ = DownloadUpdateCoreAsync(update, automatic: true);
                        return;
                    }
                    // Still soaking or backing off: ask again the moment that ends, not a day after this
                    // check — a session opened during the soak otherwise never downloads it (GitHub #130).
                    var retry = _autoDownloadCancelled ? null : AutoUpdatePolicy.RetryAt(state, update, now);
                    AutoUpdateRetryAtUtc = retry;
                    DebugLog.Write("Updater", $"Auto-update: {update.TagName} not downloaded automatically ({why})" +
                        (retry is { } at ? $"; next check {at.LocalDateTime:g}." : "."));
                    if (IsReadyToInstall) return; // keep the queued older build; it installs first
                    // Says when, so a known update with "Update automatically" on doesn't look stuck.
                    var waitText = retry is { } when
                        ? Loc.T("Settings.UpdateDownloadsAfter", update.TagName, when.LocalDateTime)
                        : null;
                    if (waitText is not null) UpdateStatusText = waitText;
                    else if (UpdateStatusText == _autoWaitStatusText) UpdateStatusText = "";
                    _autoWaitStatusText = waitText;
                }

                LatestVersionTag = update.TagName;
                IsLatestPrerelease = update.IsPrerelease;
                IsUpToDate = false;
                IsUpdateAvailable = true;
            });
        }
        catch (Exception ex)
        {
            // Silent: no toast, no status text, no error banner on startup. Auto-update retries soon,
            // so a check made before the network is up (launch at login) isn't lost for a day.
            if (AutoUpdateActive) AutoUpdateRetryAtUtc = DateTimeOffset.UtcNow + AutoUpdatePolicy.FailedCheckRetry;
            DebugLog.Write("Updater", $"Update check failed ({ex.GetType().Name}: {ex.Message}).");
        }
    }

    /// <summary>Shortest time the pill shows "Checking…" so a fast answer never flashes.</summary>
    private const int MinCheckingVisibleMs = 500;

    [RelayCommand]
    private async Task CheckForUpdateAsync()
    {
        // Never while downloading: the check would cancel the download through _updateCts.
        if (_updateService is null || IsCheckingForUpdate || IsDownloadingUpdate) return;

        // Reset state. IsUpToDate is deliberately NOT cleared here: re-checking while
        // the pill still read "✓ Up to date" snapped it to accent, then "Checking…",
        // then back to grey — the flicker. It only drops when the result says so.
        _updateStatusGeneration++;
        IsUpdateAvailable = false;
        IsDownloadingUpdate = false;
        IsReadyToInstall = false;
        DownloadProgress = 0;
        // The button itself now shows "Checking..." while polling, so keep the
        // separate status line empty for this state to avoid duplicate text.
        UpdateStatusText = "";
        IsCheckingForUpdate = true;
        _downloadedInstallerPath = null;
        var started = Stopwatch.StartNew();

        try
        {
            _updateCts?.Cancel();
            _updateCts?.Dispose();
            _updateCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

            var update = await _updateService.CheckForUpdateAsync(IncludePrereleaseUpdates, _updateCts.Token);

            // A cached/fast answer made the "Checking…" state a sub-frame flash. Hold
            // it long enough to read as a deliberate state change.
            var hold = MinCheckingVisibleMs - (int)started.ElapsedMilliseconds;
            if (hold > 0) await Task.Delay(hold);

            if (update is null)
            {
                // Show the result inline on the button ("✓ Up to date") and keep
                // it there — it's the confirmation that everything is current.
                IsUpToDate = true;
            }
            else if (update.InstallerApiUrl is null)
            {
                IsUpToDate = false;
                LatestVersionTag = update.TagName;
                IsLatestPrerelease = update.IsPrerelease;
                UpdateStatusText = Loc.T("Settings.UpdateInstallerMissing", update.TagName);
            }
            else
            {
                IsUpToDate = false;
                LatestVersionTag = update.TagName;
                IsLatestPrerelease = update.IsPrerelease;
                UpdateStatusText = CanInstallInApp
                    ? Loc.T("Settings.UpdateVersionAvailable", update.TagName)
                    : Loc.T("Settings.UpdateVersionAvailableHint", update.TagName, ExternalUpdateHint ?? "");
                IsUpdateAvailable = true;
                DebugLog.Write("Updater", $"Update found: {update.TagName}");
            }
        }
        catch (OperationCanceledException)
        {
            IsUpToDate = false;
            ShowUpdateError(Loc.T("Settings.UpdateCheckTimedOut"));
            _ = ClearUpdateStatusAfterDelay();
        }
        catch (Exception ex)
        {
            IsUpToDate = false;
            ShowUpdateError(Loc.T("Settings.UpdateCheckFailed"));
            _ = ClearUpdateStatusAfterDelay();
            DebugLog.Write("Updater", ex);
        }
        finally
        {
            IsCheckingForUpdate = false;
        }
    }

    [RelayCommand]
    private Task DownloadUpdateAsync() => DownloadUpdateCoreAsync(null, automatic: false);

    /// <summary>
    /// Downloads and verifies the installer. The Update pill calls it with no release (it
    /// re-checks for a fresh URL); auto-update passes the release its check just returned.
    /// With auto-update on, a verified download is queued for the next launch.
    /// </summary>
    private async Task DownloadUpdateCoreAsync(UpdateInfo? known, bool automatic)
    {
        if (_updateService is null || IsDownloadingUpdate) return;

        IsUpdateAvailable = false;
        IsDownloadingUpdate = true;
        DownloadProgress = 0;
        UpdateStatusText = Loc.T("Settings.DownloadingUpdate");
        _autoDownloadRunning = automatic;
        _autoDownloadPrerelease = automatic && known is { IsPrerelease: true };
        var recheck = false;

        // No deadline (X16): a slow link may take as long as it needs. ResumableDownload retries a
        // stalled transfer and gives up on its own, so this token is only the user's Cancel.
        var cts = new CancellationTokenSource();
        _updateCts?.Cancel();
        _updateCts?.Dispose();
        _updateCts = cts;
        var token = cts.Token;
        var update = known;
        var live = true; // progress reports apply only while this run is the current one

        try
        {
            // Re-check to get fresh URL
            update ??= await _updateService.CheckForUpdateAsync(IncludePrereleaseUpdates, token);
            if (update is null || update.InstallerApiUrl is null)
            {
                UpdateStatusText = Loc.T("Settings.UpdateGone");
                IsDownloadingUpdate = false;
                _ = ClearUpdateStatusAfterDelay();
                return;
            }

            if (automatic)
                DebugLog.Write("Updater", $"Auto-update: downloading {update.TagName} ({update.InstallerSize} bytes).");

            // The percentage lives on the download pill; the line below just names the release.
            UpdateStatusText = Loc.T("Settings.DownloadingInBackground", update.TagName);
            var progress = new Progress<double>(p =>
                Dispatcher.UIThread.Post(() =>
                {
                    // A report still queued when this run ended (cancel, failure) or was replaced
                    // must not write over the newer state.
                    if (!live || token.IsCancellationRequested || !ReferenceEquals(_updateCts, cts)) return;
                    p = double.IsFinite(p) ? Math.Clamp(p, 0, 100) : 0;
                    // Every network chunk reports; a fraction-of-a-percent change is not worth a re-layout.
                    if (p < 100 && Math.Abs(p - DownloadProgress) < 0.25) return;
                    DownloadProgress = p;
                }));

            _downloadedInstallerPath = await _updateService.DownloadInstallerAsync(
                update, progress, token, requireChecksums: true);
            live = false;

            UpdateStatusText = Loc.T("Settings.UpdateReady");
            if (MayQueue(update))
            {
                try
                {
                    await _updateService.ScheduleAutoInstallAsync(update, _downloadedInstallerPath, AutoStore);
                    if (!MayQueue(update))
                    {
                        // Turned off (or pre-releases off) while the file was hashed: nothing may stay
                        // queued. Ready first, so the discard keeps the file for Install & Restart.
                        IsReadyToInstall = true;
                        DiscardAutoInstall(cancelDownload: false, "turned off while queuing");
                        return;
                    }
                    IsAutoInstallPending = true;
                    IsAutoInstallPostponed = false;
                    LatestVersionTag = update.TagName;
                    UpdateStatusText = QueuedUpdateText(update.TagName);
                }
                catch (Exception ex)
                {
                    // Couldn't queue it (state file unwritable): the verified file still
                    // installs through Install & Restart this session.
                    DebugLog.Write("Updater", ex);
                }
            }
            IsReadyToInstall = true;
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("corrupted"))
        {
            ShowUpdateError(Loc.T("Settings.DownloadCorrupted"));
            _ = ClearUpdateStatusAfterDelay();
            if (automatic) RecordAutoDownloadFailure(update, ex, hard: false);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("SHA-256"))
        {
            ShowUpdateError(Loc.T("Settings.UpdateVerifyFailed"));
            _ = ClearUpdateStatusAfterDelay();
            DebugLog.Write("Updater", ex.Message);
            if (automatic) RecordAutoDownloadFailure(update, ex, hard: true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // The user (Cancel), the toggle or leaving the pre-release channel stopped it:
            // not a failure to back off from.
            UpdateStatusText = Loc.T("Settings.DownloadCancelled");
            _ = ClearUpdateStatusAfterDelay();
            DebugLog.Write("Updater", Loc.T("Settings.DownloadCancelled"));
            if (automatic && update is { IsPrerelease: true } && !IncludePrereleaseUpdates)
            {
                recheck = true; // pre-releases turned off: ask the stable channel instead (below)
            }
            else if (automatic && update is not null)
            {
                // "Not now": no automatic retry this session; the Update pill stays as the manual path.
                _autoDownloadCancelled = true;
                LatestVersionTag = update.TagName;
                IsLatestPrerelease = update.IsPrerelease;
                IsUpdateAvailable = true;
            }
        }
        catch (Exception ex)
        {
            ShowUpdateError(Loc.T("Settings.DownloadFailed"));
            _ = ClearUpdateStatusAfterDelay();
            DebugLog.Write("Updater", ex);
            if (automatic) RecordAutoDownloadFailure(update, ex, hard: false);
        }
        finally
        {
            live = false;
            IsDownloadingUpdate = false;
            _autoDownloadRunning = false;
            _autoDownloadPrerelease = false;
        }
        if (recheck) _ = CheckForUpdateSilentAsync();
    }

    /// <summary>
    /// Counts a failed automatic download (backoff 1 h, then 6 h; blocked after 3, or at once
    /// on a SHA-256 mismatch) and brings back the manual "Update to X" pill as the fallback.
    /// </summary>
    private void RecordAutoDownloadFailure(UpdateInfo? update, Exception ex, bool hard)
    {
        if (update is null) return; // failed before the release was known: nothing to count

        var now = DateTimeOffset.UtcNow;
        try
        {
            var state = AutoUpdatePolicy.RecordDownloadFailure(AutoStore.Load(), update.TagName, now, hard);
            AutoStore.Save(state);
            // The backoff ends within the session; the recheck loop retries then instead of a day later.
            AutoUpdateRetryAtUtc = state.Blocked ? null : now + AutoUpdatePolicy.BackoffAfter(state.Failures);
            var next = state.Blocked
                ? "blocked"
                : $"next try after {(now + AutoUpdatePolicy.BackoffAfter(state.Failures)).LocalDateTime:g}";
            DebugLog.Write("Updater",
                $"Auto-update: download of {update.TagName} failed ({ex.GetType().Name}: {ex.Message}); failure {state.Failures}, {next}.");
        }
        catch (Exception e)
        {
            DebugLog.Write("Updater", e);
        }

        LatestVersionTag = update.TagName;
        IsLatestPrerelease = update.IsPrerelease;
        IsUpdateAvailable = true;
        var isError = UpdateStatusIsError;
        UpdateStatusText += " " + Loc.T("Settings.UpdateUseButton");
        UpdateStatusIsError = isError;
    }

    /// <summary>
    /// Drops the install queued for the next launch (toggle off, settings reset, channel change,
    /// replaced or pulled release) and deletes its file, unless Install &amp; Restart still offers
    /// that file this session. Optionally stops a running automatic download.
    /// </summary>
    private void DiscardAutoInstall(bool cancelDownload, string reason)
    {
        if (cancelDownload && _autoDownloadRunning) _updateCts?.Cancel();

        try
        {
            var state = AutoStore.Load();
            if (state?.Pending is { } p)
            {
                var inUse = IsReadyToInstall && string.Equals(p.InstallerPath, _downloadedInstallerPath, StringComparison.Ordinal);
                if (!inUse && UpdateService.IsOwnedInstallerFile(p.InstallerPath))
                {
                    try { File.Delete(p.InstallerPath); } catch { /* best effort */ }
                }
                state.Pending = null;
                AutoStore.Save(state);
                DebugLog.Write("Updater", $"Auto-update: pending {p.Tag} discarded ({reason}).");
            }
        }
        catch (Exception ex)
        {
            DebugLog.Write("Updater", ex);
        }

        if (IsAutoInstallPending && IsReadyToInstall)
            UpdateStatusText = Loc.T("Settings.UpdateReady"); // manual Install & Restart still works
        IsAutoInstallPending = false;
        IsAutoInstallPostponed = false;
    }

    /// <summary>Takes down the Install &amp; Restart state of a queued auto-update, so the discard
    /// that follows deletes its file too (it is no longer offered this session).</summary>
    private void ResetReadyInstallIfQueued()
    {
        if (!IsAutoInstallPending || !IsReadyToInstall) return;
        IsReadyToInstall = false;
        _downloadedInstallerPath = null;
        UpdateStatusText = "";
    }

    [RelayCommand]
    private void PostponeAutoInstall()
    {
        try
        {
            var state = AutoStore.Load();
            if (state?.Pending is not { } p) return;

            var until = DateTimeOffset.UtcNow + AutoUpdatePolicy.PostponeFor;
            p.PostponedUntilUtc = until;
            AutoStore.Save(state);
            IsAutoInstallPostponed = true;
            UpdateStatusText = Loc.T("Settings.UpdatePostponed", p.Tag, until.LocalDateTime);
            DebugLog.Write("Updater", $"Auto-update: install postponed until {until.LocalDateTime:g}.");
        }
        catch (Exception ex)
        {
            DebugLog.Write("Updater", ex);
        }
    }

    /// <summary>
    /// Startup (UI thread, before the silent check): reports what the launch-time installer did
    /// ("Updated to X." / a failure note), cleans up the finished installer, and turns a queued
    /// install back into the Install &amp; Restart state once its file re-verifies.
    /// </summary>
    public void RestoreAutoUpdateState()
    {
        if (UpdateService.CompletedAutoUpdate is { } done && AutoUpdatePolicy.IsSafeTag(done.Tag))
        {
            LatestVersionTag = done.Tag;
            UpdateStatusText = Loc.T("Settings.UpdatedTo", UpdateService.CurrentVersion.ToString(3));
        }
        if (UpdateService.LaunchInstallNote is { } note)
        {
            UpdateStatusText = note;
            IsUpdateAvailable = false; // the silent check brings the Update pill back
        }

        // A plain delete (a metadata operation), kept on this thread so it can't race the
        // other auto-update.json writes, which all happen here.
        UpdateService.DeleteStaleInstaller(AutoStore);

        if (!AutoUpdateActive)
        {
            DiscardAutoInstall(cancelDownload: false, "automatic updates are off");
            return;
        }

        var pending = AutoStore.Load()?.Pending;
        if (pending is null) return;

        var owned = UpdateService.IsOwnedInstallerFile(pending.InstallerPath);
        var action = AutoUpdatePolicy.DecideLaunchAction(pending, UpdateService.CurrentVersion,
            UpdateService.AutoMode, AutoUpdateActive, hasFilesToOpen: false, owned, DateTimeOffset.UtcNow, out var reason);
        if (action == LaunchAction.Completed) return; // settled by the next launch's Program.Main
        if (action == LaunchAction.Discard)
        {
            DiscardAutoInstall(cancelDownload: false, reason);
            return;
        }
        if (!owned || !AutoUpdatePolicy.IsSafeTag(pending.Tag)) return;

        _ = Task.Run(async () =>
        {
            bool match;
            try
            {
                await using var fs = File.OpenRead(pending.InstallerPath);
                var hash = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(fs)).ToLowerInvariant();
                match = string.Equals(hash, pending.Sha256, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex)
            {
                DebugLog.Write("Updater", ex);
                return;
            }

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!match)
                {
                    try
                    {
                        var state = AutoStore.Load() ?? new AutoUpdateState();
                        if (state.Pending?.InstallerPath == pending.InstallerPath) state.Pending = null;
                        state.Tag = pending.Tag;
                        state.Blocked = true;
                        AutoStore.Save(state);
                        try { File.Delete(pending.InstallerPath); } catch { /* best effort */ }
                        DebugLog.Write("Updater", $"Auto-update: pending {pending.Tag} discarded (failed SHA-256 re-check).");
                    }
                    catch (Exception ex)
                    {
                        DebugLog.Write("Updater", ex);
                    }
                    return;
                }

                // A check or download may have started meanwhile; leave its state alone. Nor may a
                // queue discarded meanwhile (switch or pre-releases turned off) come back on screen.
                if (IsDownloadingUpdate || IsReadyToInstall) return;
                if (!AutoUpdateActive || AutoStore.Load()?.Pending?.InstallerPath != pending.InstallerPath) return;

                _downloadedInstallerPath = pending.InstallerPath;
                LatestVersionTag = pending.Tag;
                IsLatestPrerelease = pending.IsPrerelease;
                IsAutoInstallPending = true;
                IsAutoInstallPostponed = pending.PostponedUntilUtc is { } until && until > DateTimeOffset.UtcNow;
                IsUpdateAvailable = false;
                IsReadyToInstall = true;
                UpdateStatusText = IsAutoInstallPostponed
                    ? Loc.T("Settings.UpdatePostponed", pending.Tag, pending.PostponedUntilUtc!.Value.LocalDateTime)
                    : QueuedUpdateText(pending.Tag);
            });
        });
    }

    [RelayCommand]
    private void CancelUpdate()
    {
        _updateCts?.Cancel();
    }

    [RelayCommand]
    private void InstallUpdate()
    {
        if (_updateService is null || string.IsNullOrEmpty(_downloadedInstallerPath)) return;

        if (_updateService.LaunchInstaller(_downloadedInstallerPath))
        {
            // Shut down the app so Inno Setup can replace files.
            // TryShutdown (not Shutdown) so ShutdownRequested fires and the
            // graceful-save handler runs — Shutdown() skips it and loses the
            // queue snapshot / history flush / final scrobble on every update.
            if (Avalonia.Application.Current?.ApplicationLifetime
                is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
            {
                desktop.TryShutdown(0);
            }
        }
        else
        {
            ShowUpdateError(Loc.T("Settings.InstallerFailed"));
            IsReadyToInstall = false;
        }
    }

    // Bumped by every check so a clear timer from an EARLIER check can't fire in the
    // middle of a later one (that flipped the pill back to accent mid-"Checking…").
    private int _updateStatusGeneration;

    private async Task ClearUpdateStatusAfterDelay(int delayMs = 5000)
    {
        var generation = _updateStatusGeneration;
        await Task.Delay(delayMs);
        if (generation != _updateStatusGeneration) return;
        if (!IsUpdateAvailable && !IsDownloadingUpdate && !IsReadyToInstall)
            UpdateStatusText = "";
    }

    // ── Developer Mode (About tab) ──

    [ObservableProperty] private bool _developerMode;

    /// <summary>Rows shown by the version manager: the newest few releases, plus the
    /// rest once "Show older versions" is clicked.</summary>
    public ObservableCollection<DevReleaseItem> DevReleases { get; } = new();

    /// <summary>Full fetched release list backing <see cref="DevReleases"/>.</summary>
    private readonly List<DevReleaseItem> _allReleases = new();

    /// <summary>How many releases show before the "Show older versions" link.</summary>
    private const int VisibleReleaseLimit = 8;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasHiddenReleases))]
    [NotifyPropertyChangedFor(nameof(ShowOlderVersionsLabel))]
    private int _hiddenReleaseCount;

    public bool HasHiddenReleases => HiddenReleaseCount > 0;

    public string ShowOlderVersionsLabel => Localization.Loc.T("Settings.SeeMoreReleases");

    /// <summary>True once the full history is expanded; shows the collapse control.</summary>
    [ObservableProperty] private bool _isReleaseHistoryExpanded;

    [ObservableProperty] private bool _isLoadingReleases;
    [ObservableProperty] private bool _showDevReleasesEmpty;
    [ObservableProperty] private string _devStatusText = "";
    [ObservableProperty] private bool _isDevDownloading;
    [ObservableProperty] private double _devDownloadProgress;
    [ObservableProperty] private string _devLogText = "";

    /// <summary>Banner above the log pane when a previous session died and its
    /// log was preserved; null hides it. Only the Clear button removes it.</summary>
    [ObservableProperty] private string? _preservedCrashBanner;

    // 1 while a Developer Mode log refresh is queued on the UI thread (DebugLog.Changed
    // fires on any thread; one pending refresh absorbs a whole burst of writes).
    private int _devLogRefreshQueued;

    /// <summary>The Copy Logs content: any preserved crash log from a previous
    /// session first, then the whole live session log.</summary>
    private static string ComposeDevLogText()
        => CrashJournal.PreservedBlock is { } preserved
            ? preserved + Environment.NewLine + DebugLog.Snapshot()
            : DebugLog.Snapshot();

    /// <summary>How many of the newest session-log lines the Settings pane shows.</summary>
    internal const int DevLogPaneLines = 100;

    /// <summary>How many of a preserved crash log's last lines the pane shows (under its two-line banner).</summary>
    internal const int DevLogPanePreservedLines = 60;

    /// <summary>
    /// The log pane's text: the newest part of what Copy Logs copies. The pane lays its whole
    /// text out again on every log line, and that was up to 500 session lines plus 400 of a
    /// preserved crash log, wrapped, each time (owner 12-07: Settings lagged with the pane open).
    /// </summary>
    private static string ComposeDevLogPaneText()
        => CrashJournal.PreservedBlock is { } preserved
            ? DebugLog.Tail(preserved, 2, DevLogPanePreservedLines) + Environment.NewLine + DebugLog.Snapshot(DevLogPaneLines)
            : DebugLog.Snapshot(DevLogPaneLines);

    [ObservableProperty] private bool _devLogsCopied;

    private CancellationTokenSource? _devCts;

    partial void OnDeveloperModeChanged(bool value)
    {
        _settings.DeveloperMode = value;
        _ = SaveAsync();

        // Mirror LibVLC warnings/errors into the session log while dev mode is
        // on, so "Copy Logs" captures audio-engine complaints (see DebugLog).
        DebugLog.VlcBridgeEnabled = value;
        // UI-thread stall detection runs only while Developer Mode is on.
        UiStallWatchdog.SetEnabled(value);

        if (value)
        {
            // Dev mode used to enable the VLC bridge but leave DebugLogger off, so
            // every Playback/KeepAlive/SessionVolume entry was a no-op in the one log
            // users actually send — a device change mid-dropout left no trace at all.
            // Only ever turned on here: the debug panel enables it independently and
            // deliberately keeps it on after closing, so switching dev mode off must
            // not silently kill logging someone else asked for.
            DebugLogger.IsEnabled = true;
            DebugLogger.MirrorPlaybackToSessionLog = true;

            PreservedCrashBanner = CrashJournal.PreservedBanner;
            DevLogText = ComposeDevLogPaneText();
            _ = RefreshReleasesAsync();
        }
    }

    /// <summary>Version equality ignoring the assembly's 4th (revision) component.</summary>
    private static bool IsSameVersion(Version a, Version b) =>
        a.Major == b.Major && a.Minor == b.Minor && Math.Max(a.Build, 0) == Math.Max(b.Build, 0);

    private async Task RefreshReleasesAsync()
    {
        if (_updateService is null || IsLoadingReleases) return;

        IsLoadingReleases = true;
        ShowDevReleasesEmpty = false;
        DevStatusText = "";

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var releases = await _updateService.ListReleasesAsync(cts.Token);

            var current = UpdateService.CurrentVersion;
            var latest = UpdateService.PickLatestRelease(releases);
            _allReleases.Clear();
            foreach (var release in releases)
            {
                var isCurrent = IsSameVersion(release.Version, current);
                _allReleases.Add(new DevReleaseItem
                {
                    TagName = release.Info.TagName,
                    VersionDisplay = $"{release.Version.Major}.{release.Version.Minor}.{release.Version.Build}",
                    DateDisplay = release.PublishedAt?.ToLocalTime().ToString("MMM d, yyyy") ?? "",
                    IsPrerelease = release.Info.IsPrerelease,
                    IsCurrent = isCurrent,
                    IsLatest = ReferenceEquals(release, latest),
                    CanInstall = !isCurrent
                                 && UpdateService.SupportsInAppUpdate
                                 && release.Info.InstallerApiUrl is not null,
                    WarningText = release.WarningText,
                    Info = release.Info
                });
            }

            DevReleases.Clear();
            foreach (var item in _allReleases.Take(VisibleReleaseLimit))
                DevReleases.Add(item);
            HiddenReleaseCount = Math.Max(0, _allReleases.Count - VisibleReleaseLimit);
            IsReleaseHistoryExpanded = false;

            ShowDevReleasesEmpty = DevReleases.Count == 0;
            DebugLog.Write("VersionManager", $"Loaded {_allReleases.Count} releases from GitHub.");
        }
        catch (Exception ex)
        {
            TransientStatus.Show(nameof(DevStatusText), v => DevStatusText = v, Loc.T("Settings.ReleasesLoadFailed"));
            ShowDevReleasesEmpty = DevReleases.Count == 0;
            DebugLog.Write("VersionManager", ex);
        }
        finally
        {
            IsLoadingReleases = false;
        }
    }

    /// <summary>Expands the version list to the full fetched history.</summary>
    [RelayCommand]
    private void ShowOlderReleases()
    {
        foreach (var item in _allReleases.Skip(DevReleases.Count))
            DevReleases.Add(item);
        HiddenReleaseCount = 0;
        IsReleaseHistoryExpanded = true;
    }

    /// <summary>Collapses the version list back to the newest few releases.</summary>
    [RelayCommand]
    private void HideOlderReleases()
    {
        while (DevReleases.Count > VisibleReleaseLimit)
            DevReleases.RemoveAt(DevReleases.Count - 1);
        HiddenReleaseCount = Math.Max(0, _allReleases.Count - VisibleReleaseLimit);
        IsReleaseHistoryExpanded = false;
    }

    /// <summary>
    /// Installs the picked release through the same verified pipeline as a normal
    /// update (size + SHA-256 checks), then shuts down so the installer can swap
    /// files. Copies that can't self-install open the release page instead.
    /// </summary>
    [RelayCommand]
    private async Task InstallReleaseAsync(DevReleaseItem? item)
    {
        if (item is null || _updateService is null || IsDevDownloading) return;

        if (!item.CanInstall)
        {
            // Copies that can't self-install: download the installer in-app (same
            // verified pipeline, with progress + cancel) into the user's Downloads
            // folder. Releases without a matching asset open the release page.
            if (item.Info.InstallerApiUrl is null)
                Helpers.PlatformHelper.OpenUrl(item.Info.ReleaseUrl);
            else
                await DownloadReleaseToDownloadsAsync(item);
            return;
        }

        IsDevDownloading = true;
        DevDownloadProgress = 0;
        DevStatusText = Loc.T("Settings.DownloadingTag", item.TagName);
        DebugLog.Write("VersionManager", Loc.T("Settings.InstallingTag", item.TagName));

        try
        {
            _devCts?.Cancel();
            _devCts?.Dispose();
            _devCts = new CancellationTokenSource(); // no deadline (X16); ResumableDownload handles stalls

            var progress = new Progress<double>(p =>
                Dispatcher.UIThread.Post(() =>
                {
                    DevDownloadProgress = p;
                    DevStatusText = Loc.T("Settings.DownloadingTagPercent", item.TagName, p);
                }));

            // requireChecksums, same as the normal update path. This defaulted to false,
            // so any listed release without a SHA256SUMS asset had a ~100 MB executable
            // run *elevated* after only a Content-Length equality check.
            var installerPath = await _updateService.DownloadInstallerAsync(
                item.Info, progress, _devCts.Token, requireChecksums: true);

            DevStatusText = Loc.T("Settings.InstallingTag", item.TagName);
            if (_updateService.LaunchInstaller(installerPath))
            {
                // TryShutdown so the ShutdownRequested save handler runs (see InstallUpdate).
                if (Avalonia.Application.Current?.ApplicationLifetime
                    is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
                {
                    desktop.TryShutdown(0);
                }
            }
            else
            {
                TransientStatus.Show(nameof(DevStatusText), v => DevStatusText = v, Loc.T("Settings.InstallerFailed"));
                DebugLog.Write("VersionManager", "LaunchInstaller returned false.");
            }
        }
        catch (OperationCanceledException)
        {
            TransientStatus.Show(nameof(DevStatusText), v => DevStatusText = v, Loc.T("Settings.DownloadCancelled"));
        }
        catch (Exception ex)
        {
            TransientStatus.Show(nameof(DevStatusText), v => DevStatusText = v, Loc.T("Settings.DownloadFailed"));
            DebugLog.Write("VersionManager", ex);
        }
        finally
        {
            IsDevDownloading = false;
        }
    }

    /// <summary>
    /// Downloads a release's installer to the user's Downloads folder through the
    /// verified pipeline (GitHub-pinned URL, size + SHA-256 checks), then reveals
    /// the file. Used when this copy can't install in place (Scoop / portable).
    /// </summary>
    private async Task DownloadReleaseToDownloadsAsync(DevReleaseItem item)
    {
        if (_updateService is null) return;

        IsDevDownloading = true;
        DevDownloadProgress = 0;
        DevStatusText = Loc.T("Settings.DownloadingTag", item.TagName);

        try
        {
            _devCts?.Cancel();
            _devCts?.Dispose();
            _devCts = new CancellationTokenSource(); // no deadline (X16); ResumableDownload handles stalls

            var downloads = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            Directory.CreateDirectory(downloads);
            // The asset name comes from the GitHub API response, and the asset filter
            // only checks a prefix and a suffix — so "Noctis-..\..\..\evil-Setup.exe"
            // passes it and escapes Downloads (Path.Combine also discards the base
            // entirely if the name is rooted). Reject anything that isn't a bare
            // filename and fall back to a locally-derived name.
            var assetName = item.Info.InstallerAssetName;
            if (string.IsNullOrWhiteSpace(assetName) ||
                !string.Equals(Path.GetFileName(assetName), assetName, StringComparison.Ordinal))
            {
                assetName = $"Noctis-{Helpers.TitleFormatter.SanitizeForFilename(item.TagName)}-installer";
            }

            var destination = Path.Combine(downloads, assetName);

            var progress = new Progress<double>(p =>
                Dispatcher.UIThread.Post(() =>
                {
                    DevDownloadProgress = p;
                    DevStatusText = Loc.T("Settings.DownloadingTagPercent", item.TagName, p);
                }));

            var path = await _updateService.DownloadInstallerAsync(
                item.Info, progress, _devCts.Token, destination);

            TransientStatus.Show(nameof(DevStatusText), v => DevStatusText = v, Loc.T("Settings.SavedToDownloads", item.TagName));
            DebugLog.Write("VersionManager", $"Downloaded {item.TagName} to {path}");
            Helpers.PlatformHelper.ShowInFileManager(path);
        }
        catch (OperationCanceledException)
        {
            TransientStatus.Show(nameof(DevStatusText), v => DevStatusText = v, Loc.T("Settings.DownloadCancelled"));
        }
        catch (Exception ex)
        {
            TransientStatus.Show(nameof(DevStatusText), v => DevStatusText = v, Loc.T("Settings.DownloadFailed"));
            DebugLog.Write("VersionManager", ex);
        }
        finally
        {
            IsDevDownloading = false;
        }
    }

    [RelayCommand]
    private void CancelDevDownload() => _devCts?.Cancel();

    [RelayCommand]
    private async Task CopyDevLogsAsync()
    {
        var clipboard = (Avalonia.Application.Current?.ApplicationLifetime
            as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)
            ?.MainWindow?.Clipboard;
        if (clipboard is null) return;

        try { await clipboard.SetTextAsync(ComposeDevLogText()); } catch { return; }

        DevLogsCopied = true;
        await Task.Delay(1500);
        DevLogsCopied = false;
    }

    [RelayCommand]
    private void ClearDevLogs()
    {
        CrashJournal.ClearPreserved();
        PreservedCrashBanner = null;
        DebugLog.Clear();
        DevLogText = ComposeDevLogPaneText();
    }

    /// <summary>Opens the app data folder, which also holds crash.log.</summary>
    [RelayCommand]
    private void OpenLogsFolder() => Helpers.PlatformHelper.OpenFolder(Helpers.AppPaths.DataRoot);

    [RelayCommand]
    private void OpenGitHub()
    {
        Helpers.PlatformHelper.OpenUrl("https://github.com/heartached/Noctis");
    }

    /// <summary>True briefly after the version is copied — drives the inline
    /// "Copied!" confirmation next to the version number.</summary>
    [ObservableProperty] private bool _versionCopied;

    /// <summary>Copies version + OS/arch info to the clipboard (handy for bug reports).</summary>
    [RelayCommand]
    private async Task CopyVersionInfoAsync()
    {
        var v = UpdateService.CurrentVersion;
        var info = $"Noctis {v.Major}.{v.Minor}.{v.Build} — " +
                   $"{System.Runtime.InteropServices.RuntimeInformation.OSDescription} " +
                   $"({System.Runtime.InteropServices.RuntimeInformation.OSArchitecture})";

        var clipboard = (Avalonia.Application.Current?.ApplicationLifetime
            as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)
            ?.MainWindow?.Clipboard;
        if (clipboard is null) return;

        try { await clipboard.SetTextAsync(info); } catch { return; }

        VersionCopied = true;
        await Task.Delay(1500);
        VersionCopied = false;
    }
    /// <summary>Opens the GitHub release page for the available update — used by
    /// Scoop / portable copies that can't safely run the in-app installer.</summary>
    [RelayCommand]
    private void OpenLatestRelease()
    {
        var url = string.IsNullOrEmpty(LatestVersionTag)
            ? "https://github.com/heartached/Noctis/releases/latest"
            : $"https://github.com/heartached/Noctis/releases/tag/{LatestVersionTag}";
        Helpers.PlatformHelper.OpenUrl(url);
    }

    [RelayCommand]
    private void OpenDiscord()
    {
        Helpers.PlatformHelper.OpenUrl("https://discord.gg/BNCDZQUVx7");
    }

    [RelayCommand]
    private void OpenWebsite()
    {
        Helpers.PlatformHelper.OpenUrl("https://noctisapp.cc/");
    }

    /// <summary>Where "Become a supporter" (Settings › About) leads.</summary>
    public const string SupporterUrl = "https://buymeacoffee.com/heartached";

    [RelayCommand]
    private void OpenSupporter()
    {
        Helpers.PlatformHelper.OpenUrl(SupporterUrl);
    }

    [RelayCommand]
    private void OpenStatisticsPage()
    {
        OpenStatisticsRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void OpenRecap()
    {
        OpenRecapRequested?.Invoke(this, EventArgs.Empty);
    }
}

/// <summary>One choice of Settings › Artists › Hide small artists: "3 songs".</summary>
public sealed record ArtistMinSongsOption(int Songs, string Label)
{
    public override string ToString() => Label;
}
