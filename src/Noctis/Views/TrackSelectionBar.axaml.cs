using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Helpers;
using Noctis.ViewModels;

namespace Noctis.Views;

/// <summary>The window that draws the player island: where a selection bar rests, in the
/// window's coordinates (the middle of its bottom edge), or null to leave it where its page put it.</summary>
internal interface ISelectionBarLaneHost
{
    Point? SelectionBarLane();
}

/// <summary>
/// The floating selection bar of a song list. DataContext: the page's
/// <see cref="TrackSelectionState"/>. Each button raises an event the page handles with its
/// selection (the page owns the selection; this only shows it). It lives in its page but is
/// drawn on the island's lane (<see cref="ISelectionBarLaneHost"/>) and wears the island's
/// surface (<see cref="UpdateSurface"/>).
/// </summary>
public partial class TrackSelectionBar : UserControl
{
    public event EventHandler? AddToPlaylistRequested;
    public event EventHandler? PlayNextRequested;
    public event EventHandler? FavoriteRequested;
    public event EventHandler? RemoveRequested;
    /// <summary>Done (checkbox mode): end the mode, clear the selection. Outside checkbox mode
    /// the page clears it on Esc or a click beside the rows (owner 12-17: no X on the bar).</summary>
    public event EventHandler? DoneRequested;

    public TrackSelectionBar()
    {
        InitializeComponent();
        AddToPlaylistButton.Click += (_, e) => Raise(AddToPlaylistRequested, e);
        PlayNextButton.Click += (_, e) => Raise(PlayNextRequested, e);
        FavoriteButton.Click += (_, e) => Raise(FavoriteRequested, e);
        RemoveButton.Click += (_, e) => Raise(RemoveRequested, e);
        DoneButton.Click += (_, e) => Raise(DoneRequested, e);

        var mac = PlatformHelper.IsMacOS;
        SpaceCap.Text = ShortcutKeyFormatter.KeyName(Key.Space, mac);
        EnterCap.Text = ShortcutKeyFormatter.KeyName(Key.Return, mac);
    }

    private void Raise(EventHandler? handler, RoutedEventArgs e)
    {
        e.Handled = true;
        handler?.Invoke(this, EventArgs.Empty);
    }

    private MainWindowViewModel? _windowVm;
    private bool _surfacePosted;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Localization.Loc.Instance.CultureChanged += OnCultureChanged;
        (DataContext as TrackSelectionState)?.Relabel();
        LayoutUpdated += OnLayoutUpdated;
        AppGlass.Changed += OnSurfaceInputsChanged;
        ActualThemeVariantChanged += OnSurfaceInputsChanged;
        ResourcesChanged += OnSurfaceResourcesChanged;
        _windowVm = TopLevel.GetTopLevel(this)?.DataContext as MainWindowViewModel;
        if (_windowVm != null) _windowVm.PropertyChanged += OnWindowVmPropertyChanged;
        UpdateSurface();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Localization.Loc.Instance.CultureChanged -= OnCultureChanged;
        LayoutUpdated -= OnLayoutUpdated;
        AppGlass.Changed -= OnSurfaceInputsChanged;
        ActualThemeVariantChanged -= OnSurfaceInputsChanged;
        ResourcesChanged -= OnSurfaceResourcesChanged;
        if (_windowVm != null) _windowVm.PropertyChanged -= OnWindowVmPropertyChanged;
        _windowVm = null;
        base.OnDetachedFromVisualTree(e);
    }

    // The language can be switched off the UI thread: even the DataContext is read on the bar's.
    private void OnCultureChanged(object? sender, EventArgs e)
    {
        if (CheckAccess()) (DataContext as TrackSelectionState)?.Relabel();
        else Avalonia.Threading.Dispatcher.UIThread.Post(() => (DataContext as TrackSelectionState)?.Relabel());
    }

    // -- Lane --

    private void OnLayoutUpdated(object? sender, EventArgs e) => PlaceOnLane();

    /// <summary>
    /// Owner 12-17: centred on its page the bar sat off the player bar's centre line by half the
    /// sidebar and the page's margins (45 px beside the icon rail, 102 px beside the expanded
    /// sidebar, 1280 px window). The window names the lane (the island's centre line, a gap over
    /// its top); the bar keeps its layout in the page and is drawn there after every layout pass
    /// (sidebar, docked panel, window size, the island coming and going). A transform, so placing
    /// it never lays the page out again.
    /// </summary>
    internal void PlaceOnLane()
    {
        if (TopLevel.GetTopLevel(this) is not { } top || top is not ISelectionBarLaneHost host
            || this.GetVisualParent() is not Visual parent || Bounds.Width <= 0
            || host.SelectionBarLane() is not { } lane || top.TranslatePoint(lane, parent) is not { } target)
            return;
        // Whole, though: a page clips to its bounds, and a narrow window leaves less room
        // beside the sidebar than half the bar. It then stays as near the line as it fits.
        var x = target.X;
        var half = Bounds.Width / 2;
        for (var a = parent; a != null && a != top; a = a.GetVisualParent())
        {
            if (!a.ClipToBounds || a.TranslatePoint(default, parent) is not { } p0
                || a.TranslatePoint(new Point(a.Bounds.Width, 0), parent) is not { } p1)
                continue;
            double left = Math.Min(p0.X, p1.X), right = Math.Max(p0.X, p1.X);
            x = right - left >= Bounds.Width ? Math.Clamp(x, left + half, right - half) : (left + right) / 2;
        }
        var dx = x - Bounds.Center.X;
        var dy = target.Y - Bounds.Bottom;
        if (RenderTransform is TranslateTransform t && Math.Abs(t.X - dx) < 0.01 && Math.Abs(t.Y - dy) < 0.01) return;
        if (RenderTransform == null && Math.Abs(dx) < 0.01 && Math.Abs(dy) < 0.01) return;
        RenderTransform = new TranslateTransform(dx, dy);
    }

    // -- Surface --

    private void OnSurfaceInputsChanged(object? sender, EventArgs e) => QueueSurface();

    private void OnSurfaceResourcesChanged(object? sender, ResourcesChangedEventArgs e) => QueueSurface();

    private void OnWindowVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWindowViewModel.IslandBackdropColor)) QueueSurface();
    }

    /// <summary>Once per burst, after the resource bindings have taken the new values.</summary>
    private void QueueSurface()
    {
        if (_surfacePosted) return;
        _surfacePosted = true;
        Dispatcher.UIThread.Post(() =>
        {
            _surfacePosted = false;
            UpdateSurface();
        });
    }

    /// <summary>The colour the bar shows over the page under it, wash included (for tests).</summary>
    internal Color SurfaceColor { get; private set; }

    /// <summary>
    /// The island's fill (IslandBackgroundColor at Glass Opacity: GlassMenuTintOpacity is the
    /// island's own value) over what the island sits on. With Liquid Glass on it is that tint
    /// over the frost, as on the island; off, it is that colour made opaque, as the sidebar's,
    /// because the bar floats over the list's rows and their text must not show through it.
    /// Its text and icons then flip through IslandContrast where the theme's would not read.
    /// </summary>
    internal void UpdateSurface()
    {
        var theme = ActualThemeVariant;
        var fill = this.TryFindResource("IslandBackgroundColor", theme, out var f) && f is Color fc ? fc : Color.Parse("#202020");
        var opacity = this.TryFindResource("GlassMenuTintOpacity", theme, out var o) && o is double d ? Math.Clamp(d, 0, 1) : 0.4;
        var under = _windowVm?.IslandBackdropColor
            ?? (this.TryFindResource("AppMainBackgroundColor", theme, out var p) && p is Color pc ? pc : Color.Parse("#252525"));
        var overPage = IslandContrast.Surface(under, fill, opacity);

        var glass = BarGlass.EffectiveGlassActive;
        var color = glass ? fill : overPage;
        var alpha = glass ? opacity : 1;
        if (BarGlass.Background is not ISolidColorBrush old || old.Color != color || Math.Abs(old.Opacity - alpha) > 0.001)
            BarGlass.Background = new SolidColorBrush(color, alpha);

        var shown = overPage;
        if (this.TryFindResource("IslandLiftBrush", theme, out var l) && l is ISolidColorBrush lift)
            shown = AlbumTintPalette.Flatten(
                Color.FromArgb((byte)Math.Round(lift.Color.A * lift.Opacity), lift.Color.R, lift.Color.G, lift.Color.B), shown);
        SurfaceColor = shown;
        IslandContrast.Apply(BarGlass.Resources, IslandContrast.OverridesFor(shown,
            key => this.TryFindResource(key, theme, out var r) ? r as IBrush : null));
    }
}
