using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Models;
using Noctis.ViewModels;

namespace Noctis.Views;

/// <summary>
/// Home (owner 12-18, Home design E). Wiring only: the page width the shelves size from, the
/// section order, the sideways shelves' arrows, and the shared track / album menus.
/// </summary>
public partial class HomeView : UserControl
{
    private EventHandler? _pendingScrollRestore;

    /// <summary>Each sideways shelf with its heading's two arrows and the glide they drive.</summary>
    private readonly List<(ScrollViewer Shelf, Button Back, Button Next, ShelfGlide Glide)> _shelves;

    public HomeView()
    {
        InitializeComponent();
        _shelves = new()
        {
            (HighlightsShelf, HighlightsBack, HighlightsNext, new ShelfGlide(HighlightsShelf)),
            (LastPlayedShelf, LastPlayedBack, LastPlayedNext, new ShelfGlide(LastPlayedShelf)),
            (MostPlayedShelf, MostPlayedBack, MostPlayedNext, new ShelfGlide(MostPlayedShelf)),
            (TopArtistsShelf, TopArtistsBack, TopArtistsNext, new ShelfGlide(TopArtistsShelf)),
        };
        foreach (var (shelf, back, next, _) in _shelves)
        {
            back.Tag = shelf;
            next.Tag = shelf;
            shelf.ScrollChanged += (_, _) => UpdateShelfArrows(shelf, back, next);
            shelf.SizeChanged += (_, _) => UpdateShelfArrows(shelf, back, next);
            UpdateShelfArrows(shelf, back, next);
        }
        // The page inside the scroll viewer (its vertical bar excluded), as the mockup's 100 %.
        SectionsPanel.SizeChanged += (_, e) => { if (e.WidthChanged) (DataContext as HomeViewModel)?.UpdatePageWidth(e.NewSize.Width); };
        InitStoryCard();
    }

    // ── Section order ──

    private HomeViewModel? _orderVm;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_orderVm != null) _orderVm.PropertyChanged -= OnVmPropertyChanged;
        _orderVm = DataContext as HomeViewModel;
        if (_orderVm != null)
        {
            _orderVm.PropertyChanged += OnVmPropertyChanged;
            if (SectionsPanel.Bounds.Width > 0) _orderVm.UpdatePageWidth(SectionsPanel.Bounds.Width);
        }
        ApplySectionOrder();
        SyncStoryCard(animate: false);
    }

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(HomeViewModel.SectionOrder)) ApplySectionOrder();
        else if (e.PropertyName is nameof(HomeViewModel.IsStoryCardShown) or nameof(HomeViewModel.StoryCard))
            SyncStoryCard(animate: true);
    }

    /// <summary>Stacks the sections in the view model's order (each section's Tag is its key).
    /// Only touches the tree when the order actually changed.</summary>
    internal void ApplySectionOrder()
    {
        if (_orderVm == null) return;
        var kids = SectionsPanel.Children;
        var current = kids.Select(k => k.Tag as string).ToList();
        var wanted = _orderVm.SectionOrder.Where(current.Contains).ToList();
        if (current.SequenceEqual(wanted)) return;
        var byKey = kids.ToDictionary(k => (string)k.Tag!);
        kids.Clear();
        foreach (var key in wanted) kids.Add(byKey[key]);
    }

    // ── Shelf arrows ──

    /// <summary>A shelf that fits needs no arrows; otherwise Back is off at the start and Next at
    /// the end (the mockup's rule).</summary>
    private static void UpdateShelfArrows(ScrollViewer shelf, Button back, Button next)
    {
        var max = Math.Max(0, shelf.Extent.Width - shelf.Viewport.Width);
        var fits = max <= 2;
        back.IsVisible = next.IsVisible = !fits;
        back.IsEnabled = shelf.Offset.X > 2;
        next.IsEnabled = shelf.Offset.X < max - 2;
    }

    /// <summary>An arrow glides the shelf a page on (owner 12-18: no jump). A click during a
    /// glide pages on from where that glide is heading, so quick clicks add up.</summary>
    private void OnShelfArrowClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ScrollViewer shelf } button) return;
        var entry = _shelves.First(s => ReferenceEquals(s.Shelf, shelf));
        var forward = ReferenceEquals(entry.Next, button);
        entry.Glide.GlideTo(PageTarget(shelf, entry.Glide.Target, forward));
        e.Handled = true;
    }

    /// <summary>
    /// Where an arrow takes a shelf from <paramref name="from"/>: a viewport of whole items on,
    /// landing on an item's left edge (the stride is the first item's width plus the panel's
    /// gap), clamped to the ends.
    /// </summary>
    private static double PageTarget(ScrollViewer shelf, double from, bool forward)
    {
        var max = Math.Max(0, shelf.Extent.Width - shelf.Viewport.Width);
        var stride = ItemStride(shelf);
        var page = stride > 0
            ? Math.Max(1, Math.Floor((shelf.Viewport.Width + 1) / stride)) * stride
            : shelf.Viewport.Width * 0.85;
        var target = from + (forward ? page : -page);
        if (stride > 0) target = Math.Round(target / stride) * stride;
        return Math.Clamp(target, 0, max);
    }

    private static double ItemStride(ScrollViewer shelf)
    {
        Panel? panel = shelf.Content switch
        {
            Panel p => p,
            ItemsControl items => items.ItemsPanelRoot,
            _ => null,
        };
        if (panel == null || panel.Children.Count == 0) return 0;
        var first = panel.Children[0];
        var gap = panel switch
        {
            StackPanel s => s.Spacing,
            WrapPanel w => w.LineSpacing,
            _ => 0,
        };
        var width = panel is WrapPanel wrap && !double.IsNaN(wrap.ItemWidth) ? wrap.ItemWidth : first.Bounds.Width;
        return width > 0 ? width + gap : 0;
    }

    // ── Context menus (shared builders, v2 layout as on the Albums and album pages) ──

    private TrackContextMenuBuilder? _trackMenuBuilder;
    private AlbumContextMenuBuilder? _albumMenuBuilder;
    /// <summary>Culture each menu's strings were read in (they are read once, at Build).</summary>
    private string? _trackMenuCulture, _albumMenuCulture;
    private Control? _menuOwner;

    // Most Played rows and Last Played covers share TopSongRow; the row says which list it is in.
    private static bool IsLastPlayedRow(Control? c) => c?.DataContext is TopSongRow { IsLastPlayed: true };

    /// <summary>A Most Played row or Last Played cover plays on DOUBLE click (user ask 09-14),
    /// like every flat track list in the app; a single click leaves it alone. Taps that land on
    /// a button inside it belong to that button.</summary>
    private void OnChartRowDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not Control row || row.DataContext is not TopSongRow item) return;
        if (e.Source is Control source && source.FindAncestorOfType<Button>(true) is { } inner
            && !ReferenceEquals(inner, row)) return;
        if (DataContext is not HomeViewModel vm) return;
        vm.PlayChartRowCommand.Execute(item);
    }

    // View Artist ▸ shows each artist's picture in every Home menu (owner 10-09 charts,
    // 10-10 everywhere).
    private void OnChartRowContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (IsLastPlayedRow(sender as Control))
            OpenTrackMenu(sender, e, static vm => vm.PlayLastPlayedCommand, static vm => vm.ShuffleLastPlayedCommand);
        else
            OpenTrackMenu(sender, e, static vm => vm.PlayTopSongCommand, static vm => vm.ShuffleTopSongsCommand);
    }

    private void OnTimeRotationContextRequested(object? sender, ContextRequestedEventArgs e)
        => OpenTrackMenu(sender, e, static vm => vm.PlayTimeRotationCommand, static vm => vm.ShuffleTimeRotationCommand);

    private void OnHeavyRotationContextRequested(object? sender, ContextRequestedEventArgs e)
        => OpenTrackMenu(sender, e, static vm => vm.PlayHeavyRotationCommand, static vm => vm.ShuffleHeavyRotationCommand);

    private void OnRediscoveredContextRequested(object? sender, ContextRequestedEventArgs e)
        => OpenTrackMenu(sender, e, static vm => vm.PlayRediscoveredCommand, static vm => vm.ShuffleRediscoveredCommand);

    // GitHub #177: a Last.fm mix pill; Play / Shuffle act on its own mix (the ItemsControl's Tag).
    private void OnLastFmMixContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if ((sender as Control)?.FindAncestorOfType<ItemsControl>()?.Tag is not LastFmMixRow row) return;
        OpenTrackMenu(sender, e, _ => row.PlayCommand, _ => row.ShuffleCommand);
    }

    private void OpenTrackMenu(object? sender, ContextRequestedEventArgs e,
        Func<HomeViewModel, ICommand> playCommand, Func<HomeViewModel, ICommand> shuffleCommand)
    {
        if (OpenTrackMenu(sender as Control, playCommand, shuffleCommand))
            e.Handled = true;
    }

    private bool OpenTrackMenu(Control? owner,
        Func<HomeViewModel, ICommand> playCommand, Func<HomeViewModel, ICommand> shuffleCommand)
    {
        if (owner == null) return false;
        // Top-song rows wrap their Track in a TopSongRow for rank display.
        var track = owner.DataContext switch
        {
            Track t => t,
            TopSongRow r => r.Track,
            _ => null,
        };
        if (track == null) return false;
        if (DataContext is not HomeViewModel vm) return false;

        // v2 layout (10-09 redesign); rebuilt after a live language switch so it follows it.
        if (_trackMenuBuilder == null || _trackMenuCulture != Loc.Instance.Culture.Name)
        {
            _trackMenuCulture = Loc.Instance.Culture.Name;
            _trackMenuBuilder = new TrackContextMenuBuilder();
            _trackMenuBuilder.Build(Loc.T("LibraryAlbums.RemoveFromLibrary"), null, this, v2: true, removeIsDanger: true);
        }

        _trackMenuBuilder.Bind(
            track,
            playCommand: playCommand(vm),
            shuffleCommand: shuffleCommand(vm),
            playNextCommand: vm.PlayNextCommand,
            addToQueueCommand: vm.AddToQueueCommand,
            addToPlaylistCommand: vm.AddTrackToNewPlaylistCommand,
            toggleFavoriteCommand: vm.ToggleTrackFavoriteCommand,
            openMetadataCommand: vm.OpenTrackMetadataCommand,
            searchLyricsCommand: vm.SearchLyricsTrackCommand,
            showInExplorerCommand: vm.ShowInExplorerTrackCommand,
            removeCommand: vm.RemoveTrackFromLibraryCommand,
            convertCommand: vm.ConvertTrackCommand,
            scanReplayGainCommand: vm.ScanTrackReplayGainCommand,
            startRadioCommand: vm.StartRadioCommand,
            snoozeCommand: vm.SnoozeForMonthCommand,
            viewAlbumCommand: vm.ViewAlbumFromTrackCommand,
            viewArtistCommand: vm.ViewArtistCommand,
            artistPhotoSource: vm.CachedArtistPhoto);

        OpenMenu(_trackMenuBuilder.Menu, owner);
        return true;
    }

    /// <summary>Right-click on the Most played and Recently added cards: the shared album menu
    /// for the album the card shows (its Tag).</summary>
    private void OnCardAlbumContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is Control owner && OpenAlbumMenu(owner))
            e.Handled = true;
    }

    internal bool OpenAlbumMenu(Control owner)
    {
        var album = owner.DataContext as Album ?? owner.Tag as Album;
        if (album == null) return false;
        if (DataContext is not HomeViewModel vm) return false;
        // Home has no album tiles to Ctrl-select any more: the menu acts on this album.
        vm.CtrlSelectedAlbums = new List<Album>();

        if (_albumMenuBuilder == null || _albumMenuCulture != Loc.Instance.Culture.Name)
        {
            _albumMenuCulture = Loc.Instance.Culture.Name;
            _albumMenuBuilder = new AlbumContextMenuBuilder();
            _albumMenuBuilder.Build(Loc.T("LibraryAlbums.RemoveFromLibrary"), this, v2: true, removeIsDanger: true);
        }

        _albumMenuBuilder.Bind(
            album,
            playCommand: vm.PlayAlbumCommand,
            shuffleCommand: vm.ShuffleAlbumCommand,
            playNextCommand: vm.PlayNextAlbumCommand,
            addToQueueCommand: vm.AddAlbumToQueueCommand,
            addToPlaylistCommand: vm.AddAlbumToNewPlaylistCommand,
            toggleFavoritesCommand: vm.ToggleAlbumFavoritesCommand,
            openMetadataCommand: vm.OpenMetadataCommand,
            showInExplorerCommand: vm.ShowInExplorerAlbumCommand,
            removeCommand: vm.RemoveFromLibraryCommand,
            convertCommand: vm.ConvertAlbumCommand,
            scanReplayGainCommand: vm.ScanAlbumReplayGainCommand,
            snoozeCommand: vm.SnoozeAlbumForMonthCommand);
        _albumMenuBuilder.BindSendToFolder(album, vm.SendAlbumToFolderCommand); // GitHub #121
        _albumMenuBuilder.BindFindLyrics(album, vm.FindLyricsAlbumCommand); // GitHub #195
        _albumMenuBuilder.BindDiscogsGenres(album, vm.DiscogsGenresAlbumCommand); // GitHub #267

        OpenMenu(_albumMenuBuilder.Menu, owner);
        return true;
    }

    private void OpenMenu(ContextMenu menu, Control owner)
    {
        // Close any menu still open from a previous rapid right-click so menus
        // don't stack on top of each other.
        ContextMenuCoordinator.NotifyOpening(menu);
        MenuOpenAnimation.CloseNow(menu);

        // Detach from the previous owner so Open() doesn't throw
        // "Cannot show ContextMenu on a different control".
        if (_menuOwner != null && !ReferenceEquals(_menuOwner, owner))
            _menuOwner.ContextMenu = null;
        if (menu.Parent is Control prev && !ReferenceEquals(prev, owner))
            prev.ContextMenu = null;

        _menuOwner = owner;
        owner.ContextMenu = menu;
        menu.Placement = PlacementMode.Pointer;
        menu.Open(owner);
    }

    // ── Scroll position across navigation ──

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        CancelPendingScrollRestore();
        foreach (var s in _shelves) s.Glide.Land();
        if (DataContext is HomeViewModel vm)
            vm.SavedScrollOffset = PageScroll.Offset.Y;
        base.OnDetachedFromVisualTree(e);
    }

    private void CancelPendingScrollRestore()
    {
        if (_pendingScrollRestore != null)
        {
            LayoutUpdated -= _pendingScrollRestore;
            _pendingScrollRestore = null;
            Opacity = 1;
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        if (DataContext is HomeViewModel vm && vm.SavedScrollOffset > 0)
        {
            Opacity = 0;
            var targetOffset = vm.SavedScrollOffset;
            var attempts = 0;

            _pendingScrollRestore = (s, args) =>
            {
                attempts++;
                var sv = PageScroll;
                if (sv.Extent.Height < targetOffset && attempts < 10)
                    return;

                var clampedOffset = Math.Min(targetOffset, Math.Max(0, sv.Extent.Height - sv.Viewport.Height));
                sv.Offset = new Vector(0, clampedOffset);
                Opacity = 1;
                CancelPendingScrollRestore();
            };

            LayoutUpdated += _pendingScrollRestore;
        }
    }
}
