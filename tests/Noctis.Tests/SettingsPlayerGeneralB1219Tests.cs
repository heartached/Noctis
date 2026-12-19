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
/// Settings layout B (owner 12-19) on Player and General (G:/NoctisWT/SETTINGS_B_LAYOUT.md).
/// Player: six sub-tabs (Buttons with four small headings and a note line, Player island,
/// Playback, Queue, Mini player, Cover Flow); Albums View / Carousel case / Glow went to Pages and
/// Now Playing Artwork / Disc Scratching to Lyrics. General: one page in four named sections, Start
/// page in Basics, the two taskbar switches moved in from Appearance at the end of Startup and window.
/// </summary>
public class SettingsPlayerGeneralB1219Tests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
    private Window? _window;

    public void Dispose()
    {
        _window?.Close();
        try { Directory.Delete(_root, true); } catch { }
    }

    private async Task<(SettingsView View, SettingsViewModel Vm)> OpenAsync(double width = 1100, double height = 800, string? tab = null, double scaling = 1)
    {
        _window?.Close();
        AddToPlaylistDialogTests.EnsureAppStyles(); // the icons the pickers' templates use
        var vm = new SettingsViewModel(new PersistenceService(_root), new FakeLibraryService(), new NoPlays());
        await vm.LoadAsync();
        if (tab is not null) vm.SelectedSettingsTab = tab;
        var view = new SettingsView { DataContext = vm };
        _window = new Window { Width = width, Height = height, Content = view };
        // Before Show, as a window opened on a 125% monitor (Avalonia.Headless).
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
        view.SubTabPagesForTests(SettingsViewModel.TabPlayer).Single(p => p.SubTab == key);

    /// <summary>The texts of <paramref name="keys"/> found in <paramref name="root"/>, in the order they appear.</summary>
    private static string[] TitlesIn(ILogical root, params string[] keys)
    {
        var texts = keys.Select(k => Loc.T(k)).ToHashSet();
        return root.GetLogicalDescendants().OfType<TextBlock>()
            .Where(t => t.Text is { } s && texts.Contains(s) && !t.Classes.Contains("subtab-title"))
            .Select(t => t.Text!).Distinct().ToArray();
    }

    private static string[] T(params string[] keys) => keys.Select(k => Loc.T(k)).ToArray();

    /// <summary>The 15 px row titles of a container, in order (as the Audio test reads them).</summary>
    private static string[] RowTitles(ILogical root) => root.GetLogicalDescendants().OfType<TextBlock>()
        .Where(t => t.FontSize is 15 && !t.Classes.Contains("subtab-title")).Select(t => t.Text!).ToArray();

    private static readonly string[] PlaybackButtons =
    {
        "Settings.StopButton", "Settings.StopOnlyInExclusive", "Settings.RepeatButton", "Settings.Shuffle",
        "Settings.SkipBackForward", "Settings.PlaybackSpeed", "Settings.SleepTimer", "Settings.SleepTimerFadeOut",
    };
    private static readonly string[] ThisSongButtons =
        { "Settings.FavoriteButton", "Settings.QuickPlaylistButton", "Settings.TrashButton", "Settings.TrashFolder", "Settings.ChaptersButton" };
    private static readonly string[] OpenButtons = { "Settings.LyricsButton", "Settings.MiniPlayerButton", "Settings.EqualizerButton" };
    private static readonly string[] ShowButtons = { "Settings.PlaybackTime", "Settings.InlineVolumeSlider", "Settings.IdleQueuePill" };

    // ── Player ──

    [AvaloniaFact]
    public async Task Player_HasSixSubTabs_OnAStrip_InTheLayoutOrder()
    {
        var (view, vm) = await OpenAsync(tab: SettingsViewModel.TabPlayer);
        var keys = new[]
        {
            SettingsViewModel.SubPlayerButtons, SettingsViewModel.SubPlayerIsland, SettingsViewModel.SubPlayerPlayback,
            SettingsViewModel.SubPlayerQueue, SettingsViewModel.SubPlayerMini, SettingsViewModel.SubPlayerCoverFlow,
        };
        Assert.True(vm.IsSubTabStripVisible);
        Assert.Equal(keys, view.SubTabPagesForTests(SettingsViewModel.TabPlayer).Select(p => p.SubTab));
        Assert.Equal(new[] { "Buttons", "Island", "Playback", "Queue", "Mini", "Cover Flow" },
            view.SubTabStripForTests!.Children.OfType<RadioButton>().Select(r => ((TextBlock)r.Content!).Text));
        // Every container sits directly in the panel: nothing of the tab is left outside them.
        Assert.All(view.PlayerTabPanel.Children, c => Assert.IsType<SettingsSubTabPage>(c));
        // Only the first shows until another is picked.
        Assert.Equal(new[] { true, false, false, false, false, false },
            view.SubTabPagesForTests(SettingsViewModel.TabPlayer).Select(p => p.IsVisible));
    }

    [AvaloniaFact]
    public async Task Player_Buttons_NoteLine_ThenFourHeadings_EachOverItsButtons()
    {
        var (view, _) = await OpenAsync(tab: SettingsViewModel.TabPlayer);
        var buttons = Page(view, SettingsViewModel.SubPlayerButtons);
        var card = Assert.Single(buttons.Children.OfType<Border>());
        var parts = ((StackPanel)card.Child!).Children;

        Assert.Equal(9, parts.Count);
        var note = Assert.IsType<TextBlock>(parts[0]);
        Assert.Contains("card-note", note.Classes);
        Assert.Equal("Picks the buttons the player island shows.", note.Text);

        var groups = new[]
        {
            ("PLAYBACK", PlaybackButtons), ("THIS SONG", ThisSongButtons), ("OPEN", OpenButtons), ("SHOW", ShowButtons),
        };
        var all = PlaybackButtons.Concat(ThisSongButtons).Concat(OpenButtons).Concat(ShowButtons).ToArray();
        for (var g = 0; g < groups.Length; g++)
        {
            var heading = Assert.IsType<TextBlock>(parts[1 + 2 * g]);
            Assert.Contains("card-heading", heading.Classes);
            Assert.Equal(groups[g].Item1, heading.Text);
            var row = Assert.IsType<Border>(parts[2 + 2 * g]);
            Assert.True(row.Classes.Contains("setting-row") && row.Classes.Contains("first")); // no hairline under a heading
            Assert.Equal(T(groups[g].Item2), TitlesIn(row, all));
        }
    }

    [AvaloniaFact]
    public async Task Player_OtherSubTabs_HoldTheLayoutRows_InOrder()
    {
        var (view, _) = await OpenAsync(tab: SettingsViewModel.TabPlayer);
        Assert.Equal(T("Settings.ArtworkClick", "Settings.ShowPlaySource", "Settings.TitleOpensPlaySource", "Settings.WaveformSeekBar", "Settings.PlayerIslandWidth"),
            RowTitles(Page(view, SettingsViewModel.SubPlayerIsland)));
        Assert.Equal(T("Settings.PlayerIslandWidth", "Settings.SpreadControls"),
            TitlesIn(Page(view, SettingsViewModel.SubPlayerIsland), "Settings.PlayerIslandWidth", "Settings.SpreadControls"));
        Assert.Equal(T("Settings.PlayCountAfter", "Settings.Autoplay", "Settings.KeepShuffleOn", "Settings.PreviousRestartsSong", "Settings.ExplicitContent"),
            RowTitles(Page(view, SettingsViewModel.SubPlayerPlayback)));
        Assert.Equal(T("Settings.QueueRows", "Settings.QueueWidth", "Settings.KeepPlayedInQueue", "Settings.MissingSongs"),
            RowTitles(Page(view, SettingsViewModel.SubPlayerQueue)));
        Assert.Equal(T("Settings.MiniPlayerDesign", "Settings.MiniPlayerWindow", "Settings.MiniPlayerOpacity", "Settings.MiniPlayerFrostedBackground", "Settings.MiniPlayerScaleControls"),
            RowTitles(Page(view, SettingsViewModel.SubPlayerMini)));
        Assert.Equal(T("Settings.CoverFlowLayout"), RowTitles(Page(view, SettingsViewModel.SubPlayerCoverFlow)));
        // The Mini player card keeps its name (code and tests find it by it).
        Assert.Same(view.FindControl<Border>("MiniPlayerSectionCard"),
            Page(view, SettingsViewModel.SubPlayerMini).Children.OfType<Border>().Single());
    }

    [AvaloniaFact]
    public async Task Player_RowsMovedOut_AreNoLongerOnIt()
    {
        var (view, _) = await OpenAsync(tab: SettingsViewModel.TabPlayer);
        // Albums View, Carousel case, Glow (to Pages); Now Playing Artwork, Disc Scratching (to Lyrics).
        Assert.Empty(TitlesIn(view.PlayerTabPanel, "Settings.AlbumsView", "Settings.CarouselCase", "Settings.CarouselGlow",
            "Settings.NowPlayingArtwork", "Settings.DiscScratching"));
    }

    [AvaloniaFact]
    public async Task Player_MiniSubTab_FollowsTheMiniPlayerFeature_AndThePickFallsBack()
    {
        var (view, vm) = await OpenAsync(tab: SettingsViewModel.TabPlayer);
        string?[] Labels() => view.SubTabStripForTests!.Children.OfType<RadioButton>().Select(r => ((TextBlock)r.Content!).Text).ToArray();
        vm.SelectSubTab(SettingsViewModel.TabPlayer, SettingsViewModel.SubPlayerMini);
        Pump(30);
        Assert.True(Page(view, SettingsViewModel.SubPlayerMini).IsVisible);

        vm.MiniPlayerEnabled = false;
        Pump(30);
        Assert.Equal(new[] { "Buttons", "Island", "Playback", "Queue", "Cover Flow" }, Labels());
        Assert.Equal(SettingsViewModel.SubPlayerButtons, vm.SelectedSubTabKey);
        Assert.True(Page(view, SettingsViewModel.SubPlayerButtons).IsVisible);
        Assert.False(Page(view, SettingsViewModel.SubPlayerMini).IsVisible);
        Assert.True(view.SubTabStripForTests!.Children.OfType<RadioButton>().First().IsChecked);
        // A search never shows the empty Mini player title (its card is gated off).
        view.SettingsSearchBox.Text = "mini player opacity";
        Pump(30);
        Assert.False(view.FindControl<TextBlock>("MiniPlayerSectionTitle")!.IsEffectivelyVisible);
        view.SettingsSearchBox.Text = "";
        Pump(30);

        // Turned on from another tab (Plugins): back on the strip the next time Player shows.
        vm.SelectedSettingsTab = SettingsViewModel.TabPlugins;
        Pump(30);
        vm.MiniPlayerEnabled = true;
        vm.SelectedSettingsTab = SettingsViewModel.TabPlayer;
        Pump(30);
        Assert.Equal(new[] { "Buttons", "Island", "Playback", "Queue", "Mini", "Cover Flow" }, Labels());
        vm.SelectSubTab(SettingsViewModel.TabPlayer, SettingsViewModel.SubPlayerMini);
        Pump(30);
        Assert.True(view.FindControl<Border>("MiniPlayerSectionCard")!.IsEffectivelyVisible);
    }

    [AvaloniaFact]
    public async Task Player_FoldsUnderASwitch_StillOpenAndClose()
    {
        var (view, vm) = await OpenAsync(tab: SettingsViewModel.TabPlayer);
        var buttons = Page(view, SettingsViewModel.SubPlayerButtons);
        foreach (var (title, read) in new (string, Func<bool>)[]
                 {
                     ("Settings.StopButton", () => vm.PlaybackBarShowStop),
                     ("Settings.SkipBackForward", () => vm.PlaybackBarShowSkipButtons),
                     ("Settings.QuickPlaylistButton", () => vm.PlaybackBarShowQuickPlaylist),
                     ("Settings.TrashButton", () => vm.PlaybackBarShowTrash),
                 })
        {
            var toggle = buttons.GetLogicalDescendants().OfType<LottieToggle>().Single(t => AutomationProperties.GetName(t) == Loc.T(title));
            // The fold is the CollapsibleContent next to the switch's grid, in the same wrapper.
            var fold = ((Panel)((Control)toggle.Parent!).Parent!).Children.OfType<CollapsibleContent>().First();
            var before = toggle.IsChecked;
            toggle.IsChecked = !before;
            Pump(20);
            Assert.Equal(!before, read());
            Assert.Equal(!before, fold.IsOpen);
            toggle.IsChecked = before;
            Pump(20);
            Assert.Equal(before, read());
            Assert.Equal(before, fold.IsOpen);
        }
    }

    [AvaloniaFact]
    public async Task Player_Search_FindsARowInEverySubTab_AndEnterLandsOnIt()
    {
        var (view, vm) = await OpenAsync(tab: SettingsViewModel.TabPlayer);
        foreach (var (query, key, title) in new[]
                 {
                     ("sleep timer fade out", SettingsViewModel.SubPlayerButtons, "Settings.SleepTimerFadeOut"),
                     ("spread controls", SettingsViewModel.SubPlayerIsland, "Settings.SpreadControls"),
                     ("previous restarts the song", SettingsViewModel.SubPlayerPlayback, "Settings.PreviousRestartsSong"),
                     ("missing songs", SettingsViewModel.SubPlayerQueue, "Settings.MissingSongs"),
                     ("scale controls with window size", SettingsViewModel.SubPlayerMini, "Settings.MiniPlayerScaleControls"),
                     ("cover flow layout", SettingsViewModel.SubPlayerCoverFlow, "Settings.CoverFlowLayout"),
                 })
        {
            // Start from another sub-tab, so the landing is the search's doing.
            vm.SelectSubTab(SettingsViewModel.TabPlayer, key == SettingsViewModel.SubPlayerQueue ? SettingsViewModel.SubPlayerButtons : SettingsViewModel.SubPlayerQueue);
            view.SettingsSearchBox.Text = query;
            Pump(30);
            Assert.Equal(SettingsViewModel.TabPlayer, vm.SelectedSettingsTab);
            Assert.True(vm.Sections.Single(s => s.Key == SettingsViewModel.TabPlayer).MatchCount >= 1, query);
            var row = view.PlayerTabPanel.GetLogicalDescendants().OfType<TextBlock>().First(t => t.Text == Loc.T(title));
            Assert.True(row.IsEffectivelyVisible, query);

            view.SettingsSearchBox.Focus();
            _window!.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Pump(30);
            Assert.Equal(key, vm.SelectedSubTab(SettingsViewModel.TabPlayer));
            view.SettingsSearchBox.Text = "";
            Pump(30);
            Assert.True(Page(view, key).IsVisible, query);
            Assert.True(row.IsEffectivelyVisible, query);
        }
    }

    [AvaloniaFact]
    public async Task Player_QuickPlaylistLink_LandsOnButtons()
    {
        var (view, vm) = await OpenAsync(tab: SettingsViewModel.TabPlayer);
        vm.SelectSubTab(SettingsViewModel.TabPlayer, SettingsViewModel.SubPlayerQueue);
        vm.SelectedSettingsTab = SettingsViewModel.TabGeneral;
        Pump(30);
        // MainWindowViewModel's island link (SettingsSubTabs1219Tests checks it names this sub-tab).
        vm.ShowSettingsTab(SettingsViewModel.TabPlayer, SettingsViewModel.SubPlayerButtons);
        Pump(400);
        Assert.Equal(SettingsViewModel.SubPlayerButtons, vm.SelectedSubTabKey);
        var quick = Page(view, SettingsViewModel.SubPlayerButtons).GetLogicalDescendants().OfType<LottieToggle>()
            .Single(t => AutomationProperties.GetName(t) == Loc.T("Settings.QuickPlaylistButton"));
        Assert.True(quick.IsEffectivelyVisible);
    }

    // ── General ──

    [AvaloniaFact]
    public async Task General_IsOnePage_InFourNamedSections_WithTheLayoutRows()
    {
        var (view, vm) = await OpenAsync(tab: SettingsViewModel.TabGeneral);
        Assert.False(vm.HasSubTabStrip(SettingsViewModel.TabGeneral));
        Assert.False(view.SubTabStripHost.IsVisible);
        Assert.Empty(view.GeneralTabPanel.GetLogicalDescendants().OfType<SettingsSubTabPage>());

        var children = view.GeneralTabPanel.Children;
        var titles = children.OfType<TextBlock>().Where(t => t.Classes.Contains("section-title")).ToList();
        Assert.Equal(T("Settings.Sub.General.Basics", "Settings.Section.StartupWindow", "Settings.Section.Sidebar", "Settings.Section.Files"),
            titles.Select(t => t.Text));
        Assert.All(titles, t => Assert.True(t.IsEffectivelyVisible));

        var sections = new[]
        {
            new[] { "Settings.Language.Title", "Settings.SidebarStartPage" },
            new[]
            {
                "Settings.StartupWindowBehaviour", "Settings.OpenNoctisWhenComputer", "Settings.StartMinimizedTray", "Settings.OpenInFullScreen",
                "Settings.RestoreLastPlayedTrack", "Settings.MinimizeTray", "Settings.CloseTray", "Settings.SongProgressTaskbar", "Settings.MediaControlsTaskbar",
            },
            new[]
            {
                "Settings.KeepSidebarExpanded", "Settings.HoverExpandSidebar", "Settings.HideSidebarUntilHover", "Settings.SidebarPages",
                "Settings.NewPlaylistPosition", "Settings.RemoveEmptyFolders",
            },
            new[] { "Settings.OpenAudioFilesNoctis", "Settings.OpenFile" },
        };
        var all = sections.SelectMany(s => s).ToArray();
        for (var i = 0; i < titles.Count; i++)
        {
            // The card right under each title holds that section's rows, in order, and no other.
            var card = (Border)children[children.IndexOf(titles[i]) + 1];
            Assert.Contains("group-card", card.Classes);
            Assert.Equal(T(sections[i]), TitlesIn(card, all));
        }
        Assert.Equal(4, children.OfType<Border>().Count());
    }

    [AvaloniaFact]
    public async Task General_TaskbarRows_MovedIn_AreBound()
    {
        var (view, vm) = await OpenAsync(tab: SettingsViewModel.TabGeneral);
        foreach (var (title, read) in new (string, Func<bool>)[]
                 {
                     ("Settings.SongProgressTaskbar", () => vm.TaskbarProgressEnabled),
                     ("Settings.MediaControlsTaskbar", () => vm.TaskbarMediaControlsEnabled),
                 })
        {
            var toggle = view.GeneralTabPanel.GetLogicalDescendants().OfType<LottieToggle>().Single(t => AutomationProperties.GetName(t) == Loc.T(title));
            // Windows-only, as in Appearance: the row follows the platform gate.
            var row = toggle.GetLogicalAncestors().OfType<Border>().First(b => b.Classes.Contains("setting-row"));
            Assert.Equal(vm.IsTaskbarProgressSupported, row.IsVisible);
            var before = read();
            Assert.Equal(before, toggle.IsChecked);
            toggle.IsChecked = !before;
            Assert.Equal(!before, read());
            toggle.IsChecked = before;
            Assert.Equal(before, read());
        }
    }

    [AvaloniaFact]
    public async Task General_Search_FindsTheMovedRows_AndEnterStaysOnGeneral()
    {
        // From a tab without the words: the search goes to the first tab with hits (General).
        var (view, vm) = await OpenAsync(tab: SettingsViewModel.TabStatistics);
        view.SettingsSearchBox.Text = "start page";
        Pump(30);
        Assert.Equal(SettingsViewModel.TabGeneral, vm.SelectedSettingsTab);
        view.SettingsSearchBox.Focus();
        _window!.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Pump(30);
        Assert.Equal(SettingsViewModel.TabGeneral, vm.SelectedSettingsTab);
        Assert.True(view.FindControl<ComboBox>("SidebarStartPageCombo")!.IsEffectivelyVisible);

        view.SettingsSearchBox.Text = "restore last played track";
        Pump(30);
        Assert.Equal(SettingsViewModel.TabGeneral, vm.SelectedSettingsTab);
        Assert.True(view.GeneralTabPanel.GetLogicalDescendants().OfType<TextBlock>()
            .First(t => t.Text == Loc.T("Settings.RestoreLastPlayedTrack")).IsEffectivelyVisible);
        view.SettingsSearchBox.Text = "";
        Pump(30);
    }

    // ── Fit ──

    /// <summary>At the smallest window (a 732 px sheet), at 100% and 125% scaling, nothing in a
    /// Player sub-tab or a General section reaches past the right edge of its card.</summary>
    [AvaloniaFact]
    public async Task NothingSticksOutOfItsCard_AtTheMinimumWidth()
    {
        var problems = new List<string>();
        var checkedCards = 0;
        const double width = 732;
        foreach (var scale in new[] { 1.0, 1.25 })
        {
            var (view, vm) = await OpenAsync(width: width, height: 600, tab: SettingsViewModel.TabGeneral, scaling: scale);
            void Check(Control panel, string where)
            {
                _window!.UpdateLayout();
                foreach (var card in panel.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("setting-card") && b.IsEffectivelyVisible))
                {
                    checkedCards++;
                    foreach (var c in card.GetVisualDescendants().OfType<Control>().Where(c => c.IsEffectivelyVisible && c.Bounds.Width > 0))
                    {
                        if (c.TranslatePoint(new Point(c.Bounds.Width, 0), card) is not { } right) continue;
                        if (right.X > card.Bounds.Width + 0.5)
                            problems.Add($"{scale:P0} {where}: {c.GetType().Name} '{(c as TextBlock)?.Text ?? AutomationProperties.GetName(c)}' ends at {right.X:0.0} of {card.Bounds.Width:0.0}");
                    }
                }
            }
            Check(view.GeneralTabPanel, "General");
            vm.SelectedSettingsTab = SettingsViewModel.TabPlayer;
            Pump(30);
            foreach (var sub in vm.SubTabsOf(SettingsViewModel.TabPlayer))
            {
                vm.SelectSubTab(SettingsViewModel.TabPlayer, sub.Key);
                Pump(30);
                Check(Page(view, sub.Key), "Player " + sub.Key);
            }
        }
        Assert.True(checkedCards >= 2 * 10, $"only {checkedCards} cards checked");
        Assert.True(problems.Count == 0, string.Join('\n', problems.Distinct()));
    }

    private sealed class NoPlays : IPlayHistoryService
    {
        public IReadOnlyList<PlayHistoryEvent> Events => Array.Empty<PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }
}
