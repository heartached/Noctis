using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using Avalonia.Platform.Storage;
using Avalonia.Styling;

namespace Noctis.Plugins.YouTubeImport;

/// <summary>
/// The "Add from YouTube" window, built in code (a plugin ships no XAML). The layout of the
/// app's old YouTubeDownloadDialog: header with the destination, one search row, then setup /
/// skeleton / results / empty hint, and a footer with the status and the yt-dlp version; plus
/// the format picker, a folder you can change, and the recent downloads. It borrows Noctis's
/// pill styles (PillDialog.axaml) when they load, and looks plain but works when they do not.
/// </summary>
public sealed class YouTubeImportView : UserControl
{
    internal const string PillStylesUri = "avares://Noctis.UI/Assets/PillDialog.axaml";
    internal const string DropDownStylesUri = "avares://Noctis.UI/Assets/DropDowns.axaml";

    private static readonly IBrush Coral = new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
        GradientStops = { new GradientStop(Color.FromRgb(0xFF, 0x7A, 0x6B), 0), new GradientStop(Color.FromRgb(0xF0, 0x44, 0x4E), 1) },
    };
    // A grey that shows on both themes: the white tint the thumbnail box and the loading bones had
    // vanished on the light page.
    internal static readonly IBrush PlaceholderBrush = new SolidColorBrush(Color.FromArgb(0x24, 0x80, 0x80, 0x80));
    private static readonly IBrush FailedBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0x8A, 0x80));
    // Drawn in its own 22 px box (Stretch.None): Uniform drew the 17 px-wide triangle at the
    // box's left edge. The box centre is 11; the triangle's is 12.2, 7% of its width to the
    // right, because a play triangle centred by its box looks left-heavy.
    private static readonly Geometry PlayGlyph = Geometry.Parse("M 3.56,0 L 20.84,11 L 3.56,22 Z");
    private static readonly Geometry SearchGlyph = Geometry.Parse("M 10.5,3 A 7.5,7.5 0 1 0 15.6,16.1 L 20.3,20.8 L 21.7,19.4 L 17,14.7 A 7.5,7.5 0 0 0 10.5,3 Z M 10.5,5 A 5.5,5.5 0 1 1 10.5,16 A 5.5,5.5 0 1 1 10.5,5 Z");
    // The tick's ink is 16 x 11.9 (of a 24 box). In a 13 x 13 box with Stretch.Uniform it was drawn
    // 13 x 9.7 at the box's top (Avalonia's Uniform scales the geometry's bounds and places them
    // at the top-left, as with PlayGlyph above), so it sat 1.7 px above the "In your library" text
    // it is centred with (owner 11-27). Only a width now: the box is the ink, and centring the box
    // centres the tick.
    private static readonly Geometry CheckGlyph = Geometry.Parse("M 4,12.5 L 9.5,18 L 20,7.5 L 18.6,6.1 L 9.5,15.2 L 5.4,11.1 Z");
    internal const double CheckWidth = 13;

    public YouTubeImportViewModel ViewModel { get; }

    internal TextBox QueryBox { get; }
    internal ComboBox FormatBox { get; }
    internal ItemsControl ResultsList { get; }
    internal ItemsControl RecentList { get; }
    /// <summary>The strip above the rows: a playlist's name with Download all / Stop, or "Show playlist".</summary>
    internal Control PlaylistBar { get; }

    /// <summary>The least height the rows keep (setup, hint, results).</summary>
    internal const double BodyMinHeight = 180;
    /// <summary>The recent list's own most, and the least worth showing (under it the section goes).</summary>
    internal const double RecentMaxHeight = 150;
    internal const double RecentMinHeight = 40;
    private readonly Grid _root;
    private readonly Control _header;
    private readonly Control _footer;
    private readonly ScrollViewer _recentScroll;
    /// <summary>The recent section's holder: hidden when the window has no room for it (<see cref="FitRecent"/>).</summary>
    internal Control RecentHost { get; }

    public YouTubeImportView(YouTubeImportViewModel vm)
    {
        ViewModel = vm;
        DataContext = vm;
        TryAddPillStyles();
        vm.PickFolder = PickFolderAsync;

        // ── Header: icon, title, where downloads go (Change / Use default). ──
        var title = new TextBlock { Text = "Add from YouTube", FontSize = 18, FontWeight = FontWeight.Bold };
        var savesTo = new TextBlock { FontSize = 13, Opacity = 0.6, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        savesTo.Bind(TextBlock.TextProperty, new Binding(nameof(vm.DestinationFolder)) { StringFormat = "Saves to {0}" });
        savesTo.Bind(ToolTip.TipProperty, new Binding(nameof(vm.DestinationFolder)));
        savesTo.Bind(IsVisibleProperty, new Binding(nameof(vm.HasDestination)));
        var change = SmallButton("Change", nameof(vm.ChangeFolderCommand));
        AutomationName(change, "Change download folder");
        var reset = SmallButton("Use default", nameof(vm.ResetFolderCommand));
        reset.Bind(IsVisibleProperty, new Binding(nameof(vm.HasCustomFolder)));
        var folderRow = new DockPanel { LastChildFill = true };
        var folderButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(10, 0, 0, 0), Children = { change, reset } };
        DockPanel.SetDock(folderButtons, Dock.Right);
        folderRow.Children.Add(folderButtons);
        folderRow.Children.Add(savesTo);

        var badge = new Border
        {
            Width = 56, Height = 56, CornerRadius = new CornerRadius(16), Background = Coral,
            Child = new Avalonia.Controls.Shapes.Path { Data = PlayGlyph, Fill = Brushes.White, Width = 22, Height = 22, Stretch = Stretch.None, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        };
        var headerText = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center, Children = { title, folderRow } };
        var headerGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("56,16,*") };
        headerGrid.Children.Add(badge);
        Grid.SetColumn(headerText, 2);
        headerGrid.Children.Add(headerText);

        // ── Search or paste a link + the round search button + the format. ──
        QueryBox = new TextBox { Name = "QueryBox", PlaceholderText = "Search or paste a link", MinHeight = 40, VerticalContentAlignment = VerticalAlignment.Center };
        QueryBox.Classes.Add("pill-field");
        QueryBox.Bind(TextBox.TextProperty, new Binding(nameof(vm.Query)) { Mode = BindingMode.TwoWay });
        QueryBox.KeyBindings.Add(new KeyBinding { Gesture = new KeyGesture(Key.Enter), Command = vm.SearchCommand });
        AutomationName(QueryBox, "Search or paste a link");
        var searchButton = new Button
        {
            Width = 40, Height = 40, Padding = new Thickness(0), Margin = new Thickness(8, 0, 0, 0),
            Command = vm.SearchCommand,
            Content = new Avalonia.Controls.Shapes.Path { Data = SearchGlyph, Width = 14, Height = 14, Stretch = Stretch.Uniform },
        };
        searchButton.Classes.Add("pill-primary");
        searchButton.Bind(IsEnabledProperty, new Binding("!" + nameof(vm.IsSearching)));
        ToolTip.SetTip(searchButton, "Search");
        AutomationName(searchButton, "Search");
        if (searchButton.Content is Avalonia.Controls.Shapes.Path glyph) glyph.Bind(Avalonia.Controls.Shapes.Shape.FillProperty, searchButton.GetResourceObservable("AccentForegroundBrush"));
        FormatBox = new ComboBox { Name = "FormatBox", MinWidth = 196, MinHeight = 40, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Stretch, ItemsSource = vm.Formats };
        FormatBox.Classes.Add("pill-field");
        FormatBox.Bind(SelectingItemsControl.SelectedItemProperty, new Binding(nameof(vm.SelectedFormat)) { Mode = BindingMode.TwoWay });
        ToolTip.SetTip(FormatBox, vm.Formats.Count > 1 ? "Format and quality" : "Format (MP3 and Opus need ffmpeg)");
        AutomationName(FormatBox, "Format and quality");
        var searchRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
        searchRow.Bind(IsEnabledProperty, new Binding("!" + nameof(vm.ShowSetup)));
        searchRow.Children.Add(QueryBox);
        Grid.SetColumn(searchButton, 1);
        searchRow.Children.Add(searchButton);
        Grid.SetColumn(FormatBox, 2);
        searchRow.Children.Add(FormatBox);

        PlaylistBar = BuildPlaylistBar(vm);
        var header = new StackPanel { Spacing = 16, Margin = new Thickness(0, 0, 0, 14), Children = { headerGrid, searchRow, PlaylistBar } };

        // ── Body: setup, skeleton, empty hint, results. ──
        // Only the rows on screen are built: a playlist has hundreds, and each row is some 30 controls.
        ResultsList = new ItemsControl
        {
            Name = "ResultsList",
            ItemTemplate = new FuncDataTemplate<YouTubeImportViewModel.ResultRow>((_, _) => BuildRow(), supportsRecycling: false),
            ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel()),
        };
        ResultsList.Bind(ItemsControl.ItemsSourceProperty, new Binding(nameof(vm.Results)));
        var results = new ScrollViewer { HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled, Content = ResultsList, Padding = new Thickness(0, 0, 12, 0) };
        results.Bind(IsVisibleProperty, new Binding(nameof(vm.ShowResults)));

        // Clipped: when the window is too short for everything, the rows never draw over what is beside them.
        var body = new Panel { MinHeight = BodyMinHeight, ClipToBounds = true, Children = { BuildSetup(vm), BuildSkeleton(vm), BuildEmpty(vm), results } };

        // ── Recent downloads. ──
        RecentList = new ItemsControl { Name = "RecentList", ItemTemplate = new FuncDataTemplate<RecentDownload>((_, _) => BuildRecentRow(), supportsRecycling: false) };
        RecentList.Bind(ItemsControl.ItemsSourceProperty, new Binding(nameof(vm.Recent)));
        var recentHeader = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var clear = SmallButton("Clear", nameof(vm.ClearRecentCommand));
        AutomationName(clear, "Clear recent downloads");
        DockPanel.SetDock(clear, Dock.Right);
        recentHeader.Children.Add(clear);
        recentHeader.Children.Add(new TextBlock { Text = "Recent downloads", FontSize = 13, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        // Titles trim to the window: never a sideways scroll (the app's ScrollViewer default is Auto).
        _recentScroll = new ScrollViewer { MaxHeight = RecentMaxHeight, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled, Content = RecentList, Padding = new Thickness(0, 0, 12, 0) };
        var recentSection = new StackPanel
        {
            Margin = new Thickness(0, 12, 0, 0),
            Children = { recentHeader, _recentScroll },
        };
        recentSection.Bind(IsVisibleProperty, new Binding(nameof(vm.ShowRecent)));
        var recent = new Panel { Name = "RecentHost", Children = { recentSection } };
        RecentHost = recent;

        // ── Footer: status, then the yt-dlp version note (and Update for a copy it may not replace). ──
        var status = new TextBlock { FontSize = 12.5, Opacity = 0.6, TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis };
        status.Bind(TextBlock.TextProperty, new Binding(nameof(vm.StatusMessage)));
        status.Bind(ToolTip.TipProperty, new Binding(nameof(vm.StatusMessage)));
        status.Bind(IsVisibleProperty, new Binding(nameof(vm.HasStatus)));
        var version = new TextBlock { FontSize = 11, Opacity = 0.4, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        version.Bind(TextBlock.TextProperty, new Binding(nameof(vm.ToolVersionText)));
        var update = new Button { Name = "UpdateToolButton", Content = "Update", MinHeight = 0, Padding = new Thickness(10, 2), FontSize = 11, Command = vm.InstallToolCommand };
        update.Classes.Add("pill-secondary");
        update.Bind(IsVisibleProperty, new Binding(nameof(vm.ShowToolUpdate)));
        ToolTip.SetTip(update, "Install an up-to-date copy of yt-dlp for Noctis.");
        AutomationName(update, "Update yt-dlp");
        var versionRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { version, update } };
        versionRow.Bind(IsVisibleProperty, new Binding(nameof(vm.HasToolVersion)));
        var footer = new Border
        {
            Margin = new Thickness(0, 14, 0, 0), Padding = new Thickness(0, 12, 0, 0), BorderThickness = new Thickness(0, 1, 0, 0),
            Child = new StackPanel { Spacing = 4, Children = { status, versionRow } },
        };
        footer.Bind(Border.BorderBrushProperty, footer.GetResourceObservable("SystemControlForegroundBaseLowBrush"));

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto"),
            MaxWidth = 760,
            Margin = new Thickness(28, 24, 28, 18),
        };
        root.Children.Add(header);
        Grid.SetRow(body, 1);
        root.Children.Add(body);
        Grid.SetRow(recent, 2);
        root.Children.Add(recent);
        Grid.SetRow(footer, 3);
        root.Children.Add(footer);
        Content = root;
        _root = root;
        _header = header;
        _footer = footer;
        root.SizeChanged += (_, _) => FitRecent();
        header.SizeChanged += (_, _) => FitRecent();
        footer.SizeChanged += (_, _) => FitRecent();

        ActualThemeVariantChanged += (_, _) => ApplyBackground();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ViewModel.Attach();
        ApplyBackground();
    }

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        QueryBox.Focus();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ViewModel.Detach();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        // Escape closes the window, as it closed the dialog. Only the view's own window: shown
        // in Settings it sits inside Noctis's main window, where Esc goes back to the plugin page.
        if (e.Key == Key.Escape && TopLevel.GetTopLevel(this) is Window window && ReferenceEquals(window.Content, this))
        {
            e.Handled = true;
            window.Close();
            return;
        }
        base.OnKeyDown(e);
    }

    /// <summary>
    /// Gives the recent list the room the rows leave. The rows keep <see cref="BodyMinHeight"/>;
    /// the list gets up to <see cref="RecentMaxHeight"/> of what is over, and with less than
    /// <see cref="RecentMinHeight"/> the whole section steps aside. Before, the list always took
    /// its 150 and, in a short window (the plugin's page in Settings), the rows' minimum was
    /// pushed out over the search row above and the list below (seen 12-13: a row lay over Stop).
    /// </summary>
    private void FitRecent()
    {
        if (_root.Bounds.Height <= 0) return;
        const double chrome = 44;   // the section's top margin (12) and its header row with Clear
        var free = _root.Bounds.Height - _header.Bounds.Height - _footer.Bounds.Height - BodyMinHeight - chrome;
        var max = Math.Clamp(free, 0, RecentMaxHeight);
        var show = max >= RecentMinHeight;
        if (show && Math.Abs(_recentScroll.MaxHeight - max) > 0.5) _recentScroll.MaxHeight = max;
        if (RecentHost.IsVisible != show) RecentHost.IsVisible = show;
    }

    /// <summary>The plugin window is dark whatever the theme: paint Noctis's page colour so text stays readable in light mode.</summary>
    private void ApplyBackground()
    {
        var variant = ActualThemeVariant;
        var dark = variant != ThemeVariant.Light;
        Color page = this.TryFindResource("AppMainBackgroundColor", variant, out var p) && p is Color c
            ? c
            : dark ? Color.FromRgb(0x1C, 0x1C, 0x1F) : Color.FromRgb(0xF2, 0xF2, 0xF5);
        Background = new SolidColorBrush(page);
    }

    private void TryAddPillStyles()
    {
        try
        {
            var include = new StyleInclude(new Uri("avares://Noctis.Plugins.YouTubeImport/")) { Source = new Uri(PillStylesUri) };
            _ = include.Loaded; // throws now, not at first layout, when the app has no such file
            Styles.Add(include);
            PillStylesLoaded = true;
            // The Settings drop-down's card and rows for the format list (Noctis 1.6.6 has it; an
            // older one keeps the pill list).
            var lists = new StyleInclude(new Uri("avares://Noctis.Plugins.YouTubeImport/")) { Source = new Uri(DropDownStylesUri) };
            try { _ = lists.Loaded; Styles.Add(lists); } catch { }
        }
        catch
        {
            PillStylesLoaded = false;
        }
    }

    /// <summary>Tests: whether Noctis's pill styles were found.</summary>
    internal bool PillStylesLoaded { get; private set; }

    private async Task<string?> PickFolderAsync()
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { CanPickFolder: true } storage) return null;
        var picks = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Folder for YouTube downloads", AllowMultiple = false });
        return picks.Count > 0 ? picks[0].TryGetLocalPath() : null;
    }

    private static void AutomationName(Control control, string name) => Avalonia.Automation.AutomationProperties.SetName(control, name);

    private static Button SmallButton(string text, string command)
    {
        var b = new Button { Content = text, MinHeight = 0, Padding = new Thickness(12, 4), FontSize = 12 };
        b.Classes.Add("pill-secondary");
        b.Bind(Button.CommandProperty, new Binding(command));
        return b;
    }

    /// <summary>
    /// The strip between the search row and the rows. For a playlist: its name, how many songs,
    /// and Download all; while that runs, "Downloading 3 of 27" and Stop. For a song pasted from
    /// a playlist link: "This song is in a playlist." and Show playlist.
    /// </summary>
    private static Control BuildPlaylistBar(YouTubeImportViewModel vm)
    {
        var name = new TextBlock { Name = "PlaylistName", FontSize = 13.5, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        name.Bind(TextBlock.TextProperty, new Binding(nameof(vm.PlaylistTitle)));
        name.Bind(ToolTip.TipProperty, new Binding(nameof(vm.PlaylistTitle)));
        var count = new TextBlock { Name = "PlaylistCount", FontSize = 12, Opacity = 0.6, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        count.Bind(TextBlock.TextProperty, new Binding(nameof(vm.PlaylistCountText)));
        var playlistText = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { name, count } };
        playlistText.Bind(IsVisibleProperty, new Binding(nameof(vm.IsPlaylist)));

        var offerText = new TextBlock { Text = "This song is in a playlist.", FontSize = 12.5, Opacity = 0.7, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        offerText.Bind(IsVisibleProperty, new Binding(nameof(vm.HasPlaylistOffer)));

        var downloadAll = new Button { Name = "DownloadAllButton", Content = "Download all", MinHeight = 34, Padding = new Thickness(16, 0), FontSize = 12.5, VerticalContentAlignment = VerticalAlignment.Center, Command = vm.DownloadAllCommand };
        downloadAll.Classes.Add("pill-primary");
        downloadAll.Bind(IsVisibleProperty, new Binding(nameof(vm.ShowDownloadAll)));
        ToolTip.SetTip(downloadAll, "Download every song of this playlist that is not in your library yet");
        AutomationName(downloadAll, "Download all");

        var batch = new TextBlock { Name = "BatchText", FontSize = 12.5, Opacity = 0.7, VerticalAlignment = VerticalAlignment.Center, FontFeatures = new FontFeatureCollection { FontFeature.Parse("+tnum") } };
        batch.Bind(TextBlock.TextProperty, new Binding(nameof(vm.BatchText)));
        var stop = new Button { Name = "StopAllButton", Content = "Stop", MinHeight = 34, Padding = new Thickness(16, 0), FontSize = 12.5, VerticalContentAlignment = VerticalAlignment.Center, Command = vm.StopAllCommand };
        stop.Classes.Add("pill-secondary");
        AutomationName(stop, "Stop downloading");
        var running = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, VerticalAlignment = VerticalAlignment.Center, Children = { batch, stop } };
        running.Bind(IsVisibleProperty, new Binding(nameof(vm.IsDownloadingAll)));

        var showPlaylist = new Button { Name = "ShowPlaylistButton", Content = "Show playlist", MinHeight = 34, Padding = new Thickness(16, 0), FontSize = 12.5, VerticalContentAlignment = VerticalAlignment.Center, Command = vm.ShowPlaylistCommand };
        showPlaylist.Classes.Add("pill-secondary");
        showPlaylist.Bind(IsVisibleProperty, new Binding(nameof(vm.HasPlaylistOffer)));
        AutomationName(showPlaylist, "Show playlist");

        var buttons = new Panel { Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Children = { downloadAll, running, showPlaylist } };
        var bar = new DockPanel { Name = "PlaylistBar", LastChildFill = true, MinHeight = 38 };
        DockPanel.SetDock(buttons, Dock.Right);
        bar.Children.Add(buttons);
        bar.Children.Add(new Panel { Children = { playlistText, offerText } });
        bar.Bind(IsVisibleProperty, new Binding(nameof(vm.ShowPlaylistBar)));
        return bar;
    }

    private static Control BuildSetup(YouTubeImportViewModel vm)
    {
        var install = new Button { Name = "InstallButton", MinWidth = 160, Margin = new Thickness(0, 8, 0, 0), HorizontalAlignment = HorizontalAlignment.Center, Command = vm.InstallToolCommand };
        install.Classes.Add("pill-primary");
        var label = new TextBlock();
        label.Bind(TextBlock.TextProperty, new Binding(nameof(vm.IsInstallingTool)) { Converter = new FuncValueConverter<bool, string>(busy => busy ? "Installing…" : "Install yt-dlp") });
        install.Content = label;
        install.Bind(IsEnabledProperty, new Binding("!" + nameof(vm.IsInstallingTool)));
        AutomationName(install, "Install yt-dlp");
        var bar = PillBar();
        bar.Width = 160;
        bar.HorizontalAlignment = HorizontalAlignment.Center;
        bar.Bind(PillProgressBar.ValueProperty, new Binding(nameof(vm.InstallProgress)));
        bar.Bind(PillProgressBar.IsIndeterminateProperty, new Binding(nameof(vm.InstallProgress)) { Converter = new FuncValueConverter<double, bool>(p => p <= 0) });
        bar.Bind(IsVisibleProperty, new Binding(nameof(vm.IsInstallingTool)));
        var panel = new StackPanel
        {
            Name = "SetupPanel", Spacing = 10, Margin = new Thickness(0, 30), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = "One-time setup", FontSize = 14, FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center },
                new TextBlock { Text = "Downloads need yt-dlp. Noctis installs it once and keeps it updated.", FontSize = 11.5, Opacity = 0.55, MaxWidth = 320, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center },
                install,
                bar,
            },
        };
        panel.Bind(IsVisibleProperty, new Binding(nameof(vm.ShowSetup)));
        return panel;
    }

    private static Control BuildSkeleton(YouTubeImportViewModel vm)
    {
        var panel = new StackPanel { Spacing = 8, Opacity = 0.7 };
        foreach (var (top, bottom) in new[] { (220, 140), (180, 168), (248, 120) })
        {
            var lines = new StackPanel
            {
                Spacing = 8, VerticalAlignment = VerticalAlignment.Center,
                Children = { Bone(top, 10), Bone(bottom, 8) },
            };
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("56,14,*") };
            grid.Children.Add(Bone(56, 56, 12));
            Grid.SetColumn(lines, 2);
            grid.Children.Add(lines);
            var card = new Border { CornerRadius = new CornerRadius(18), Padding = new Thickness(10), Child = grid };
            card.Classes.Add("pill-well");
            panel.Children.Add(card);
        }
        panel.Bind(IsVisibleProperty, new Binding(nameof(vm.ShowSkeleton)));
        return panel;

        static Border Bone(double width, double height, double radius = -1) => new()
        {
            Width = width, Height = height, CornerRadius = new CornerRadius(radius < 0 ? height / 2 : radius),
            HorizontalAlignment = HorizontalAlignment.Left, Background = PlaceholderBrush,
        };
    }

    private static Control BuildEmpty(YouTubeImportViewModel vm)
    {
        var text = new TextBlock
        {
            Text = "Find a song or paste a playlist link, then download it into your library.", FontSize = 12.5, Opacity = 0.5, MaxWidth = 320,
            TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        text.Bind(IsVisibleProperty, new Binding(nameof(vm.ShowEmpty)));
        return text;
    }

    /// <summary>The card's third line (the bar and its stage, or the error): always laid out, so a card
    /// is the same height idle, downloading, failed and done (owner 11-27: it jumped when the bar
    /// came and went). Two lines of the error fit.</summary>
    internal const double StatusLineHeight = 30;
    private const double StatusLineGap = 6;
    /// <summary>Idle and done, the title and artist sit this far down: centred on the cover, with
    /// the empty third line below them. They glide up when the line is used.</summary>
    internal const double HeadDrop = (StatusLineHeight + StatusLineGap) / 2;
    internal const double BarHeight = 6;
    private static readonly TimeSpan FadeTime = TimeSpan.FromMilliseconds(180);
    private static readonly TimeSpan GlideTime = TimeSpan.FromMilliseconds(240);
    /// <summary>Widest text beside the tick; the done side keeps this width, so nothing beside it moves.</summary>
    internal const string LongestDoneText = "Already in your library";

    /// <summary>The pill bar (Noctis's SmoothProgressBar look): grey track that shows on both
    /// themes, accent fill.</summary>
    private static PillProgressBar PillBar()
    {
        var bar = new PillProgressBar { Height = BarHeight, TrackBrush = PlaceholderBrush };
        bar.Bind(PillProgressBar.FillBrushProperty, bar.GetResourceObservable("AccentColorBrush"));
        return bar;
    }

    private static Binding Shown(string property) => new Binding(property) { Converter = new FuncValueConverter<bool, double>(on => on ? 1 : 0) };

    /// <summary>
    /// One result card: thumbnail, title, channel · duration, then the third line (bar and stage, or
    /// the error); on the right Download, the percent, or the tick with "In your library" and Show.
    /// Every state is laid out all the time and only fades (and the title glides), so the card keeps
    /// its height and the title its width from Download to done.
    /// </summary>
    private static Control BuildRow()
    {
        var thumb = new Image { Stretch = Stretch.UniformToFill };
        thumb.Bind(Image.SourceProperty, new Binding(nameof(YouTubeImportViewModel.ResultRow.Thumbnail)));
        var art = new Border { Width = 56, Height = 56, CornerRadius = new CornerRadius(12), ClipToBounds = true, Background = PlaceholderBrush, Child = thumb, VerticalAlignment = VerticalAlignment.Center };

        var title = new TextBlock { FontSize = 13.5, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        title.Bind(TextBlock.TextProperty, new Binding(nameof(YouTubeImportViewModel.ResultRow.Title)));
        title.Bind(ToolTip.TipProperty, new Binding(nameof(YouTubeImportViewModel.ResultRow.Title)));
        var subtitle = new TextBlock { FontSize = 11.5, Opacity = 0.6, TextTrimming = TextTrimming.CharacterEllipsis };
        subtitle.Bind(TextBlock.TextProperty, new Binding(nameof(YouTubeImportViewModel.ResultRow.Subtitle)));
        var head = new StackPanel { Name = "RowHead", Spacing = 3, Children = { title, subtitle } };
        head.Bind(RenderTransformProperty, new Binding(nameof(YouTubeImportViewModel.ResultRow.HasStatusLine))
        {
            Converter = new FuncValueConverter<bool, ITransform>(used => TransformOperations.Parse(used ? "translateY(0px)" : $"translateY({HeadDrop.ToString(System.Globalization.CultureInfo.InvariantCulture)}px)")),
        });

        // Third line: the bar (sweeping until there is a number) and the stage, or the error.
        var bar = PillBar();
        bar.Name = "RowBar";
        bar.Bind(PillProgressBar.ValueProperty, new Binding(nameof(YouTubeImportViewModel.ResultRow.Progress)));
        bar.Bind(PillProgressBar.IsIndeterminateProperty, new Binding(nameof(YouTubeImportViewModel.ResultRow.IsIndeterminate)));
        var stage = new TextBlock { FontSize = 11, Opacity = 0.55, TextTrimming = TextTrimming.CharacterEllipsis };
        stage.Bind(TextBlock.TextProperty, new Binding(nameof(YouTubeImportViewModel.ResultRow.BusyText)));
        var busy = new StackPanel { Spacing = 5, Children = { bar, stage } };
        busy.Bind(OpacityProperty, Shown(nameof(YouTubeImportViewModel.ResultRow.IsBusy)));
        var failed = new TextBlock { Foreground = FailedBrush, FontSize = 11, TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis };
        failed.Bind(TextBlock.TextProperty, new Binding(nameof(YouTubeImportViewModel.ResultRow.FailedText)));
        failed.Bind(OpacityProperty, Shown(nameof(YouTubeImportViewModel.ResultRow.Failed)));
        var statusLine = new Panel { Name = "RowStatusLine", Height = StatusLineHeight, Margin = new Thickness(0, StatusLineGap, 0, 0), Children = { busy, failed } };
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { head, statusLine } };

        // Right side: Download, the percent, or done; all laid out, one shown (cross-fade).
        var download = new Button { Content = "Download", MinHeight = 34, Padding = new Thickness(16, 0), FontSize = 12.5, VerticalContentAlignment = VerticalAlignment.Center };
        download.Classes.Add("pill-secondary");
        download.Bind(Button.CommandProperty, new Binding(nameof(YouTubeImportViewModel.ResultRow.DownloadCommand)));
        download.Bind(KeyboardNavigation.IsTabStopProperty, new Binding(nameof(YouTubeImportViewModel.ResultRow.ShowDownload)));
        // The buttons fade in a holder: their pill style has transitions of its own.
        var downloadHolder = new Border { Child = download, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        downloadHolder.Bind(OpacityProperty, Shown(nameof(YouTubeImportViewModel.ResultRow.ShowDownload)));
        downloadHolder.Bind(IsHitTestVisibleProperty, new Binding(nameof(YouTubeImportViewModel.ResultRow.ShowDownload)));

        // The percent follows the drawn fill (it counts up with the glide), in digits of one width
        // in a box of fixed width: it neither jitters nor moves what is beside it.
        var percent = new TextBlock
        {
            Name = "RowPercent", Text = "0%", FontSize = 12.5, FontWeight = FontWeight.SemiBold, Opacity = 0.7, Width = 44,
            TextAlignment = TextAlignment.Right, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
            FontFeatures = new FontFeatureCollection { FontFeature.Parse("+tnum") },
        };
        bar.ShownPercentChanged += p => percent.Text = p.ToString(System.Globalization.CultureInfo.InvariantCulture) + "%";
        var percentHolder = new Border { Child = percent, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        percentHolder.Bind(OpacityProperty, Shown(nameof(YouTubeImportViewModel.ResultRow.ShowPercent)));

        var check = new Avalonia.Controls.Shapes.Path { Name = "DoneCheck", Data = CheckGlyph, Width = CheckWidth, Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Center };
        check.Bind(Avalonia.Controls.Shapes.Shape.FillProperty, check.GetResourceObservable("AccentColorBrush"));
        var doneText = new TextBlock { Name = "DoneText", FontSize = 12.5, Opacity = 0.8, VerticalAlignment = VerticalAlignment.Center };
        doneText.Bind(TextBlock.TextProperty, new Binding(nameof(YouTubeImportViewModel.ResultRow.DoneText)));
        var doneSizer = new TextBlock { Text = LongestDoneText, FontSize = 12.5, Opacity = 0, IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Center };
        var doneTextCell = new Panel { VerticalAlignment = VerticalAlignment.Center, Children = { doneSizer, doneText } };
        var show = new Button { Name = "ShowButton", Content = "Show", MinHeight = 0, Padding = new Thickness(12, 4), FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        show.Classes.Add("pill-secondary");
        show.Bind(Button.CommandProperty, new Binding(nameof(YouTubeImportViewModel.ResultRow.ShowCommand)));
        show.Bind(KeyboardNavigation.IsTabStopProperty, new Binding(nameof(YouTubeImportViewModel.ResultRow.CanShow)));
        ToolTip.SetTip(show, "Show it in your library");
        AutomationName(show, "Show in library");
        var showHolder = new Border { Child = show, Margin = new Thickness(4, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        showHolder.Bind(OpacityProperty, Shown(nameof(YouTubeImportViewModel.ResultRow.CanShow)));
        showHolder.Bind(IsHitTestVisibleProperty, new Binding(nameof(YouTubeImportViewModel.ResultRow.CanShow)));
        var done = new StackPanel { Name = "DoneRow", Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Children = { check, doneTextCell, showHolder } };
        done.Bind(OpacityProperty, Shown(nameof(YouTubeImportViewModel.ResultRow.IsDone)));
        done.Bind(IsHitTestVisibleProperty, new Binding(nameof(YouTubeImportViewModel.ResultRow.IsDone)));
        var actions = new Panel { VerticalAlignment = VerticalAlignment.Center, Children = { downloadHolder, percentHolder, done } };

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("56,14,*,12,Auto") };
        grid.Children.Add(art);
        Grid.SetColumn(text, 2);
        grid.Children.Add(text);
        Grid.SetColumn(actions, 4);
        grid.Children.Add(actions);

        // A downloaded card gets the accent ring; the 1.5 px ring is always there (transparent
        // otherwise) so finishing only recolours it and nothing shifts.
        var card = new Border { CornerRadius = new CornerRadius(18), Padding = new Thickness(10, 10, 14, 10), Margin = new Thickness(0, 0, 0, 8), BorderThickness = new Thickness(1.5), BorderBrush = Brushes.Transparent, Child = grid };
        card.Classes.Add("pill-well");
        card.Classes.Add("yt-row");
        card.Bind(Border.BorderBrushProperty, new MultiBinding
        {
            Bindings = { new Binding(nameof(YouTubeImportViewModel.ResultRow.IsDone)), card.GetResourceObservable("AccentColorBrush").ToBinding() },
            Converter = new FuncMultiValueConverter<object?, IBrush?>(values =>
            {
                var list = values.ToList();
                return list.Count == 2 && list[0] is true && list[1] is IBrush accent ? accent : Brushes.Transparent;
            }),
        });

        // The picture loads when the row is on screen (a playlist's rows past the first few).
        card.DataContextChanged += (_, _) => (card.DataContext as YouTubeImportViewModel.ResultRow)?.EnsureThumbnail();

        // The motion starts once the card is on screen with its state: a card that arrives done
        // (downloaded before) or mid-download shows that state at once instead of fading into it.
        card.Loaded += (_, _) =>
        {
            (card.DataContext as YouTubeImportViewModel.ResultRow)?.EnsureThumbnail();
            var ease = new CubicEaseOut();
            foreach (var faded in new Control[] { busy, failed, downloadHolder, percentHolder, done, showHolder })
                faded.Transitions ??= new Transitions { new DoubleTransition { Property = OpacityProperty, Duration = FadeTime, Easing = ease } };
            head.Transitions ??= new Transitions { new TransformOperationsTransition { Property = RenderTransformProperty, Duration = GlideTime, Easing = ease } };
        };
        return card;
    }

    /// <summary>One recent download: title, then artist · where it went · when.</summary>
    private static Control BuildRecentRow()
    {
        var title = new TextBlock { FontSize = 12.5, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        title.Bind(TextBlock.TextProperty, new Binding(nameof(RecentDownload.Title)));
        var detail = new TextBlock { FontSize = 11, Opacity = 0.55, TextTrimming = TextTrimming.CharacterEllipsis };
        detail.Bind(TextBlock.TextProperty, new Binding(".") { Converter = new FuncValueConverter<RecentDownload?, string>(r => r is null ? "" : RecentDetail(r, DateTimeOffset.Now)) });
        var row = new StackPanel { Spacing = 1, Margin = new Thickness(0, 0, 0, 8), Children = { title, detail } };
        row.Bind(ToolTip.TipProperty, new Binding(nameof(RecentDownload.FilePath)));
        return row;
    }

    /// <summary>"Artist · In your library · 5 min ago".</summary>
    internal static string RecentDetail(RecentDownload r, DateTimeOffset now)
    {
        var age = now - r.When;
        var when = age < TimeSpan.FromMinutes(1) ? "just now"
            : age < TimeSpan.FromHours(1) ? $"{(int)age.TotalMinutes} min ago"
            : age < TimeSpan.FromDays(1) ? $"{(int)age.TotalHours} h ago"
            : r.When.LocalDateTime.ToString("d MMM yyyy", System.Globalization.CultureInfo.InvariantCulture);
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(r.Artist)) parts.Add(r.Artist);
        parts.Add(r.InLibrary ? "In your library" : "Saved to folder");
        parts.Add(when);
        return string.Join(" · ", parts);
    }
}
