using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Settings layout B (owner 12-19) for Library, Advanced and Plugins. Library has five sub-tabs
/// (Folders, Grouping, Genres, Tools, Hidden); Advanced is one page in four named sections with
/// "Update automatically" moved in from About; Plugins is one page in four named sections with the
/// search at the top of Official and the Community switch inside its own section.
/// </summary>
public class SettingsLibraryAdvancedPluginsLayoutB1219Tests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
    private Window? _window;

    public void Dispose()
    {
        _window?.Close();
        try { Directory.Delete(_root, true); } catch { }
    }

    private async Task<(SettingsView View, SettingsViewModel Vm)> OpenAsync(string tab, double width = 1100, double height = 800, double scaling = 1)
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var vm = new SettingsViewModel(new PersistenceService(_root), new FakeLibraryService(), new FakeHistoryLog());
        await vm.LoadAsync();
        vm.SelectedSettingsTab = tab;
        var view = new SettingsView { DataContext = vm };
        _window = new Window { Width = width, Height = height, Content = view };
        if (Math.Abs(scaling - 1) > 1e-9) _window.SetRenderScaling(scaling);
        _window.Show();
        Pump(30);
        return (view, vm);
    }

    private static void Pump(int ms)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Thread.Sleep(5);
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static SettingsSubTabPage Page(SettingsView view, string key) =>
        view.SubTabPagesForTests(SettingsViewModel.TabLibrary).Single(p => p.SubTab == key);

    /// <summary>The TextBlocks of <paramref name="root"/> in reading order (sub-tab titles left out).</summary>
    private static List<TextBlock> Texts(Control root) =>
        root.GetLogicalDescendants().OfType<TextBlock>().Where(t => !t.Classes.Contains("subtab-title")).ToList();

    /// <summary>Each key's text is in <paramref name="root"/>, in this order.</summary>
    private static void AssertInOrder(Control root, params string[] keys)
    {
        var texts = Texts(root);
        var last = -1;
        foreach (var key in keys)
        {
            var at = texts.FindIndex(t => t.Text == Loc.T(key));
            Assert.True(at >= 0, $"{key} ('{Loc.T(key)}') is not in {root.Name ?? root.GetType().Name}");
            Assert.True(at > last, $"{key} is out of order");
            last = at;
        }
    }

    private static int Count(SettingsView view, string key) =>
        view.GetLogicalDescendants().OfType<TextBlock>().Count(t => t.Text == Loc.T(key) && !t.Classes.Contains("subtab-title"));

    // ── Library ──

    public static readonly string[] FoldersRows =
    {
        "Settings.MediaFolderLocations", "Settings.HiddenFolders", "Settings.LibraryScan", "Settings.ScanStartup",
        "Settings.WatchFolders", "Settings.UseEmbeddedArtwork", "Settings.Sub.Library.NewMusic", "Settings.Inbox",
        "Settings.ImportDroppedFiles", "Settings.SkipKnownSongs", "Settings.HideDisconnectedDrives",
    };
    public static readonly string[] GroupingRows =
    {
        "Settings.AlbumGrouping", "Settings.AlbumGroupingWriteTags", "Settings.AlbumGroupingSaveNowHint",
        "Settings.GroupArtistsBy", "Settings.ShowArtistsAsTagged", "Settings.MergeFeaturedArtistsFrom",
        "Settings.ArtistTagSeparators", "Settings.KeepNamesTogether", "Settings.IgnoreLeadingWordsInArtistSort",
        "Settings.HideSmallArtists", "Settings.HideArtistsFewerThan",
    };
    public static readonly string[] GenresRows = { "Settings.GenreTagSeparators", "Settings.MergeGenreSpellings", "Settings.GenreAliases" };
    public static readonly string[] ToolsRows =
    {
        "Settings.Sub.Library.MetadataSources", "Settings.TagSourcesSearchMetadata", "Settings.Deezer", "Settings.MusicBrainz",
        "Settings.Sub.Library.ToolsHeading", "Settings.FindMetadata", "Settings.FindLibraryLyrics", "Settings.FindLibraryArtwork",
        "Settings.DiscogsGenres", "Settings.FindDuplicates", "Settings.OrganizeFiles", "Settings.ImportPlaylist",
    };
    public static readonly string[] HiddenRows = { "Settings.SnoozedTracks", "Settings.NoSnoozedTracks", "Settings.RemovedTracks", "Settings.NoRemovedTracks" };

    /// <summary>Rows that moved from Library to Pages (the Pages tab's agent adds them there).</summary>
    public static readonly string[] MovedToPages =
    {
        "Settings.AlbumSongHearts", "Settings.AlbumMissingSongs", "Settings.CollapseAlbumEditions", "Settings.ShowStarRatings",
        "Settings.PlaylistAlbumHeaders", "Settings.PlaylistNewBadge", "Settings.PlaylistSideRail",
        "Settings.PlaylistAddedColumn", "Settings.PlaylistFavoriteColumn",
    };

    [AvaloniaFact]
    public async Task Library_HasFiveSubTabs_WithTheLayoutsRows_InOrder()
    {
        var (view, vm) = await OpenAsync(SettingsViewModel.TabLibrary);
        Assert.True(vm.IsSubTabStripVisible);
        // Owner 12-20: "Hidden" became "Snoozed & Removed" (the page holds those two lists).
        Assert.Equal(new[] { "Folders", "Grouping", "Genres", "Tools", "Snoozed & Removed" },
            view.SubTabStripForTests!.Children.OfType<RadioButton>().Select(s => ((TextBlock)s.Content!).Text));
        Assert.Equal(new[] { SettingsViewModel.SubLibraryFolders, SettingsViewModel.SubLibraryGrouping, SettingsViewModel.SubLibraryGenres,
                SettingsViewModel.SubLibraryTools, SettingsViewModel.SubLibraryHidden },
            view.SubTabPagesForTests(SettingsViewModel.TabLibrary).Select(p => p.SubTab));

        AssertInOrder(Page(view, SettingsViewModel.SubLibraryFolders), FoldersRows);
        AssertInOrder(Page(view, SettingsViewModel.SubLibraryGrouping), GroupingRows);
        AssertInOrder(Page(view, SettingsViewModel.SubLibraryGenres), GenresRows);
        AssertInOrder(Page(view, SettingsViewModel.SubLibraryTools), ToolsRows);
        AssertInOrder(Page(view, SettingsViewModel.SubLibraryHidden), HiddenRows);

        // One card per sub-tab, the headings are small headings in it.
        foreach (var page in view.SubTabPagesForTests(SettingsViewModel.TabLibrary))
            Assert.Single(page.Children.OfType<Border>(), b => b.Classes.Contains("setting-card"));
        Assert.Contains("card-heading", Texts(view.LibraryTabPanel).First(t => t.Text == Loc.T("Settings.Sub.Library.NewMusic")).Classes);
        Assert.Contains("card-note", Texts(view.LibraryTabPanel).First(t => t.Text == Loc.T("Settings.TagSourcesSearchMetadata")).Classes);

        // Every row title once in the file; the rows that moved to Pages are not in Library.
        foreach (var key in FoldersRows.Concat(GroupingRows).Concat(GenresRows).Concat(ToolsRows).Concat(HiddenRows))
            Assert.True(Count(view, key) == 1, $"{key} shows {Count(view, key)} times");
        foreach (var key in MovedToPages)
            Assert.DoesNotContain(Texts(view.LibraryTabPanel), t => t.Text == Loc.T(key));
    }

    [AvaloniaFact]
    public async Task Library_PickingASubTab_ShowsItsRows_AndTheirSwitchesAreBound()
    {
        var (view, vm) = await OpenAsync(SettingsViewModel.TabLibrary);
        LottieToggle Toggle(string key) => view.LibraryTabPanel.GetLogicalDescendants().OfType<LottieToggle>()
            .Single(t => AutomationProperties.GetName(t) == Loc.T(key));

        var cases = new (string Sub, string Key, Func<bool> Read)[]
        {
            (SettingsViewModel.SubLibraryFolders, "Settings.WatchFolders", () => vm.WatchFoldersEnabled),
            (SettingsViewModel.SubLibraryFolders, "Settings.Inbox", () => vm.InboxEnabled),
            (SettingsViewModel.SubLibraryGrouping, "Settings.ShowArtistsAsTagged", () => vm.ShowArtistsAsTagged),
            (SettingsViewModel.SubLibraryGenres, "Settings.MergeGenreSpellings", () => vm.MergeGenreSpellings),
            (SettingsViewModel.SubLibraryTools, "Settings.Deezer", () => vm.DeezerEnabled),
        };
        foreach (var (sub, key, read) in cases)
        {
            vm.SelectSettingsSubTabCommand.Execute(sub);
            Pump(300);
            var toggle = Toggle(key);
            Assert.True(toggle.IsEffectivelyVisible, $"{key} not shown on {sub}");
            var before = read();
            toggle.IsChecked = !before;
            Assert.Equal(!before, read());
            toggle.IsChecked = before;
            Assert.Equal(before, read());
        }

        // Hidden: the snoozed list's empty line shows on its sub-tab, and not on Folders.
        var noSnoozed = Texts(view.LibraryTabPanel).First(t => t.Text == Loc.T("Settings.NoSnoozedTracks"));
        Assert.False(noSnoozed.IsEffectivelyVisible);
        vm.SelectSettingsSubTabCommand.Execute(SettingsViewModel.SubLibraryHidden);
        Pump(300);
        Assert.True(noSnoozed.IsEffectivelyVisible);
        Assert.False(Texts(view.LibraryTabPanel).First(t => t.Text == Loc.T("Settings.WatchFolders")).IsEffectivelyVisible);
    }

    [AvaloniaFact]
    public async Task Library_FoldsUnderASwitch_StillOpenAndClose()
    {
        var (view, vm) = await OpenAsync(SettingsViewModel.TabLibrary);
        vm.SelectSettingsSubTabCommand.Execute(SettingsViewModel.SubLibraryGrouping);
        Pump(300);
        var writeTags = view.LibraryTabPanel.GetLogicalDescendants().OfType<CollapsibleContent>().Single(c => c.Name == "AlbumGroupingWriteTagsFold");
        var writeTagsRow = Texts(view.LibraryTabPanel).First(t => t.Text == Loc.T("Settings.AlbumGroupingWriteTags"));
        var ignored = Texts(view.LibraryTabPanel).First(t => t.Text == Loc.T("Settings.IgnoreLeadingWordsInArtistSort"));
        var ignoredFold = ignored.GetLogicalAncestors().OfType<Border>().First(b => b.Classes.Contains("setting-row"))
            .GetLogicalDescendants().OfType<CollapsibleContent>().Single();

        vm.AlbumGroupingEnabled = true;
        vm.IgnoreLeadingWordsInArtistSort = true;
        Pump(600);
        Assert.True(writeTags.IsOpen);
        Assert.True(writeTagsRow.IsEffectivelyVisible);
        Assert.True(ignoredFold.IsOpen && ignoredFold.IsEffectivelyVisible);

        vm.AlbumGroupingEnabled = false;
        vm.IgnoreLeadingWordsInArtistSort = false;
        Pump(600);
        Assert.False(writeTags.IsOpen);
        Assert.False(writeTagsRow.IsEffectivelyVisible);
        Assert.False(ignoredFold.IsOpen);
        Assert.False(ignoredFold.IsEffectivelyVisible);
    }

    /// <summary>A search finds a row in each Library sub-tab; Enter picks that sub-tab, so the row
    /// shows once the search is cleared.</summary>
    [AvaloniaTheory]
    [InlineData("watch folders", SettingsViewModel.SubLibraryFolders, "Settings.WatchFolders")]
    [InlineData("group artists by", SettingsViewModel.SubLibraryGrouping, "Settings.GroupArtistsBy")]
    [InlineData("genre renames", SettingsViewModel.SubLibraryGenres, "Settings.GenreAliases")]
    [InlineData("find duplicates", SettingsViewModel.SubLibraryTools, "Settings.FindDuplicates")]
    [InlineData("removed tracks", SettingsViewModel.SubLibraryHidden, "Settings.RemovedTracks")]
    public async Task Library_SearchFindsTheRow_AndEnterLandsOnItsSubTab(string query, string sub, string key)
    {
        var (view, vm) = await OpenAsync(SettingsViewModel.TabLibrary);
        // Start on another sub-tab than the hit's.
        vm.SelectSubTab(SettingsViewModel.TabLibrary, sub == SettingsViewModel.SubLibraryHidden ? SettingsViewModel.SubLibraryFolders : SettingsViewModel.SubLibraryHidden);
        Pump(100);
        var row = Texts(view.LibraryTabPanel).First(t => t.Text == Loc.T(key));
        Assert.False(row.IsEffectivelyVisible);

        view.SettingsSearchBox.Text = query;
        Pump(60);
        Assert.Equal(SettingsViewModel.TabLibrary, vm.SelectedSettingsTab);
        Assert.True(vm.Sections.Single(s => s.Key == SettingsViewModel.TabLibrary).MatchCount >= 1);
        Assert.True(row.IsEffectivelyVisible, $"'{query}' does not show {key}");

        view.SettingsSearchBox.Focus();
        _window!.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Pump(60);
        Assert.Equal(sub, vm.SelectedSubTab(SettingsViewModel.TabLibrary));

        view.SettingsSearchBox.Text = "";
        Pump(400);
        Assert.True(row.IsEffectivelyVisible, $"{key} not shown after Enter and clearing the search");
    }

    [AvaloniaFact]
    public async Task Library_MediaFoldersLink_LandsOnFolders_WithTheCardShown()
    {
        var (view, vm) = await OpenAsync(SettingsViewModel.TabGeneral);
        vm.SelectSubTab(SettingsViewModel.TabLibrary, SettingsViewModel.SubLibraryHidden);
        vm.RequestMediaFoldersSection();
        Pump(400);
        Assert.Equal(SettingsViewModel.TabLibrary, vm.SelectedSettingsTab);
        Assert.Equal(SettingsViewModel.SubLibraryFolders, vm.SelectedSubTabKey);
        Assert.True(view.FindControl<Button>("AddFolderButton")!.IsEffectivelyVisible);
        Assert.Equal(0, view.SettingsScrollViewer.Offset.Y);
    }

    // ── Advanced ──

    [AvaloniaFact]
    public async Task Advanced_IsOnePage_InFourNamedSections_WithUpdateAutomaticallyMovedInFromAbout()
    {
        var (view, vm) = await OpenAsync(SettingsViewModel.TabAdvanced);
        Assert.False(vm.IsSubTabStripVisible);
        var advanced = view.AdvancedTabPanel;
        var titles = advanced.GetLogicalDescendants().OfType<TextBlock>().Where(t => t.Classes.Contains("section-title")).Select(t => t.Text).ToList();
        Assert.Equal(new[]
        {
            Loc.T("Settings.Section.Storage"), Loc.T("Settings.Sub.Advanced.ProgramsUpdates"), Loc.T("Settings.Sub.Advanced.Developer"),
            Loc.T("Settings.Section.Versions"), Loc.T("Settings.Section.Logs"), Loc.T("Settings.Section.Reset"),
        }, titles);
        AssertInOrder(advanced,
            "Settings.Section.Storage", "Settings.DiskUsage", "Settings.DataFolder", "Settings.SettingsFile",
            "Settings.Sub.Advanced.ProgramsUpdates", "Settings.Ffmpeg", "Settings.IncludePreReleaseUpdates", "Settings.AutoInstallUpdates",
            "Settings.Sub.Advanced.Developer", "Settings.DeveloperMode", "Settings.Section.Versions", "Settings.Section.Logs",
            "Settings.Section.Reset", "Settings.ClearArtworkCache", "Settings.ResetSettings");
        // ffmpeg, pre-release and Update automatically share one card.
        Border CardOf(string key) => Texts(advanced).First(t => t.Text == Loc.T(key)).GetLogicalAncestors().OfType<Border>().First(b => b.Classes.Contains("setting-card"));
        Assert.Same(CardOf("Settings.Ffmpeg"), CardOf("Settings.AutoInstallUpdates"));
        Assert.Same(CardOf("Settings.IncludePreReleaseUpdates"), CardOf("Settings.AutoInstallUpdates"));
        Assert.NotSame(CardOf("Settings.DeveloperMode"), CardOf("Settings.AutoInstallUpdates"));

        // Moved: once in the file, in Advanced, not in About; still bound, and gated as before.
        Assert.Equal(1, Count(view, "Settings.AutoInstallUpdates"));
        Assert.DoesNotContain(Texts(view.AboutTabPanel), t => t.Text == Loc.T("Settings.AutoInstallUpdates"));
        var auto = advanced.GetLogicalDescendants().OfType<LottieToggle>().Single(t => AutomationProperties.GetName(t) == Loc.T("Settings.AutoInstallUpdates"));
        var row = auto.GetLogicalAncestors().OfType<Border>().First(b => b.Classes.Contains("setting-row"));
        Assert.Equal(vm.CanAutoUpdate, row.IsVisible);
        var before = vm.AutoInstallUpdates;
        auto.IsChecked = !before;
        Assert.Equal(!before, vm.AutoInstallUpdates);
        auto.IsChecked = before;
        Assert.Equal(before, vm.AutoInstallUpdates);
    }

    [AvaloniaFact]
    public async Task Advanced_VersionsAndLogs_ShowOnlyWhileDeveloperModeIsOn()
    {
        var (view, vm) = await OpenAsync(SettingsViewModel.TabAdvanced);
        var logs = Texts(view.AdvancedTabPanel).First(t => t.Text == Loc.T("Settings.SessionLogTroubleshootingShare"));
        vm.DeveloperMode = false;
        Pump(600);
        Assert.False(logs.IsEffectivelyVisible);
        vm.DeveloperMode = true;
        Pump(600);
        Assert.True(logs.IsEffectivelyVisible);
        vm.DeveloperMode = false;
        Pump(600);
        Assert.False(logs.IsEffectivelyVisible);
    }

    [AvaloniaFact]
    public async Task Advanced_SearchFindsUpdateAutomatically()
    {
        var (view, vm) = await OpenAsync(SettingsViewModel.TabGeneral);
        view.SettingsSearchBox.Text = "pre-release";
        Pump(60);
        Assert.Equal(SettingsViewModel.TabAdvanced, vm.SelectedSettingsTab);
        Assert.True(Texts(view.AdvancedTabPanel).First(t => t.Text == Loc.T("Settings.IncludePreReleaseUpdates")).IsEffectivelyVisible);
        Assert.Equal(0, vm.Sections.Single(s => s.Key == SettingsViewModel.TabAbout).MatchCount);
    }

    // ── Plugins ──

    [AvaloniaFact]
    public async Task Plugins_IsOnePage_BuiltIn_Official_Community_MakeYourOwn()
    {
        var (view, vm) = await OpenAsync(SettingsViewModel.TabPlugins);
        Assert.False(vm.IsSubTabStripVisible);
        var list = view.FindControl<StackPanel>("PluginsListPage")!;
        var titles = list.GetLogicalDescendants().OfType<TextBlock>().Where(t => t.Classes.Contains("section-title")).Select(t => t.Text).ToList();
        Assert.Equal(new[] { Loc.T("Features.Section"), Loc.T("Plugins.OfficialSection"), Loc.T("Plugins.CommunitySection"), Loc.T("Plugins.Make.Title") }, titles);

        int IndexOf(string name) => list.Children.IndexOf(view.FindControl<Control>(name)!);
        Assert.Equal(0, IndexOf("BuiltInFeaturesSection"));
        Assert.True(IndexOf("BuiltInFeaturesSection") < IndexOf("OfficialPluginsGroup"));
        Assert.True(IndexOf("OfficialPluginsGroup") < IndexOf("CommunityPluginsGroup"));
        Assert.True(IndexOf("CommunityPluginsGroup") < IndexOf("MakePluginTitle"));
        Assert.Equal(IndexOf("MakePluginTitle") + 1, IndexOf("MakePluginCard"));

        // The search and its actions open the Official section, under its title, above its cards.
        var official = view.FindControl<StackPanel>("OfficialPluginsGroup")!;
        var header = view.FindControl<Grid>("PluginsHeader")!;
        Assert.Same(official, header.Parent);
        Assert.True(official.Children.IndexOf(header) < official.Children.IndexOf(view.FindControl<StackPanel>("OfficialPluginsSection")!));
        foreach (var name in new[] { "PluginSearchBox", "InstallPluginFromFileButton", "OpenPluginsFolderButton", "RefreshPluginsButton" })
            Assert.Contains(official, view.FindControl<Control>(name)!.GetLogicalAncestors());

        // The Community switch sits in its section, above the section's cards.
        var community = view.FindControl<StackPanel>("CommunityPluginsGroup")!;
        var trust = view.FindControl<Border>("CommunityPluginsCard")!;
        Assert.Same(community, trust.Parent);
        Assert.True(community.Children.IndexOf(trust) < community.Children.IndexOf(view.FindControl<StackPanel>("CommunityPluginsSection")!));
        Assert.Contains(Loc.T("Plugins.Make.Line"), view.FindControl<Border>("MakePluginCard")!.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text));
    }

    [AvaloniaFact]
    public async Task Plugins_CommunitySwitchOff_TheSectionAndItsSwitchStay_FindableAndUsable()
    {
        var (view, vm) = await OpenAsync(SettingsViewModel.TabPlugins);
        Assert.False(vm.CommunityPluginsEnabled);
        var toggle = view.FindControl<LottieToggle>("CommunityPluginsToggle")!;
        var title = view.FindControl<StackPanel>("CommunityPluginsGroup")!.GetLogicalDescendants().OfType<TextBlock>()
            .First(t => t.Classes.Contains("section-title"));
        Assert.True(toggle.IsEffectivelyVisible && toggle.IsEnabled);
        Assert.True(title.IsEffectivelyVisible);
        Assert.False(view.FindControl<StackPanel>("CommunityPluginsSection")!.IsVisible); // the cards stay hidden while off

        // The Settings search finds the switch from another tab.
        vm.SelectedSettingsTab = SettingsViewModel.TabGeneral;
        Pump(100);
        view.SettingsSearchBox.Text = Loc.T("Plugins.CommunityLine");
        Pump(60);
        Assert.Equal(SettingsViewModel.TabPlugins, vm.SelectedSettingsTab);
        Assert.Equal(1, vm.Sections.Single(s => s.Key == SettingsViewModel.TabPlugins).MatchCount);
        Assert.True(toggle.IsEffectivelyVisible);
        view.SettingsSearchBox.Text = "";
        Pump(60);
    }

    [AvaloniaFact]
    public async Task Plugins_APluginSearchThatMissesOfficial_KeepsTheSearchBox()
    {
        var (view, vm) = await OpenAsync(SettingsViewModel.TabPlugins);
        var box = view.FindControl<TextBox>("PluginSearchBox")!;
        box.Text = "zzzz-no-such-plugin";
        Pump(60);
        Assert.Empty(vm.OfficialCards);
        Assert.False(view.FindControl<StackPanel>("OfficialPluginsSection")!.IsVisible);
        Assert.True(box.IsEffectivelyVisible);
        Assert.True(view.FindControl<Button>("InstallPluginFromFileButton")!.IsEffectivelyVisible);
        box.Text = "";
        Pump(60);
        Assert.True(view.FindControl<StackPanel>("OfficialPluginsSection")!.IsVisible);
    }

    // ── Narrow pane: nothing sticks out of its card ──

    [AvaloniaTheory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    public async Task NarrowPane_NothingSticksOutOfItsCard_OnEveryLibrarySubTab_Advanced_AndPlugins(double scaling)
    {
        var (view, vm) = await OpenAsync(SettingsViewModel.TabLibrary, width: 732, height: 900, scaling: scaling);
        vm.AlbumGroupingEnabled = true;
        vm.IgnoreLeadingWordsInArtistSort = true;
        vm.HideSmallArtists = true;
        vm.DeveloperMode = true;
        var offenders = new List<string>();
        // The row a control is in, named by the row's first text.
        static string RowOf(Control c) =>
            c.GetVisualAncestors().OfType<Border>().FirstOrDefault(b => b.Classes.Contains("setting-row")) is { } row
                ? row.GetLogicalDescendants().OfType<TextBlock>().FirstOrDefault(t => !string.IsNullOrEmpty(t.Text))?.Text ?? "?"
                : "-";
        void Check(string where, Control panel)
        {
            Pump(600);
            Assert.True(panel.IsEffectivelyVisible, where);
            foreach (var card in panel.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("setting-card") && b.IsEffectivelyVisible))
            {
                var cardRect = new Rect(card.Bounds.Size);
                // A text box's own text and placeholder scroll inside it (clipped): not on the card.
                foreach (var c in card.GetVisualDescendants().OfType<Control>().Where(c => c.IsEffectivelyVisible && c.Bounds.Width > 0
                             && !c.GetVisualAncestors().OfType<Viewbox>().Any() && !c.GetVisualAncestors().TakeWhile(a => !ReferenceEquals(a, card)).OfType<Avalonia.Controls.Presenters.ScrollContentPresenter>().Any()))
                {
                    var origin = c.TranslatePoint(default, card);
                    if (origin is null) continue;
                    var r = new Rect(origin.Value, c.Bounds.Size);
                    if (r.Right > cardRect.Right + 0.5 || r.X < -0.5)
                        offenders.Add($"{where}: [{RowOf(c)}] {c.GetType().Name} '{c.Name}' {(c as TextBlock)?.Text} x={r.X:0.#} right={r.Right:0.#} card={cardRect.Right:0.#} in "
                            + string.Join(" < ", c.GetVisualAncestors().TakeWhile(a => !ReferenceEquals(a, card)).OfType<Control>().Take(8)
                                .Select(a => $"{a.GetType().Name}{(a.Classes.Count > 0 ? "." + string.Join(".", a.Classes) : "")} w={a.Bounds.Width:0}")));
                    if (c is TextBlock { Text.Length: > 10 } t && t.Bounds.Width < 60)
                        offenders.Add($"{where}: squeezed TextBlock '{t.Text}' w={t.Bounds.Width:0.#}");
                }
            }
        }
        foreach (var page in view.SubTabPagesForTests(SettingsViewModel.TabLibrary))
        {
            vm.SelectSettingsSubTabCommand.Execute(page.SubTab);
            Check("Library/" + page.SubTab, page);
        }
        vm.SelectedSettingsTab = SettingsViewModel.TabAdvanced;
        Check("Advanced", view.AdvancedTabPanel);
        vm.SelectedSettingsTab = SettingsViewModel.TabPlugins;
        Check("Plugins", view.FindControl<StackPanel>("PluginsListPage")!);
        // Two rows that already ran past their card at this width before layout B (their rows are
        // unchanged; reported to the lead, not restyled here): a chip of Keep these names together
        // whose name is wider than the row (its remove button falls off the card), and the Logs
        // row's three buttons. Anything else is new.
        var known = new[] { Loc.T("Settings.KeepNamesTogether"), Loc.T("Settings.SessionLogTroubleshootingShare") };
        var fresh = offenders.Where(o => !known.Any(k => o.Contains($"[{k}]"))).Distinct().ToList();
        Assert.True(fresh.Count == 0, string.Join("\n", fresh.Take(40)));
    }
}
