using System;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Noctis.Localization;
using Noctis.Models;

namespace Noctis.Views;

/// <summary>
/// The main window's minimize, maximize and close while its title bar is merged into the page
/// (Settings ▸ Appearance ▸ Title Bar, <see cref="Helpers.WindowTitleBar"/>): Windows 11's at the
/// top right, or macOS's three lights at the top left. It follows its window itself: the
/// restore glyph while maximized, faded while the window is in the background.
/// </summary>
public partial class WindowCaptionButtons : UserControl
{
    /// <summary>Which buttons show: Default shows none.</summary>
    public static readonly StyledProperty<TitleBarStyle> ButtonStyleProperty =
        AvaloniaProperty.Register<WindowCaptionButtons, TitleBarStyle>(nameof(ButtonStyle));

    /// <summary>The Windows glyphs' colour over a page that paints its own backdrop under the
    /// buttons (the lyrics page's text colour); null: the theme's text colour.</summary>
    public static readonly StyledProperty<IBrush?> GlyphBrushProperty =
        AvaloniaProperty.Register<WindowCaptionButtons, IBrush?>(nameof(GlyphBrush));

    public TitleBarStyle ButtonStyle
    {
        get => GetValue(ButtonStyleProperty);
        set => SetValue(ButtonStyleProperty, value);
    }

    public IBrush? GlyphBrush
    {
        get => GetValue(GlyphBrushProperty);
        set => SetValue(GlyphBrushProperty, value);
    }

    private Window? _window;

    public WindowCaptionButtons()
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _window = TopLevel.GetTopLevel(this) as Window;
        if (_window != null) _window.PropertyChanged += OnWindowPropertyChanged;
        // The maximize button's name follows the language too.
        Loc.Instance.PropertyChanged += OnLanguageChanged;
        SyncWindowState();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_window != null) _window.PropertyChanged -= OnWindowPropertyChanged;
        Loc.Instance.PropertyChanged -= OnLanguageChanged;
        _window = null;
        base.OnDetachedFromVisualTree(e);
    }

    // The language can be switched off the UI thread: the names are set on the buttons, on theirs.
    private void OnLanguageChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (CheckAccess()) SyncWindowState();
        else Avalonia.Threading.Dispatcher.UIThread.Post(SyncWindowState);
    }

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == WindowBase.IsActiveProperty || e.Property == Window.WindowStateProperty)
            SyncWindowState();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ButtonStyleProperty)
        {
            WindowsButtons.IsVisible = ButtonStyle == TitleBarStyle.Windows;
            MacButtons.IsVisible = ButtonStyle == TitleBarStyle.Mac;
        }
        else if (change.Property == GlyphBrushProperty)
        {
            foreach (var button in new[] { WindowsMinimizeButton, WindowsMaximizeButton, WindowsCloseButton })
            {
                if (GlyphBrush is { } brush) button.Foreground = brush;
                else button.ClearValue(ForegroundProperty);
            }
        }
    }

    private void SyncWindowState()
    {
        // A window never shown (the designer) reads as active.
        Classes.Set("inactive", _window is { IsActive: false, IsVisible: true });
        var maximized = _window?.WindowState == WindowState.Maximized;
        Classes.Set("maximized", maximized);
        var name = Loc.T(maximized ? "Main.WindowRestore" : "Main.WindowMaximize");
        AutomationProperties.SetName(WindowsMaximizeButton, name);
        AutomationProperties.SetName(MacZoomButton, name);
    }

    private void OnMinimizeClick(object? sender, RoutedEventArgs e)
    {
        if (_window != null) _window.WindowState = WindowState.Minimized;
    }

    private void OnMaximizeClick(object? sender, RoutedEventArgs e)
    {
        if (_window != null)
            _window.WindowState = _window.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => _window?.Close();
}
