using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using System.ComponentModel;
using Noctis.Helpers;
using System.Collections.Generic;
using System.Linq;
using Noctis.ViewModels;
using Noctis.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Noctis.Views;

public partial class SettingsView : UserControl
{
    private const double PreampThumbSize = 14;
    private const double PreampDefault = 0.0;
    private const double CrossfadeDurationDefault = 6.0; // matches the Settings reset value

    private SettingsViewModel? _trackedViewModel;
    private readonly TranslateTransform _preampThumbTransform = new();
    private bool _isPreampDragging;
    private DateTime _lastPreampPressAt = DateTime.MinValue;
    private Point _lastPreampPressPosition;

    public SettingsView()
    {
        InitializeComponent();
        DeferTabPages();
        InitWarmUp();

        if (EqSavePresetButton.Flyout is Flyout eqPresetFlyout)
        {
            eqPresetFlyout.Opened += OnEqPresetFlyoutOpened;
            eqPresetFlyout.Closing += OnEqPresetFlyoutClosing;
        }

        // Settings search: the card index is built lazily on the first keystroke (all tab
        // panels exist by then) and applied on every change. Watch the property, not
        // TextChanged: the latter does not fire for a programmatic/bound Text set.
        SettingsSearchBox.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty) ApplySearch();
        };
        SettingsSearchBox.KeyDown += OnSearchBoxKeyDown;
        DataContextChanged += OnSettingsDataContextChanged;
        // The rail pill follows its row when the rows move or resize (no slide then).
        RailHost.LayoutUpdated += (_, _) =>
        {
            if (!_railPillSlidePending) PlaceRailPill(animate: false);
        };

        // Output Device picker: re-enumerate the endpoints as the dropdown opens, so a
        // just-plugged DAC (or a default-device change) shows up without leaving Settings.
        OutputDeviceCombo.DropDownOpened += (_, _) =>
            _trackedViewModel?.RefreshOutputDevicesCommand.Execute(null);

        // Pre-amp pill slider: the visible track/fill/thumb are drawn on a Canvas and
        // positioned from code-behind. The real Slider is transparent and only handles
        // pointer input (drag + double-press-to-reset), mirroring the metadata volume slider.
        PreampThumb.RenderTransform = _preampThumbTransform;
        PreampSlider.AddHandler(InputElement.PointerPressedEvent, OnPreampPointerPressed, RoutingStrategies.Tunnel);
        PreampSlider.AddHandler(InputElement.PointerMovedEvent, OnPreampPointerMoved, RoutingStrategies.Tunnel);
        PreampSlider.AddHandler(InputElement.PointerReleasedEvent, OnPreampPointerReleased, RoutingStrategies.Tunnel);
        PreampSlider.PointerCaptureLost += OnPreampCaptureLost;

        // Double-clicking a slider's knob snaps it back to the shipped default (the
        // island width and both opacity sliders). Defaults come from a fresh AppSettings
        // so this can never drift from what a new install gets.
        var defaults = new Noctis.Models.AppSettings();
        AttachThumbDoubleTapReset(IslandWidthSlider, defaults.PlaybackBarWidth);
        AttachThumbDoubleTapReset(QueueWidthSlider, defaults.QueuePanelWidth);
        AttachThumbDoubleTapReset(AudioBalanceSlider, defaults.AudioBalance);
        AttachThumbDoubleTapReset(PlayerBarOpacitySlider, defaults.PlaybackBarBackgroundOpacity);
        AttachThumbDoubleTapReset(BackgroundBlurSlider, defaults.BackgroundBlurAmount);
        AttachThumbDoubleTapReset(TrackBoxOpacitySlider, defaults.PlaybackBarTrackBoxOpacity);
        AttachThumbDoubleTapReset(MiniPlayerOpacitySlider, defaults.MiniPlayerBackgroundOpacity);
        PreampSlider.PropertyChanged += OnPreampSliderPropertyChanged;
        PreampSlider.SizeChanged += (_, _) => UpdatePreampVisual();
        DispatcherTimer.RunOnce(UpdatePreampVisual, TimeSpan.FromMilliseconds(10));

        // Drop focus from the ListenBrainz token box when the user clicks anywhere
        // outside it, same behaviour as the top-bar search box. Tunnel so it runs
        // before inner controls handle the press.
        AddHandler(PointerPressedEvent, OnSettingsPointerPressed, RoutingStrategies.Tunnel);

        // The EQ preset combo lives inside SettingsScrollViewer; its momentum-scroll
        // behavior would otherwise consume wheel events routed through it, including
        // events over the open dropdown. Suspend it while the dropdown is open so the
        // wheel reaches the popup's own ScrollViewer (same fix as the genre combo).
        if (this.FindControl<ComboBox>("EqPresetCombo") is { } eqCombo)
        {
            eqCombo.DropDownOpened += OnEqPresetDropDownOpened;
            eqCombo.DropDownClosed += OnEqPresetDropDownClosed;
        }

        // Plugins → Make your own plugin: three steps side by side, stacked on a narrow pane.
        MakePluginSteps.SizeChanged += (_, e) => LayoutMakePluginSteps(e.NewSize.Width);
        // Plugins: search + Install from file / folder / refresh (actions under the search box when
        // they don't fit beside it), and the cards per row from the page width.
        PluginsHeader.SizeChanged += (_, e) => LayoutPluginsHeader(e.NewSize.Width);
        PluginsTabPanel.SizeChanged += (_, e) => LayoutPluginGrid(e.NewSize.Width);
        // A plugin's page: on a narrow pane its settings' controls drop under their labels.
        PluginDetailPage.SizeChanged += (_, e) => LayoutPluginRows(e.NewSize.Width);
        // A plugin's own view shown here wears the same theme as in its window.
        PluginViewTheme.Apply(PluginViewHost);
    }

    /// <summary>Room the search box keeps beside the header's actions before they drop under it.</summary>
    internal const double PluginSearchMinWidth = 200;

    private void LayoutPluginsHeader(double width)
    {
        var stacked = width < PluginsHeaderActions.DesiredSize.Width + PluginSearchMinWidth;
        Grid.SetRow(PluginsHeaderActions, stacked ? 1 : 0);
        Grid.SetColumn(PluginsHeaderActions, stacked ? 0 : 1);
        Grid.SetColumnSpan(PluginsHeaderActions, stacked ? 2 : 1);
        Grid.SetColumnSpan(PluginSearchBox, stacked ? 2 : 1);
        PluginsHeaderActions.HorizontalAlignment = stacked ? Avalonia.Layout.HorizontalAlignment.Left : Avalonia.Layout.HorizontalAlignment.Stretch;
        PluginsHeaderActions.Margin = stacked ? new Thickness(0, 8, 0, 0) : new Thickness(10, 0, 0, 0);
    }

    /// <summary>Narrowest a plugin card gets before the grid drops a column, and the gap between cards.</summary>
    internal const double PluginCardMinWidth = 190;
    internal const double PluginCardGap = 12;
    internal const int PluginGridMaxColumns = 4;

    /// <summary>Cards per row for a page <paramref name="width"/> wide: as many as fit at
    /// <see cref="PluginCardMinWidth"/>, at least one, at most <see cref="PluginGridMaxColumns"/>.</summary>
    internal static int PluginGridColumnsFor(double width)
        => Math.Clamp((int)Math.Floor((width + PluginCardGap) / (PluginCardMinWidth + PluginCardGap)), 1, PluginGridMaxColumns);

    private void LayoutPluginGrid(double width)
    {
        if (width <= 0 || DataContext is not SettingsViewModel vm) return;
        var columns = PluginGridColumnsFor(width);
        if (vm.PluginGridColumns != columns) vm.PluginGridColumns = columns;
    }

    // ── A plugin's page ──

    private double _pluginGridScrollOffset;
    private PluginCardItem? _openedPluginCard;

    /// <summary>
    /// The page opens at the top with the back button focused (keyboard users land on it); going
    /// back restores where the grid was scrolled and puts focus on the card that opened the page.
    /// </summary>
    private void OnPluginDetailChanged(SettingsViewModel vm)
    {
        // From the grid the page comes in from the right (back from a view it came from the left).
        PluginDetailPage.Classes.Set("from-left", false);
        PluginDetailPage.Classes.Set("from-right", true);
        if (vm.SelectedPluginCard is { } card)
        {
            if (_openedPluginCard is null) _pluginGridScrollOffset = SettingsScrollViewer.Offset.Y;
            _openedPluginCard = card;
            ScrollToTop();
            Dispatcher.UIThread.Post(() =>
            {
                if (PluginDetailHost.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Name == "PluginBackButton") is { } back)
                    back.Focus(NavigationMethod.Unspecified); // focus moves (Tab goes on from Back), no ring for a mouse click
            }, DispatcherPriority.Loaded);
            return;
        }

        var opened = _openedPluginCard;
        _openedPluginCard = null;
        if (opened is null) return;
        var offset = _pluginGridScrollOffset;
        Dispatcher.UIThread.Post(() =>
        {
            SettingsScrollViewer.Offset = new Vector(SettingsScrollViewer.Offset.X, offset);
            var cardButton = PluginsListPage.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(b => b.Classes.Contains("plugin-card") && ReferenceEquals(b.DataContext, opened));
            cardButton?.Focus(NavigationMethod.Unspecified);
        }, DispatcherPriority.Loaded);
    }

    /// <summary>Below this page width a plugin setting's control sits under its label (the slider
    /// alone is 248 wide).</summary>
    internal const double PluginRowStackWidth = 520;

    private void LayoutPluginRows(double width) => PluginDetailPage.Classes.Set("narrow", width > 0 && width < PluginRowStackWidth);

    // ── A plugin's own view, in place of its page ──

    /// <summary>
    /// The size this view needs to give an open plugin view the room it needs (PluginViewSize) with
    /// the rail, the header and the margins around it; null once
    /// the view leaves. MainWindow grows the Settings card to it (SizeSettingsCard).
    /// </summary>
    public event Action<Size?>? CardSizeRequested;

    private Noctis.Services.Plugins.PluginViewEntry? _shownPluginView;

    /// <summary>
    /// The view opens with the Back pill focused and asks for the card size it needs; it leaves
    /// with the card back to its own size and, on Back, focus on the view's Open button. The page
    /// it covered comes back from the left (it went out that way).
    /// </summary>
    private void OnPluginViewChanged(SettingsViewModel vm)
    {
        if (vm.OpenPluginViewEntry is { } view)
        {
            _shownPluginView = view;
            PluginDetailPage.Classes.Set("from-right", false);
            PluginDetailPage.Classes.Set("from-left", true);
            Dispatcher.UIThread.Post(() =>
            {
                if (!ReferenceEquals(vm.OpenPluginViewEntry, view)) return;
                CardSizeRequested?.Invoke(PluginViewCardSize(view));
                PluginViewBackButton.Focus(NavigationMethod.Unspecified);
            }, DispatcherPriority.Loaded);
            return;
        }

        var left = _shownPluginView;
        _shownPluginView = null;
        if (left is null) return;
        CardSizeRequested?.Invoke(null);
        Dispatcher.UIThread.Post(() =>
        {
            // Not when Settings closed or moved to another tab or plugin meanwhile.
            if (vm.IsPluginViewOpen || !PluginDetailPage.IsEffectivelyVisible) return;
            var buttons = PluginDetailHost.GetVisualDescendants().OfType<Button>().ToList();
            var target = buttons.FirstOrDefault(b => ReferenceEquals(b.DataContext, left))
                         ?? buttons.FirstOrDefault(b => b.Name == "PluginBackButton");
            target?.Focus(NavigationMethod.Unspecified);
        }, DispatcherPriority.Loaded);
    }

    /// <summary>What this view needs for <paramref name="view"/>: the view's size plus everything
    /// around its frame (this view's size minus the frame's, as laid out now).</summary>
    private Size PluginViewCardSize(Noctis.Services.Plugins.PluginViewEntry view)
    {
        var frame = PluginViewFrame.Bounds.Size;
        var size = PluginViewSize(view.ReadSizeHint(), PluginViewHost.Content as Control);
        return new Size(size.Width + Bounds.Width - frame.Width, size.Height + Bounds.Height - frame.Height);
    }

    /// <summary>
    /// The room a plugin view needs in place of its page: its minimum size (PluginViewWindow.Resolve,
    /// no screen cap: the main window caps the card; the hint's minimum, else 480 x 360), and on a
    /// size-to-content axis the control's own desired size, never under that minimum. Not the
    /// preferred window size (1000 x 680 by default): that is for the pop-out window, and asking it
    /// of the card made every plugin view grow Settings far past its other pages (Discord "Fix.
    /// That. Modal.", 11-06). The card never shrinks below its own size, so most views just fill it.
    /// </summary>
    internal static Size PluginViewSize(Noctis.Services.Plugins.PluginViewSizeHint hint, Control? content)
    {
        var size = PluginViewWindow.Resolve(hint, null);
        double width = size.MinWidth, height = size.MinHeight;
        var byWidth = size.SizeToContent.HasFlag(SizeToContent.Width);
        var byHeight = size.SizeToContent.HasFlag(SizeToContent.Height);
        if (content is not null && (byWidth || byHeight))
        {
            content.Measure(new Size(byWidth ? double.PositiveInfinity : size.Width, byHeight ? double.PositiveInfinity : size.Height));
            if (byWidth) width = Math.Max(size.MinWidth, content.DesiredSize.Width);
            if (byHeight) height = Math.Max(size.MinHeight, content.DesiredSize.Height);
            content.InvalidateMeasure(); // its slot measures it again with the real room
        }
        return new Size(width, height);
    }

    /// <summary>The page header's "..." menu: Visit homepage (its address in the tooltip) and Open
    /// folder, the two quiet actions that used to be big pills. Rows light up in the accent like
    /// the Queue Rows drop-downs (owner 10-29).</summary>
    internal static List<MenuItem> PluginMoreMenuItems(SettingsViewModel vm, PluginCardItem card)
    {
        var items = new List<MenuItem>();
        if (card.HasHomepage)
        {
            var homepage = new MenuItem
            {
                Name = "PluginPageHomepageItem",
                Classes = { "accent-rows" },
                Header = Noctis.Localization.Loc.T("Plugins.Detail.Homepage"),
                Command = vm.OpenPluginHomepageCommand,
                CommandParameter = card,
            };
            ToolTip.SetTip(homepage, card.Homepage);
            items.Add(homepage);
        }
        if (card.Installed is { } plugin)
            items.Add(new MenuItem
            {
                Name = "PluginPageFolderItem",
                Classes = { "accent-rows" },
                Header = Noctis.Localization.Loc.T("Plugins.OpenPluginFolder"),
                Command = vm.OpenPluginDirectoryCommand,
                CommandParameter = plugin,
            });
        // Uninstall here too (Discord feedback 11-03: "no way to remove plugins"): the red row at
        // the bottom of the page is easy to miss on a plugin with many settings.
        if (card.Installed is { } installed)
            items.Add(new MenuItem
            {
                Name = "PluginPageUninstallItem",
                Classes = { "danger" },
                Header = Noctis.Localization.Loc.T("Plugins.Remove"),
                Command = vm.RemovePluginCommand,
                CommandParameter = installed,
            });
        return items;
    }

    /// <summary>The menu last opened from a plugin page's "..." button (tests).</summary>
    internal MenuFlyout? PluginMoreMenu { get; private set; }

    private void OnPluginMoreClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.DataContext is not PluginCardItem card || DataContext is not SettingsViewModel vm) return;
        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        // Closes with the pop like every other menu (the style only opens it that way).
        MenuOpenAnimation.SetEnableFlyoutClose(menu, true);
        foreach (var item in PluginMoreMenuItems(vm, card)) menu.Items.Add(item);
        if (menu.Items.Count == 0) return;
        PluginMoreMenu = menu;
        menu.ShowAt(button);
    }

    /// <summary>Below this width the three Make your own plugin steps stack: side by side, each
    /// column would wrap its one line into four or five.</summary>
    internal const double MakePluginStepsStackWidth = 560;

    private bool _makePluginStepsStacked;

    private void LayoutMakePluginSteps(double width)
    {
        var stacked = width < MakePluginStepsStackWidth;
        if (stacked == _makePluginStepsStacked) return;
        _makePluginStepsStacked = stacked;
        var grid = MakePluginSteps;
        grid.ColumnDefinitions = new ColumnDefinitions(stacked ? "*" : "*,*,*");
        grid.RowDefinitions = new RowDefinitions(stacked ? "Auto,Auto,Auto" : "Auto");
        for (var i = 0; i < grid.Children.Count; i++)
        {
            var step = grid.Children[i];
            Grid.SetColumn(step, stacked ? 0 : i);
            Grid.SetRow(step, stacked ? i : 0);
            step.Margin = i == 0 ? default : stacked ? new Thickness(0, 12, 0, 0) : new Thickness(16, 0, 0, 0);
        }
    }

    // ── Settings search ──

    private SettingsSearchIndex? _searchIndex;

    /// <summary>Test hook: the index as built so far (null until the first query).</summary>
    internal SettingsSearchIndex? SearchIndexForTests => _searchIndex;
    internal void ApplySearchForTests() => ApplySearch();

    /// <summary>
    /// Section key → x:Name of its page panel. The index is keyed by the section key so the
    /// rail badge counts line up (they never did for "Account &amp; Sync", whose panel name
    /// differed from its key).
    /// </summary>
    internal static readonly (string Tab, string PanelName)[] TabPanels =
    {
        (SettingsViewModel.TabGeneral, "GeneralTabPanel"),
        (SettingsViewModel.TabAppearance, "AppearanceTabPanel"),
        (SettingsViewModel.TabPlayer, "PlayerTabPanel"),
        (SettingsViewModel.TabLyrics, "LyricsTabPanel"),
        (SettingsViewModel.TabShortcuts, "ShortcutsTabPanel"),
        (SettingsViewModel.TabAudio, "AudioTabPanel"),
        (SettingsViewModel.TabLibrary, "LibraryTabPanel"),
        (SettingsViewModel.TabAdvanced, "AdvancedTabPanel"),
        (SettingsViewModel.TabAccountDevices, "AccountSyncTabPanel"),
        (SettingsViewModel.TabIntegrations, "IntegrationsTabPanel"),
        (SettingsViewModel.TabPlugins, "PluginsTabPanel"),
        (SettingsViewModel.TabStatistics, "StatisticsTabPanel"),
        (SettingsViewModel.TabAbout, "AboutTabPanel"),
    };

    private SettingsSearchIndex EnsureSearchIndex()
    {
        if (_searchIndex is not null) return _searchIndex;
        // The index reads every card's text and visibility, which needs each page bound.
        foreach (var (tab, _) in TabPanels)
            RealizeTabPage(tab);
        var panels = new List<(string Tab, Control Panel)>();
        foreach (var (tab, name) in TabPanels)
        {
            if (this.FindControl<Control>(name) is { } panel)
            {
                RealizeListRows(panel);
                panels.Add((tab, panel));
            }
        }
        return _searchIndex = SettingsSearchIndex.Build(panels);
    }

    /// <summary>
    /// Rows a list builds from a template (the Shortcuts tab's actions and groups, General's
    /// sidebar pages) only exist once the list is laid out, and a page never shown is never
    /// laid out: "Play / Pause" found nothing until the Shortcuts tab had been opened. Builds
    /// those rows (templates only, no layout) so the index sees their labels.
    /// </summary>
    private static void RealizeListRows(Control panel)
    {
        var done = new HashSet<ItemsControl>();
        bool found;
        do
        {
            found = false;
            // Repeat: a row can hold a list of its own (a shortcut group's rows).
            foreach (var list in Avalonia.LogicalTree.LogicalExtensions.GetLogicalDescendants(panel).OfType<ItemsControl>().ToList())
            {
                // Pickers' entries are choices, not setting labels, and live in a popup.
                if (list is ComboBox || !done.Add(list)) continue;
                found = true;
                list.ApplyTemplate();
                foreach (var presenter in list.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ItemsPresenter>())
                    presenter.ApplyTemplate();
                foreach (var row in list.GetRealizedContainers())
                {
                    if (row is Avalonia.Controls.Presenters.ContentPresenter cp) cp.ApplyTemplate();
                    else if (row is TemplatedControl tc) tc.ApplyTemplate();
                }
            }
        } while (found);
    }

    // ── Lazy tab pages (GitHub #139) ──

    // All thirteen pages used to join the tree on the first open, though only one shows:
    // styling ~2,100 controls allocated ~35 MB at once (headless Release harness,
    // SettingsOpenCostTests), and the gen1/gen2 collections that followed paused every
    // thread, the audio render thread included — an audible skip on Linux. The pages are
    // still built here (x:Name fields, the code-behind wiring), but each one stays out of
    // the tree until its tab is first shown, and then stays in.
    private Panel? _tabHost;
    private readonly List<Control> _tabHostOrder = new();
    private readonly Dictionary<string, Control> _deferredTabPages = new();

    /// <summary>Test hook: the pages still waiting for their first visit.</summary>
    internal IReadOnlyCollection<string> DeferredTabsForTests => _deferredTabPages.Keys;

    private void DeferTabPages()
    {
        foreach (var (tab, name) in TabPanels)
        {
            if (this.FindControl<Control>(name) is not { Parent: Panel host } page) continue;
            if (_tabHost is null)
            {
                _tabHost = host;
                _tabHostOrder.AddRange(host.Children);
            }
            if (!ReferenceEquals(host, _tabHost)) continue;
            host.Children.Remove(page);
            _deferredTabPages[tab] = page;
        }
    }

    /// <summary>Puts <paramref name="tab"/>'s page back in its original slot.</summary>
    private void RealizeTabPage(string tab)
    {
        if (FinishPartialPage(tab)) return; // the warm-up had started on it
        if (_tabHost is null || !_deferredTabPages.Remove(tab, out var page)) return;
        InsertTabPage(page);
    }

    private void InsertTabPage(Control page)
    {
        var host = _tabHost!;
        var order = _tabHostOrder.IndexOf(page);
        var index = host.Children.Count(c => _tabHostOrder.IndexOf(c) < order);
        host.Children.Insert(index, page);
    }

    // ── Page switch motion (owner 11-14: "clean and smooth" through the categories) ──

    // The outgoing page goes at once (the pages share one StackPanel: two visible would stack,
    // and keeping the old one drawing would double the cost of the heaviest frame); the
    // incoming one fades in from a few px below (a page further down the rail) or above (one
    // further up). The glide
    // starts after the page's first layout pass (Loaded priority): a page's first visit styles
    // and lays out hundreds of controls, and a transition started with the click had most of
    // its 200 ms used up before the first frame showed, which read as a plain swap.
    internal const double PageEnterOffset = 10;
    internal static readonly TimeSpan PageEnterDuration = TimeSpan.FromMilliseconds(200);
    internal static readonly TimeSpan RailPillDuration = TimeSpan.FromMilliseconds(220);
    // PluginPageEase's curve: a quick start that settles softly, no overshoot.
    private static readonly Avalonia.Animation.Easings.Easing MotionEase = new CubicBezierEase(0.2, 0.9, 0.3, 1);

    private string? _shownTab;
    private Control? _enteringPage;
    private int _pageMotionGeneration;

    /// <summary>The app's reduce-motion switch (inherited); on, every switch here is instant.</summary>
    private bool MotionOff => Noctis.Controls.TransportGlyph.GetReduceMotion(this);

    private Control? TabPageFor(string? tab)
    {
        foreach (var (key, name) in TabPanels)
            if (key == tab) return this.FindControl<Control>(name);
        return null;
    }

    private static Avalonia.Media.Transformation.TransformOperations Translate(double x, double y)
    {
        var builder = Avalonia.Media.Transformation.TransformOperations.CreateBuilder(1);
        builder.AppendTranslate(x, y);
        return builder.Build();
    }

    /// <summary>A page at rest: fully opaque, no offset, nothing running.</summary>
    private static void SettlePage(Control page)
    {
        // Transitions first: dropping them ends a running glide on its local (end) value.
        page.ClearValue(TransitionsProperty);
        page.ClearValue(OpacityProperty);
        page.ClearValue(RenderTransformProperty);
    }

    /// <summary>
    /// Brings <paramref name="tab"/>'s page on (realizing it on its first visit). With
    /// <paramref name="animate"/> it glides in; a switch during a glide settles the page that was
    /// coming in at once and starts the new one from its own start, so nothing is left half faded.
    /// </summary>
    private void ShowTabPage(string tab, bool animate)
    {
        var previous = _shownTab;
        _shownTab = tab;
        RealizeTabPage(tab);
        var page = TabPageFor(tab);
        var generation = ++_pageMotionGeneration;

        if (_enteringPage is { } entering && !ReferenceEquals(entering, page)) SettlePage(entering);
        _enteringPage = null;
        if (TabPageFor(previous) is { } left && !ReferenceEquals(left, page)) SettlePage(left);
        if (page is null) return;

        var vm = _trackedViewModel;
        if (!animate || previous is null || previous == tab || vm is null || MotionOff || !IsEffectivelyVisible)
        {
            SettlePage(page);
            return;
        }

        var keys = vm.Sections.Select(s => s.Key).ToList();
        var direction = keys.IndexOf(tab) >= keys.IndexOf(previous) ? 1 : -1;
        page.Transitions = null; // the start state goes on instantly
        page.Opacity = 0;
        page.RenderTransform = Translate(0, direction * PageEnterOffset);
        _enteringPage = page;
        Dispatcher.UIThread.Post(() =>
        {
            if (generation != _pageMotionGeneration) return; // another switch took over
            page.Transitions = new Avalonia.Animation.Transitions
            {
                new Avalonia.Animation.DoubleTransition { Property = OpacityProperty, Duration = PageEnterDuration, Easing = MotionEase },
                new Avalonia.Animation.TransformOperationsTransition { Property = RenderTransformProperty, Duration = PageEnterDuration, Easing = MotionEase },
            };
            page.Opacity = 1;
            page.RenderTransform = Translate(0, 0);
        }, DispatcherPriority.Loaded);
    }

    // ── Rail selection pill ──

    private readonly List<Button> _railRows = new();
    private Rect _railPillRect;
    private bool _railPillSlidePending;

    /// <summary>
    /// A switch: the pill slides once the new page has been laid out, in step with the page's
    /// glide (started with the click, a first visit's layout pass ate most of the slide). The
    /// rows don't move on a switch, so layout passes in between leave the pill where it is.
    /// </summary>
    private void SlideRailPill()
    {
        if (MotionOff || !IsEffectivelyVisible)
        {
            PlaceRailPill(animate: false);
            return;
        }
        if (_railPillSlidePending) return; // one slide per frame, to the row selected by then
        _railPillSlidePending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _railPillSlidePending = false;
            PlaceRailPill(animate: true);
        }, DispatcherPriority.Loaded);
    }

    private Button? ActiveRailRow()
    {
        if (_railRows.Count == 0 || _railRows.Any(r => TopLevel.GetTopLevel(r) is null))
        {
            _railRows.Clear();
            _railRows.AddRange(RailHost.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("rail-item")));
        }
        return _railRows.FirstOrDefault(r => r.DataContext is SettingsSection { IsSelected: true });
    }

    /// <summary>
    /// Puts the accent pill under the selected rail row. On a switch (<paramref name="animate"/>)
    /// it slides there; when the rows themselves move or resize (window size, Interface Size) it
    /// follows at once.
    /// </summary>
    private void PlaceRailPill(bool animate)
    {
        var pill = RailSelectionPill;
        var row = ActiveRailRow();
        if (row is null || !row.IsEffectivelyVisible || row.Bounds.Width <= 0
            || row.TranslatePoint(default, RailHost) is not { } origin)
        {
            if (_railPillRect != default) pill.Opacity = 0;
            _railPillRect = default;
            return;
        }

        var rect = new Rect(origin, row.Bounds.Size);
        if (rect == _railPillRect) return;
        var slide = animate && _railPillRect != default && !MotionOff && IsEffectivelyVisible;
        if (rect.Size != _railPillRect.Size)
        {
            pill.Width = rect.Width;
            pill.Height = rect.Height;
        }
        // One Transitions instance for the pill's life: a second switch mid-slide then turns it
        // from where it is (a fresh instance would restart it from the old target).
        var transitions = _railPillTransitions ??= new Avalonia.Animation.Transitions
        {
            new Avalonia.Animation.TransformOperationsTransition { Property = RenderTransformProperty, Duration = RailPillDuration, Easing = MotionEase },
        };
        pill.Transitions = slide ? transitions : null; // null also ends a running slide
        pill.RenderTransform = Translate(rect.X, rect.Y);
        pill.Transitions = transitions; // re-arming never animates
        pill.Opacity = 1;
        _railPillRect = rect;
    }

    private Avalonia.Animation.Transitions? _railPillTransitions;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == Noctis.Controls.TransportGlyph.ReduceMotionProperty)
            Classes.Set("motion-off", MotionOff);
    }

    /// <summary>Focus the rail's search box (Ctrl+F while the modal is open).</summary>
    public void FocusSearch()
    {
        SettingsSearchBox.Focus();
        SettingsSearchBox.SelectAll();
    }

    private void ApplySearch()
    {
        var query = SettingsSearchBox.Text ?? string.Empty;
        // Nothing to restore and nothing to hide: don't walk the tree for an empty box.
        if (_searchIndex is null && query.Trim().Length == 0) return;
        var index = EnsureSearchIndex();
        index.Apply(query);

        if (DataContext is not SettingsViewModel vm) return;
        var counts = index.CountByTab(query);
        foreach (var section in vm.Sections)
            section.MatchCount = counts.TryGetValue(section.Key, out var n) ? n : 0;

        // Typing something the current section doesn't contain jumps to the first section
        // that does, so the user never stares at an empty page.
        if (query.Trim().Length > 0 && !counts.ContainsKey(vm.SelectedSettingsTab))
        {
            var first = vm.Sections.FirstOrDefault(sct => sct.MatchCount > 0);
            if (first is not null) vm.SelectedSettingsTab = first.Key;
        }
    }

    private void OnSearchBoxKeyDown(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape when !string.IsNullOrEmpty(SettingsSearchBox.Text):
                // First Escape clears the query; the next one closes Settings as usual.
                SettingsSearchBox.Text = string.Empty;
                e.Handled = true;
                break;
            case Key.Return when DataContext is SettingsViewModel vm:
                if (_searchIndex?.FirstMatch(SettingsSearchBox.Text ?? string.Empty, vm.SelectedSettingsTab) is { } hit)
                {
                    if (hit.Tab != vm.SelectedSettingsTab) vm.SelectedSettingsTab = hit.Tab;
                    hit.Card.BringIntoView();
                }
                e.Handled = true;
                break;
        }
    }

    // Enter in the ffmpeg path box re-probes the path so the user gets an explicit
    // "validate now" affordance after pasting. The Text binding already updates the
    // status live on each edit; this is a deliberate confirmation step.
    private void OnFfmpegPathKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Return && DataContext is SettingsViewModel vm)
        {
            vm.RefreshFfmpegStatus();
            e.Handled = true;
        }
    }

    // Enter in the profile name box commits the edit and drops focus, so the caret/edit
    // affordance disappears (same defocus target used when clicking outside the token box).
    private void OnProfileNameKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Return)
        {
            SettingsScrollViewer?.Focus(NavigationMethod.Pointer);
            e.Handled = true;
        }
    }

    private void OnEqPresetDropDownOpened(object? sender, EventArgs e)
    {
        if (SettingsScrollViewer is not null)
            SmoothScrollBehavior.SetIsEnabled(SettingsScrollViewer, false);
    }

    private void OnEqPresetDropDownClosed(object? sender, EventArgs e)
    {
        if (SettingsScrollViewer is not null)
            SmoothScrollBehavior.SetIsEnabled(SettingsScrollViewer, true);
    }

    // ── Save EQ preset flyout (GitHub #95) ──

    // The flyout's content attaches each time it opens: start from a clean state, prefill
    // the selected user preset's name (so re-saving overwrites it) and focus the box.
    private void OnEqPresetNameBoxAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is not TextBox box || DataContext is not SettingsViewModel vm) return;
        vm.EqPresetSaveError = "";
        if (string.IsNullOrEmpty(vm.NewEqPresetName) && vm.UserEqPresetNames.Contains(vm.SelectedEqPresetName))
            vm.NewEqPresetName = vm.SelectedEqPresetName;
        Dispatcher.UIThread.Post(() =>
        {
            box.Focus();
            box.SelectAll();
        }, DispatcherPriority.Input);
    }

    private void OnEqPresetNameKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Return)
        {
            SaveEqPresetFromFlyout();
            e.Handled = true;
        }
    }

    private void OnEqSavePresetClick(object? sender, RoutedEventArgs e) => SaveEqPresetFromFlyout();

    // Open/close motion: the custom theme editor's 180ms CubicEaseOut fade + 0.96 scale
    // (ThemeEditorDialog), played on the FlyoutPresenter. Same recipe as ColorPickerFlyout:
    // the first Closing is cancelled so the fade-out can play, then the real Hide runs.
    private static readonly TimeSpan EqPresetMotionDuration = TimeSpan.FromMilliseconds(180);
    private static readonly Avalonia.Media.Transformation.TransformOperations EqPresetShrunk =
        Avalonia.Media.Transformation.TransformOperations.Parse("scale(0.96)");
    private static readonly Avalonia.Media.Transformation.TransformOperations EqPresetRest =
        Avalonia.Media.Transformation.TransformOperations.Parse("scale(1)");
    private Control? _eqPresetMotionBody;
    private bool _eqPresetCloseHeld;

    private static Avalonia.Animation.Transitions BuildEqPresetMotion() => new()
    {
        new Avalonia.Animation.DoubleTransition { Property = OpacityProperty, Duration = EqPresetMotionDuration, Easing = new Avalonia.Animation.Easings.CubicEaseOut() },
        new Avalonia.Animation.TransformOperationsTransition { Property = RenderTransformProperty, Duration = EqPresetMotionDuration, Easing = new Avalonia.Animation.Easings.CubicEaseOut() },
    };

    private void OnEqPresetFlyoutOpened(object? sender, EventArgs e)
    {
        _eqPresetCloseHeld = false;
        var body = EqPresetFlyoutBody.FindAncestorOfType<FlyoutPresenter>() ?? (Control)EqPresetFlyoutBody;
        if (!ReferenceEquals(_eqPresetMotionBody, body))
        {
            _eqPresetMotionBody = body;
            body.PropertyChanged += OnEqPresetMotionBodyPropertyChanged;
        }
        body.Transitions = null;
        body.RenderTransformOrigin = RelativePoint.Center;
        body.Opacity = 0;
        body.RenderTransform = EqPresetShrunk;
        body.Transitions = BuildEqPresetMotion();
        Dispatcher.UIThread.Post(() =>
        {
            body.Opacity = 1;
            body.RenderTransform = EqPresetRest;
        }, DispatcherPriority.Render);
    }

    private void OnEqPresetFlyoutClosing(object? sender, CancelEventArgs e)
    {
        if (_eqPresetCloseHeld)
        {
            _eqPresetCloseHeld = false;
            return;
        }
        if (_eqPresetMotionBody is not { } body) return;

        e.Cancel = true;
        _eqPresetCloseHeld = true;
        body.Transitions = BuildEqPresetMotion();
        Dispatcher.UIThread.Post(() =>
        {
            body.Opacity = 0;
            body.RenderTransform = EqPresetShrunk;
        }, DispatcherPriority.Render);
    }

    private void OnEqPresetMotionBodyPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != OpacityProperty || !_eqPresetCloseHeld) return;
        if (sender is not Control body || body.Opacity > 0.001) return;
        EqSavePresetButton.Flyout?.Hide();
    }

    /// <summary>Closes the flyout on success; a refused name keeps it open with the reason shown.</summary>
    private void SaveEqPresetFromFlyout()
    {
        if (DataContext is not SettingsViewModel vm) return;
        if (vm.SaveUserEqPreset(vm.NewEqPresetName))
            EqSavePresetButton.Flyout?.Hide();
    }

    private void OnSettingsPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var tokenBox = this.FindControl<TextBox>("ListenBrainzTokenBox");
        if (tokenBox is not { IsFocused: true })
            tokenBox = this.FindControl<TextBox>("ListenBrainzApiUrlBox");
        if (tokenBox is not { IsFocused: true })
            return;

        bool insideBox = false;
        if (e.Source is Visual clickSource)
        {
            Visual? v = clickSource;
            while (v != null)
            {
                if (ReferenceEquals(v, tokenBox)) { insideBox = true; break; }
                v = v.GetVisualParent();
            }
        }

        if (!insideBox)
            Dispatcher.UIThread.Post(() => SettingsScrollViewer.Focus(NavigationMethod.Pointer),
                DispatcherPriority.Background);
    }

    private void OnSettingsDataContextChanged(object? sender, EventArgs e)
    {
        if (_trackedViewModel != null)
            _trackedViewModel.PropertyChanged -= OnSettingsViewModelPropertyChanged;

        _trackedViewModel = DataContext as SettingsViewModel;

        if (_trackedViewModel != null)
        {
            _trackedViewModel.PropertyChanged += OnSettingsViewModelPropertyChanged;
            ShowTabPage(_trackedViewModel.SelectedSettingsTab, animate: false);
            PlaceRailPill(animate: false);
        }
    }

    private void OnSettingsViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            // The media-folders card is the first card on the Library tab (the view model
            // already switched tabs), so landing there is just a scroll to the top.
            // The lyrics page's island ⋯ ▸ Lyrics background settings (the tab switch came first).
            case nameof(SettingsViewModel.LyricsBackgroundScrollRequest):
                ScrollToLyricsBackground();
                break;
            case nameof(SettingsViewModel.MediaFoldersScrollRequest):
            case nameof(SettingsViewModel.SelectedSettingsTab):
                if (_trackedViewModel is { } selected)
                {
                    ShowTabPage(selected.SelectedSettingsTab, animate: true);
                    SlideRailPill();
                }
                NoteWarmUpActivity(WarmUpIdle); // the glide and the pill first
                ScrollToTop();
                Dispatcher.UIThread.Post(LogStyleProbe, DispatcherPriority.Background);
                break;

            // Phone app / Web Remote / Local API turned on: their body glides open below the
            // fold (Local API is the page's last card), so follow the card down as it grows.
            case nameof(SettingsViewModel.SelectedPluginCard):
                if (_trackedViewModel is { } pluginsVm) OnPluginDetailChanged(pluginsVm);
                break;
            case nameof(SettingsViewModel.OpenPluginViewEntry):
                if (_trackedViewModel is { } viewVm) OnPluginViewChanged(viewVm);
                break;

            case nameof(SettingsViewModel.IsPhoneCardOpen):
                if (_trackedViewModel?.IsPhoneCardOpen == true) FollowReveal(PhoneCard, PhoneBody);
                break;
            case nameof(SettingsViewModel.IsWebRemoteCardOpen):
                if (_trackedViewModel?.IsWebRemoteCardOpen == true) FollowReveal(WebRemoteCard, WebRemoteBody);
                break;
            case nameof(SettingsViewModel.LocalApiRunning):
                if (_trackedViewModel?.LocalApiRunning == true) FollowReveal(LocalApiCard, LocalApiBody);
                break;

            // Version-manager download started: bring the progress bar + Cancel
            // button into view (the release list can push them off-screen).
            case nameof(SettingsViewModel.IsDevDownloading):
                if (_trackedViewModel?.IsDevDownloading == true)
                    Dispatcher.UIThread.Post(
                        () => DevDownloadPanel.BringIntoView(),
                        DispatcherPriority.Loaded);
                break;
        }
    }

    private EventHandler? _followReveal;

    /// <summary>
    /// Keeps <paramref name="card"/>'s bottom edge on screen while <paramref name="body"/>
    /// glides open: after every layout pass the scroller moves down by whatever the card
    /// has grown past the viewport, so the page scrolls in step with the reveal instead of
    /// jumping once (a single BringIntoView at the start sees the still-folded height).
    /// Never scrolls the card's top out of view. Ends when the reveal lands or reverses.
    /// </summary>
    private void FollowReveal(Control card, Noctis.Controls.CollapsibleContent body)
    {
        var scroller = SettingsScrollViewer;
        if (scroller is null || !card.IsEffectivelyVisible) return;

        if (_followReveal is not null) scroller.LayoutUpdated -= _followReveal;
        _followReveal = (_, _) =>
        {
            if (!body.IsOpen)
            {
                Stop();
                return;
            }
            if (card.TranslatePoint(default, scroller) is { } top)
            {
                const double gap = 16;
                var overflow = top.Y + card.Bounds.Height + gap - scroller.Viewport.Height;
                overflow = Math.Min(overflow, top.Y - gap); // keep the card's header in view
                if (overflow > 0.5)
                {
                    var max = Math.Max(0, scroller.Extent.Height - scroller.Viewport.Height);
                    var y = Math.Min(scroller.Offset.Y + overflow, max);
                    if (y > scroller.Offset.Y) scroller.Offset = new Vector(scroller.Offset.X, y);
                }
            }
            if (body.Reveal >= 0.999) Stop();
        };
        scroller.LayoutUpdated += _followReveal;

        void Stop()
        {
            if (_followReveal is not null) scroller.LayoutUpdated -= _followReveal;
            _followReveal = null;
        }
    }

    private void ScrollToTop()
    {
        Dispatcher.UIThread.Post(
            () => SettingsScrollViewer.Offset = new Vector(SettingsScrollViewer.Offset.X, 0),
            DispatcherPriority.Loaded);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        OnSettingsDataContextChanged(this, EventArgs.Empty);
        Dispatcher.UIThread.Post(LogStyleProbe, DispatcherPriority.Background);
        if (IsEffectivelyVisible) StartWarmUp();
    }

    internal static readonly HashSet<string> StyleProbeTabs = new(); // internal for tests

    /// <summary>
    /// The probe is a macOS diagnostic: elsewhere it only walked the whole Settings tree on
    /// each tab's first open and filled "Copy Logs" with lines nobody reads (owner 11-02).
    /// </summary>
    internal static bool StyleProbeEnabled = OperatingSystem.IsMacOS(); // tests turn it on

    /// <summary>
    /// macOS diagnostics (owner's Mac, 09-26): styled values that came out wrong there —
    /// square pill buttons and text boxes, invisible section titles, slider tracks gone —
    /// while cards and locally set values drew fine. One line per session in "Copy Logs"
    /// with what the styles actually resolved to, so wrong values and right-values-wrong-
    /// pixels can be told apart. Once per tab per session.
    /// </summary>
    private void LogStyleProbe()
    {
        if (!StyleProbeEnabled) return;
        var tab = (DataContext as SettingsViewModel)?.SelectedSettingsTab ?? "?";
        if (StyleProbeTabs.Contains(tab)) return;
        try
        {
            var all = this.GetVisualDescendants().ToList();
            var title = all.OfType<TextBlock>().FirstOrDefault(t => t.Classes.Contains("section-title") && t.IsEffectivelyVisible);
            var pill = all.OfType<Button>().FirstOrDefault(b => b.Classes.Contains("pill-action") && b.IsEffectivelyVisible);
            var pillPresenter = pill?.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ContentPresenter>().FirstOrDefault();
            var box = all.OfType<TextBox>().FirstOrDefault(t => t.IsEffectivelyVisible);
            var boxBorder = box?.GetVisualDescendants().OfType<Border>().FirstOrDefault(x => x.Name == "PART_BorderElement");
            var slider = all.OfType<Slider>().FirstOrDefault(s => s.Classes.Contains("accent-slider") && s.IsEffectivelyVisible);
            var track = slider?.GetVisualDescendants().OfType<RepeatButton>().FirstOrDefault(r => r.Name == "PART_IncreaseButton")
                ?.GetVisualDescendants().OfType<Border>().FirstOrDefault();
            if (title == null && pill == null && slider == null) return; // nothing realized yet
            StyleProbeTabs.Add(tab);
            DebugLog.Write("SettingsStyle",
                $"{tab}: title opacity={title?.Opacity:0.##} fg={title?.Foreground} | " +
                $"pill radius={pillPresenter?.CornerRadius} bg={pillPresenter?.Background} | " +
                $"textbox radius={box?.CornerRadius} border={boxBorder?.CornerRadius} | " +
                $"slider track opacity={track?.Opacity:0.##} radius={track?.CornerRadius} h={track?.Bounds.Height:0.#} bg={track?.Background}");
        }
        catch (Exception ex)
        {
            StyleProbeTabs.Add(tab);
            DebugLog.Write("SettingsStyle", $"{tab}: probe failed: {ex.Message}");
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        StopWarmUp();
        if (_trackedViewModel != null)
        {
            _trackedViewModel.PropertyChanged -= OnSettingsViewModelPropertyChanged;
            _trackedViewModel = null;
        }
        base.OnDetachedFromVisualTree(e);
    }

    private async void OnPickAvatarClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (DataContext is not SettingsViewModel vm) return;

            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel == null) return;

            var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = Noctis.Localization.Loc.T("Picker.ChooseProfilePicture"),
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType(Noctis.Localization.Loc.T("Picker.Images"))
                    {
                        Patterns = new[] { "*.png", "*.jpg", "*.jpeg", "*.webp", "*.bmp", "*.gif" }
                    }
                }
            });

            if (files.Count == 0) return;

            var sourcePath = files[0].Path.LocalPath;
            if (string.IsNullOrWhiteSpace(sourcePath))
                return;

            // The view model copies the picture into its profile folder under a unique
            // name (see SetProfileAvatarAsync for why the name must change per pick).
            await vm.SetProfileAvatarAsync(sourcePath);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SettingsView] Avatar pick failed: {ex.Message}");
        }
    }

    private async void OnModifyLyricsBackgroundClick(object? sender, RoutedEventArgs e)
    {
        // async void: an escaped exception would crash the app.
        try
        {
            if (DataContext is not SettingsViewModel vm) return;
            var library = App.Services?.GetService<ILibraryService>();
            if (library == null) return;

            var ytDlp = App.Services?.GetService<Services.YouTube.YtDlpTool>();
            var ffmpeg = App.Services?.GetService<IAudioConverterService>();
            var dialog = new LyricsBackgroundPickerDialog
            {
                DataContext = new LyricsBackgroundPickerViewModel(vm, library, ytDlp, () => ffmpeg?.GetFfmpegPath())
            };
            if (TopLevel.GetTopLevel(this) is Window owner)
            {
                DialogHelper.SizeToOwner(dialog, owner);
                await dialog.ShowDialog(owner);
            }
            else dialog.Show();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SettingsView] Lyrics background picker failed: {ex.Message}");
        }
    }

    private void OnPreampSliderDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is SettingsViewModel vm)
            vm.ReplayGainPreampDb = PreampDefault;
    }

    // Double-tapping the crossfade duration slider restores the default duration
    // (same affordance as the ReplayGain pre-amp slider).
    private void OnCrossfadeSliderDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is SettingsViewModel vm)
        {
            vm.CrossfadeDuration = CrossfadeDurationDefault;
            e.Handled = true;
        }
    }

    // Double-tapping an EQ gain slider resets that band to 0 dB (same affordance
    // as the ReplayGain pre-amp slider).
    private void OnEqGainSliderDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Slider { DataContext: EqBandViewModel band })
        {
            band.GainDb = 0;
            e.Handled = true;
        }
    }

    private void OnEqPreampSliderDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is SettingsViewModel vm)
        {
            vm.EqPreampDb = 0;
            e.Handled = true;
        }
    }

    // A plugin's number slider: double-tapping restores the plugin.json default, like the
    // Settings sliders above.
    private void OnPluginSliderDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Slider { DataContext: Noctis.Services.Plugins.PluginSettingItem item })
        {
            item.ResetToDefault();
            e.Handled = true;
        }
    }

    // Double-tapping the lyrics minimum-line-opacity slider restores the fresh-install
    // value (same affordance as the pre-amp and crossfade sliders).
    private void OnLyricsMinLineOpacitySliderDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is SettingsViewModel vm)
        {
            vm.LyricsMinLineOpacity = Models.AppSettings.LyricsMinLineOpacityDefault;
            e.Handled = true;
        }
    }

    // Double-tapping the album page tint-strength slider restores the full cover colour.
    private void OnAlbumPageTintStrengthSliderDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is SettingsViewModel vm)
        {
            vm.AlbumPageTintStrength = Models.AppSettings.AlbumPageTintStrengthDefault;
            e.Handled = true;
        }
    }

    // Double-tapping a Drift knob (GitHub #111) restores the stock Drift look for that knob.
    private void OnDriftMovementSliderDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is SettingsViewModel vm)
        {
            vm.LyricsDriftMovement = Models.AppSettings.LyricsDriftKnobDefault;
            e.Handled = true;
        }
    }

    private void OnDriftSaturationSliderDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is SettingsViewModel vm)
        {
            vm.LyricsDriftSaturation = Models.AppSettings.LyricsDriftKnobDefault;
            e.Handled = true;
        }
    }

    private void OnDriftBlurSliderDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is SettingsViewModel vm)
        {
            vm.LyricsDriftBlur = Models.AppSettings.LyricsDriftKnobDefault;
            e.Handled = true;
        }
    }

    private void OnPreampSliderPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Slider.ValueProperty ||
            e.Property.Name is nameof(Bounds) or nameof(IsEnabled))
        {
            UpdatePreampVisual();
        }
    }

    private void UpdatePreampVisual()
    {
        if (PreampSlider == null ||
            PreampTrackBackground == null ||
            PreampTrackFill == null ||
            PreampThumb == null)
            return;

        PillSliderVisualHelper.UpdateVisual(
            PreampSlider,
            PreampTrackBackground,
            PreampTrackFill,
            PreampThumb,
            _preampThumbTransform,
            PreampThumbSize,
            enabledBackgroundOpacity: 0.4,
            disabledBackgroundOpacity: 0.2);
    }

    private void OnPreampPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Slider slider) return;
        if (!e.GetCurrentPoint(slider).Properties.IsLeftButtonPressed) return;

        var position = e.GetPosition(slider);
        if (IsPreampDoublePress(position))
        {
            _isPreampDragging = false;
            _lastPreampPressAt = DateTime.MinValue;
            e.Pointer.Capture(null);
            if (DataContext is SettingsViewModel vm)
                vm.ReplayGainPreampDb = PreampDefault;
            e.Handled = true;
            return;
        }

        _lastPreampPressAt = DateTime.UtcNow;
        _lastPreampPressPosition = position;
        _isPreampDragging = true;
        e.Pointer.Capture(slider);
        slider.Value = PillSliderVisualHelper.GetValueFromPointer(slider, position, PreampThumbSize);
        e.Handled = true;
    }

    private void OnPreampPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_isPreampDragging) return;
        if (sender is not Slider slider) return;

        slider.Value = PillSliderVisualHelper.GetValueFromPointer(slider, e.GetPosition(slider), PreampThumbSize);
        e.Handled = true;
    }

    private void OnPreampPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isPreampDragging) return;

        _isPreampDragging = false;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    /// <summary>
    /// Resets <paramref name="slider"/> to <paramref name="defaultValue"/> on a
    /// double-click of its thumb. The track is excluded on purpose: a double-click there
    /// is two ordinary jumps, and turning it into a reset would surprise anyone clicking
    /// quickly to fine-tune. The two-way binding carries the value to the view model.
    /// </summary>
    private static void AttachThumbDoubleTapReset(Slider slider, double defaultValue)
    {
        slider.DoubleTapped += (_, e) =>
        {
            if (e.Source is not Visual source) return;
            if (source.FindAncestorOfType<Thumb>(includeSelf: true) == null) return;
            slider.Value = defaultValue;
            e.Handled = true;
        };
    }

    private void OnPreampCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        _isPreampDragging = false;
    }

    private bool IsPreampDoublePress(Point position)
    {
        var elapsed = DateTime.UtcNow - _lastPreampPressAt;
        if (elapsed > TimeSpan.FromMilliseconds(400))
            return false;

        var dx = position.X - _lastPreampPressPosition.X;
        var dy = position.Y - _lastPreampPressPosition.Y;
        return dx * dx + dy * dy <= 36;
    }

}
