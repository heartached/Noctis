using System;
using System.Collections.Generic;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.ViewModels;

namespace Noctis.Views;

/// <summary>
/// Settings ▸ Appearance ▸ Title Bar (Discord 12-15, DendyAly and Halil): the system's title bar
/// (Default), or the page running to the window's top edge with the window's buttons over it, in
/// Windows' or macOS's look (<see cref="WindowTitleBar"/>). Applied live. Nothing of a page ever
/// sits under the buttons; the content makes room instead (<see cref="WindowTitleBar.Compute"/>):
/// <list type="bullet">
/// <item>the top bar row is at least as tall as the buttons' band, so a page without a top bar
/// starts below them, and its first / last column keeps the title and the corner buttons
/// beside them;</item>
/// <item>Mac: the sidebar rail starts below the lights (they sit centred above it);</item>
/// <item>the Settings sheet's top edge stays below the band;</item>
/// <item>the lyrics page fills the band with its backdrop; its queue and lyrics drawers start
/// below it, and it shows its own drag strip there (LyricsView TitleBarDragStrip).</item>
/// </list>
/// The window drags from the top bar's empty background and its title, and from the band above
/// the rail (TitleBarDragArea): on Windows those are HTCAPTION, so drag, double-click, Aero snap
/// and the right-click system menu are Windows' own.
/// </summary>
public partial class MainWindow
{
    private WindowTitleBar.Layout _titleBarLayout = WindowTitleBar.Layout.SystemBar;
    private readonly Dictionary<Control, double> _titleBarBaseTops = new();
    private bool _titleBarInitialized;

    /// <summary>No drawn title bar of Avalonia's own while the client area is extended: Noctis
    /// draws the buttons (WindowCaptionButtons). Avalonia's Fluent one has caption buttons and a
    /// title strip; this theme has no template, so nothing is drawn.</summary>
    private static readonly ControlTheme NoDrawnDecorations = new(typeof(WindowDrawnDecorations));

    private void InitializeTitleBar()
    {
        if (DataContext is not MainWindowViewModel vm || _titleBarInitialized) return;
        _titleBarInitialized = true;
        if (OperatingSystem.IsWindows()) WindowDecorationsTheme = NoDrawnDecorations;
        WindowTitleBar.KeepCloseEnabled(this, () => _titleBarLayout.Merged);

        // The margins the layout moves, as the XAML has them (other code changes only their
        // left edge: SidebarResizeGrip, SidebarMotion).
        foreach (var name in new[] { "SidebarWrapper", "SidebarResizeGrip", "SettingsGlass", "SettingsCard",
                     "QueuePopupPanel", "QueueGlass", "LyricsPanelWrapper" })
            if (this.FindControl<Control>(name) is { } c) _titleBarBaseTops[c] = c.Margin.Top;

        vm.Settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SettingsViewModel.TitleBarStyle)) ApplyTitleBar();
        };
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MainWindowViewModel.IsLyricsViewActive)
                or nameof(MainWindowViewModel.IsSidebarHidden))
                ApplyTitleBar();
        };
        vm.Lyrics.PropertyChanged += OnTitleBarLyricsPropertyChanged;
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty) ApplyTitleBar();
        };
        // Not Windows: Avalonia.Native does not hit-test TitleBar roles, so a press on a drag
        // area (TitleBarDragArea, the top bar's title, the lyrics page's strip) moves the window
        // here. On Windows those areas are HTCAPTION: their presses never reach the client.
        if (!OperatingSystem.IsWindows())
            AddHandler(PointerPressedEvent, OnTitleBarDragPressed, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        ApplyTitleBar();
    }

    private void OnTitleBarLyricsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LyricsViewModel.LyricsPrimaryFg)) SyncCaptionGlyphs();
    }

    /// <summary>The style in effect, the window's extension into its frame and every room the
    /// content makes for the buttons. Idempotent.</summary>
    internal void ApplyTitleBar()
    {
        if (DataContext is not MainWindowViewModel vm) return;
        var style = vm.Settings.TitleBarStyleMode;
        var layout = WindowTitleBar.Compute(style, WindowTitleBar.DrawsOwnButtons,
            fullScreen: WindowState == WindowState.FullScreen, sidebarHidden: vm.IsSidebarHidden);
        _titleBarLayout = layout;

        // The frame: extended for either merged style, kept so through full screen (the layout
        // already shows no buttons there; switching the frame at that moment would resize the
        // window under the full-screen change).
        var extend = style != TitleBarStyle.Default;
        ExtendClientAreaTitleBarHeightHint = extend
            ? (style == TitleBarStyle.Mac ? WindowTitleBar.MacBand : WindowTitleBar.WindowsBand)
            : -1;
        ExtendClientAreaToDecorationsHint = extend;
        WindowTitleBar.SetIsMerged(this, layout.Merged);

        if (WindowCaption is { } caption)
        {
            caption.ButtonStyle = layout.OwnButtons ? layout.Style : TitleBarStyle.Default;
            caption.IsVisible = layout.OwnButtons;
        }
        if (TitleBarDragArea is { } drag) drag.IsVisible = layout.Merged;
        if (TopBarRow is { } row) row.MinHeight = layout.Band;
        if (TopBarLeftReserve is { } left) left.Width = layout.TopBarLeftReserve;
        if (TopBarRightReserve is { } right) right.Width = layout.TopBarRightReserve;

        foreach (var (control, baseTop) in _titleBarBaseTops)
        {
            var top = control.Name switch
            {
                "SidebarWrapper" or "SidebarResizeGrip" => baseTop + layout.RailTopShift,
                "SettingsGlass" or "SettingsCard" => layout.Merged ? Math.Max(baseTop, layout.SheetTop) : baseTop,
                _ => baseTop + (vm.IsLyricsViewActive ? layout.LyricsPageDrawerShift : 0),
            };
            var m = control.Margin;
            if (m.Top != top) control.Margin = new Thickness(m.Left, top, m.Right, m.Bottom);
        }
        SyncCaptionGlyphs();
    }

    /// <summary>Over the lyrics page the Windows glyphs take the lyrics' own text colour (white on
    /// a dark cover, dark on a light one); elsewhere the theme's.</summary>
    private void SyncCaptionGlyphs()
    {
        if (WindowCaption is not { } caption || DataContext is not MainWindowViewModel vm) return;
        caption.GlyphBrush = vm.IsLyricsViewActive && _titleBarLayout.Merged ? vm.Lyrics.LyricsPrimaryFg : null;
    }

    private void OnTitleBarDragPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!_titleBarLayout.Merged || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed
            || !IsTitleBarElement(e.Source as Visual)) return;
        e.Handled = true;
        if (e.ClickCount == 2)
        {
            // macOS zooms (or minimizes, as System Settings says) on a double-click inside the
            // extended title bar band by itself, before the press gets here: toggling again would
            // put the window straight back (measured 12-21: the second press arrived with the
            // state already Maximized and the window never changed size). Only a double-click the
            // system left alone, on a drag area below its band, is answered here.
            if (WindowTitleBar.SystemAnsweredDoubleClick(_titleBarStateAtFirstPress, WindowState)) return;
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        }
        else
        {
            _titleBarStateAtFirstPress = WindowState;
            BeginMoveDrag(e);
        }
    }

    /// <summary>The window's state at the first press of a double-click on a drag area.</summary>
    private WindowState _titleBarStateAtFirstPress;

    /// <summary>The role Avalonia's hit test gives a point: the nearest one set on the visual or
    /// an ancestor (PresentationSource.GetChromeRoleFromVisual).</summary>
    internal static bool IsTitleBarElement(Visual? visual)
    {
        for (; visual != null; visual = visual.GetVisualParent())
        {
            var role = WindowDecorationProperties.GetElementRole(visual);
            if (role != WindowDecorationsElementRole.None) return role == WindowDecorationsElementRole.TitleBar;
        }
        return false;
    }

    /// <summary>
    /// The top bar's title sits in the middle of the whole bar (owner 12-18). This keeps the same
    /// room free at both of its ends: the wider of what stands at the left (the window's own
    /// buttons with a merged title bar) and at the right (the corner buttons and theirs), so the
    /// title stays centred and a long one trims before it reaches them.
    /// </summary>
    private void WireTopBarTitleInset()
    {
        void Update()
        {
            if (TopBarTitle is not { } title) return;
            var left = TopBarLeftReserve?.Bounds.Width ?? 0;
            var right = TopBarRightReserve?.Bounds.Width ?? 0;
            if (CornerActions is { IsVisible: true } corner)
                right += corner.Bounds.Width + corner.Margin.Left + corner.Margin.Right;
            title.SideInset = Math.Max(left, right);
        }
        foreach (var control in new Control?[] { CornerActions, TopBarLeftReserve, TopBarRightReserve })
        {
            if (control is null) continue;
            control.PropertyChanged += (_, e) =>
            {
                if (e.Property == BoundsProperty || e.Property == IsVisibleProperty) Update();
            };
        }
        Update();
    }
}
