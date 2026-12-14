using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Noctis.Helpers;
using Noctis.Mobile.ViewModels;

namespace Noctis.Mobile.Views;

public partial class AlbumPage : UserControl
{
    /// <summary>The hero's share of the viewport height when the screen is wider than that
    /// (landscape): a square cover would fill the whole screen.</summary>
    private const double HeroMaxViewportShare = 0.62;

    /// <summary>The fade covers the cover's lower 45%: the title block sits on its last part.</summary>
    private const double HeroFadeShare = 0.45;

    /// <summary>Height of the floating button row below the status bar, and how far the scrim
    /// takes to fade in (<see cref="HeroChrome"/>'s, which the artist page shares).</summary>
    internal const double TopBarHeight = HeroChrome.TopBarHeight, ScrimRun = HeroChrome.ScrimRun;

    /// <summary>The description's folded height in lines (Apple shows two or three).</summary>
    internal const int DescriptionLines = 3;

    /// <summary>The full-bleed cover's chrome: status bar strip, fades, scrim, status bar icons.</summary>
    private readonly HeroChrome _chrome;

    /// <summary>The description's fold (shared with the artist page's biography).</summary>
    private readonly DescriptionFold _description;

    public AlbumPage()
    {
        InitializeComponent();
        _description = new DescriptionFold(DescriptionText, DescriptionClip, DescriptionFolded, DescriptionFoldedHead,
            DescriptionFoldedTail, DescriptionMore, DescriptionLines);
        _chrome = new HeroChrome(this, Hero, HeroFade, TopFade, TopScrim, TopBar, PageBody, "Album", UpdateScrollChrome, _description.SetMoreFade, SelectBar);
        AlbumScroll.SizeChanged += (_, _) => LayoutHero();
        AlbumScroll.ScrollChanged += (_, _) => UpdateScrollChrome();
        AlbumTitle.SizeChanged += (_, _) => UpdateScrollChrome();
        DataContextChanged += (_, _) => Attach();
        _chrome.ApplyTint();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Attach();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Detach();
        base.OnDetachedFromVisualTree(e);
    }

    private void Attach()
    {
        Detach();
        if (DataContext is not AlbumPageViewModel vm || VisualRoot == null) return;
        _chrome.Attach(vm.Shell, vm.Tint);
        _description.Measure();
        _motionVm = vm;
        vm.PropertyChanged += OnMotionInputChanged;
        vm.Shell.PropertyChanged += OnMotionInputChanged;
        if (TopLevel.GetTopLevel(this) is { } top)
        {
            _pressWatch = top;
            top.AddHandler(PointerPressedEvent, OnAnyPress, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
            top.AddHandler(PointerReleasedEvent, OnAnyRelease, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        }
        vm.RefreshMotion();
        UpdateMotion();
    }

    private void Detach()
    {
        _chrome.Detach();
        if (_motionVm is { } vm)
        {
            vm.PropertyChanged -= OnMotionInputChanged;
            vm.Shell.PropertyChanged -= OnMotionInputChanged;
        }
        _motionVm = null;
        if (_pressWatch is { } top)
        {
            top.RemoveHandler(PointerPressedEvent, OnAnyPress);
            top.RemoveHandler(PointerReleasedEvent, OnAnyRelease);
        }
        _pressWatch = null;
        _held = false;
        UpdateMotion();
    }

    // ── The animated cover (MotionCover) ──

    private AlbumPageViewModel? _motionVm;
    private TopLevel? _pressWatch;
    private bool _held;
    private Noctis.Mobile.Services.IBatterySaver? _saver;

    private void OnMotionInputChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AlbumPageViewModel.MotionPath) or nameof(ShellViewModel.CurrentPage)
            or nameof(ShellViewModel.IsSuspended) or nameof(ShellViewModel.IsNowPlayingOpen) or nameof(ShellViewModel.IsLyricsOpen)
            or nameof(ShellViewModel.IsQueueOpen) or nameof(ShellViewModel.IsMenuOpen) or nameof(ShellViewModel.IsSheetOpen)
            or nameof(ShellViewModel.IsPromptOpen) or nameof(ShellViewModel.IsAlbumNoteOpen) or nameof(ShellViewModel.AnimatedCovers))
            UpdateMotion();
    }

    /// <summary>A finger down on the cover or anywhere off the page (the mini player's drag up, a
    /// sheet): the native video does not follow what moves over or under it, so it steps aside
    /// until the finger lifts. Taps on the title, the buttons and the songs leave it playing.</summary>
    private void OnAnyPress(object? sender, Avalonia.Input.PointerPressedEventArgs e)
    {
        var onPage = new Rect(Bounds.Size).Contains(e.GetPosition(this));
        var onCover = new Rect(Hero.Bounds.Size).Contains(e.GetPosition(Hero));
        if (onPage && !onCover) return;
        _held = true;
        UpdateMotion();
    }

    private void OnAnyRelease(object? sender, Avalonia.Input.PointerReleasedEventArgs e)
    {
        if (!_held) return;
        _held = false;
        UpdateMotion();
    }

    /// <summary>The video's box: the cover below the floating buttons, down to halfway through the
    /// cover's fade (the title sits on the rest), its bottom edge fading out over that half.</summary>
    private void PlaceMotion()
    {
        // NaN until the hero is first laid out (LayoutHero sets the fade's height).
        var bottom = double.IsNaN(HeroFade.Height) ? 0 : Math.Round(HeroFade.Height / 2);
        var margin = new Thickness(0, Math.Round(_chrome.BarBottom), 0, bottom);
        if (MotionCover.Margin != margin) MotionCover.Margin = margin;
        if (bottom > 0 && MotionCover.FadeBottom != bottom) MotionCover.FadeBottom = bottom;
    }

    /// <summary>Feeds the animated cover: the album's loop, and whether it may move now.</summary>
    private void UpdateMotion()
    {
        var vm = _motionVm;
        WatchBatterySaver(vm?.Shell);
        MotionCover.Source = vm?.MotionPath;
        MotionCover.IsSeen = IsMotionSeen(vm, AlbumScroll.Offset.Y, _held);
        if (MotionCover.Source != null && vm?.Shell.BatterySaver?.IsOn == true)
            Noctis.Services.DebugLog.WriteOnce("AnimatedCover", "AnimatedCover.BatterySaver", "Battery Saver is on: the animated cover stays still");
    }

    /// <summary>Battery Saver turned on or off stops or starts the loop at once; listened to only
    /// while the page is in the tree (on Android, listening keeps a broadcast receiver).</summary>
    private void WatchBatterySaver(ShellViewModel? shell)
    {
        var saver = shell?.BatterySaver;
        if (ReferenceEquals(saver, _saver)) return;
        if (_saver != null) _saver.Changed -= OnBatterySaverChanged;
        _saver = saver;
        if (_saver != null) _saver.Changed += OnBatterySaverChanged;
    }

    private void OnBatterySaverChanged(object? sender, EventArgs e) => UpdateMotion();

    /// <summary>
    /// Whether the album page's cover may move (internal for tests): the page on top (not covered
    /// by a page sliding over it, nor left), scrolled to the top (the native video does not follow
    /// a scroll), nothing over it (Now Playing, lyrics, queue, a menu, a sheet, a question, a
    /// note), the app in front, no Battery Saver, Animated Covers on, no finger on it. Off screen
    /// it never decodes.
    /// </summary>
    internal static bool IsMotionSeen(AlbumPageViewModel? vm, double scrollOffset, bool held) =>
        vm is { IsOnTop: true }
        && vm.Shell is { IsNowPlayingOpen: false, IsLyricsOpen: false, IsQueueOpen: false, IsMenuOpen: false, IsSheetOpen: false,
            IsPromptOpen: false, IsAlbumNoteOpen: false, IsSuspended: false }
        && vm.Shell.AnimatedCovers != AnimatedCoversSetting.Off
        && vm.Shell.BatterySaver?.IsOn != true
        && scrollOffset <= 0.5
        && !held;

    private void LayoutHero()
    {
        var width = AlbumScroll.Bounds.Width;
        if (width <= 0) return;
        var height = Math.Min(width, Math.Max(320, AlbumScroll.Bounds.Height * HeroMaxViewportShare));
        Hero.Height = height;
        HeroFade.Height = Math.Round(height * HeroFadeShare);
        _chrome.ApplyFades();   // the fade and the body's ramp follow the hero's size
        PlaceMotion();
        UpdateScrollChrome();
    }

    /// <summary>The scroll-driven chrome at the current offset; see <see cref="ScrollChrome"/>.
    /// Direct Opacity sets per scroll event (a repaint, no layout), no transition: a transition
    /// restarted on every frame stalls (repo trap).</summary>
    private void UpdateScrollChrome()
    {
        var titleTop = Hero.Height + TitleBlock.Margin.Top - AlbumScroll.Offset.Y;
        var chrome = ScrollChrome(titleTop, AlbumTitle.Bounds.Height, _chrome.BarBottom);
        _chrome.ApplyScrim(chrome.Scrim, AlbumScroll.Offset.Y + _chrome.BarBottom - Hero.Height);
        AlbumTitle.Opacity = chrome.BigTitle;
        SmallTitle.Opacity = chrome.SmallTitle;
        PlaceMotion();     // the status bar's height may arrive late
        UpdateMotion();    // still while scrolled: the native video does not follow the page
    }

    /// <summary>See <see cref="HeroChrome.ScrollChrome"/>.</summary>
    internal static (double Scrim, double BigTitle, double SmallTitle) ScrollChrome(double titleTop, double titleHeight, double barBottom) =>
        HeroChrome.ScrollChrome(titleTop, titleHeight, barBottom);

    /// <summary>See <see cref="HeroChrome.TopFadeBrush"/>.</summary>
    internal static LinearGradientBrush TopFadeBrush(Color color, double alpha) => HeroChrome.TopFadeBrush(color, alpha);
}

/// <summary>
/// Cuts a line by character with no visible mark: the folded description's last line runs on
/// to the edge under MORE's fade, which stands in for the ellipsis.
/// </summary>
internal sealed class UnmarkedTrimming : TextTrimming
{
    public static readonly UnmarkedTrimming Instance = new();

    public override TextCollapsingProperties CreateCollapsingProperties(TextCollapsingCreateInfo createInfo) =>
        new TextTrailingCharacterEllipsis("​", createInfo.Width, createInfo.TextRunProperties, createInfo.FlowDirection);
}
