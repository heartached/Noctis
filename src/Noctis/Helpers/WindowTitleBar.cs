using System;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Noctis.Models;

namespace Noctis.Helpers;

/// <summary>
/// Settings ▸ Appearance ▸ Title Bar (Discord 12-15): the main window's system title bar, or none
/// with the page running to the top edge and the window's buttons drawn over it. What each
/// platform can do (Avalonia 12.1):
/// <list type="bullet">
/// <item>Windows: ExtendClientAreaToDecorationsHint takes the caption away and keeps the native
/// frame (resize borders, shadow, snap, the system menu). Avalonia's WM_NCHITTEST asks the
/// visual under the pointer for its WindowDecorationProperties.ElementRole: TitleBar is
/// HTCAPTION (drag, double-click, right-click menu), MaximizeButton is HTMAXBUTTON (the
/// Windows 11 snap layouts), and the caption buttons' input is passed on to them
/// (WindowImpl.CustomCaptionProc). Both button styles are drawn by Noctis
/// (WindowCaptionButtons).</item>
/// <item>macOS: the same hint keeps the native traffic lights over a full-size content view
/// (Avalonia.Native: no drawn decorations), so only the Mac style is offered and Noctis draws no
/// buttons of its own; the page leaves the lights their corner.</item>
/// <item>Linux: on X11 the hint does nothing unless Avalonia's internal drawn-decorations option
/// is on (X11Window.SetExtendClientAreaToDecorationsHint returns at once), and Avalonia 12 has no
/// Wayland backend (XWayland), so the choice is not offered.</item>
/// </list>
/// </summary>
public static class WindowTitleBar
{
    /// <summary>Whether <paramref name="style"/> does what it says on this platform.</summary>
    public static bool IsSupported(TitleBarStyle style) =>
        IsSupported(style, OperatingSystem.IsWindows(), OperatingSystem.IsMacOS());

    internal static bool IsSupported(TitleBarStyle style, bool windows, bool mac) => style switch
    {
        TitleBarStyle.Default => true,
        TitleBarStyle.Windows => windows,
        TitleBarStyle.Mac => windows || mac,
        _ => false,
    };

    /// <summary>The stored choice where the platform honours it, else the system bar (a settings
    /// file from another computer must not leave a window without buttons).</summary>
    public static TitleBarStyle Effective(TitleBarStyle stored) =>
        IsSupported(stored) ? stored : TitleBarStyle.Default;

    /// <summary>The Settings row shows only where there is more than the system bar to pick.</summary>
    public static bool IsChoiceOffered => IsSupported(TitleBarStyle.Mac);

    /// <summary>
    /// A double-click on a drag area off Windows: true when the window's state already changed
    /// between its two presses, which only the system does (macOS zooms or minimizes on a
    /// double-click in the extended title bar band before the press reaches the window).
    /// </summary>
    internal static bool SystemAnsweredDoubleClick(WindowState atFirstPress, WindowState atSecondPress) =>
        atFirstPress != atSecondPress;

    /// <summary>Noctis draws the buttons itself (Windows); macOS keeps its own traffic lights.</summary>
    public static bool DrawsOwnButtons => OperatingSystem.IsWindows();

    // ── Geometry, in layout units (they scale with Interface Size like the rest of the window) ──

    /// <summary>Windows caption buttons: Windows 11's 46 × 32 at 100 %.</summary>
    public const double WindowsButtonWidth = 46;
    public const double WindowsButtonHeight = 32;
    public const double WindowsGroupWidth = WindowsButtonWidth * 3;

    /// <summary>Mac buttons: 12 px lights 20 px apart (macOS), each in a 20 px wide hit target,
    /// the group centred over the 60 px sidebar rail (its left margin 8: lights from 12 to 64).</summary>
    public const double MacLightSize = 12;
    public const double MacButtonWidth = 20;
    public const double MacGroupLeft = 8;
    public const double MacGroupWidth = MacButtonWidth * 3;
    public const double MacGroupRight = MacGroupLeft + MacGroupWidth;

    /// <summary>The band at the top the buttons sit in. Windows: the buttons' height. Mac: room
    /// for the lights above the rail, which starts where the band ends.</summary>
    public const double WindowsBand = WindowsButtonHeight;
    public const double MacBand = 36;

    /// <summary>Room between the page's own controls and the window's buttons.</summary>
    public const double Gap = 8;

    /// <summary>The top bar's own insets the reserves account for: TopBarView's padding on the
    /// left, CornerActions' right margin on the right (MainWindow.axaml).</summary>
    internal const double TopBarLeftPadding = 12;
    internal const double CornerActionsRightMargin = 12;

    /// <summary>The sidebar rail's top margin and the Settings sheet's margin with the system bar.</summary>
    internal const double RailTop = 8;
    internal const double SheetMargin = 24;

    /// <summary>
    /// Where the window's content makes room for the buttons. Everything that would sit under
    /// them moves instead: no page control is ever covered.
    /// </summary>
    internal readonly record struct Layout(
        bool Merged,
        bool OwnButtons,
        TitleBarStyle Style,
        double Band,
        double TopBarLeftReserve,
        double TopBarRightReserve,
        double RailTopShift,
        double SheetTop,
        double LyricsPageDrawerShift)
    {
        public static readonly Layout SystemBar = new(false, false, TitleBarStyle.Default, 0, 0, 0, 0, SheetMargin, 0);
    }

    /// <param name="style">The effective style.</param>
    /// <param name="ownButtons">Noctis draws the buttons (Windows); false: macOS's own lights.</param>
    /// <param name="fullScreen">Full screen has no title bar at all (FullScreenCaption takes over).</param>
    /// <param name="sidebarHidden">The rail is hidden (Ctrl+B, auto-hide): the page starts at the
    /// window's left edge, where the Mac buttons are.</param>
    internal static Layout Compute(TitleBarStyle style, bool ownButtons, bool fullScreen, bool sidebarHidden)
    {
        if (style == TitleBarStyle.Default || fullScreen) return Layout.SystemBar;
        if (style == TitleBarStyle.Windows)
            return new Layout(true, ownButtons, style, WindowsBand,
                TopBarLeftReserve: 0,
                // The corner buttons end Gap left of the window's buttons.
                TopBarRightReserve: WindowsGroupWidth + Gap - CornerActionsRightMargin,
                RailTopShift: 0,
                SheetTop: Math.Max(SheetMargin, WindowsBand + Gap),
                // The lyrics page fills the band; its queue and lyrics drawers start below it.
                LyricsPageDrawerShift: WindowsBand);
        return new Layout(true, ownButtons, style, MacBand,
            // Only a page that starts at the window's edge reaches the lights.
            TopBarLeftReserve: sidebarHidden ? MacGroupRight + Gap - TopBarLeftPadding : 0,
            TopBarRightReserve: 0,
            RailTopShift: MacBand - RailTop,
            SheetTop: Math.Max(SheetMargin, MacBand + Gap),
            LyricsPageDrawerShift: 0);
    }

    /// <summary>
    /// True on the main window (and so on every view inside it) while its title bar is merged into
    /// the page. A page with its own full-height backdrop (the lyrics page) shows a drag strip
    /// at the top while it is set.
    /// </summary>
    public static readonly AttachedProperty<bool> IsMergedProperty =
        AvaloniaProperty.RegisterAttached<Control, bool>("IsMerged", typeof(WindowTitleBar), inherits: true);
    public static bool GetIsMerged(Control c) => c.GetValue(IsMergedProperty);
    public static void SetIsMerged(Control c, bool value) => c.SetValue(IsMergedProperty, value);

    // ── Windows: keep Close in the system menu ──

    private const uint WM_WINDOWPOSCHANGED = 0x0047;
    private const uint WM_INITMENU = 0x0116;
    private const uint SC_CLOSE = 0xF060;
    private const uint MF_BYCOMMAND = 0x0;
    private const uint MF_ENABLED = 0x0;

    [DllImport("user32.dll")]
    private static extern IntPtr GetSystemMenu(IntPtr hWnd, bool bRevert);

    [DllImport("user32.dll")]
    private static extern bool EnableMenuItem(IntPtr hMenu, uint uIDEnableItem, uint uEnable);

    /// <summary>
    /// Avalonia greys out Close in the window's system menu whenever it extends the client area
    /// (WindowImpl.ExtendClientArea: DisableCloseButton), which also turns Alt+F4 off; it does so
    /// right before the SWP_FRAMECHANGED that sends WM_WINDOWPOSCHANGED. Turned back on there and
    /// when a menu opens. Messages the hook acts on, for tests.
    /// </summary>
    internal static bool ReenablesCloseOn(uint msg) => msg is WM_WINDOWPOSCHANGED or WM_INITMENU;

    /// <summary>Hooks <paramref name="window"/>'s window procedure (Windows only, once).</summary>
    public static void KeepCloseEnabled(Window window, Func<bool> merged)
    {
        if (!OperatingSystem.IsWindows()) return;
        Win32Properties.AddWndProcHookCallback(window, (IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
        {
            if (ReenablesCloseOn(msg) && merged())
            {
                try { EnableMenuItem(GetSystemMenu(hWnd, false), SC_CLOSE, MF_BYCOMMAND | MF_ENABLED); }
                catch (Exception) { /* never break the window procedure */ }
            }
            return IntPtr.Zero;
        });
    }
}
