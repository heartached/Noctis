using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Noctis.Controls;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.ViewModels;

namespace Noctis.Views;

/// <summary>
/// Layout B (owner 12-19): sub-tabs inside a long tab. The strip under the page title (one per
/// tab, built on its first showing and kept) picks which of the tab's
/// <see cref="SettingsSubTabPage"/> containers shows; the others stay hidden, so they are neither
/// measured nor drawn. While a search is typed every container of every tab shows, each under its
/// title (the search hides a title whose cards it all hid), and the strip hides; clearing the
/// search brings the picked sub-tab back. A tab without a strip (not converted yet) shows all its
/// containers with their titles, as a plain page of sections.
/// </summary>
public partial class SettingsView
{
    /// <summary>Containers by tab, in XAML order (found once: the warm-up empties panels for a while).</summary>
    private readonly Dictionary<string, List<SettingsSubTabPage>> _subTabPages = new();
    /// <summary>The strip of each tab shown so far.</summary>
    private readonly Dictionary<string, SlidingPillStrip> _subTabStrips = new();
    /// <summary>The sub-tab each tab showed last (the direction of the next one's glide).</summary>
    private readonly Dictionary<string, string?> _shownSubTabs = new();
    /// <summary>Containers that hold at least one card (an empty one never shows its title).</summary>
    private readonly HashSet<SettingsSubTabPage> _subTabPagesWithCards = new();

    /// <summary>Test hooks.</summary>
    internal IReadOnlyList<SettingsSubTabPage> SubTabPagesForTests(string tab) =>
        _subTabPages.TryGetValue(tab, out var list) ? list : Array.Empty<SettingsSubTabPage>();
    internal SlidingPillStrip? SubTabStripForTests => SubTabStripHost.Child as SlidingPillStrip;
    internal SlidingPillStrip SubTabStripOfForTests(string tab) => SubTabStripOf(tab, _trackedViewModel!);

    private void InitSubTabs()
    {
        foreach (var (tab, name) in TabPanels)
        {
            if (this.FindControl<Control>(name) is not { } panel) continue;
            var pages = panel.GetLogicalDescendants().OfType<SettingsSubTabPage>().ToList();
            if (pages.Count == 0) continue;
            _subTabPages[tab] = pages;
            foreach (var page in pages)
                if (page.GetLogicalDescendants().OfType<Border>().Any(b => b.Classes.Contains(SettingsSearchIndex.CardClass)))
                    _subTabPagesWithCards.Add(page);
        }
    }

    /// <summary>The tab's containers: the picked one alone, or all of them (search, no strip).</summary>
    private void ApplySubTabVisibility()
    {
        if (_trackedViewModel is not { } vm) return;
        var searching = vm.IsSearchActive;
        foreach (var (tab, pages) in _subTabPages)
        {
            var strip = vm.HasSubTabStrip(tab);
            var picked = vm.SelectedSubTab(tab);
            foreach (var page in pages)
            {
                var all = searching || !strip;
                page.IsVisible = all || page.SubTab == picked;
                page.Classes.Set("titled", all && _subTabPagesWithCards.Contains(page));
            }
            if (!searching) _shownSubTabs[tab] = strip ? picked : null;
        }
    }

    /// <summary>The strip for the shown tab in its slot (the slot itself hides with no strip or a search).</summary>
    private void UpdateSubTabStrip()
    {
        if (_trackedViewModel is not { } vm) return;
        var tab = vm.SelectedSettingsTab;
        SubTabStripHost.Child = vm.HasSubTabStrip(tab) ? SubTabStripOf(tab, vm) : null;
    }

    private SlidingPillStrip SubTabStripOf(string tab, SettingsViewModel vm)
    {
        if (_subTabStrips.TryGetValue(tab, out var strip)) return strip;
        // No gaps: the segments share the whole track, as in the mockup.
        strip = new SlidingPillStrip { Spacing = 0, FillWidth = true };
        foreach (var sub in vm.SubTabsOf(tab))
        {
            // Bound to the strings themselves (as {loc:T} is): a language switch re-labels the strip.
            var label = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis };
            label.Bind(TextBlock.TextProperty, new Binding($"[{sub.LabelKey}]") { Source = Loc.Instance, Mode = BindingMode.OneWay });
            var segment = new RadioButton
            {
                DataContext = sub,
                Content = label,
                GroupName = "SettingsSubTabs." + tab,
                Command = vm.SelectSettingsSubTabCommand,
                CommandParameter = sub.Key,
            };
            segment.Classes.Add("seg");
            segment.Bind(RadioButton.IsCheckedProperty, new Binding(nameof(SettingsSubTab.IsSelected)) { Mode = BindingMode.OneWay });
            segment.Bind(AutomationProperties.NameProperty, new Binding($"[{sub.TitleKey}]") { Source = Loc.Instance, Mode = BindingMode.OneWay });
            strip.Children.Add(segment);
        }
        strip.AddHandler(KeyDownEvent, OnSubTabStripKeyDown);
        _subTabStrips[tab] = strip;
        return strip;
    }

    /// <summary>The sub-tabs a tab offers changed (Player › Mini player follows the Mini Player
    /// built-in feature): its strip is built again from them, and the containers follow the pick.</summary>
    private void OnSubTabsChanged(object? sender, string tab)
    {
        _subTabStrips.Remove(tab);
        UpdateSubTabStrip();
        ApplySubTabVisibility();
    }

    /// <summary>Left / Right move the pick along the strip (and the focus with it), as a tab row does.</summary>
    private void OnSubTabStripKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Left or Key.Right) || sender is not SlidingPillStrip strip || _trackedViewModel is not { } vm) return;
        var segments = strip.Children.OfType<RadioButton>().Where(r => r.IsVisible).ToList();
        var at = segments.FindIndex(r => r.IsFocused);
        if (at < 0) at = segments.FindIndex(r => r.IsChecked == true);
        var next = at + (e.Key == Key.Right ? 1 : -1);
        e.Handled = true;
        if (next < 0 || next >= segments.Count) return;
        segments[next].Focus(NavigationMethod.Directional);
        if (segments[next].DataContext is SettingsSubTab sub) vm.SelectSubTab(vm.SelectedSettingsTab, sub.Key);
    }

    /// <summary>A sub-tab picked on the shown tab: its cards come in with the page switch's glide
    /// (from below for one further right on the strip, above for one further left), at the top.</summary>
    private void OnSubTabPicked(object? sender, string tab)
    {
        if (_trackedViewModel is not { } vm) return;
        _shownSubTabs.TryGetValue(tab, out var previous);
        ApplySubTabVisibility();
        if (tab != vm.SelectedSettingsTab || vm.IsSearchActive) return;
        var picked = vm.SelectedSubTab(tab);
        var page = SubTabPagesForTests(tab).FirstOrDefault(p => p.SubTab == picked);
        NoteWarmUpActivity(WarmUpIdle);
        ScrollToTop();
        if (page is null) return;

        var generation = ++_pageMotionGeneration;
        if (_enteringPage is { } entering && !ReferenceEquals(entering, page)) SettlePage(entering);
        _enteringPage = null;
        var keys = vm.SubTabsOf(tab).Select(s => s.Key).ToList();
        if (previous is null || previous == picked || MotionOff || !IsEffectivelyVisible)
        {
            SettlePage(page);
            return;
        }
        GlideIn(page, keys.IndexOf(picked!) >= keys.IndexOf(previous) ? 1 : -1, generation);
    }

    /// <summary>Search Enter on a card in a sub-tab: that sub-tab is the picked one once the search clears.</summary>
    private void PickSubTabOf(SettingsSearchIndex.Entry hit)
    {
        if (_trackedViewModel is not { } vm) return;
        for (ILogical? v = hit.Card; v != null && !ReferenceEquals(v, hit.Panel); v = v.LogicalParent)
            if (v is SettingsSubTabPage { SubTab: { } key })
            {
                vm.SelectSubTab(hit.Tab, key);
                return;
            }
    }
}
