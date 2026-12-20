using System;
using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.Input;

namespace Noctis.ViewModels;

/// <summary>
/// Settings layout B (owner 12-19): a long tab shows one strip of sub-tabs under its title and
/// only the picked sub-tab's cards, so no page scrolls for long. The pick is remembered per tab
/// while the app runs (the first sub-tab by default; never saved). The view (SettingsView) shows
/// the strip and the picked sub-tab's container (SettingsSubTabPage); a search shows every
/// sub-tab's container of the tab, each under its own title.
/// How to convert a tab: G:/NoctisWT/SETTINGS_B_HOWTO.md.
/// </summary>
public partial class SettingsViewModel
{
    // ── Sub-tab keys (SettingsSubTabPage.SubTab in SettingsView.axaml) ──
    public const string SubAppearanceTheme = "theme";
    public const string SubAppearanceColours = "colours";
    public const string SubAppearanceWindow = "window";
    public const string SubAppearanceText = "text";
    public const string SubAppearanceArtwork = "artwork";

    public const string SubPagesHome = "home";
    public const string SubPagesAlbums = "albums";
    public const string SubPagesAlbumPage = "album-page";
    public const string SubPagesArtistPage = "artist-page";
    public const string SubPagesPlaylists = "playlists";

    public const string SubPlayerButtons = "buttons";
    public const string SubPlayerIsland = "island";
    public const string SubPlayerPlayback = "playback";
    public const string SubPlayerQueue = "queue";
    public const string SubPlayerMini = "mini";
    public const string SubPlayerCoverFlow = "cover-flow";

    public const string SubLyricsLook = "look";
    public const string SubLyricsBehaviour = "behaviour";
    public const string SubLyricsBackground = "background";
    public const string SubLyricsSources = "sources";
    public const string SubLyricsSaving = "saving";
    public const string SubLyricsVideos = "videos";

    public const string SubAudioTransitions = "transitions";
    public const string SubAudioVolume = "volume";
    public const string SubAudioOutput = "output";
    public const string SubAudioEqualizer = "equalizer";

    public const string SubLibraryFolders = "folders";
    public const string SubLibraryGrouping = "grouping";
    public const string SubLibraryGenres = "genres";
    public const string SubLibraryTools = "tools";
    public const string SubLibraryHidden = "hidden";

    public const string SubStatisticsOverview = "overview";
    public const string SubStatisticsTop = "top";
    public const string SubStatisticsLibrary = "library";
    public const string SubStatisticsHistory = "history";

    /// <summary>One declared sub-tab: its key, the strip's short label, its full name, and (rarely)
    /// whether this platform has anything to show in it.</summary>
    internal sealed record SubTabSpec(string Key, string LabelKey, string TitleKey, Func<SettingsViewModel, bool>? Available = null)
    {
        public SubTabSpec(string key, string labelAndTitleKey) : this(key, labelAndTitleKey, labelAndTitleKey) { }
    }

    /// <summary>A tab's sub-tabs in strip order. <paramref name="StripOn"/>: the tab has been
    /// converted (its rows sit in one SettingsSubTabPage per sub-tab), so the strip shows and only
    /// the picked container does. Off: no strip, and any container the tab has shows with its
    /// title as a plain section title (a tab not converted yet keeps working as one page).</summary>
    internal sealed record SubTabTab(string Tab, bool StripOn, SubTabSpec[] Subs);

    /// <summary>Every tab with sub-tabs (layout file G:/NoctisWT/SETTINGS_B_LAYOUT.md). Each tab is
    /// its own entry, a blank line apart, so the agents converting them touch separate lines.</summary>
    internal static readonly SubTabTab[] SubTabTabs =
    {
        new(TabAppearance, StripOn: true, new SubTabSpec[]
        {
            new(SubAppearanceTheme, "Settings.Section.Theme"),
            new(SubAppearanceColours, "Settings.Sub.Appearance.Colours"),
            new(SubAppearanceWindow, "Settings.Sub.Appearance.Window", "Settings.Sub.Appearance.WindowGlass"),
            new(SubAppearanceText, "Settings.Sub.Appearance.Text", "Settings.Sub.Appearance.ScrollingText"),
            new(SubAppearanceArtwork, "Settings.Section.Artwork", "Settings.Sub.Appearance.MovingArtwork"),
        }),

        new(TabPages, StripOn: true, new SubTabSpec[]
        {
            new(SubPagesHome, "Settings.Section.Home"),
            new(SubPagesAlbums, "Settings.Sub.Pages.Albums"),
            new(SubPagesAlbumPage, "Settings.Sub.Pages.AlbumPageStrip", "Settings.Section.AlbumPage"),
            new(SubPagesArtistPage, "Settings.Sub.Pages.ArtistPageStrip", "Settings.Sub.Pages.ArtistPage"),
            new(SubPagesPlaylists, "Settings.Sub.Pages.Playlists", "Settings.Sub.Pages.SongsPlaylists"),
        }),

        new(TabPlayer, StripOn: true, new SubTabSpec[]
        {
            new(SubPlayerButtons, "Settings.Sub.Player.Buttons"),
            new(SubPlayerIsland, "Settings.Sub.Player.Island", "Settings.Section.PlayerIsland"),
            new(SubPlayerPlayback, "Settings.Section.Playback"),
            new(SubPlayerQueue, "Settings.Sub.Player.QueueStrip", "Settings.Section.Queue"),
            // Its one card hides while the Mini Player built-in feature is off (Plugins): so does
            // the sub-tab (RefreshSubTabs follows the switch while the app runs).
            new(SubPlayerMini, "Settings.Sub.Player.Mini", "Settings.Section.MiniPlayer", vm => vm.MiniPlayerEnabled),
            new(SubPlayerCoverFlow, "Settings.Sub.Player.CoverFlow"),
        }),

        new(TabLyrics, StripOn: true, new SubTabSpec[]
        {
            new(SubLyricsLook, "Settings.Sub.Lyrics.Look"),
            new(SubLyricsBehaviour, "Settings.Sub.Lyrics.Behaviour"),
            new(SubLyricsBackground, "Settings.Sub.Lyrics.Background"),
            new(SubLyricsSources, "Settings.Sub.Lyrics.Sources", "Settings.Section.OnlineLyrics"),
            new(SubLyricsSaving, "Settings.Sub.Lyrics.Saving", "Settings.Section.SavingLyrics"),
            new(SubLyricsVideos, "Settings.Sub.Lyrics.Videos", "Settings.Section.MusicVideos"),
        }),

        new(TabAudio, StripOn: true, new SubTabSpec[]
        {
            new(SubAudioTransitions, "Settings.Sub.Audio.Transitions"),
            new(SubAudioVolume, "Settings.Sub.Audio.Volume"),
            new(SubAudioOutput, "Settings.Section.Output", "Settings.Section.Output", vm => vm.HasAudioOutputRows),
            new(SubAudioEqualizer, "Settings.Section.Equalizer"),
        }),

        new(TabLibrary, StripOn: true, new SubTabSpec[]
        {
            new(SubLibraryFolders, "Settings.Sub.Library.Folders", "Settings.Section.Folders"),
            new(SubLibraryGrouping, "Settings.Sub.Library.Grouping", "Settings.Sub.Library.AlbumsArtists"),
            new(SubLibraryGenres, "Settings.Sub.Library.Genres"),
            new(SubLibraryTools, "Settings.Section.Tools", "Settings.Sub.Library.TagsTools"),
            new(SubLibraryHidden, "Settings.Sub.Library.Hidden", "Settings.Section.HiddenTracks"),
        }),

        // Owner 12-20 (design B, Tabs): the Statistics page's own words for its parts.
        new(TabStatistics, StripOn: true, new SubTabSpec[]
        {
            new(SubStatisticsOverview, "Statistics.Overview"),
            new(SubStatisticsTop, "Settings.Sub.Statistics.TopStrip", "Settings.Section.TopPlayed"),
            new(SubStatisticsLibrary, "Statistics.Library"),
            new(SubStatisticsHistory, "Settings.Sub.Statistics.HistoryStrip", "Statistics.PlayHistory"),
        }),
    };

    /// <summary>Audio › Output has a row on this platform: every one is Windows-only but Mono Audio
    /// and Balance (Windows and Linux), so macOS has neither the sub-tab nor its card.</summary>
    public bool HasAudioOutputRows =>
        IsExclusiveAudioSupported || IsChannelMixSupported || IsUpmixSupported || IsHeadphoneSurroundSupported;

    private Dictionary<string, IReadOnlyList<SettingsSubTab>>? _subTabs;

    private Dictionary<string, IReadOnlyList<SettingsSubTab>> SubTabMap => _subTabs ??= BuildSubTabs();

    private Dictionary<string, IReadOnlyList<SettingsSubTab>> BuildSubTabs()
    {
        var map = new Dictionary<string, IReadOnlyList<SettingsSubTab>>();
        foreach (var t in SubTabTabs)
        {
            var list = OfferedSubTabs(t);
            if (list.Count > 0) list[0].IsSelected = true; // the first one until another is picked
            map[t.Tab] = list;
        }
        return map;
    }

    private List<SettingsSubTab> OfferedSubTabs(SubTabTab t) =>
        t.Subs.Where(s => s.Available?.Invoke(this) ?? true)
            .Select(s => new SettingsSubTab(t.Tab, s.Key, s.LabelKey, s.TitleKey)).ToList();

    /// <summary>Raised when the sub-tabs a tab offers change while the app runs (args: the tab).</summary>
    public event EventHandler<string>? SubTabsChanged;

    /// <summary>
    /// Re-reads which of <paramref name="tab"/>'s sub-tabs are offered, for an <c>available</c> rule
    /// that follows a setting (Player › Mini player and the Mini Player built-in feature). The pick
    /// stays, or goes to the first sub-tab when its own is no longer offered.
    /// </summary>
    private void RefreshSubTabs(string tab)
    {
        if (_subTabs is null || SubTabTabs.FirstOrDefault(t => t.Tab == tab) is not { } def) return;
        var picked = SelectedSubTab(tab);
        var list = OfferedSubTabs(def);
        if (list.Select(s => s.Key).SequenceEqual(SubTabsOf(tab).Select(s => s.Key))) return;
        if (list.Count > 0) (list.FirstOrDefault(s => s.Key == picked) ?? list[0]).IsSelected = true;
        _subTabs[tab] = list;
        SubTabsChanged?.Invoke(this, tab);
        if (SelectedSubTab(tab) != picked) SubTabPicked?.Invoke(this, tab);
        if (tab == SelectedSettingsTab) OnSubTabsTabChanged();
    }

    /// <summary>The sub-tabs <paramref name="tab"/> declares (this platform's), in strip order; empty for none.</summary>
    public IReadOnlyList<SettingsSubTab> SubTabsOf(string tab) =>
        SubTabMap.TryGetValue(tab, out var list) ? list : Array.Empty<SettingsSubTab>();

    /// <summary>True when <paramref name="tab"/> is shown as sub-tabs (a strip and one picked container).</summary>
    public bool HasSubTabStrip(string tab) =>
        SubTabTabs.Any(t => t.Tab == tab && t.StripOn) && SubTabsOf(tab).Count > 1;

    /// <summary>The picked sub-tab's key of <paramref name="tab"/>; null for a tab without sub-tabs.</summary>
    public string? SelectedSubTab(string tab) => SubTabsOf(tab).FirstOrDefault(s => s.IsSelected)?.Key;

    /// <summary>The strip's segments: the shown tab's sub-tabs, or none.</summary>
    public IReadOnlyList<SettingsSubTab> SelectedTabSubTabs =>
        HasSubTabStrip(SelectedSettingsTab) ? SubTabsOf(SelectedSettingsTab) : Array.Empty<SettingsSubTab>();

    /// <summary>The picked sub-tab of the shown tab (null without a strip).</summary>
    public string? SelectedSubTabKey => HasSubTabStrip(SelectedSettingsTab) ? SelectedSubTab(SelectedSettingsTab) : null;

    /// <summary>A search is typed: every sub-tab's cards show, each under its title, and no strip.</summary>
    public bool IsSearchActive => !string.IsNullOrWhiteSpace(SearchQuery);

    /// <summary>The strip shows: the shown tab has sub-tabs and no search is active.</summary>
    public bool IsSubTabStripVisible => HasSubTabStrip(SelectedSettingsTab) && !IsSearchActive;

    /// <summary>Raised when any tab's picked sub-tab changes (args: the tab).</summary>
    public event EventHandler<string>? SubTabPicked;

    /// <summary>The strip: picks a sub-tab of the shown tab.</summary>
    [RelayCommand]
    private void SelectSettingsSubTab(string key) => SelectSubTab(SelectedSettingsTab, key);

    /// <summary>Picks <paramref name="key"/> on <paramref name="tab"/> (remembered while the app runs).
    /// An unknown key changes nothing.</summary>
    public void SelectSubTab(string tab, string key)
    {
        var list = SubTabsOf(tab);
        if (list.All(s => s.Key != key)) return;
        if (SelectedSubTab(tab) == key) return;
        foreach (var s in list) s.IsSelected = s.Key == key;
        SubTabPicked?.Invoke(this, tab);
        if (tab == SelectedSettingsTab) OnPropertyChanged(nameof(SelectedSubTabKey));
    }

    /// <summary>
    /// The one way to send someone to a place in Settings: <paramref name="tab"/>, on the sub-tab
    /// <paramref name="subTab"/> that holds the row (picked first, so the page comes in on it).
    /// Opening the sheet itself is MainWindowViewModel.OpenSettings.
    /// </summary>
    public void ShowSettingsTab(string tab, string? subTab = null)
    {
        if (subTab is not null) SelectSubTab(tab, subTab);
        SelectedSettingsTab = tab;
    }

    /// <summary>The tab switched (OnSelectedSettingsTabChanged): the strip follows.</summary>
    private void OnSubTabsTabChanged()
    {
        OnPropertyChanged(nameof(SelectedTabSubTabs));
        OnPropertyChanged(nameof(SelectedSubTabKey));
        OnPropertyChanged(nameof(IsSubTabStripVisible));
    }

    partial void OnSearchQueryChanged(string value)
    {
        OnPropertyChanged(nameof(IsSearchActive));
        OnPropertyChanged(nameof(IsSubTabStripVisible));
    }

    private void RelabelSubTabs()
    {
        if (_subTabs is null) return;
        foreach (var list in _subTabs.Values)
            foreach (var s in list) s.Relabel();
    }
}
