using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Settings layout B (owner 12-19): sub-tabs inside a long tab. A strip under the page title picks
/// which SettingsSubTabPage of the tab shows; a search shows every one under its own title; the
/// pick is remembered per tab; deep links land on the sub-tab that holds their row. Audio is the
/// first tab converted (Transitions, Volume, Output, Equalizer); Pages is the new tab.
/// </summary>
[Collection("Localization")]
public class SettingsSubTabs1219Tests : IDisposable
{
    private static readonly string[] Cultures = { "en", "ar", "de", "es", "fa", "fr", "ja", "ko", "nl", "ru", "tr", "zh-Hans", "zh-Hant" };

    private readonly ITestOutputHelper _o;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
    private Window? _window;

    public SettingsSubTabs1219Tests(ITestOutputHelper o) => _o = o;

    public void Dispose()
    {
        _window?.Close();
        try { Directory.Delete(_root, true); } catch { }
    }

    private async Task<(SettingsView View, SettingsViewModel Vm)> OpenAsync(double width = 1100, double height = 800, string? tab = null)
    {
        AddToPlaylistDialogTests.EnsureAppStyles(); // the icons the pickers' templates use
        var vm = new SettingsViewModel(new PersistenceService(_root), new FakeLibraryService(), new NoPlays());
        await vm.LoadAsync();
        if (tab is not null) vm.SelectedSettingsTab = tab;
        var view = new SettingsView { DataContext = vm };
        _window = new Window { Width = width, Height = height, Content = view };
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

    private static SettingsSubTabPage Page(SettingsView view, string tab, string key) =>
        view.SubTabPagesForTests(tab).Single(p => p.SubTab == key);

    private static TextBlock TitleOf(SettingsSubTabPage page) =>
        page.Children.OfType<TextBlock>().First(t => t.Classes.Contains("subtab-title"));

    /// <summary>The row whose title TextBlock reads <paramref name="text"/>, found in <paramref name="root"/>.</summary>
    private static TextBlock Row(Control root, string text) =>
        root.GetLogicalDescendants().OfType<TextBlock>().First(t => t.Text == text && !t.Classes.Contains("subtab-title"));

    private static List<RadioButton> Segments(SlidingPillStrip strip) => strip.Children.OfType<RadioButton>().ToList();

    // ── The strip ──

    [AvaloniaFact]
    public async Task Strip_ShowsOnATabWithSubTabs_NotOnOthers_NorDuringASearch()
    {
        var (view, vm) = await OpenAsync(tab: SettingsViewModel.TabAudio);

        Assert.True(vm.IsSubTabStripVisible);
        Assert.True(view.SubTabStripHost.IsEffectivelyVisible);
        var strip = Assert.IsType<SlidingPillStrip>(view.SubTabStripForTests);
        Assert.Equal(new[] { "Transitions", "Volume", "Output", "Equalizer" },
            Segments(strip).Select(s => ((TextBlock)s.Content!).Text));
        Assert.Equal(new[] { true, false, false, false }, Segments(strip).Select(s => s.IsChecked == true));

        vm.SelectedSettingsTab = SettingsViewModel.TabGeneral;
        Pump(20);
        Assert.False(vm.IsSubTabStripVisible);
        Assert.False(view.SubTabStripHost.IsVisible);

        vm.SelectedSettingsTab = SettingsViewModel.TabPages;
        Pump(20);
        Assert.True(view.SubTabStripHost.IsVisible);
        Assert.Equal(5, Segments(view.SubTabStripForTests!).Count);

        vm.SelectedSettingsTab = SettingsViewModel.TabAudio;
        view.SettingsSearchBox.Text = "gapless";
        Pump(20);
        Assert.False(vm.IsSubTabStripVisible);
        Assert.False(view.SubTabStripHost.IsVisible);

        view.SettingsSearchBox.Text = "";
        Pump(20);
        Assert.True(view.SubTabStripHost.IsVisible);
    }

    [AvaloniaFact]
    public async Task PickingASubTab_ShowsOnlyItsCards_AndScrollsToTheTop()
    {
        var (view, vm) = await OpenAsync(height: 500, tab: SettingsViewModel.TabAudio);
        var audio = view.AudioTabPanel;
        Assert.True(Row(audio, "Gapless Playback").IsEffectivelyVisible);
        Assert.False(Row(audio, "Sound Check").IsEffectivelyVisible);
        Assert.False(Row(audio, "Output Device").IsEffectivelyVisible);
        Assert.False(Row(audio, "Equalizer").IsEffectivelyVisible);

        view.SettingsScrollViewer.Offset = new Vector(0, 200);
        Pump(20);
        Assert.True(view.SettingsScrollViewer.Offset.Y > 0, "the page did not scroll: the test proves nothing");

        // The strip's own segment, clicked as a user does (its command).
        var volume = Segments(view.SubTabStripForTests!)[1];
        volume.Command!.Execute(volume.CommandParameter);
        Pump(400);

        Assert.Equal(SettingsViewModel.SubAudioVolume, vm.SelectedSubTabKey);
        Assert.Equal(new[] { false, true, false, false }, view.SubTabPagesForTests(SettingsViewModel.TabAudio).Select(p => p.IsVisible));
        Assert.True(Row(audio, "Sound Check").IsEffectivelyVisible);
        Assert.True(Row(audio, "ReplayGain").IsEffectivelyVisible);
        Assert.False(Row(audio, "Gapless Playback").IsEffectivelyVisible);
        Assert.Equal(0, view.SettingsScrollViewer.Offset.Y);
        // Its title is the strip's job: not shown over the cards.
        Assert.False(TitleOf(Page(view, SettingsViewModel.TabAudio, SettingsViewModel.SubAudioVolume)).IsEffectivelyVisible);
        Assert.True(volume.IsChecked);
        // The glide ended at rest.
        var page = Page(view, SettingsViewModel.TabAudio, SettingsViewModel.SubAudioVolume);
        Assert.Equal(1, page.Opacity, 3);
    }

    [AvaloniaFact]
    public async Task PickingASubTab_GlidesItsCardsIn_LikeATabSwitch()
    {
        var keep = SettingsView.WarmUpEnabled;
        SettingsView.WarmUpEnabled = false;
        try
        {
            var (view, vm) = await OpenAsync(tab: SettingsViewModel.TabAudio);
            vm.SelectSubTab(SettingsViewModel.TabAudio, SettingsViewModel.SubAudioOutput);
            var output = Page(view, SettingsViewModel.TabAudio, SettingsViewModel.SubAudioOutput);
            // Further right on the strip: from below, faded out, before its first layout.
            Assert.Equal(0, output.Opacity);
            Assert.Equal(SettingsView.PageEnterOffset, output.RenderTransform!.Value.M32, 3);
            Pump(400);
            Assert.Equal(1, output.Opacity, 3);
            Assert.Equal(0, output.RenderTransform!.Value.M32, 3);

            // Further left: from above.
            vm.SelectSubTab(SettingsViewModel.TabAudio, SettingsViewModel.SubAudioTransitions);
            var transitions = Page(view, SettingsViewModel.TabAudio, SettingsViewModel.SubAudioTransitions);
            Assert.Equal(-SettingsView.PageEnterOffset, transitions.RenderTransform!.Value.M32, 3);
            Pump(400);
            Assert.Equal(1, transitions.Opacity, 3);
        }
        finally
        {
            SettingsView.WarmUpEnabled = keep;
        }
    }

    [AvaloniaFact]
    public async Task ThePick_IsRememberedPerTab_AndStartsOnTheFirst()
    {
        var (view, vm) = await OpenAsync(tab: SettingsViewModel.TabAudio);
        Assert.Equal(SettingsViewModel.SubAudioTransitions, vm.SelectedSubTabKey);
        vm.SelectSettingsSubTabCommand.Execute(SettingsViewModel.SubAudioEqualizer);

        vm.SelectedSettingsTab = SettingsViewModel.TabPages;
        Pump(20);
        Assert.Equal(SettingsViewModel.SubPagesHome, vm.SelectedSubTabKey);
        vm.SelectSettingsSubTabCommand.Execute(SettingsViewModel.SubPagesArtistPage);

        vm.SelectedSettingsTab = SettingsViewModel.TabGeneral;
        Pump(20);
        Assert.Null(vm.SelectedSubTabKey);

        vm.SelectedSettingsTab = SettingsViewModel.TabAudio;
        Pump(20);
        Assert.Equal(SettingsViewModel.SubAudioEqualizer, vm.SelectedSubTabKey);
        Assert.True(Page(view, SettingsViewModel.TabAudio, SettingsViewModel.SubAudioEqualizer).IsVisible);
        Assert.Equal(new[] { false, false, false, true }, Segments(view.SubTabStripForTests!).Select(s => s.IsChecked == true));
        vm.SelectedSettingsTab = SettingsViewModel.TabPages;
        Assert.Equal(SettingsViewModel.SubPagesArtistPage, vm.SelectedSubTabKey);

        // Not saved: settings.json knows nothing of it, a new view model starts on the first again.
        await vm.SaveAsync();
        var saved = Directory.GetFiles(_root, "*.json", SearchOption.AllDirectories);
        Assert.NotEmpty(saved);
        Assert.All(saved, f => Assert.DoesNotContain("artist-page", File.ReadAllText(f)));
        var fresh = new SettingsViewModel(new PersistenceService(_root), new FakeLibraryService(), new NoPlays());
        await fresh.LoadAsync();
        Assert.Equal(SettingsViewModel.SubAudioTransitions, fresh.SelectedSubTab(SettingsViewModel.TabAudio));
    }

    // ── Search ──

    [AvaloniaFact]
    public async Task Search_FindsARowInASubTabNotPicked_WithTheRightTitles_AndClearingBringsThePickBack()
    {
        var (view, vm) = await OpenAsync(tab: SettingsViewModel.TabAudio);
        var transitions = Page(view, SettingsViewModel.TabAudio, SettingsViewModel.SubAudioTransitions);
        var volume = Page(view, SettingsViewModel.TabAudio, SettingsViewModel.SubAudioVolume);
        Assert.False(volume.IsVisible);

        view.SettingsSearchBox.Text = "sound check";
        Pump(30);

        Assert.Equal(SettingsViewModel.TabAudio, vm.SelectedSettingsTab);
        Assert.True(vm.Sections.Single(s => s.Key == SettingsViewModel.TabAudio).MatchCount >= 1);
        Assert.True(Row(view.AudioTabPanel, "Sound Check").IsEffectivelyVisible);
        Assert.True(TitleOf(volume).IsEffectivelyVisible);
        Assert.Equal("Volume", TitleOf(volume).Text);
        // Every container shows; a title over no hit goes with its cards.
        Assert.All(view.SubTabPagesForTests(SettingsViewModel.TabAudio), p => Assert.True(p.IsVisible));
        Assert.False(TitleOf(transitions).IsEffectivelyVisible);
        Assert.False(Row(view.AudioTabPanel, "Gapless Playback").IsEffectivelyVisible);

        view.SettingsSearchBox.Text = "";
        Pump(30);
        Assert.True(transitions.IsVisible);
        Assert.False(volume.IsVisible);
        Assert.False(TitleOf(transitions).IsEffectivelyVisible);
        Assert.True(Row(view.AudioTabPanel, "Gapless Playback").IsEffectivelyVisible);
        Assert.All(vm.Sections, s => Assert.Equal(0, s.MatchCount));
    }

    [AvaloniaFact]
    public async Task Search_CountsHitsInEverySubTab_FromAnotherTab_AndEnterKeepsTheHitsSubTab()
    {
        var (view, vm) = await OpenAsync(tab: SettingsViewModel.TabGeneral);
        // Two Audio cards in sub-tabs that are not picked (Volume's ReplayGain row, Output's
        // Balance row); "pre-amp" is only in ReplayGain.
        view.SettingsSearchBox.Text = "pre-amp";
        Pump(30);
        Assert.Equal(SettingsViewModel.TabAudio, vm.SelectedSettingsTab); // jumped to the tab with hits
        Assert.Equal(1, vm.Sections.Single(s => s.Key == SettingsViewModel.TabAudio).MatchCount);

        view.SettingsSearchBox.Focus();
        _window!.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Pump(30);
        Assert.Equal(SettingsViewModel.SubAudioVolume, vm.SelectedSubTab(SettingsViewModel.TabAudio));

        view.SettingsSearchBox.Text = "";
        Pump(30);
        Assert.True(Page(view, SettingsViewModel.TabAudio, SettingsViewModel.SubAudioVolume).IsVisible);
        Assert.True(Row(view.AudioTabPanel, "ReplayGain").IsEffectivelyVisible);
    }

    // ── Deep links ──

    [AvaloniaFact]
    public async Task DeepLinks_LandOnTheSubTabThatHoldsTheirRow()
    {
        var (view, vm) = await OpenAsync(tab: SettingsViewModel.TabGeneral);

        vm.ShowSettingsTab(SettingsViewModel.TabAudio, SettingsViewModel.SubAudioEqualizer);
        Pump(400);
        Assert.Equal(SettingsViewModel.TabAudio, vm.SelectedSettingsTab);
        Assert.Equal(SettingsViewModel.SubAudioEqualizer, vm.SelectedSubTabKey);
        Assert.True(Row(view.AudioTabPanel, "Equalizer").IsEffectivelyVisible);
        Assert.Equal(new[] { false, false, false, true }, Segments(view.SubTabStripForTests!).Select(s => s.IsChecked == true));

        // The app's own links: the lyrics page's Lyrics background, the media folders card.
        vm.RequestLyricsBackgroundSection();
        Assert.Equal(SettingsViewModel.TabLyrics, vm.SelectedSettingsTab);
        Assert.Equal(SettingsViewModel.SubLyricsBackground, vm.SelectedSubTab(SettingsViewModel.TabLyrics));
        vm.RequestMediaFoldersSection();
        Assert.Equal(SettingsViewModel.TabLibrary, vm.SelectedSettingsTab);
        Assert.Equal(SettingsViewModel.SubLibraryFolders, vm.SelectedSubTab(SettingsViewModel.TabLibrary));

        // An unknown sub-tab changes nothing but the tab.
        vm.ShowSettingsTab(SettingsViewModel.TabAudio, "nope");
        Assert.Equal(SettingsViewModel.SubAudioEqualizer, vm.SelectedSubTabKey);
    }

    [AvaloniaFact]
    public void QuickPlaylistAndLyricsBackgroundLinks_NameTheirSubTabs()
    {
        // MainWindowViewModel's two links that pick a tab themselves (it cannot be built headless
        // here): they go through ShowSettingsTab with the sub-tab of their row.
        var src = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Noctis", "ViewModels", "MainWindowViewModel.cs"));
        Assert.Contains("Settings.ShowSettingsTab(SettingsViewModel.TabPlayer, SettingsViewModel.SubPlayerButtons);", src);
        Assert.Contains("Settings.ShowSettingsTab(SettingsViewModel.TabLyrics, SettingsViewModel.SubLyricsBackground);", src);
        Assert.DoesNotContain("SelectedSettingsTab = SettingsViewModel.", src);
    }

    // ── Keyboard and accessibility ──

    [AvaloniaFact]
    public async Task LeftAndRight_MoveThePick_TabReachesEverySegment_AndEachHasANameAndState()
    {
        var (view, vm) = await OpenAsync(tab: SettingsViewModel.TabAudio);
        var segments = Segments(view.SubTabStripForTests!);
        Assert.All(segments, s => Assert.True(s.Focusable && s.IsTabStop));
        Assert.Equal(new[] { "Transitions", "Volume", "Output", "Equalizer" }, segments.Select(AutomationProperties.GetName));

        segments[0].Focus(NavigationMethod.Tab);
        _window!.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
        Pump(20);
        Assert.Equal(SettingsViewModel.SubAudioVolume, vm.SelectedSubTabKey);
        Assert.True(segments[1].IsFocused);
        _window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
        _window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
        _window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None); // past the end: stays
        Pump(20);
        Assert.Equal(SettingsViewModel.SubAudioEqualizer, vm.SelectedSubTabKey);
        _window.KeyPressQwerty(PhysicalKey.ArrowLeft, RawInputModifiers.None);
        Pump(20);
        Assert.Equal(SettingsViewModel.SubAudioOutput, vm.SelectedSubTabKey);
        Assert.True(segments[2].IsFocused);

        // The selected state is exposed: the picked segment reads as on, the others off.
        foreach (var (segment, picked) in segments.Zip(new[] { false, false, true, false }))
        {
            var peer = ControlAutomationPeer.CreatePeerForElement(segment);
            var state = peer.GetProvider<ISelectionItemProvider>()?.IsSelected
                        ?? peer.GetProvider<IToggleProvider>()?.ToggleState == ToggleState.On;
            Assert.Equal(picked, state);
        }
    }

    // ── Layout ──

    /// <summary>
    /// Real text measuring only (NOCTIS_TEST_SKIA=1). Every tab's strip (the longest: Lyrics, six
    /// sub-tabs) at the smallest window (780: the Settings sheet is 732 wide) in all thirteen
    /// languages: the strip never runs past its track, and at Interface Size 100% no label is
    /// trimmed, but for Russian Player (Воспроизведение, 106 px, has no shorter word: the six labels
    /// need 344 px of 294, so it and Cover Flow trim). At 125% (the sheet lays out at 576) labels
    /// trim (six segments share 270 px), but the strip still fits and every label keeps room for a
    /// letter or two and the ellipsis.
    /// </summary>
    [AvaloniaFact]
    public async Task Strip_FitsAtTheMinimumWindowWidth_InEveryLanguage()
    {
        if (!HeadlessTestApp.RealRendering) return;
        var problems = new List<string>();
        var trimmedAt125 = new List<string>();
        var measured = 0;
        try
        {
            foreach (var (sheetWidth, scale) in new[] { (732.0, 100), (576.0, 125) })
            {
                _window?.Close();
                var (view, vm) = await OpenAsync(width: sheetWidth, height: 600, tab: SettingsViewModel.TabAudio);
                foreach (var culture in Cultures)
                {
                    Loc.Instance.SetCulture(culture);
                    Dispatcher.UIThread.RunJobs();
                    foreach (var def in SettingsViewModel.SubTabTabs)
                    {
                        var strip = view.SubTabStripOfForTests(def.Tab);
                        view.SubTabStripHost.Child = strip;
                        view.SubTabStripHost.IsVisible = true;
                        _window!.UpdateLayout();
                        var track = view.SubTabStripHost.Bounds.Width - view.SubTabStripHost.Padding.Left - view.SubTabStripHost.Padding.Right;
                        if (strip.Bounds.Width > track + 0.5)
                            problems.Add($"{scale}% {culture} {def.Tab}: strip {strip.Bounds.Width:0.0} px in a {track:0.0} px track");
                        if (scale == 100)
                        {
                            // What the labels need against what the strip has for them (diagnostics).
                            var segs = Segments(strip);
                            var need = segs.Sum(g => Natural((TextBlock)g.Content!));
                            var budget = track - strip.Spacing * (segs.Count - 1) - segs.Sum(g => g.Padding.Left + g.Padding.Right + g.BorderThickness.Left + g.BorderThickness.Right);
                            if (need > budget) _o.WriteLine($"100% {culture} {def.Tab}: labels need {need:0} px of {budget:0}: " + string.Join(", ", segs.Select(g => $"{((TextBlock)g.Content!).Text} {Natural((TextBlock)g.Content!):0}")));
                        }
                        foreach (var segment in Segments(strip))
                        {
                            measured++;
                            if (segment.Bounds.Right > strip.Bounds.Width + 0.5)
                                problems.Add($"{scale}% {culture} {def.Tab}: '{((TextBlock)segment.Content!).Text}' ends past the strip");
                            var label = (TextBlock)segment.Content!;
                            var natural = Natural(label);
                            var trimmed = natural > label.Bounds.Width + 0.5;
                            if (trimmed && scale == 100 && !(culture == "ru" && def.Tab == SettingsViewModel.TabPlayer))
                                problems.Add($"100% {culture} {def.Tab}: '{label.Text}' needs {natural:0.0} px, has {label.Bounds.Width:0.0}");
                            if (trimmed && scale == 125) trimmedAt125.Add($"{culture} {def.Tab} '{label.Text}'");
                            // The room the label gets in its segment (less the segment's padding and
                            // border): even trimmed, a letter or two and the ellipsis.
                            var room = segment.Bounds.Width - segment.Padding.Left - segment.Padding.Right - segment.BorderThickness.Left - segment.BorderThickness.Right;
                            if (trimmed && room < 20)
                                problems.Add($"{scale}% {culture} {def.Tab}: '{label.Text}' has only {room:0.0} px");
                        }
                    }
                }
            }
        }
        finally
        {
            Loc.Instance.SetCulture("en");
        }
        _o.WriteLine($"trimmed at 125%: {trimmedAt125.Count}\n" + string.Join("\n", trimmedAt125));
        Assert.Equal(2 * 13 * SettingsViewModel.SubTabTabs.Sum(t => t.Subs.Length), measured);
        Assert.True(problems.Count == 0, string.Join('\n', problems));
    }

    private static double Natural(TextBlock label)
    {
        var probe = new TextBlock { Text = label.Text, FontSize = label.FontSize, FontWeight = label.FontWeight, FontFamily = label.FontFamily };
        probe.Measure(Size.Infinity);
        return probe.DesiredSize.Width;
    }

    [AvaloniaFact]
    public void ShareWidth_GivesEqualSharesWithRoom_AndTrimsTheLongestFirstWithout()
    {
        // Room to spare: every segment at least an equal share; a wide one keeps its width.
        Assert.Equal(new[] { 100.0, 100, 100 }, SlidingPillStrip.ShareWidth(new[] { 40.0, 60, 80 }, 300));
        Assert.Equal(new[] { 80.0, 80, 140 }, SlidingPillStrip.ShareWidth(new[] { 40.0, 60, 140 }, 300));
        // Not enough: the narrow ones keep theirs, the longest share what is left.
        Assert.Equal(new[] { 40.0, 80, 80 }, SlidingPillStrip.ShareWidth(new[] { 40.0, 90, 140 }, 200));
        Assert.Equal(200, SlidingPillStrip.ShareWidth(new[] { 70.0, 90, 140 }, 200).Sum(), 6);
        Assert.Empty(SlidingPillStrip.ShareWidth(Array.Empty<double>(), 100));
        // On whole pixels, same total, nobody below their own rounded-down share.
        Assert.Equal(new[] { 70.0, 69, 69 }, SlidingPillStrip.WholePixels(new[] { 69.4, 69.3, 69.3 }, 1));
        Assert.Equal(new[] { 47.2, 47.2 }, SlidingPillStrip.WholePixels(new[] { 47.3, 47.3 }, 1.25));
    }

    // ── The tabs: Pages, Audio, Player ──

    [AvaloniaFact]
    public async Task Containers_MatchTheDeclaredSubTabs_AndTheirTitlesTheNames()
    {
        var (view, vm) = await OpenAsync();
        foreach (var def in SettingsViewModel.SubTabTabs)
        {
            var pages = view.SubTabPagesForTests(def.Tab);
            var declared = def.Subs.Select(s => s.Key).ToList();
            if (def.StripOn)
                Assert.Equal(declared, pages.Select(p => p.SubTab)); // every sub-tab, in strip order
            else
                Assert.All(pages, p => Assert.Contains(p.SubTab, declared));
            foreach (var page in pages)
            {
                var spec = def.Subs.Single(s => s.Key == page.SubTab);
                Assert.Equal(Loc.T(spec.TitleKey), TitleOf(page).Text);
                Assert.Same(TitleOf(page), page.Children[0]);
            }
        }
        Assert.Equal(5, view.SubTabPagesForTests(SettingsViewModel.TabPages).Count);
        Assert.Equal(4, view.SubTabPagesForTests(SettingsViewModel.TabAudio).Count);
    }

    [AvaloniaFact]
    public void Rail_HasPages_AfterAppearance_WithItsIcon()
    {
        var vm = new SettingsViewModel(new PersistenceService(_root), new FakeLibraryService(), new NoPlays());
        var app = vm.SectionGroups.Single(g => g.Name == "App");
        Assert.Equal(new[] { "General", "Appearance", "Pages", "Player", "Lyrics", "Shortcuts" }, app.Sections.Select(s => s.Key));
        var pages = vm.Sections.Single(s => s.Key == SettingsViewModel.TabPages);
        Assert.Equal("RailPagesIcon", pages.IconKey);
        var icons = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Noctis.UI", "Assets", "Icons.axaml"));
        Assert.Contains("x:Key=\"RailPagesIcon\"", icons);

        vm.SelectedSettingsTab = SettingsViewModel.TabPages;
        Assert.True(vm.IsPagesTabVisible);
        Assert.Equal("Pages", vm.SelectedTabTitle);
        Assert.Equal("Sets what each page shows: Home, albums, artists, songs and playlists.", vm.SelectedTabDescription);
        Assert.Contains(SettingsView.TabPanels, p => p.Tab == SettingsViewModel.TabPages && p.PanelName == "PagesTabPanel");
    }

    [AvaloniaFact]
    public async Task Player_HoldsTheRowsMovedFromAudio_AsTheyWere()
    {
        var (view, vm) = await OpenAsync(tab: SettingsViewModel.TabPlayer);
        var player = view.PlayerTabPanel;
        var audio = view.AudioTabPanel;
        var playback = Page(view, SettingsViewModel.TabPlayer, SettingsViewModel.SubPlayerPlayback);
        // Player is converted: its Playback sub-tab shows once picked, under the strip (no title).
        Assert.True(vm.IsSubTabStripVisible);
        Assert.False(playback.IsVisible);
        vm.SelectSubTab(SettingsViewModel.TabPlayer, SettingsViewModel.SubPlayerPlayback);
        Pump(30);
        Assert.True(playback.IsEffectivelyVisible);
        Assert.False(TitleOf(playback).IsVisible);

        foreach (var name in new[] { "Count a play after", "Autoplay", "Keep Shuffle On", "Previous Restarts the Song", "Explicit Content" })
        {
            Assert.Contains(playback.GetLogicalDescendants().OfType<Control>(), c => AutomationProperties.GetName(c) == name);
            Assert.DoesNotContain(audio.GetLogicalDescendants().OfType<Control>(), c => AutomationProperties.GetName(c) == name);
        }
        // Keep Played Songs and Missing Songs: the Queue card's last rows.
        var queueCard = Row(player, "Queue Width").GetLogicalAncestors().OfType<Border>().First(b => b.Classes.Contains("group-card"));
        var rows = ((StackPanel)queueCard.Child!).Children.OfType<Border>().ToList();
        Assert.Equal("Keep Played Songs", AutomationProperties.GetName(rows[^2].GetLogicalDescendants().OfType<Control>().First(c => AutomationProperties.GetName(c) is { Length: > 0 })));
        Assert.Equal("Missing Songs", AutomationProperties.GetName(rows[^1].GetLogicalDescendants().OfType<Control>().First(c => AutomationProperties.GetName(c) is { Length: > 0 })));
        foreach (var name in new[] { "Keep Played Songs", "Missing Songs" })
            Assert.DoesNotContain(audio.GetLogicalDescendants().OfType<Control>(), c => AutomationProperties.GetName(c) == name);

        // Still bound: a moved switch drives its setting.
        var keepShuffle = playback.GetLogicalDescendants().OfType<LottieToggle>().Single(t => AutomationProperties.GetName(t) == "Keep Shuffle On");
        var before = vm.KeepShuffleOn;
        keepShuffle.IsChecked = !before;
        Assert.Equal(!before, vm.KeepShuffleOn);
    }

    [AvaloniaFact]
    public async Task Audio_RowsSitInTheirSubTabs_InTheLayoutOrder()
    {
        var (view, _) = await OpenAsync(tab: SettingsViewModel.TabAudio);
        string[] Titles(string key) => Page(view, SettingsViewModel.TabAudio, key).GetLogicalDescendants().OfType<TextBlock>()
            .Where(t => t.FontSize is 15 || t.Text == "ReplayGain" && t.FontSize is 13)
            .Select(t => t.Text!).ToArray();
        Assert.Equal(new[] { "Song Transitions", "Analyze Tempo & Key", "Gapless Playback", "Skip Silence", "Fade on play and pause" }, Titles(SettingsViewModel.SubAudioTransitions));
        Assert.Equal(new[] { "Sound Check", "ReplayGain" }, Titles(SettingsViewModel.SubAudioVolume));
        Assert.Equal(new[] { "Output Device", "Exclusive Mode", "Mono Audio", "Balance", "Multichannel Output", "Multi-channel upmix", "Headphone Surround" }, Titles(SettingsViewModel.SubAudioOutput));
        Assert.Equal(new[] { "Equalizer" }, Titles(SettingsViewModel.SubAudioEqualizer));
        // "Scan new files automatically" stays inside ReplayGain's row.
        Assert.Contains(Page(view, SettingsViewModel.TabAudio, SettingsViewModel.SubAudioVolume).GetLogicalDescendants().OfType<Control>(),
            c => AutomationProperties.GetName(c) == Loc.T("Settings.ScanNewFilesReplayGain"));
    }

    // ── Performance ──

    /// <summary>
    /// After the warm-up, picking each sub-tab builds nothing: every container's cards were styled,
    /// templated and measured ahead (also those of a page opened before the warm-up reached it).
    /// </summary>
    [AvaloniaFact]
    public async Task AfterTheWarmUp_SwitchingSubTabs_CreatesNoVisuals()
    {
        var keep = SettingsView.WarmUpEnabled;
        SettingsView.WarmUpEnabled = true;
        try
        {
            foreach (var openOn in new[] { SettingsViewModel.TabGeneral, SettingsViewModel.TabAudio })
            {
                _window?.Close();
                var (view, vm) = await OpenAsync(tab: openOn);
                var slices = 0;
                while (view.RunWarmSliceForTests() && slices < 20000) slices++;
                Assert.False(view.HasWarmUpWorkForTests);

                vm.SelectedSettingsTab = SettingsViewModel.TabAudio;
                Pump(400);
                var before = view.AudioTabPanel.GetVisualDescendants().Count();
                foreach (var key in new[] { SettingsViewModel.SubAudioVolume, SettingsViewModel.SubAudioOutput, SettingsViewModel.SubAudioEqualizer, SettingsViewModel.SubAudioTransitions })
                {
                    vm.SelectSubTab(SettingsViewModel.TabAudio, key);
                    Pump(300);
                    Assert.Equal(before, view.AudioTabPanel.GetVisualDescendants().Count());
                }
                _o.WriteLine($"opened on {openOn}: {before} visuals in Audio after {slices} slices");
            }
        }
        finally
        {
            SettingsView.WarmUpEnabled = keep;
        }
    }

    [AvaloniaFact]
    public async Task ASubTabNotPicked_IsNotLaidOutOnATabSwitch()
    {
        var keep = SettingsView.WarmUpEnabled;
        SettingsView.WarmUpEnabled = false;
        try
        {
            var (view, vm) = await OpenAsync(tab: SettingsViewModel.TabGeneral);
            vm.SelectedSettingsTab = SettingsViewModel.TabAudio;
            Pump(400);
            // Never shown, never warmed: the hidden ones' cards have no size at all.
            foreach (var key in new[] { SettingsViewModel.SubAudioVolume, SettingsViewModel.SubAudioOutput, SettingsViewModel.SubAudioEqualizer })
            {
                var page = Page(view, SettingsViewModel.TabAudio, key);
                Assert.False(page.IsVisible);
                Assert.All(page.Children.OfType<Border>(), card => Assert.Equal(default, card.Bounds));
            }
            Assert.True(Page(view, SettingsViewModel.TabAudio, SettingsViewModel.SubAudioTransitions).Bounds.Height > 0);
        }
        finally
        {
            SettingsView.WarmUpEnabled = keep;
        }
    }

    // ── Strings ──

    [AvaloniaFact]
    public void EverySubTabLabelAndName_ExistsInAllThirteenLanguages()
    {
        var keys = SettingsViewModel.SubTabTabs.SelectMany(t => t.Subs).SelectMany(s => new[] { s.LabelKey, s.TitleKey })
            .Concat(new[]
            {
                "Settings.Tab.Pages", "Settings.Desc.Pages", "Settings.Sub.Audio.Surround",
                "Settings.Sub.General.Basics", "Settings.Sub.Advanced.ProgramsUpdates", "Settings.Sub.Advanced.Developer",
            })
            .Distinct().ToList();
        var dir = Path.Combine(RepoRoot(), "src", "Noctis.UI", "Localization");
        foreach (var culture in Cultures)
        {
            var file = Path.Combine(dir, culture == "en" ? "Strings.resx" : $"Strings.{culture}.resx");
            var values = XDocument.Load(file).Root!.Elements("data")
                .ToDictionary(d => (string)d.Attribute("name")!, d => ((string?)d.Element("value") ?? "").Trim());
            foreach (var key in keys)
                Assert.True(values.TryGetValue(key, out var v) && v.Length > 0, $"{culture}: {key} missing or empty");
        }
    }

    [AvaloniaFact]
    public void SubTabState_DoesNotRepaintTheAppUnderSettings()
    {
        foreach (var name in new[] { nameof(SettingsViewModel.SelectedTabSubTabs), nameof(SettingsViewModel.SelectedSubTabKey),
                     nameof(SettingsViewModel.IsSubTabStripVisible), nameof(SettingsViewModel.IsSearchActive),
                     nameof(SettingsViewModel.IsPagesTabSelected), nameof(SettingsViewModel.IsPagesTabVisible) })
            Assert.False(MainWindow.RepaintsAppUnderSettings(name), name);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Noctis.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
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
