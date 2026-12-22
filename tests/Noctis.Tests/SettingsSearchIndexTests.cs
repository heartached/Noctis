using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

public class SettingsSearchIndexTests
{
    private static Border Card(params string[] texts)
    {
        var stack = new StackPanel();
        foreach (var t in texts) stack.Children.Add(new TextBlock { Text = t });
        var card = new Border { Child = stack };
        card.Classes.Add(SettingsSearchIndex.CardClass);
        return card;
    }

    [AvaloniaFact]
    public void Build_IndexesCardText_AndQueryMatchesEveryWord()
    {
        var general = new StackPanel();
        var tray = Card("Startup & Window Behaviour", "Minimize to tray", "Close to tray");
        var anim = Card("Text Animation", "Animate long track titles");
        general.Children.Add(tray);
        general.Children.Add(anim);
        var audio = new StackPanel();
        var eq = Card("Equalizer", "Preamp");
        audio.Children.Add(eq);

        var index = SettingsSearchIndex.Build(new[] { ("General", (Control)general), ("Audio", (Control)audio) });

        Assert.Equal(3, index.Entries.Count);
        Assert.Same(tray, Assert.Single(index.Query("minimize")).Card);
        Assert.Same(tray, Assert.Single(index.Query("close TRAY")).Card);
        Assert.Empty(index.Query("minimize animation"));      // words must all hit the same card
        Assert.Empty(index.Query(""));
        Assert.Equal(1, index.CountByTab("tray")["General"]);
        Assert.Equal("Audio", index.FirstMatch("preamp", "General")!.Tab);
    }

    [AvaloniaFact]
    public void Query_IgnoresCardsHiddenByThePage_ButNotCardsHiddenBySearch()
    {
        var panel = new StackPanel();
        var shown = Card("Developer Mode", "Show the version manager");
        var gated = Card("Developer Mode", "Engine debug");
        gated.IsVisible = false;                                  // e.g. bound to DeveloperMode=false
        var nested = Card("Developer Mode", "inside a collapsed group");
        var group = new StackPanel { IsVisible = false };
        group.Children.Add(nested);
        panel.Children.Add(shown);
        panel.Children.Add(gated);
        panel.Children.Add(group);
        var index = SettingsSearchIndex.Build(new[] { ("About", (Control)panel) });

        Assert.Same(shown, Assert.Single(index.Query("developer mode")).Card);
        Assert.Equal(1, index.CountByTab("developer")["About"]);

        // Hidden by a previous query, then queried again: still a real hit.
        index.Apply("nothing-matches");
        Assert.Contains(SettingsSearchIndex.HiddenClass, shown.Classes);
        Assert.Same(shown, Assert.Single(index.Query("developer")).Card);
    }

    [AvaloniaFact]
    public void Query_MatchesTheSectionName()
    {
        var panel = new StackPanel();
        var eq = Card("Equalizer");
        panel.Children.Add(eq);
        var index = SettingsSearchIndex.Build(new[] { ("Audio", (Control)panel) });
        Assert.Same(eq, Assert.Single(index.Query("audio")).Card);
    }

    [AvaloniaFact]
    public void Apply_HidesNonMatchingCards_ByClass_AndRestores()
    {
        var panel = new StackPanel();
        var tray = Card("Minimize to tray");
        var anim = Card("Text Animation");
        panel.Children.Add(tray);
        panel.Children.Add(anim);
        var index = SettingsSearchIndex.Build(new[] { ("General", (Control)panel) });

        index.Apply("tray");
        Assert.DoesNotContain(SettingsSearchIndex.HiddenClass, tray.Classes);
        Assert.Contains(SettingsSearchIndex.HiddenClass, anim.Classes);

        index.Apply("");
        Assert.DoesNotContain(SettingsSearchIndex.HiddenClass, tray.Classes);
        Assert.DoesNotContain(SettingsSearchIndex.HiddenClass, anim.Classes);
    }

    /// <summary>12-13: a search that found the Discord card left "Scrobbling" standing alone
    /// under it. A title goes when the search hid every card up to the next title.</summary>
    [AvaloniaFact]
    public void Apply_HidesASectionTitle_WhoseCardsAreAllHidden_AndRestores()
    {
        TextBlock Title(string text)
        {
            var t = new TextBlock { Text = text };
            t.Classes.Add(SettingsSearchIndex.SectionTitleClass);
            return t;
        }
        var panel = new StackPanel();
        var discordTitle = Title("Discord");
        var discord = Card("Discord Rich Presence");
        var scrobblingTitle = Title("Scrobbling");
        var lastFm = Card("Last.fm Scrobbling");
        var listenBrainz = Card("ListenBrainz");
        foreach (var c in new Control[] { discordTitle, discord, scrobblingTitle, lastFm, listenBrainz })
            panel.Children.Add(c);
        var index = SettingsSearchIndex.Build(new[] { ("Integrations", (Control)panel) });

        index.Apply("rich presence");
        Assert.DoesNotContain(SettingsSearchIndex.HiddenClass, discordTitle.Classes);
        Assert.Contains(SettingsSearchIndex.HiddenClass, scrobblingTitle.Classes);

        // One of its cards matches: the title stays.
        index.Apply("listenbrainz");
        Assert.Contains(SettingsSearchIndex.HiddenClass, discordTitle.Classes);
        Assert.DoesNotContain(SettingsSearchIndex.HiddenClass, scrobblingTitle.Classes);

        index.Apply("");
        Assert.DoesNotContain(SettingsSearchIndex.HiddenClass, discordTitle.Classes);
        Assert.DoesNotContain(SettingsSearchIndex.HiddenClass, scrobblingTitle.Classes);
    }

    /// <summary>End to end through the real SettingsView: typing in the rail's search box
    /// filters cards, badges the rail, and jumps to the first section with hits.</summary>
    [AvaloniaFact]
    public async Task SettingsView_SearchBox_FiltersCards_AndSwitchesSection()
    {
        var root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
        try
        {
            var vm = new SettingsViewModel(new PersistenceService(root), new FakeLibraryService(), new NoOpPlayHistory());
            await vm.LoadAsync();
            var view = new SettingsView { DataContext = vm };
            var window = new Window { Width = 920, Height = 720, Content = view };
            window.Show();

            var box = view.FindControl<TextBox>("SettingsSearchBox");
            Assert.NotNull(box);

            // macOS says "menu bar" for the tray (Loc.Platform).
            var minimizeLabel = Noctis.Localization.Loc.Platform("Settings.MinimizeTray");
            box!.Text = minimizeLabel.ToLowerInvariant();
            var cards = view.GetLogicalDescendants().OfType<Border>()
                .Where(b => b.Classes.Contains(SettingsSearchIndex.CardClass)).ToList();
            var trayCard = cards.Single(c => c.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text == minimizeLabel));
            // Layout B (owner 12-19): Appearance › Scrolling text, whose note line is the old Text Animation row's description.
            var animCard = cards.Single(c => c.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text == "Scrolls titles and names that are too long to fit."));
            Assert.DoesNotContain(SettingsSearchIndex.HiddenClass, trayCard.Classes);
            Assert.Contains(SettingsSearchIndex.HiddenClass, animCard.Classes);
            Assert.True(vm.Sections.Single(s => s.Key == SettingsViewModel.TabGeneral).MatchCount >= 1);
            Assert.Equal(SettingsViewModel.TabGeneral, vm.SelectedSettingsTab);

            // A query with hits only in another section jumps there.
            box.Text = "Keyboard shortcuts";
            Assert.Equal(SettingsViewModel.TabShortcuts, vm.SelectedSettingsTab);

            box.Text = "";
            Assert.DoesNotContain(SettingsSearchIndex.HiddenClass, animCard.Classes);
            Assert.All(vm.Sections, s => Assert.Equal(0, s.MatchCount));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    /// <summary>
    /// Every rail page has a panel and the index keys hits by the page's rail key, so the
    /// badge count lines up for all 13 pages (it never did for "Account &amp; Sync", whose
    /// panel name differed from its key).
    /// </summary>
    [AvaloniaFact]
    public async Task SettingsView_EveryRailPage_HasAPanel_AndIndexKeysMatchSectionKeys()
    {
        var root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
        try
        {
            var vm = new SettingsViewModel(new PersistenceService(root), new FakeLibraryService(), new NoOpPlayHistory());
            await vm.LoadAsync();
            var view = new SettingsView { DataContext = vm };
            var window = new Window { Width = 920, Height = 720, Content = view };
            window.Show();

            Assert.Equal(vm.Sections.Select(s => s.Key), SettingsView.TabPanels.Select(p => p.Tab));
            foreach (var (tab, panelName) in SettingsView.TabPanels)
                Assert.True(view.FindControl<Control>(panelName) is not null, $"{tab} has no panel {panelName}");

            view.FindControl<TextBox>("SettingsSearchBox")!.Text = "a";
            var tabsWithHits = view.SearchIndexForTests!.Entries.Select(e => e.Tab).Distinct().ToList();
            Assert.Subset(vm.Sections.Select(s => s.Key).ToHashSet(), tabsWithHits.ToHashSet());
            Assert.Contains(SettingsViewModel.TabAccountDevices, tabsWithHits);
            Assert.Contains(SettingsViewModel.TabLyrics, tabsWithHits);
            Assert.Contains(SettingsViewModel.TabAdvanced, tabsWithHits);

            // Cards that moved: Lyrics Studio left Settings for its own sidebar section (09-08),
            // Advanced owns Developer Mode, About no longer does.
            static bool Has(Control panel, string text) => panel.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text == text);
            Assert.False(Has(view.FindControl<Control>("LyricsTabPanel")!, "Open Lyrics Studio"));
            Assert.True(Has(view.FindControl<Control>("AdvancedTabPanel")!, "Developer Mode"));
            Assert.False(Has(view.FindControl<Control>("AboutTabPanel")!, "Developer Mode"));
            Assert.True(Has(view.FindControl<Control>("LibraryTabPanel")!, "Group Artists By"));
            Assert.True(Has(view.FindControl<Control>("PlayerTabPanel")!, "Mini Player Design"));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    /// <summary>
    /// Rows that come from a template (the Shortcuts tab's action rows, General's sidebar
    /// page rows) are searchable from a cold open, before their page was ever shown.
    /// </summary>
    [AvaloniaFact]
    public async Task SettingsView_TemplatedRows_AreSearchable_BeforeTheirPageWasShown()
    {
        var root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
        try
        {
            var vm = new SettingsViewModel(new PersistenceService(root), new FakeLibraryService(), new NoOpPlayHistory());
            await vm.LoadAsync();
            var view = new SettingsView { DataContext = vm };
            var window = new Window { Width = 920, Height = 720, Content = view };
            window.Show();

            var box = view.FindControl<TextBox>("SettingsSearchBox")!;
            box.Text = "Play / Pause";
            Assert.True(vm.Sections.Single(s => s.Key == SettingsViewModel.TabShortcuts).MatchCount >= 1);

            box.Text = "Start page";
            Assert.True(vm.Sections.Single(s => s.Key == SettingsViewModel.TabGeneral).MatchCount >= 1);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    private sealed class NoOpPlayHistory : IPlayHistoryService
    {
        public System.Collections.Generic.IReadOnlyList<PlayHistoryEvent> Events => Array.Empty<PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }
}
