using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using IPseudoClasses = Avalonia.Controls.IPseudoClasses;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 10-08: animate artwork search + one Find Metadata style. The Artwork and Animated
/// Artwork search pop-ups open and close on the pill dialog's curves and timings — fade, short
/// rise, slight grow (0.96 → 1), reversed on every way out — and each way out (click outside,
/// Esc, a pick / the VM flag, the editor closing) plays the exit once, hides the flyout and
/// leaves the VM flag false.
/// </summary>
public class MetadataArtworkSearchAnimationTests
{
    private readonly ITestOutputHelper _o;
    public MetadataArtworkSearchAnimationTests(ITestOutputHelper o) => _o = o;

    private static void EnsureAppStyles()
    {
        var app = Application.Current!;
        if (app.Resources.TryGetResource("HeartFillIcon", null, out _)) return;
        app.Resources["InterSemiBold"] = FontFamily.Default;
        app.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
        app.Styles.Add(new StyleInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Styles.axaml") });
    }

    private static bool PumpUntil(Func<bool> condition, int budgetMs = 3000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < budgetMs)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            if (condition()) return true;
            Thread.Sleep(5);
        }
        Dispatcher.UIThread.RunJobs();
        return condition();
    }

    private static MetadataViewModel Vm()
    {
        var track = new Track
        {
            Id = Guid.NewGuid(), Title = "monaco", Artist = "Bad Bunny", AlbumArtist = "Bad Bunny", Album = "nadie sabe",
            AlbumId = Guid.NewGuid(), TrackNumber = 2, Genre = "Latin", Year = 2023, Duration = TimeSpan.FromSeconds(267),
            FilePath = "C:/m/does-not-exist/monaco.flac",
        };
        var lib = new FakeLibraryService();
        lib.TrackList.Add(track);
        return new MetadataViewModel(track, new SearchPopupsShotsTests.OkTags(), lib, new TestPersistenceService(),
            new FakeAnimatedCoverService(), metadataSearch: new MetadataSearchPanelTests.FakeSearch());
    }

    private static Matrix Pose(Visual v) => ((TransformOperations)v.RenderTransform!).Value;

    private static void AssertTiming(Visual content, TimeSpan fade, TimeSpan move, object easing)
    {
        var fadeT = content.Transitions!.OfType<DoubleTransition>().Single(t => t.Property == Visual.OpacityProperty);
        var moveT = content.Transitions!.OfType<TransformOperationsTransition>().Single();
        Assert.Equal(fade, fadeT.Duration);
        Assert.Equal(move, moveT.Duration);
        Assert.Same(easing, fadeT.Easing);
        Assert.Same(easing, moveT.Easing);
    }

    /// <summary>The editor on the given tab, its open animation settled.</summary>
    private static (MetadataViewModel vm, MetadataWindow win) Editor(string tab, MetadataViewModel? withVm = null)
    {
        EnsureAppStyles();
        var vm = withVm ?? Vm();
        var win = new MetadataWindow(vm) { RequestedThemeVariant = ThemeVariant.Dark, Width = 1100, Height = 820 };
        win.Show();
        var load = vm.InitializeAsync();
        Assert.True(PumpUntil(() => load.IsCompleted));
        var host = win.GetVisualDescendants().OfType<PillDialogHost>().Single();
        Assert.True(PumpUntil(() => host.Card is { Opacity: > 0.999 }), "dialog open animation never settled");
        var tabs = win.GetVisualDescendants().OfType<TabControl>().Single();
        tabs.SelectedItem = tabs.Items.OfType<TabItem>().First(t => Equals(t.Header, tab));
        PumpUntil(() => false, 300);
        return (vm, win);
    }

    private static bool Settled(Visual content) =>
        content.Opacity > 0.999 && Math.Abs(Pose(content).M11 - 1) < 1e-4 && Math.Abs(Pose(content).M32) < 1e-3;

    /// <summary>Artwork tab, pop-up open and settled (status card: "Searching…").</summary>
    private (MetadataViewModel vm, MetadataWindow win, MetadataWindow.SearchPopoverMotion motion, Control content) OpenArtworkSearch()
    {
        var (vm, win) = Editor("Artwork");
        vm.ArtworkSearchStatus = "Searching…";
        vm.IsArtworkSearchOpen = true;
        var motion = win.ArtworkSearchMotion!;
        var content = motion.Content!;
        Assert.True(PumpUntil(() => motion.IsOpen && Settled(content)), "pop-up never settled open");
        return (vm, win, motion, content);
    }

    [AvaloniaFact]
    public void ArtworkSearch_Open_FadesRisesAndGrows_OnTheDialogsCurve()
    {
        var (vm, win) = Editor("Artwork");
        try
        {
            vm.ArtworkSearchStatus = "Searching…";
            vm.IsArtworkSearchOpen = true;
            var motion = win.ArtworkSearchMotion!;
            var content = motion.Content!;
            Assert.True(motion.IsOpen);
            // The content root holds the pill-popover cards.
            Assert.Contains(content.GetLogicalDescendants().OfType<Border>(), b => b.Classes.Contains("pill-popover"));

            // Pinned at the hidden pose first: transparent, 8 px low, at 96 %.
            Assert.Equal(0, content.Opacity);
            Assert.Equal(0.96, Pose(content).M11, 3);
            Assert.InRange(Pose(content).M32, 7.6, 8.01);

            Dispatcher.UIThread.RunJobs();
            AssertTiming(content, PillDialogHost.OpenFadeDuration, PillDialogHost.OpenMoveDuration, PillDialogHost.OpenEase);

            var midway = false;
            var sw = Stopwatch.StartNew();
            Assert.True(PumpUntil(() =>
            {
                var m = Pose(content);
                if (content.Opacity is > 0.02 and < 0.98 && m.M11 is > 0.9601 and < 0.9999) midway = true;
                return Settled(content);
            }), $"pop-up never settled: opacity {content.Opacity}, pose {Pose(content)}");
            _o.WriteLine($"settled after {sw.ElapsedMilliseconds} ms, seen midway: {midway}");
            Assert.True(midway, "the pop-up jumped to its shown pose");
            Assert.True(vm.IsArtworkSearchOpen);
        }
        finally { win.Close(); PumpUntil(() => !win.IsVisible); }
    }

    /// <summary>Starts an exit: the VM flag drops at once, the pop-up reverses on the close curve
    /// while still open, then hides once it has played — exactly once.</summary>
    private void AssertAnimatedClose(MetadataWindow win, MetadataWindow.SearchPopoverMotion motion, Control content,
        Func<bool> vmFlag, Action trigger)
    {
        var closed = 0;
        motion.Flyout.Closed += (_, _) => closed++;
        var sw = Stopwatch.StartNew();
        trigger();
        Assert.False(vmFlag(), "the VM still thinks the pop-up is open");
        Assert.True(motion.IsClosing);
        Assert.True(motion.IsOpen, "the pop-up vanished without its exit");
        AssertTiming(content, PillDialogHost.CloseDuration, PillDialogHost.CloseDuration, PillDialogHost.CloseEase);

        var midway = false;
        Assert.True(PumpUntil(() =>
        {
            if (content.Opacity is > 0.02 and < 0.98 && Pose(content).M11 is > 0.9601 and < 0.9999) midway = true;
            return !motion.IsOpen;
        }, 2000), "pop-up never hid");
        _o.WriteLine($"hidden after {sw.ElapsedMilliseconds} ms at opacity {content.Opacity:0.000}, midway {midway}");
        Assert.True(sw.ElapsedMilliseconds >= 150, $"hidden after {sw.ElapsedMilliseconds} ms: the exit was skipped");
        Assert.True(midway, "the pop-up jumped to its hidden pose");
        Assert.True(content.Opacity < 0.1);
        Assert.False(motion.IsClosing);
        Assert.False(vmFlag());
        PumpUntil(() => false, 100);
        Assert.Equal(1, closed);
        Assert.True(win.IsVisible, "the editor closed with the pop-up");
    }

    [AvaloniaFact]
    public void ArtworkSearch_VmFlag_ReversesThePopup()
    {
        // A picked result (SelectArtworkResultAsync) and the VM's CloseArtworkSearch both close
        // through the flag.
        var (vm, win, motion, content) = OpenArtworkSearch();
        try { AssertAnimatedClose(win, motion, content, () => vm.IsArtworkSearchOpen, () => vm.CloseArtworkSearchCommand.Execute(null)); }
        finally { win.Close(); PumpUntil(() => !win.IsVisible); }
    }

    [AvaloniaFact]
    public void ArtworkSearch_ClickOutside_ReversesThePopup()
    {
        var (vm, win, motion, content) = OpenArtworkSearch();
        try
        {
            var corner = new Point(130, 790); // the card's footer, well outside the pop-up
            AssertAnimatedClose(win, motion, content, () => vm.IsArtworkSearchOpen, () =>
            {
                win.MouseDown(corner, MouseButton.Left);
                win.MouseUp(corner, MouseButton.Left);
            });
        }
        finally { win.Close(); PumpUntil(() => !win.IsVisible); }
    }

    [AvaloniaFact]
    public void ArtworkSearch_Escape_ReversesThePopup_AndLeavesTheEditorOpen()
    {
        var (vm, win, motion, content) = OpenArtworkSearch();
        var host = win.GetVisualDescendants().OfType<PillDialogHost>().Single();
        try
        {
            AssertAnimatedClose(win, motion, content, () => vm.IsArtworkSearchOpen,
                () => win.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None));
            Assert.False(host.IsClosing, "Esc closed the editor under the pop-up");
        }
        finally { win.Close(); PumpUntil(() => !win.IsVisible); }
    }

    /// <summary>Esc with the caret inside the pop-up (on the desktop it is its own native
    /// window, so the key may never reach the editor's OnKeyDown).</summary>
    [AvaloniaFact]
    public void ArtworkSearch_EscapeInsideThePopup_ReversesIt()
    {
        var (vm, win, motion, content) = OpenArtworkSearch();
        var host = win.GetVisualDescendants().OfType<PillDialogHost>().Single();
        try
        {
            var inner = content.GetLogicalDescendants().OfType<TextBlock>().First(t => t.IsEffectivelyVisible);
            AssertAnimatedClose(win, motion, content, () => vm.IsArtworkSearchOpen, () =>
                inner.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape, Source = inner }));
            Assert.False(host.IsClosing);
        }
        finally { win.Close(); PumpUntil(() => !win.IsVisible); }
    }

    [AvaloniaFact]
    public void ArtworkSearch_ClosingTheEditor_TakesThePopupWithIt()
    {
        var (vm, win, motion, content) = OpenArtworkSearch();
        var closed = 0;
        motion.Flyout.Closed += (_, _) => closed++;
        win.Close();
        // Plays its exit with the card's.
        Assert.True(motion.IsClosing);
        Assert.False(vm.IsArtworkSearchOpen);
        Assert.True(PumpUntil(() => !win.IsVisible, 2000));
        PumpUntil(() => false, 100);
        Assert.False(motion.IsOpen);
        Assert.Equal(1, closed);
    }

    [AvaloniaFact]
    public void ArtworkSearch_ReopenDuringTheExit_ReversesFromWhereItIs()
    {
        var (vm, win, motion, content) = OpenArtworkSearch();
        try
        {
            vm.IsArtworkSearchOpen = false;
            PumpUntil(() => content.Opacity < 0.8, 500);
            var from = content.Opacity;
            vm.IsArtworkSearchOpen = true;   // a new search right after the dismiss
            Assert.True(content.Opacity >= from - 0.05, $"opacity jumped from {from} to {content.Opacity}");
            Assert.False(motion.IsClosing);
            Assert.True(PumpUntil(() => Settled(content)));
            // The exit's pending hide must not take the reopened pop-up down.
            PumpUntil(() => false, PillDialogHost.CloseDuration.Milliseconds + 150);
            Assert.True(motion.IsOpen);
            Assert.True(vm.IsArtworkSearchOpen);

            // And it still closes normally afterwards.
            AssertAnimatedClose(win, motion, content, () => vm.IsArtworkSearchOpen, () => vm.IsArtworkSearchOpen = false);
            // Reopening after a full close plays the entrance again.
            vm.IsArtworkSearchOpen = true;
            Assert.True(motion.IsOpen);
            Assert.Equal(0, content.Opacity);
            Assert.True(PumpUntil(() => Settled(content)));
        }
        finally { win.Close(); PumpUntil(() => !win.IsVisible); }
    }

    /// <summary>Owner 10-08: "remove the Find Online button inside of the Details tab". The
    /// header pill is the single entry point: the Details tab has no Find Metadata button and
    /// no leftover gap above its first field, and clicking the header pill opens the
    /// panel.</summary>
    [AvaloniaFact]
    public void DetailsTab_HasNoFindMetadata_HeaderPillOpensThePanel()
    {
        var (vm, win) = Editor("Details");
        try
        {
            var tabs = win.GetVisualDescendants().OfType<TabControl>().Single();
            var detailsRoot = (Control)tabs.Items.OfType<TabItem>().First(t => Equals(t.Header, "Details")).Content!;
            static string? Label(Button b) => b.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault()?.Text;
            var detailsButtons = detailsRoot.GetVisualDescendants().OfType<Button>().ToList();
            Assert.DoesNotContain(detailsButtons, b => b.Classes.Contains("find-metadata"));
            Assert.DoesNotContain(detailsButtons, b => b.Command == vm.OpenSearchPanelCommand);
            Assert.DoesNotContain(detailsButtons, b => Label(b) == "Find Metadata");

            // No leftover gap: with no Mixed hint and no applied banner, the first field (Title)
            // sits at the very top of the tab's stack.
            var stack = detailsRoot.GetVisualDescendants().OfType<StackPanel>().First(s => s.Spacing == 16);
            var first = stack.Children.First(c => c.IsVisible);
            Assert.Equal(0, first.Bounds.Y, 1);
            Assert.Contains(first.GetVisualDescendants().OfType<TextBox>(), t => t.Text == "monaco");

            var header = win.GetVisualDescendants().OfType<Button>()
                .Single(b => b.Command == vm.ToggleSearchPanelCommand);
            Assert.True(header.IsEffectivelyVisible);
            Assert.Equal("Find Metadata", Label(header));
            Assert.Contains("find-metadata", header.Classes);
            var centre = header.TranslatePoint(new Point(header.Bounds.Width / 2, header.Bounds.Height / 2), win)!.Value;
            win.MouseDown(centre, MouseButton.Left);
            win.MouseUp(centre, MouseButton.Left);
            Assert.True(vm.SearchPanel.IsOpen);
        }
        finally { win.Close(); PumpUntil(() => !win.IsVisible); }
    }

    [AvaloniaFact]
    public void AnimatedArtworkSearch_OpensAndClosesTheSameWay()
    {
        var (vm, win) = Editor("Animated Artwork");
        try
        {
            vm.AnimatedSearchStatus = "Searching…";
            vm.IsAnimatedArtworkSearchOpen = true;
            var motion = win.AnimatedSearchMotion!;
            var content = motion.Content!;
            Assert.True(motion.IsOpen);
            Assert.Equal(0, content.Opacity);
            Dispatcher.UIThread.RunJobs();
            AssertTiming(content, PillDialogHost.OpenFadeDuration, PillDialogHost.OpenMoveDuration, PillDialogHost.OpenEase);
            Assert.True(PumpUntil(() => Settled(content)));

            var corner = new Point(130, 790);
            AssertAnimatedClose(win, motion, content, () => vm.IsAnimatedArtworkSearchOpen, () =>
            {
                win.MouseDown(corner, MouseButton.Left);
                win.MouseUp(corner, MouseButton.Left);
            });
        }
        finally { win.Close(); PumpUntil(() => !win.IsVisible); }
    }

    [AvaloniaFact]
    public void AnimatedArtworkTab_HasNoInlineSearchBox_TheChooserOwnsSearching()
    {
        // Owner 11-02: the tab's own "Album name, or Apple Music link" box duplicated the
        // chooser's box (both bound to the same text). Only the chooser searches now.
        var (vm, win) = Editor("Animated Artwork");
        try
        {
            Assert.DoesNotContain(win.GetVisualDescendants().OfType<TextBox>(),
                b => b.IsEffectivelyVisible && b.KeyBindings.Any(k => k.Command == vm.SearchAnimatedCoverCommand));
            Assert.Contains(win.GetVisualDescendants().OfType<Button>(),
                b => b.Name == "SearchAnimatedArtworkButton" && b.IsEffectivelyVisible);
        }
        finally { win.Close(); PumpUntil(() => !win.IsVisible); }
    }

    [AvaloniaFact]
    public void AnimatedArtworkChooser_TypingASpace_KeepsWhatWasTyped()
    {
        // The chooser's box is now the only search box (the tab's own one went 11-03): an
        // artist name with a space must type through, not reach Space = Play/Pause.
        var apple = new AnimatedArtworkChooserTests.Apple();
        var http = new System.Net.Http.HttpClient(new AnimatedArtworkChooserTests.StubHandler(apple.Respond));
        var track = new Track
        {
            Id = Guid.NewGuid(), Title = "Taste", Artist = "Sabrina Carpenter", AlbumArtist = "Sabrina Carpenter",
            Album = "Short n' Sweet", AlbumId = Guid.NewGuid(), FilePath = "C:/m/does-not-exist/taste.flac",
        };
        var lib = new FakeLibraryService();
        lib.TrackList.Add(track);
        var vm = new MetadataViewModel(track, new SearchPopupsShotsTests.OkTags(), lib, new TestPersistenceService(),
            new FakeAnimatedCoverService(), itunes: new Noctis.Services.ITunesArtworkService(http),
            metadataSearch: new MetadataSearchPanelTests.FakeSearch());
        var (_, win) = Editor("Animated Artwork", vm);
        try
        {
            var search = vm.SearchAnimatedCoverCommand.ExecuteAsync(null);
            Assert.True(PumpUntil(() => search.IsCompleted, 5000), "search never finished");
            var motion = win.AnimatedSearchMotion!;
            var content = motion.Content!;
            Assert.True(PumpUntil(() => motion.IsOpen && Settled(content)), "chooser never settled open");
            var box = content.GetVisualDescendants().OfType<TextBox>().Single(b => b.Name == "ChooserSearchBox");
            box.Focus();
            Assert.True(PumpUntil(() => box.IsFocused));
            win.KeyTextInput("selena");
            win.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
            win.KeyTextInput(" ");
            win.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
            win.KeyTextInput("gomez");
            PumpUntil(() => false, 50);
            Assert.Equal("selena gomez", box.Text);
            Assert.Equal("selena gomez", vm.AnimatedSearchInput);
        }
        finally { win.Close(); PumpUntil(() => !win.IsVisible); }
    }

    [AvaloniaFact]
    public void AnimatedArtworkChooser_ShowsAGridOfAlbums_WithWorkingButtons_AndSearchesAgainFromItsOwnBox()
    {
        // Was: one album, labelled with the edited track's tags, and no way to refine the query
        // without closing the pop-up. Now: a card per album with a loop, quality buttons bound to
        // the window's VM from inside the pop-up, and a search box in the pop-up itself.
        var apple = new AnimatedArtworkChooserTests.Apple();
        var http = new System.Net.Http.HttpClient(new AnimatedArtworkChooserTests.StubHandler(apple.Respond));
        var track = new Track
        {
            Id = Guid.NewGuid(), Title = "Taste", Artist = "Sabrina Carpenter", AlbumArtist = "Sabrina Carpenter",
            Album = "Short n' Sweet", AlbumId = Guid.NewGuid(), FilePath = "C:/m/does-not-exist/taste.flac",
        };
        var lib = new FakeLibraryService();
        lib.TrackList.Add(track);
        var vm = new MetadataViewModel(track, new SearchPopupsShotsTests.OkTags(), lib, new TestPersistenceService(),
            new FakeAnimatedCoverService(), itunes: new Noctis.Services.ITunesArtworkService(http),
            metadataSearch: new MetadataSearchPanelTests.FakeSearch());
        var (_, win) = Editor("Animated Artwork", vm);
        try
        {
            var search = vm.SearchAnimatedCoverCommand.ExecuteAsync(null);
            Assert.True(PumpUntil(() => search.IsCompleted, 5000), "search never finished");
            var motion = win.AnimatedSearchMotion!;
            var content = motion.Content!;
            Assert.True(PumpUntil(() => motion.IsOpen && Settled(content)), "chooser never settled open");
            PumpUntil(() => false, 100);

            var texts = content.GetVisualDescendants().OfType<TextBlock>()
                .Where(t => t.IsEffectivelyVisible).Select(t => t.Text).ToList();
            Assert.Contains("Short n' Sweet (Deluxe)", texts);
            Assert.Equal(3, texts.Count(t => t == "Sabrina Carpenter"));
            Assert.Contains(texts, t => t != null && t.Contains("Clean", StringComparison.Ordinal));

            var qualityButtons = content.GetVisualDescendants().OfType<Button>()
                .Where(b => b.IsEffectivelyVisible && b.CommandParameter is AnimatedArtworkChoice).ToList();
            Assert.Equal(6, qualityButtons.Count);
            // Bound through $parent[Window] from inside the pop-up: a null command is a dead button.
            Assert.All(qualityButtons, b => Assert.Same(vm.SelectAnimatedArtworkResultCommand, b.Command));
            Assert.Equal(3, qualityButtons.Count(b => b.Classes.Contains("pill-primary")));
            var posters = content.GetVisualDescendants().OfType<Button>()
                .Where(b => b.IsEffectivelyVisible && b.Classes.Contains("chooser-poster")).ToList();
            Assert.Equal(3, posters.Count);
            Assert.All(posters, b => Assert.Same(vm.PreviewAnimatedArtworkResultCommand, b.Command));

            // Refine from the chooser's own box: a pasted link, Enter.
            var box = content.GetVisualDescendants().OfType<TextBox>().Single(b => b.Name == "ChooserSearchBox");
            Assert.Equal("Short n' Sweet — Sabrina Carpenter", box.Watermark);
            box.Focus();
            Assert.True(PumpUntil(() => box.IsFocused));
            win.KeyTextInput("https://music.apple.com/gb/album/short-n-sweet-deluxe/1795512297");
            PumpUntil(() => false, 50);
            win.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Assert.True(PumpUntil(() => !vm.IsSearchingAnimatedCover && vm.AnimatedArtworkSearchResults.Count == 1, 5000),
                $"re-search from the chooser did not run ({vm.AnimatedArtworkSearchResults.Count} results)");
            Assert.Equal("Short n' Sweet (Deluxe)", vm.AnimatedArtworkSearchResults[0].CollectionName);
            Assert.True(motion.IsOpen);
        }
        finally { win.Close(); PumpUntil(() => !win.IsVisible); }
    }
    // ── Owner 11-04: one chooser design for Artwork and Animated Artwork ──

    private static ITunesArtworkService.ArtworkCandidate Candidate(long id, string title) =>
        new(id, title, "Silk Sonic", "https://x/300.jpg", "https://x/1000.jpg", "https://x/max.jpg", "https://x/view");

    [AvaloniaFact]
    public void BothSearchPopups_AreTheSameChooserCard()
    {
        var (_, win) = Editor("Artwork");
        try
        {
            var still = Assert.IsType<ArtworkChooserCard>(win.ArtworkSearchMotion!.Content);
            var animated = Assert.IsType<ArtworkChooserCard>(win.AnimatedSearchMotion!.Content);
            Assert.NotSame(still, animated);
            Assert.Equal(Loc.T("Metadata.ChooseArtwork"), still.Title);
            Assert.Equal(Loc.T("Metadata.ChooseAnimatedArtwork"), animated.Title);

            // Owner 12-20: no heading over the search box ("Choose Animated Artwork" / "From
            // Apple Music" are gone from both); the title only names the card for a screen reader.
            foreach (var card in new[] { still, animated })
            {
                Assert.Equal(card.Title, Avalonia.Automation.AutomationProperties.GetName(card));
                var texts = card.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
                Assert.DoesNotContain(card.Title, texts);
                Assert.DoesNotContain("From Apple Music", texts);
                var box = card.GetLogicalDescendants().OfType<TextBox>().First(t => t.Name == "ChooserSearchBox");
                var stack = Assert.IsType<StackPanel>(((Control)box.Parent!).Parent);
                Assert.Same(box.Parent, stack.Children[0]);
            }
        }
        finally { win.Close(); PumpUntil(() => !win.IsVisible); }
    }

    [AvaloniaFact]
    public void ArtworkChooser_HasTheAnimatedTiles_StandardMaxPills_SearchBox_AndNoHoverZoom()
    {
        var (vm, win) = Editor("Artwork");
        try
        {
            vm.ArtworkSearchResults.Add(new ArtworkSearchResult(Candidate(1, "An Evening With Silk Sonic"), null));
            vm.ArtworkSearchResults.Add(new ArtworkSearchResult(Candidate(2, "Leave the Door Open"), null));
            vm.HasArtworkSearchResults = true;
            vm.IsArtworkSearchOpen = true;
            var motion = win.ArtworkSearchMotion!;
            var content = motion.Content!;
            Assert.True(PumpUntil(() => motion.IsOpen && Settled(content)), "pop-up never settled open");

            Assert.Single(content.GetVisualDescendants().OfType<TextBox>(), b => b.Name == "ChooserSearchBox");
            var pills = content.GetVisualDescendants().OfType<Button>()
                .Where(b => b.IsEffectivelyVisible && b.CommandParameter is ArtworkSearchChoice).ToList();
            Assert.Equal(4, pills.Count);
            Assert.All(pills, b => Assert.Same(vm.SelectArtworkChoiceCommand, b.Command));
            Assert.Equal(new object[] { Loc.T("Metadata.Max"), Loc.T("Metadata.Max") },
                pills.Where(b => b.Classes.Contains("pill-primary")).Select(b => b.Content!));
            Assert.Equal(new object[] { Loc.T("Metadata.Standard"), Loc.T("Metadata.Standard") },
                pills.Where(b => b.Classes.Contains("pill-secondary")).Select(b => b.Content!));

            // 12.png: hovering Standard / Max showed the album title, hanging off the card. The
            // title tooltip now sits on the text lines only.
            var card = (Visual)content;
            foreach (var pill in pills)
                for (Visual? v = pill; v != null && v != card; v = v.GetVisualParent())
                    Assert.Null(ToolTip.GetTip((Control)v));

            // Still covers don't preview: no hand, no tooltip, no play badge.
            var posters = content.GetVisualDescendants().OfType<Button>()
                .Where(b => b.IsEffectivelyVisible && b.Classes.Contains("chooser-poster")).ToList();
            Assert.Equal(2, posters.Count);
            Assert.All(posters, p => Assert.False(p.IsHitTestVisible));
            Assert.All(posters, p => Assert.Null(ToolTip.GetTip(p)));
            Assert.DoesNotContain(content.GetVisualDescendants().OfType<Border>(), b => b.Classes.Contains("play-badge") && b.IsEffectivelyVisible);

            // 11.png: the global hover zoom (Button:pointerover scale 1.045) grew a tile past the
            // grid's clip, its top edge cut flat. Nothing in the card zooms.
            foreach (var b in new[] { posters[0], pills[0], pills[1] })
            {
                ((IPseudoClasses)b.Classes).Set(":pointerover", true);
                Dispatcher.UIThread.RunJobs();
                Assert.True(b.RenderTransform is null || b.RenderTransform.Value.IsIdentity,
                    $"{string.Join(",", b.Classes)} zooms on hover");
                ((IPseudoClasses)b.Classes).Set(":pointerover", false);
            }
        }
        finally { win.Close(); PumpUntil(() => !win.IsVisible); }
    }

    [AvaloniaFact]
    public void AnimatedChooser_PostersPreview_AndDoNotZoomOnHover()
    {
        var apple = new AnimatedArtworkChooserTests.Apple();
        var http = new System.Net.Http.HttpClient(new AnimatedArtworkChooserTests.StubHandler(apple.Respond));
        var track = new Track
        {
            Id = Guid.NewGuid(), Title = "Taste", Artist = "Sabrina Carpenter", AlbumArtist = "Sabrina Carpenter",
            Album = "Short n' Sweet", AlbumId = Guid.NewGuid(), FilePath = "C:/m/does-not-exist/taste.flac",
        };
        var lib = new FakeLibraryService();
        lib.TrackList.Add(track);
        var vm = new MetadataViewModel(track, new SearchPopupsShotsTests.OkTags(), lib, new TestPersistenceService(),
            new FakeAnimatedCoverService(), itunes: new ITunesArtworkService(http),
            metadataSearch: new MetadataSearchPanelTests.FakeSearch());
        var (_, win) = Editor("Animated Artwork", vm);
        try
        {
            var search = vm.SearchAnimatedCoverCommand.ExecuteAsync(null);
            Assert.True(PumpUntil(() => search.IsCompleted, 5000), "search never finished");
            var motion = win.AnimatedSearchMotion!;
            var content = motion.Content!;
            Assert.True(PumpUntil(() => motion.IsOpen && Settled(content)), "chooser never settled open");
            var poster = content.GetVisualDescendants().OfType<Button>()
                .First(b => b.IsEffectivelyVisible && b.Classes.Contains("chooser-poster"));
            Assert.True(poster.IsHitTestVisible);
            Assert.Equal(Loc.T("Metadata.AnimPreviewTip"), ToolTip.GetTip(poster));
            ((IPseudoClasses)poster.Classes).Set(":pointerover", true);
            Dispatcher.UIThread.RunJobs();
            Assert.True(poster.RenderTransform is null || poster.RenderTransform.Value.IsIdentity);
        }
        finally { win.Close(); PumpUntil(() => !win.IsVisible); }
    }

    [AvaloniaFact]
    public async System.Threading.Tasks.Task ArtworkChooser_TypedQuery_SearchesItInsteadOfTheTags()
    {
        var urls = new List<string>();
        const string json = """
            {"resultCount":1,"results":[{"wrapperType":"collection","collectionType":"Album",
            "collectionId":1585120236,"artistName":"Bruno Mars, Anderson .Paak & Silk Sonic","collectionName":"An Evening With Silk Sonic",
            "collectionViewUrl":"https://music.apple.com/us/album/an-evening-with-silk-sonic/1585120236?uo=4",
            "artworkUrl100":"https://is1-ssl.mzstatic.com/image/thumb/Music/v4/aa/bb/x.jpg/100x100bb.jpg"}]}
            """;
        var http = new System.Net.Http.HttpClient(new AnimatedArtworkChooserTests.StubHandler(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            lock (urls) urls.Add(url);
            return System.Threading.Tasks.Task.FromResult(url.Contains("/search?", StringComparison.Ordinal)
                ? new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new System.Net.Http.StringContent(json) }
                : new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        }));
        var track = new Track { Title = "Skate", Artist = "Silk Sonic", Album = "Skate", FilePath = "C:/m/nope.flac" };
        var vm = new MetadataViewModel(track, new SearchPopupsShotsTests.OkTags(), new FakeLibraryService(), new TestPersistenceService(),
            new FakeAnimatedCoverService(), itunes: new ITunesArtworkService(http));
        await vm.InitializeAsync();

        vm.ArtworkSearchInput = "An Evening With Silk Sonic";
        await vm.SearchArtworkCommand.ExecuteAsync(null);

        Assert.True(vm.HasArtworkSearchResults, vm.ArtworkSearchStatus);
        Assert.Equal("An Evening With Silk Sonic", Assert.Single(vm.ArtworkSearchResults).CollectionName);
        Assert.Equal(string.Empty, vm.ArtworkSearchStatus);
        Assert.Equal("An Evening With Silk Sonic", vm.ArtworkSearchQueryHint);
        var searches = urls.Where(u => u.Contains("/search?", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(searches);
        Assert.All(searches, u => Assert.Contains("term=An%20Evening%20With%20Silk%20Sonic", u));

        // Empty box: the tags again, shown as the watermark.
        vm.ArtworkSearchInput = string.Empty;
        await vm.SearchArtworkCommand.ExecuteAsync(null);
        Assert.StartsWith("Skate — ", vm.ArtworkSearchQueryHint);
    }
}
