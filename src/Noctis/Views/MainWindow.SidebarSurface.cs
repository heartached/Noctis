using System;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Noctis.Controls;
using Noctis.Helpers;
using Noctis.ViewModels;

namespace Noctis.Views;

/// <summary>
/// Owner 12-08 (mockup A): the sidebar wears the player bar's look on every theme. The bar's
/// fill is its IslandBackgroundColor at Settings › Glass Opacity over the page, a shade
/// lighter on the dark themes (IslandLiftBrush) and light grey on the Light theme. The rail
/// takes that colour made opaque with Liquid Glass off (it covers the page when it expands
/// over it) and the bar's tint over the frost with it on; its text and icons then flip the
/// way the bar's do (IslandContrast) when the theme's colours would not read on it.
/// </summary>
public partial class MainWindow
{
    private GlassPanel? _sidebarGlass;
    private Border? _sidebarScope;
    private Border? _sidebarLift;
    private GlassPanel? _idleIslandGlass;
    private Panel? _idleIslandScope;
    private bool _sidebarSurfacePosted;

    /// <summary>The colour the rail shows over the theme's page, wash included.</summary>
    internal Color? SidebarSurfaceColor { get; private set; }

    /// <summary>Keys the rail sets on top of the island's (IslandContrast.Keys).</summary>
    private static readonly string[] SidebarSurfaceKeys =
        ["IslandBackground", "SidebarHoverBrush", "SidebarSelectedHoverBrush", "SecondaryTextBrush"];

    private void InitializeSidebarSurface(MainWindowViewModel vm)
    {
        InitializeIdleIslandSurface(vm);
        _sidebarGlass = this.FindControl<GlassPanel>("SidebarGlass");
        _sidebarScope = this.FindControl<Border>("SidebarScope");
        _sidebarLift = this.FindControl<Border>("SidebarLift");
        if (_sidebarGlass == null || _sidebarScope == null) return;
        AppGlass.Changed += (_, _) => QueueSidebarSurface();
        ActualThemeVariantChanged += (_, _) => QueueSidebarSurface();
        // A theme or accent swap replaces the window's resources: the glass hears of it
        // (its own Resources and the scope's below it are not its ancestors').
        _sidebarGlass.ResourcesChanged += (_, _) => QueueSidebarSurface();
        vm.Player.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(PlayerViewModel.IslandBackgroundOpacity)) QueueSidebarSurface();
        };
        UpdateSidebarSurface();
    }

    /// <summary>Once per burst, after the resource bindings have taken the new values.</summary>
    private void QueueSidebarSurface()
    {
        if (_sidebarSurfacePosted) return;
        _sidebarSurfacePosted = true;
        Dispatcher.UIThread.Post(() =>
        {
            _sidebarSurfacePosted = false;
            UpdateSidebarSurface();
        });
    }

    internal void UpdateSidebarSurface()
    {
        if (_sidebarGlass == null || _sidebarScope == null || DataContext is not MainWindowViewModel vm) return;

        var page = ResolveThemeColor("AppMainBackground", Color.Parse("#252525"));
        // The theme's own rail colour and wash where it has them (Dark, 12-16: the bar's made
        // its rail a light grey on the black page), the bar's otherwise.
        var fill = this.TryFindResource("SidebarRailColor", ActualThemeVariant, out var rf) && rf is Color rc
            ? rc
            : this.TryFindResource("IslandBackgroundColor", ActualThemeVariant, out var f) && f is Color fc
                ? fc : Color.Parse("#202020");
        var overPage = IslandContrast.Surface(page, fill, vm.Player.IslandBackgroundOpacity);

        // Glass on: the bar's tint (its colour at GlassTintOpacity, bound to Glass Opacity)
        // over the frost. Off: the bar's colour over the page, opaque.
        var brush = new SolidColorBrush(_sidebarGlass.EffectiveGlassActive ? fill : overPage);
        if (_sidebarGlass.Background is not ISolidColorBrush old || old.Color != brush.Color)
            _sidebarGlass.Background = brush;

        var shown = overPage;
        var lift = this.TryFindResource("SidebarRailLiftBrush", ActualThemeVariant, out var rl) && rl is ISolidColorBrush railLift
            ? railLift
            : this.TryFindResource("IslandLiftBrush", ActualThemeVariant, out var l) && l is ISolidColorBrush islandLift
                ? islandLift : null;
        if (_sidebarLift != null && !ReferenceEquals(_sidebarLift.Background, lift))
            _sidebarLift.Background = lift;
        if (lift != null)
            shown = AlbumTintPalette.Flatten(
                Color.FromArgb((byte)Math.Round(lift.Color.A * lift.Opacity), lift.Color.R, lift.Color.G, lift.Color.B), shown);
        SidebarSurfaceColor = shown;

        var overrides = IslandContrast.OverridesFor(shown,
            key => this.TryFindResource(key, ActualThemeVariant, out var r) ? r as IBrush : null);
        var res = _sidebarScope.Resources;
        IslandContrast.Apply(res, overrides);

        // The search capsule pops out of the rail in the rail's own colour.
        SetSidebarSurfaceKey(res, "IslandBackground", shown);
        if (overrides == null)
        {
            // The theme's own colours read here: its hover wash and drag card too.
            foreach (var key in SidebarSurfaceKeys)
                if (key != "IslandBackground") res.Remove(key);
            return;
        }
        // Flipped text: the washes and the playlist icon flip with it (they were tuned for a
        // dark rail on every built-in theme, the Light one included).
        var ink = IslandContrast.UsesDarkForeground(shown) ? Colors.Black : Colors.White;
        SetSidebarSurfaceKey(res, "SidebarHoverBrush", Color.FromArgb(0x1A, ink.R, ink.G, ink.B));
        SetSidebarSurfaceKey(res, "SecondaryTextBrush", Color.FromArgb(0x80, ink.R, ink.G, ink.B));
        SetSidebarSurfaceKey(res, "SidebarSelectedHoverBrush",
            AlbumTintPalette.Flatten(Color.FromArgb(0x30, ink.R, ink.G, ink.B), shown));
    }

    /// <summary>
    /// The idle "Nothing playing" pill (GitHub #92) has the island's fill: on the Light theme
    /// 40 % #202020 over the white page, light grey under the theme's #F0F0F0 text (1.6:1 at the
    /// label's old 0.6 opacity, 12-13). Like the island and the rail it flips its text through
    /// IslandContrast where the theme's colours would not read on what it shows.
    /// </summary>
    private void InitializeIdleIslandSurface(MainWindowViewModel vm)
    {
        _idleIslandGlass = this.FindControl<GlassPanel>("IdleIslandGlass");
        _idleIslandScope = this.FindControl<Panel>("IdleIslandScope");
        if (_idleIslandGlass == null || _idleIslandScope == null) return;
        AppGlass.Changed += (_, _) => QueueIdleIslandSurface();
        ActualThemeVariantChanged += (_, _) => QueueIdleIslandSurface();
        _idleIslandGlass.ResourcesChanged += (_, _) => QueueIdleIslandSurface();
        vm.Player.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(PlayerViewModel.IslandBackgroundOpacity)) QueueIdleIslandSurface();
        };
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MainWindowViewModel.IslandBackdropColor) or nameof(MainWindowViewModel.IsIdleIslandVisible))
                QueueIdleIslandSurface();
        };
        UpdateIdleIslandSurface();
    }

    private bool _idleIslandSurfacePosted;

    private void QueueIdleIslandSurface()
    {
        if (_idleIslandSurfacePosted) return;
        _idleIslandSurfacePosted = true;
        Dispatcher.UIThread.Post(() =>
        {
            _idleIslandSurfacePosted = false;
            UpdateIdleIslandSurface();
        });
    }

    /// <summary>The colour the idle pill shows over what lies under it, wash included.</summary>
    internal Color? IdleIslandSurfaceColor { get; private set; }

    internal void UpdateIdleIslandSurface()
    {
        if (_idleIslandGlass == null || _idleIslandScope == null || DataContext is not MainWindowViewModel vm) return;
        var under = vm.IslandBackdropColor
            ?? (this.TryFindResource("AppMainBackground", ActualThemeVariant, out var p) && p is ISolidColorBrush pb
                ? pb.Color : Color.Parse("#252525"));
        var shown = IslandContrast.SurfaceOf(_idleIslandGlass, under);
        if (this.TryFindResource("IslandLiftBrush", ActualThemeVariant, out var l) && l is ISolidColorBrush lift)
            shown = AlbumTintPalette.Flatten(
                Color.FromArgb((byte)Math.Round(lift.Color.A * lift.Opacity), lift.Color.R, lift.Color.G, lift.Color.B), shown);
        IdleIslandSurfaceColor = shown;
        IslandContrast.Apply(_idleIslandScope.Resources, IslandContrast.OverridesFor(shown,
            key => this.TryFindResource(key, ActualThemeVariant, out var r) ? r as IBrush : null));
    }

    private static void SetSidebarSurfaceKey(IResourceDictionary res, string key, Color color)
    {
        if (res.TryGetValue(key, out var v) && v is ISolidColorBrush b && b.Color == color) return;
        res[key] = new SolidColorBrush(color);
    }
}
