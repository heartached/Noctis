using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Models;
using Noctis.ViewModels;

namespace Noctis.Views;

public partial class ArtistDetailView : UserControl
{
    // One shared track menu for the song rows (TrackContextMenuBuilder pattern).
    private TrackContextMenuBuilder? _trackMenuBuilder;
    private Control? _menuOwner;

    public ArtistDetailView()
    {
        InitializeComponent();
        // "Read more" is only offered when the seven-line cap actually collapsed a line.
        // LayoutUpdated covers width changes and text swaps; the check is a few property
        // reads on the already-computed text layout, and the VM write is change-gated.
        BioText.LayoutUpdated += OnBioLayoutUpdated;
        PageScrollViewer.ScrollChanged += (_, _) => UpdateSongsToolbar();
        // Closing Edit Info / Find Lyrics gave focus back to the clicked tab and the page
        // scrolled up to it (GitHub #223); only keyboard focus moves the page now.
        KeyboardFocusScroll.Apply(PageScrollViewer);
        // Settings › Artwork › Artist videos: cross-fade on the first frame; pause while the
        // hero is scrolled away.
        HeroVideo.PropertyChanged += (_, e) =>
        {
            if (e.Property == VideoBackdrop.HasFrameProperty) ApplyHeroVideoFrame(HeroVideo.HasFrame);
            // An old 1080p file: the page fetches the hero-size one in the background.
            else if (e.Property == VideoBackdrop.ClipPixelSizeProperty && HeroVideo.ClipPixelSize is { Width: > 0 } clip)
                (DataContext as ArtistDetailViewModel)?.OnArtistVideoClipSize(clip.Width, clip.Height);
        };
        PageScrollViewer.ScrollChanged += (_, _) => UpdateHeroVideoPause();
        // Follows a theme or accent tint swapping the page colour. Every resources change re-reads
        // the colour; the brush is only rebuilt when it changed (11-27: a new brush per walk
        // repainted the hero on every walk, 3-4 of them per theme switch).
        // Settings › Artwork › Artist Page Colour: the page colour may be the theme's tinted by
        // the picture (ApplyPageColour), so the fades, the scrim and the pill follow that.
        this.GetResourceObservable("AppMainBackground").Subscribe(new Avalonia.Reactive.AnonymousObserver<object?>(o =>
        {
            _themePage = o as IBrush;
            ApplyPageColour();
        }));
        // The logo replaces the name only once it is on screen (a missing or broken file never is).
        HeroLogo.PropertyChanged += (_, e) => { if (e.Property == Image.SourceProperty) UpdateHeroName(); };
        // The wide header image keeps its 2:1 shape across the band's width (UpdateHeroWide).
        Hero.SizeChanged += (_, _) => UpdateHeroWide();
        // The round picture lies over the video's layers and shows as if it lay under them.
        HeroStills.PropertyChanged += (_, e) => { if (e.Property == OpacityProperty) UpdateHeroPortraitOpacity(); };
        HeroVideoStill.PropertyChanged += (_, e) => { if (e.Property == OpacityProperty) UpdateHeroPortraitOpacity(); };
        HeroVideo.PropertyChanged += (_, e) => { if (e.Property == OpacityProperty || e.Property == IsVisibleProperty) UpdateHeroPortraitOpacity(); };
        // A header without a wide picture is as tall as what stands in it.
        HeroText.SizeChanged += (_, _) => UpdateHeroHeight();
    }

    // ── The page colour (the theme's, or tinted by the picture) ──

    private readonly PageColourBrushCache _fade = new(HeroFadeBrush);
    private readonly PageColourBrushCache _afterFade = new(HeroAfterFadeBrush);
    private readonly PageColourBrushCache _nameScrim = new(HeroNameScrimBrush);

    /// <summary>The theme's page colour (AppMainBackground), at load and on every theme change.</summary>
    private IBrush? _themePage;

    /// <summary>
    /// The page colour: the theme's, or with Settings › Artwork › Artist Page Colour on, the
    /// theme's tinted by the picture (ArtistDetailViewModel.ArtistPageTint keeps the theme's text
    /// readable on it). A see-through page (Liquid Glass, Smoke) stays see-through: the tinted
    /// colour with the theme page's own transparency (the hero's fades end in it opaque and
    /// HeroAfterFade takes it back out), and <see cref="PageWash"/> tints the glass under it.
    /// </summary>
    internal IBrush? PageBrush()
    {
        if (TintedPage() is not { } tinted) return _themePage;
        var (tint, solid) = tinted;
        return solid.Color.A == 255 && solid.Opacity >= 1
            ? new SolidColorBrush(tint)
            : new SolidColorBrush(Color.FromArgb(solid.Color.A, tint.R, tint.G, tint.B), solid.Opacity);
    }

    /// <summary>
    /// What the scroll viewer paints over the theme's page: nothing without the tint; the tinted
    /// colour on an opaque page; on a see-through page a wash at the tint's strength that turns
    /// the theme's colour into the tinted one and keeps the glass (owner 12-16: with Liquid Glass
    /// on the switch did nothing, a tint over the glass was left out so as not to close it).
    /// </summary>
    internal IBrush? PageWash()
    {
        if (TintedPage() is not { } tinted) return null;
        var (tint, solid) = tinted;
        if (solid.Color.A == 255 && solid.Opacity >= 1) return new SolidColorBrush(tint);
        return new SolidColorBrush(ArtistDetailViewModel.ArtistPageWash(tint, Color.FromRgb(solid.Color.R, solid.Color.G, solid.Color.B)));
    }

    /// <summary>The tinted page colour (opaque) and the theme's page brush, or null without the tint.</summary>
    private (Color Tint, ISolidColorBrush Theme)? TintedPage()
    {
        if (_trackedVm?.PageTintEdge is not { } edge || _themePage is not ISolidColorBrush solid) return null;
        var opaque = Color.FromRgb(solid.Color.R, solid.Color.G, solid.Color.B);
        var text = this.TryFindResource("SystemControlForegroundBaseHighBrush", ActualThemeVariant, out var found) && found is ISolidColorBrush ink
            ? ink.Color
            : Noctis.Services.ThemeDerivation.IsDarkSurface(opaque) ? Colors.White : Colors.Black;
        return (ArtistDetailViewModel.ArtistPageTint(edge, opaque, text, glass: solid.Color.A < 255 || solid.Opacity < 1), solid);
    }

    private void ApplyPageColour()
    {
        var page = PageBrush();
        UpdatePageBackdrop();
        // Transparent, never null: the mouse wheel does nothing over a place where nothing is painted
        // (12-17: the page did not scroll over its empty parts).
        PageScrollViewer.Background = PageBackdrop.IsVisible ? Brushes.Transparent : PageWash() ?? Brushes.Transparent;
        HeroPageFade.Background = _fade.For(page);
        HeroAfterFade.Background = _afterFade.For(page);
        HeroNameScrim.Fill = _nameScrim.For(page);
        SongsToolbar.Background = null; // painted again in the new colour if it is at the top
        UpdateSongsToolbar();
        OnPageColour(page);
    }

    // ── No wide picture: the picture's colours behind the whole page (owner 12-17, design A) ──

    /// <summary>On a see-through page (Liquid Glass, Smoke) the colours let the glass through.</summary>
    internal const double PageBackdropGlassOpacity = 0.6;

    private (string Path, bool Dark)? _backdropFor;
    private bool _backdropMade;

    /// <summary>The header shows no wide image and no video: the round picture (or just the name)
    /// on the page itself.</summary>
    private bool IsPlainHero => _trackedVm is { HasHeroBand: false, HasArtistVideo: false, ArtistVideoPending: false };

    /// <summary>
    /// Shows the soft colours of the picture (else the newest cover) behind the page while the
    /// header is a plain one and Settings › Artwork › Artist Page Colour is on; the header's own
    /// wash, glow, scrim and fades have nothing to do then. Made off the UI thread once per
    /// picture and kind of page; until it is there the page has its tinted colour.
    /// </summary>
    internal void UpdatePageBackdrop()
    {
        var path = _trackedVm is { IsPageTinted: true } vm && IsPlainHero ? vm.HeroArtPath : null;
        var page = _themePage as ISolidColorBrush;
        if (string.IsNullOrEmpty(path) || page == null)
        {
            if (_trackedVm == null) ReleaseBackdrop();
            ShowBackdrop(false);
            return;
        }
        var key = (path, Noctis.Services.ThemeDerivation.IsDarkSurface(page.Color));
        PageBackdrop.Opacity = page.Color.A < 255 || page.Opacity < 1 ? PageBackdropGlassOpacity : 1;
        if (_backdropFor != key)
        {
            ReleaseBackdrop();
            _backdropFor = key;
            var ui = Dispatcher.UIThread; // taken here: asked for from the task, a headless test run can bind it to that thread
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                var made = ArtistPageBackdrop.Make(key.path, key.Item2);
                ui.Post(() =>
                {
                    if (_backdropFor != key || _backdropMade) { made?.Dispose(); return; }
                    PageBackdrop.Source = made;
                    _backdropMade = true;
                    ApplyPageColour();
                });
            });
        }
        ShowBackdrop(PageBackdrop.Source != null);
    }

    private void ShowBackdrop(bool shown)
    {
        PageBackdrop.IsVisible = shown;
        HeroWash.IsVisible = HeroStills.IsVisible = !shown;
        HeroNameScrim.IsVisible = HeroPageFade.IsVisible = HeroAfterFade.IsVisible = !shown;
    }

    private void ReleaseBackdrop()
    {
        var old = PageBackdrop.Source as IDisposable;
        PageBackdrop.Source = null;
        _backdropFor = null;
        _backdropMade = false;
        old?.Dispose();
    }

    // ── The band's height ──

    /// <summary>
    /// The height of a header with a wide image or a video: two thirds of the page, as Apple
    /// Music's (owner 12-17, design A; it was half of it, and 400 at least), never taller than
    /// half its width (the images are 2:1), under <see cref="HeroMinHeight"/> or over
    /// <see cref="HeroMaxHeight"/>.
    /// </summary>
    internal const double HeroMinHeight = 430, HeroMaxHeight = 900, HeroViewportShare = 0.66;

    /// <summary>A plain header (the round picture, or just the name) is as tall as its contents,
    /// with this much room over them.</summary>
    internal const double HeroPlainTop = 64;

    internal static double HeroHeightFor(double viewportHeight, double width)
        => viewportHeight > 0 && double.IsFinite(viewportHeight)
            ? Math.Round(Math.Clamp(Math.Min(viewportHeight * HeroViewportShare, width * 0.5), HeroMinHeight, HeroMaxHeight))
            : HeroMinHeight;

    private void UpdateHeroHeight()
    {
        var page = PageScrollViewer.Bounds.Size;
        var height = HeroHeightFor(page.Height, page.Width);
        if (IsPlainHero)
        {
            // The lines' own heights: the block's is cut to the header's while it is too low.
            var lines = HeroText.Children.Where(c => c.IsVisible).Sum(c => c.DesiredSize.Height);
            if (lines > 0) height = Math.Ceiling(HeroPlainTop + lines + HeroText.Margin.Bottom);
        }
        if (Hero.Height != height) Hero.Height = height;
    }

    /// <summary>
    /// The round picture is drawn over the scrim, the page fade and so over the video and the
    /// still of a parked video's last frame; it is as strong as it would be under them: with the
    /// stills (gone while the video plays), and through the video and that still only as far as
    /// they are see-through (a cross-fade). Without that a video held for 30 s (Settings open,
    /// the window in the background) showed its frozen frame with the picture on top of it, and
    /// so did the moment before the restarted clip's first frame (owner 12-07).
    /// </summary>
    private void UpdateHeroPortraitOpacity()
    {
        var video = HeroVideo.IsVisible ? Math.Clamp(HeroVideo.Opacity, 0, 1) : 0;
        HeroPortrait.Opacity = HeroStills.Opacity * (1 - video) * (1 - Math.Clamp(HeroVideoStill.Opacity, 0, 1));
    }

    // ── Apple Music header: the wide image, the scrim behind the name ──

    /// <summary>Where the wide image's crop sits, from its top: a quarter of what does not fit
    /// (Apple's wide images put the face in the upper half; the middle cut through The Weeknd's
    /// chin at 2560 px, the top showed only hair at 3400).</summary>
    internal const double HeroWideCropFromTop = 0.25;

    /// <summary>The wide image at the band's width and its own shape (never shorter than the
    /// band), moved up by <see cref="HeroWideCropFromTop"/> of the part that does not fit.</summary>
    internal void UpdateHeroWide()
    {
        var width = Hero.Bounds.Width;
        var band = Hero.Bounds.Height > 0 ? Hero.Bounds.Height : Hero.Height;
        if (width <= 0 || band <= 0) return;
        // How wide the band is on the screen: a picture spreads across it only while it stays sharp.
        if (_trackedVm != null)
        {
            var top = TopLevel.GetTopLevel(this);
            var scale = (top?.RenderScaling ?? 1) * (top is Window window ? window.GetValue(Noctis.Helpers.UiScale.AppliedProperty) : 1);
            var device = Math.Round(width * scale);
            if (_trackedVm.HeroBandDeviceWidth != device) _trackedVm.HeroBandDeviceWidth = device;
        }
        var aspect = _trackedVm?.HeroBandAspect is > 0 and var a ? a : 2;
        var height = Math.Max(band, width / aspect);
        HeroWide.Height = height;
        var crop = _trackedVm?.IsHeroBandPicture == true ? HeroPictureCropFromTop : HeroWideCropFromTop;
        HeroWide.Margin = new Thickness(0, -(height - band) * crop, 0, 0);
    }

    /// <summary>Where a picture spread across the band is cropped, from its top: an eighth of what
    /// does not fit. Portraits put the face in their upper third; a wide image's quarter cut
    /// through the forehead of a square one.</summary>
    internal const double HeroPictureCropFromTop = 0.125;

    /// <summary>The scrim behind the name and the buttons, over the header's last 320 px: a black
    /// fade on a dark page; on a light page (Light, a light custom theme) the page colour,
    /// stronger, so the theme's dark text reads over a dark picture and the logo's contrast rule
    /// (against the page colour) holds.</summary>
    internal static IBrush? HeroNameScrimBrush(IBrush? page)
    {
        Color At(Color c, byte a) => Color.FromArgb(a, c.R, c.G, c.B);
        var light = page is ISolidColorBrush solid && !Noctis.Services.ThemeDerivation.IsDarkSurface(solid.Color);
        var c = light ? ((ISolidColorBrush)page!).Color : Colors.Black;
        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops = light
                ? new GradientStops { new(At(c, 0x00), 0), new(At(c, 0x24), 0.14), new(At(c, 0xB8), 0.44), new(At(c, 0xE0), 0.62), new(At(c, 0xE0), 1) }
                : new GradientStops { new(At(c, 0x00), 0), new(At(c, 0x80), 0.5), new(At(c, 0x60), 1) },
        };
    }

    // ── The artist's logo in place of the name ──

    /// <summary>The page colour the hero fades into, under the name (null for a non-solid brush).</summary>
    private Color? _heroSurface;

    /// <summary>The theme's page colour, at load and on every theme change: the view model decides
    /// with it whether the logo's colour reads there (ArtistDetailViewModel.HasArtistLogo).</summary>
    private void OnPageColour(IBrush? page)
    {
        _heroSurface = (page as ISolidColorBrush)?.Color;
        if (_trackedVm != null) _trackedVm.HeroSurfaceColor = _heroSurface;
    }

    /// <summary>The name hides only while the logo stands in for it and is decoded.</summary>
    internal void UpdateHeroName()
    {
        var logoShown = _trackedVm?.HasArtistLogo == true && HeroLogo.Source != null;
        HeroName.IsVisible = !logoShown;
        // A lettering can fill its image to the edge (Jack Harlow's heavy capitals touched the genre
        // line above): more room over it than under.
        HeroLogo.Margin = HeroLogoTinted.Margin = logoShown ? new Thickness(0, 8, 0, 4) : default;
        UpdateHeroLogoTint(logoShown ? _trackedVm?.ArtistLogoTint : null);
    }

    /// <summary>The logo drawn in one colour, and what it was drawn from.</summary>
    private Avalonia.Media.Imaging.RenderTargetBitmap? _heroLogoTinted;
    private (IImage Source, Color Tint)? _heroLogoTintedFor;

    /// <summary>
    /// The logo in <paramref name="tint"/> instead of its own colour (ArtistDetailViewModel.
    /// ArtistLogoTint: the lettering does not read on this theme's page), or as it is for null.
    /// The tinted copy is drawn once, the tint through the logo's own transparency, and shown
    /// over the logo, which keeps its place (its size is the copy's) but is not painted. Not a
    /// live mask: that would be composed again with every frame of the video behind.
    /// </summary>
    internal void UpdateHeroLogoTint(Color? tint)
    {
        if (tint is not { } ink || HeroLogo.Source is not Avalonia.Media.Imaging.Bitmap source
            || source.PixelSize.Width <= 0 || source.PixelSize.Height <= 0)
        {
            ClearHeroLogoTint();
            return;
        }
        if (_heroLogoTintedFor is { } made && ReferenceEquals(made.Source, source) && made.Tint == ink) return;
        var copy = new Avalonia.Media.Imaging.RenderTargetBitmap(source.PixelSize, source.Dpi);
        var area = new Rect(source.Size);
        using (var context = copy.CreateDrawingContext())
        using (context.PushOpacityMask(new ImageBrush(source) { Stretch = Stretch.Fill }, area))
            context.FillRectangle(new SolidColorBrush(ink), area);
        var old = _heroLogoTinted;
        _heroLogoTinted = copy;
        _heroLogoTintedFor = (source, ink);
        HeroLogoTinted.Source = copy;
        HeroLogoTinted.IsVisible = true;
        HeroLogo.Opacity = 0;
        old?.Dispose();
    }

    /// <summary>Also when the page is left: the view model is let go then (TrackViewModel), which
    /// comes through UpdateHeroName with no logo.</summary>
    private void ClearHeroLogoTint()
    {
        HeroLogoTinted.IsVisible = false;
        HeroLogoTinted.Source = null;
        HeroLogo.Opacity = 1;
        _heroLogoTinted?.Dispose();
        _heroLogoTinted = null;
        _heroLogoTintedFor = null;
    }

    // ── Artist video in the hero ──

    private WindowBase? _heroWindow;
    private bool _heroWindowActive = true;

    /// <summary>The video's first frame is up (true) or it went away (false): the still art
    /// fades out over the playing video, and back in without it (both ~250 ms transitions).</summary>
    internal void ApplyHeroVideoFrame(bool hasFrame)
    {
        if (hasFrame && HeroVideoStill.Source != null)
        {
            // Back from a park: the clip starts anew under the still of its last frame, which
            // fades out over it (the video itself is opaque at once, so nothing shows through).
            SetInstantly(HeroVideo, 1);
            HeroVideoStill.Opacity = 0;
            DispatcherTimer.RunOnce(ReleaseHeroStillIfHidden, TimeSpan.FromMilliseconds(400));
        }
        HeroVideo.Opacity = hasFrame ? 1 : 0;
        HeroStills.Opacity = hasFrame ? 0 : 1;
        // The portrait held back for this video stays so while it plays, and returns once it goes.
        (DataContext as ArtistDetailViewModel)?.OnArtistVideoFrame(hasFrame);
    }

    /// <summary>The host window came to the front (true) or went to the background (false).</summary>
    internal void OnHeroWindowActiveChanged(bool active)
    {
        _heroWindowActive = active;
        UpdateHeroVideoPause();
    }

    /// <summary>Share of the hero that must still be on screen for its video to play.</summary>
    internal const double HeroVisibleToPlay = 0.3;

    /// <summary>The video holds its frame while the window is in the background, the Settings
    /// sheet covers the page, or less than <see cref="HeroVisibleToPlay"/> of the hero is
    /// scrolled into view (VideoBackdrop parks it while the window is minimized on its own).</summary>
    internal void UpdateHeroVideoPause()
    {
        var heroHeight = Math.Max(1, Hero.Bounds.Height);
        var heroOnScreen = PageScrollViewer.Offset.Y < heroHeight * (1 - HeroVisibleToPlay);
        var covered = _trackedVm?.IsCovered == true;
        var held = !(_heroWindowActive && heroOnScreen && !covered);
        HeroVideo.IsPaused = held;
        // Yielding to another video backdrop (the lyrics page's over this one) holds it as well:
        // VideoBackdrop does that hold itself, and the page parks it all the same. Asked of the
        // list, not of the hero, which has no player (and so no rank) while it is parked.
        held |= VideoBackdrop.IsOutranked(HeroVideo.Priority);
        // Held long enough, the page lets the player (and its decoder's memory) go.
        if (held != _heroHeldReported)
        {
            _heroHeldReported = held;
            _trackedVm?.OnArtistVideoHeld(held);
        }
    }

    private bool _heroHeldReported;

    private void OnBackdropsChanged() => Dispatcher.UIThread.Post(UpdateHeroVideoPause);

    /// <summary>
    /// Just before a held video's player goes (ArtistDetailViewModel.IsArtistVideoParked): its
    /// last frame, as the hero shows it, becomes a still over the hero, so nothing on screen
    /// changes; playing again fades it out over the restarted clip (<see cref="ApplyHeroVideoFrame"/>).
    /// </summary>
    internal void TakeHeroStill()
    {
        if (!HeroVideo.HasFrame || HeroVideo.Bounds.Width < 1 || HeroVideo.Bounds.Height < 1) return;
        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        var size = new PixelSize((int)Math.Ceiling(HeroVideo.Bounds.Width * scale), (int)Math.Ceiling(HeroVideo.Bounds.Height * scale));
        var still = new RenderTargetBitmap(size, new Vector(96 * scale, 96 * scale));
        still.Render(HeroVideo);
        ClearHeroStill();
        HeroVideoStill.Source = still;
        SetInstantly(HeroVideoStill, HeroVideo.Opacity);
    }

    private void ReleaseHeroStillIfHidden()
    {
        if (HeroVideoStill.Opacity == 0) ClearHeroStill();
    }

    private void ClearHeroStill()
    {
        var old = HeroVideoStill.Source as IDisposable;
        HeroVideoStill.Source = null;
        SetInstantly(HeroVideoStill, 0);
        old?.Dispose();
    }

    /// <summary>Sets an opacity without its transition.</summary>
    private static void SetInstantly(Visual visual, double opacity)
    {
        var transitions = visual.Transitions;
        visual.Transitions = null;
        visual.Opacity = opacity;
        visual.Transitions = transitions;
    }

    private void OnTrackedVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ArtistDetailViewModel.IsCovered)) UpdateHeroVideoPause();
        else if (e.PropertyName is nameof(ArtistDetailViewModel.HeroBandAspect) or nameof(ArtistDetailViewModel.IsHeroBandPicture))
            UpdateHeroWide();
        else if (e.PropertyName is nameof(ArtistDetailViewModel.HasHeroBand) or nameof(ArtistDetailViewModel.ArtistVideoPending)
                 or nameof(ArtistDetailViewModel.HasArtistVideo))
        {
            UpdateHeroWide();
            UpdateHeroHeight();
            ApplyPageColour();
        }
        else if (e.PropertyName is nameof(ArtistDetailViewModel.PageTintEdge) or nameof(ArtistDetailViewModel.HeroArtPath)) ApplyPageColour();
        else if (e.PropertyName is nameof(ArtistDetailViewModel.HasArtistLogo) or nameof(ArtistDetailViewModel.ArtistLogoTint)) UpdateHeroName();
        else if (e.PropertyName == nameof(ArtistDetailViewModel.HasLatestRelease)) UpdateOverviewLayout();
        // Set before the video's path, which is when the hero reads them.
        else if (e.PropertyName is nameof(ArtistDetailViewModel.ArtistVideoDecodeSide) or nameof(ArtistDetailViewModel.ArtistVideoDecoderThreads))
            ApplyHeroDecodeSide();
        // Left the page (or the video was removed): no still of it stays behind.
        else if (e.PropertyName == nameof(ArtistDetailViewModel.ArtistVideoPath) && _trackedVm?.HasArtistVideo != true)
            ClearHeroStill();
    }

    /// <summary>
    /// The hero's decode cap: the quality's (Settings › Artwork › Artist Video Quality), never
    /// wider than the screen the window is on. The hero spans the window at most, so pixels past
    /// the screen's width are decoded only to be thrown away: a 2160p clip decoded at 2560 px
    /// took ~1.3-1.4 cores against ~1.6-1.9 at 3840 (ArtistVideoPerfProbeTests.DecodeCost_PerQuality).
    /// </summary>
    private void ApplyHeroDecodeSide()
    {
        var side = _trackedVm?.ArtistVideoDecodeSide ?? VideoBackdrop.MaxLongSide;
        // Only asked while attached: a detached visual has no screen (and the query throws).
        var screen = this.IsAttachedToVisualTree()
            ? TopLevel.GetTopLevel(this)?.Screens?.ScreenFromVisual(this)?.Bounds.Width ?? 0
            : 0;
        HeroVideo.MaxDecodeSide = ClampDecodeSide(side, screen);
        HeroVideo.DecoderThreads = _trackedVm?.ArtistVideoDecoderThreads ?? 0;
    }

    internal static int ClampDecodeSide(int side, int screenWidth)
        => Math.Max(VideoBackdrop.MaxLongSide, screenWidth > 0 ? Math.Min(side, screenWidth) : side);

    /// <summary>
    /// The hero's fade into the page: the page colour as a vertical gradient, transparent at the
    /// top. It was a page-coloured Border under a gradient OpacityMask, which is an offscreen
    /// layer the size of the hero redrawn with every video frame (probe, real Skia at 1600x900:
    /// 20.5-25.6 ms a frame with it, 13.8 without). Each stop's alpha is the old mask's.
    /// Always the opaque page colour at the bottom: a see-through page (Liquid Glass paints it
    /// at 35%, Smoke at #99) left the hero's bottom edge showing as a hard cut across the page
    /// (owner 11-27, most visible under an artist video). <see cref="HeroAfterFadeBrush"/>
    /// takes the opaque colour back out below the hero.
    /// </summary>
    internal static IBrush? HeroFadeBrush(IBrush? page)
    {
        if (page is not ISolidColorBrush solid) return page;
        var c = solid.Color;
        Color At(double mask) => Color.FromArgb((byte)Math.Round(255 * mask), c.R, c.G, c.B);
        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(At(0), 0.4),
                new GradientStop(At(0xB0 / 255.0), 0.82),
                new GradientStop(At(1), 1),
            },
        };
    }

    /// <summary>
    /// Under the hero on a see-through page: the opaque page colour the hero ends in, fading
    /// out downwards into the page's own (translucent) surface, so there is no edge where the
    /// hero stops. Null (nothing drawn) on an opaque page, where the hero's fade already ends
    /// in the page's exact colour.
    /// </summary>
    internal static IBrush? HeroAfterFadeBrush(IBrush? page)
    {
        if (page is not ISolidColorBrush solid) return null;
        var c = solid.Color;
        if (c.A == 255 && solid.Opacity >= 1) return null;
        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(255, c.R, c.G, c.B), 0),
                new GradientStop(Color.FromArgb(0x50, c.R, c.G, c.B), 0.5),
                new GradientStop(Color.FromArgb(0, c.R, c.G, c.B), 1),
            },
        };
    }

    /// <summary>The brush built from the page colour, kept while the colour (and whether the page
    /// is opaque) stays the same.</summary>
    internal sealed class PageColourBrushCache(Func<IBrush?, IBrush?> build)
    {
        private (Color Color, double Opacity)? _for;
        private IBrush? _brush;

        public IBrush? For(IBrush? page)
        {
            if (page is not ISolidColorBrush solid)
            {
                _for = null;
                return _brush = build(page);
            }
            var key = (solid.Color, solid.Opacity);
            if (_for == key) return _brush;
            _for = key;
            return _brush = build(page);
        }
    }

    private void HookHeroWindow()
    {
        UnhookHeroWindow();
        VideoBackdrop.RegistrationChanged += OnBackdropsChanged;
        _heroWindow = TopLevel.GetTopLevel(this) as WindowBase;
        if (_heroWindow != null)
        {
            _heroWindow.Activated += OnHeroWindowActivated;
            _heroWindow.Deactivated += OnHeroWindowDeactivated;
            _heroWindowActive = _heroWindow.IsActive;
        }
        UpdateHeroVideoPause();
    }

    private void UnhookHeroWindow()
    {
        VideoBackdrop.RegistrationChanged -= OnBackdropsChanged;
        if (_heroWindow == null) return;
        _heroWindow.Activated -= OnHeroWindowActivated;
        _heroWindow.Deactivated -= OnHeroWindowDeactivated;
        _heroWindow = null;
    }

    private void OnHeroWindowActivated(object? sender, EventArgs e) => OnHeroWindowActiveChanged(true);
    private void OnHeroWindowDeactivated(object? sender, EventArgs e) => OnHeroWindowActiveChanged(false);

    /// <summary>The header "…" menu: plugin entries (API 1.7) for this artist go at the end; a line
    /// only between two groups that show a row.</summary>
    internal void OnOptionsMenuOpening(object? sender, EventArgs e)
    {
        if (sender is not MenuFlyout menu) return;
        PluginLibraryMenu.BindArtistMenu(menu, (DataContext as ArtistDetailViewModel)?.ArtistName);
        MenuV2.RefreshLayout(menu.Items);
    }

    // ── Scroll position across navigation ──
    // The view-model survives in the navigation history while an album/track page is
    // open; the view is rebuilt on Back. Save the offset when leaving, restore it once
    // the sections have laid out to at least that height (tiles resize on the first
    // measure, so the extent grows over a few layout passes). Mirrors AlbumDetailView.

    private ArtistDetailViewModel? _trackedVm;
    private EventHandler? _pendingScrollRestore;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        TrackViewModel(DataContext as ArtistDetailViewModel);
        TryRestoreScroll();
        HookHeroWindow();
        // The Total length tile is written in the UI language: re-read it if that changed while
        // the page was away, and on a switch while it is up.
        (DataContext as ArtistDetailViewModel)?.RefreshLocalizedTexts();
        Localization.Loc.Instance.CultureChanged += OnCultureChanged;
    }

    private void OnCultureChanged(object? sender, EventArgs e)
    {
        // The language can be set off the UI thread (StatisticsView posts its refresh too).
        if (CheckAccess()) (DataContext as ArtistDetailViewModel)?.RefreshLocalizedTexts();
        else Avalonia.Threading.Dispatcher.UIThread.Post(() => (DataContext as ArtistDetailViewModel)?.RefreshLocalizedTexts());
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        CancelPendingScrollRestore();
        if (_trackedVm != null)
            _trackedVm.SavedScrollOffset = PageScrollViewer.Offset.Y;
        TrackViewModel(null);
        UnhookHeroWindow();
        Localization.Loc.Instance.CultureChanged -= OnCultureChanged;
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        // An in-place VM swap (same view reused for another artist) fires neither
        // attach nor detach: save the outgoing artist's offset, restore the incoming one's.
        if (_trackedVm != null && !ReferenceEquals(_trackedVm, DataContext))
            _trackedVm.SavedScrollOffset = PageScrollViewer.Offset.Y;
        TrackViewModel(DataContext as ArtistDetailViewModel);
        // The viewer's width doesn't change with the artist, so size the new VM's tiles here.
        UpdateWidthLayout(PageScrollViewer.Bounds.Width);
        if (this.IsAttachedToVisualTree())
            TryRestoreScroll();
    }

    private void TrackViewModel(ArtistDetailViewModel? vm)
    {
        if (ReferenceEquals(_trackedVm, vm)) return;
        if (_trackedVm != null)
        {
            _trackedVm.TabChanged -= OnTabChanged;
            _trackedVm.SongsPageChanged -= OnSongsPageChanged;
            _trackedVm.PropertyChanged -= OnTrackedVmPropertyChanged;
            _trackedVm.BeforeArtistVideoPark = null;
        }
        _trackedVm = vm;
        if (_trackedVm != null)
        {
            _trackedVm.TabChanged += OnTabChanged;
            _trackedVm.SongsPageChanged += OnSongsPageChanged;
            _trackedVm.PropertyChanged += OnTrackedVmPropertyChanged;
            _trackedVm.BeforeArtistVideoPark = TakeHeroStill;
            _trackedVm.HeroSurfaceColor = _heroSurface;
        }
        _heroHeldReported = false;
        if (vm != null) ApplyHeroDecodeSide();
        UpdateHeroVideoPause();
        UpdateHeroName();
        UpdateHeroWide();
        UpdateHeroHeight();
        ApplyPageColour();
    }

    /// <summary>A tab switch lands at the top of the tab strip: the hero stays above,
    /// the new tab's content starts right under the tabs.</summary>
    private void OnTabChanged(object? sender, EventArgs e)
    {
        CancelPendingScrollRestore();
        var sv = PageScrollViewer;
        var target = Math.Min(sv.Offset.Y, Math.Max(0, Hero.Bounds.Height + 8));
        sv.Offset = new Vector(0, target);
    }

    /// <summary>Another page of the Songs tab: when the list's top has scrolled away, the page goes
    /// back up to it (the toolbar at the top, the first row of the new page under it).</summary>
    internal void OnSongsPageChanged(object? sender, EventArgs e)
    {
        CancelPendingScrollRestore();
        if (PageScrollViewer.Content is not Visual content) return;
        if (SongsPanel.TranslatePoint(new Point(0, SongsToolbar.Bounds.Y), content) is not { } place) return;
        if (PageScrollViewer.Offset.Y > place.Y) PageScrollViewer.Offset = new Vector(0, Math.Max(0, place.Y));
    }

    private void TryRestoreScroll()
    {
        CancelPendingScrollRestore();
        if (_trackedVm is not { SavedScrollOffset: > 0 } vm)
        {
            PageScrollViewer.Offset = new Vector(0, 0);
            return;
        }

        var target = vm.SavedScrollOffset;
        var attempts = 0;
        _pendingScrollRestore = (_, _) =>
        {
            attempts++;
            var sv = PageScrollViewer;
            var max = Math.Max(0, sv.Extent.Height - sv.Viewport.Height);
            // Wait for the page to be tall enough, but never forever: after a handful
            // of passes take whatever is scrollable (a shrunken library after a rescan).
            if (max < target && attempts < 12)
            {
                // The Songs tab's list is virtualized: below the fold (under the tall hero
                // and Top Favorites) it realizes no row and counts each one at a small
                // estimate, so the page stays far shorter than the saved offset and never
                // grows on its own. Step down one screen: the list's first rows come into
                // view, it measures them and the extent grows to the real one on the next
                // pass. (Jumping straight to the end realizes only the tail, which keeps
                // the short estimate for every row above it.)
                if (max > sv.Offset.Y)
                    sv.Offset = new Vector(0, Math.Min(max, sv.Offset.Y + sv.Viewport.Height));
                return;
            }
            sv.Offset = new Vector(0, Math.Min(target, max));
            CancelPendingScrollRestore();
        };
        PageScrollViewer.LayoutUpdated += _pendingScrollRestore;
    }

    private void CancelPendingScrollRestore()
    {
        if (_pendingScrollRestore == null) return;
        PageScrollViewer.LayoutUpdated -= _pendingScrollRestore;
        _pendingScrollRestore = null;
    }

    private void OnBioLayoutUpdated(object? sender, EventArgs e)
    {
        if (DataContext is not ArtistDetailViewModel vm) return;
        var lines = BioText.TextLayout?.TextLines;
        var overflows = lines != null && lines.Any(l => l.HasCollapsed);
        if (vm.BioOverflows != overflows)
            vm.BioOverflows = overflows;
    }

    // ── Overview (owner 12-17, design A): Latest Release | Top Songs; About | Facts | In your library at the end ──

    internal const double ColumnGap = 24, TopSongsMinWidth = 340;
    /// <summary>Latest Release's column: the 174 px cover (three song rows), 18, its text 200, and
    /// the gap to Top Songs.</summary>
    internal const double LatestColumnWidth = 174 + 18 + 200 + ColumnGap;
    /// <summary>The least width of one column of songs when there is more than one.</summary>
    internal const double SongColumnMinWidth = 300;
    /// <summary>Page width under which Latest Release goes under Top Songs.</summary>
    internal const double OverviewNarrowBelow = 64 + TopSongsMinWidth + LatestColumnWidth;
    /// <summary>Page width under which Facts and In your library go under About.</summary>
    internal const double AboutStackBelow = 1200;

    /// <summary>Columns of songs in <paramref name="room"/>.</summary>
    internal static int SongColumnsFor(double room)
        => Math.Clamp((int)((room + ColumnGap) / (SongColumnMinWidth + ColumnGap)), 1, ArtistDetailViewModel.MaxPopularColumns);

    private void UpdateOverviewLayout()
    {
        var width = PageScrollViewer.Bounds.Width - ScrollBarGutter;
        if (width <= 0) return;
        var narrow = width < OverviewNarrowBelow;
        OverviewTopRow.Classes.Set("narrow", narrow);
        AboutRow.Classes.Set("stacked", width < AboutStackBelow);
        if (DataContext is not ArtistDetailViewModel vm) return;
        var room = width - 64;
        vm.FavoriteColumns = SongColumnsFor(room);
        vm.PopularColumns = SongColumnsFor(room - (narrow || !vm.HasLatestRelease ? 0 : LatestColumnWidth));
    }

    // ── Songs tab: the toolbar stays at the top of the page ──

    private readonly TranslateTransform _songsToolbarShift = new();

    /// <summary>Once the toolbar's place has scrolled off the top it is moved down by as much, so it
    /// stays put while the songs pass under it; only then it is painted, in the page's colour
    /// (opaque on a see-through page too: the songs must not show through it).</summary>
    internal void UpdateSongsToolbar()
    {
        if (!SongsPanel.IsVisible || PageScrollViewer.Content is not Visual content) return;
        SongsToolbar.RenderTransform ??= _songsToolbarShift;
        if (SongsPanel.TranslatePoint(new Point(0, SongsToolbar.Bounds.Y), content) is not { } place) return;
        var most = Math.Max(0, SongsPanel.Bounds.Height - SongsToolbar.Bounds.Bottom);
        var shift = Math.Clamp(PageScrollViewer.Offset.Y - place.Y, 0, most);
        _songsToolbarShift.Y = shift;
        var stuck = shift > 0;
        if (stuck == (SongsToolbar.Background != null)) return;
        SongsToolbar.Background = stuck && PageBrush() is ISolidColorBrush page
            ? new SolidColorBrush(Color.FromRgb(page.Color.R, page.Color.G, page.Color.B))
            : null;
    }

    /// <summary>The vertical scrollbar's gutter (Styles.axaml ScrollBar:vertical, measured
    /// 18px), always held back so the page width doesn't depend on whether the bar shows.</summary>
    internal const double ScrollBarGutter = 18;

    private void OnPageScrollViewerSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged) UpdateWidthLayout(e.NewSize.Width);
        UpdateHeroHeight();
    }

    private void UpdateWidthLayout(double viewerWidth)
    {
        if (viewerWidth <= 0) return;
        // The viewer's width less the gutter, whether or not the bar is showing. Measuring
        // the content instead fed the bar back into the tile size: the bar appearing
        // shrank the tiles enough to hide it again, and they bounced (Discord, veil 10-07).
        var width = viewerWidth - ScrollBarGutter;
        UpdateOverviewLayout();
        if (DataContext is not ArtistDetailViewModel vm) return;

        // Tiles at the size Home and the Albums grid use (AlbumGridMetrics: five across in
        // Auto, else the cover-size setting) over the section width (margins 32+32, 2px
        // slack for layout rounding; the grid is a UniformGrid, so it never wraps).
        var usable = width - 64 - 2;
        var columns = AlbumGridMetrics.ComputeColumns(usable, vm.AlbumTileSizeAuto, vm.AlbumTileTargetSize);
        var newSize = AlbumGridMetrics.ComputeTileSize(usable, columns, vm.IsWideAlbumSpacing);
        if (columns == vm.GridColumns && Math.Abs(newSize - vm.TileArtworkSize) < 0.5) return;

        var savedY = PageScrollViewer.Offset.Y;
        vm.GridColumns = columns;
        vm.TileArtworkSize = newSize;
        if (savedY > 0)
        {
            Dispatcher.UIThread.Post(() =>
            {
                PageScrollViewer.Offset = new Vector(
                    0,
                    Math.Min(savedY, Math.Max(0, PageScrollViewer.Extent.Height - PageScrollViewer.Viewport.Height)));
            }, DispatcherPriority.Background);
        }
    }

    // ── Album tiles: one shared v2 menu (10-09 redesign), bound to the tile on open ──
    // Replaces the per-tile XAML ContextMenu: same commands (through the shared
    // LibraryAlbumsVm) and parameters, plus the entries the Albums page tile menu has.

    private AlbumContextMenuBuilder? _albumMenuBuilder;
    /// <summary>Culture each menu's strings were read in (they are read once, at Build).</summary>
    private string? _albumMenuCulture, _trackMenuCulture;

    private void OnAlbumTileContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is Button tile && OpenAlbumMenu(tile))
            e.Handled = true;
    }

    private bool OpenAlbumMenu(Button tile)
    {
        if (tile.DataContext is not Album album) return false;
        if (DataContext is not ArtistDetailViewModel vm) return false;
        if (vm.LibraryAlbumsVm is not { } albumsVm) return false;

        // Single-album right-click on this page; clear any stale ctrl-selection on the shared VM.
        albumsVm.CtrlSelectedAlbums = new List<Album>();

        if (_albumMenuBuilder == null || _albumMenuCulture != Loc.Instance.Culture.Name)
        {
            _albumMenuCulture = Loc.Instance.Culture.Name;
            _albumMenuBuilder = new AlbumContextMenuBuilder();
            _albumMenuBuilder.Build(Loc.T("LibraryAlbums.RemoveFromLibrary"), this, v2: true, removeIsDanger: true);
        }

        _albumMenuBuilder.Bind(
            album,
            playCommand: albumsVm.PlayAlbumCommand,
            shuffleCommand: albumsVm.ShuffleAlbumCommand,
            playNextCommand: albumsVm.PlayNextCommand,
            addToQueueCommand: albumsVm.AddToQueueCommand,
            addToPlaylistCommand: albumsVm.AddToNewPlaylistCommand,
            toggleFavoritesCommand: albumsVm.ToggleAlbumFavoritesCommand,
            openMetadataCommand: albumsVm.OpenMetadataCommand,
            showInExplorerCommand: albumsVm.ShowInExplorerCommand,
            removeCommand: albumsVm.RemoveFromLibraryCommand,
            convertCommand: albumsVm.ConvertAlbumCommand,
            scanReplayGainCommand: albumsVm.ScanAlbumReplayGainCommand,
            snoozeCommand: albumsVm.SnoozeAlbumForMonthCommand);
        _albumMenuBuilder.BindSendToFolder(album, albumsVm.SendAlbumToFolderCommand); // GitHub #121
        _albumMenuBuilder.BindFindLyrics(album, albumsVm.FindLyricsAlbumCommand); // GitHub #195
        _albumMenuBuilder.BindDiscogsGenres(album, albumsVm.DiscogsGenresAlbumCommand); // GitHub #267

        OpenMenu(_albumMenuBuilder.Menu, tile, PlacementMode.Pointer);
        return true;
    }

    /// <summary>A song row plays on DOUBLE click (user ask 09-14), like every flat track list
    /// in the app; a single click leaves the row alone. Taps that land on a button inside the
    /// row (the artwork Play overlay, the "…" glyph) belong to that button.</summary>
    private void OnSongRowDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not Control row || row.DataContext is not TopSongRow item) return;
        if (e.Source is Control source && source.FindAncestorOfType<Button>(true) is { } inner
            && !ReferenceEquals(inner, row)) return;
        if (DataContext is not ArtistDetailViewModel vm) return;
        vm.PlayRowCommand.Execute(item);
    }

    private void OnPopularContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not Control owner) return;
        if (OpenTrackMenu(owner, PlacementMode.Pointer)) e.Handled = true;
    }

    /// <summary>The row's "…" glyph: the same track menu, dropped under the glyph.</summary>
    private void OnRowMenuClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control glyph) return;
        OpenTrackMenu(glyph, PlacementMode.BottomEdgeAlignedRight);
        e.Handled = true;
    }

    private bool OpenTrackMenu(Control owner, PlacementMode placement)
    {
        if (owner.DataContext is not TopSongRow row) return false;
        if (DataContext is not ArtistDetailViewModel vm) return false;
        if (vm.LibraryAlbumsVm is not { } albumsVm) return false;

        // v2 layout (10-09 redesign); rebuilt after a live language switch so it follows it.
        if (_trackMenuBuilder == null || _trackMenuCulture != Loc.Instance.Culture.Name)
        {
            _trackMenuCulture = Loc.Instance.Culture.Name;
            _trackMenuBuilder = new TrackContextMenuBuilder();
            _trackMenuBuilder.Build(Loc.T("LibraryAlbums.RemoveFromLibrary"), null, this, v2: true, removeIsDanger: true);
        }

        _trackMenuBuilder.Bind(
            row.Track,
            // The row in its own list, as a double click plays it (the Songs tab: the whole sorted,
            // filtered list from this song, not just its page).
            playCommand: new CommunityToolkit.Mvvm.Input.RelayCommand(() => vm.PlayRowCommand.Execute(row)),
            shuffleCommand: vm.ShufflePopularCommand,
            playNextCommand: albumsVm.PlayNextTrackCommand,
            addToQueueCommand: albumsVm.AddTrackToQueueCommand,
            addToPlaylistCommand: albumsVm.AddTrackToNewPlaylistCommand,
            toggleFavoriteCommand: albumsVm.ToggleTrackFavoriteCommand,
            openMetadataCommand: albumsVm.OpenTrackMetadataCommand,
            searchLyricsCommand: vm.SearchLyricsCommand,
            showInExplorerCommand: albumsVm.ShowInExplorerTrackCommand,
            removeCommand: albumsVm.RemoveTrackFromLibraryCommand);

        OpenMenu(_trackMenuBuilder.Menu, owner, placement);
        return true;
    }

    private void OpenMenu(ContextMenu menu, Control owner, PlacementMode placement)
    {
        ContextMenuCoordinator.NotifyOpening(menu);
        MenuOpenAnimation.CloseNow(menu);

        if (_menuOwner != null && !ReferenceEquals(_menuOwner, owner))
            _menuOwner.ContextMenu = null;
        if (menu.Parent is Control prev && !ReferenceEquals(prev, owner))
            prev.ContextMenu = null;

        _menuOwner = owner;
        owner.ContextMenu = menu;
        menu.Placement = placement;
        menu.Open(owner);
    }

    private async void OnChangePictureClick(object? sender, RoutedEventArgs e)
    {
        // async void: an escaped exception would crash the app.
        try
        {
            if (DataContext is not ArtistDetailViewModel vm) return;
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel == null) return;

            var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = Noctis.Localization.Loc.T("Picker.SelectArtistPicture"),
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType(Noctis.Localization.Loc.T("Picker.Images"))
                    {
                        Patterns = new[] { "*.jpg", "*.jpeg", "*.png", "*.webp", "*.bmp", "*.gif" }
                    }
                }
            });
            if (files.Count == 0) return;

            byte[] data;
            await using (var stream = await files[0].OpenReadAsync())
            using (var ms = new MemoryStream())
            {
                await stream.CopyToAsync(ms);
                data = ms.ToArray();
            }
            if (data.Length == 0) return;
            await vm.ChangePictureAsync(data);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ArtistDetailView] Change picture failed: {ex.Message}");
        }
    }

    private async void OnSearchPictureClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (DataContext is ArtistDetailViewModel vm)
                await vm.SearchPictureAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ArtistDetailView] Picture search failed: {ex.Message}");
        }
    }

    private void OnRemovePictureClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ArtistDetailViewModel vm)
            vm.RemovePicture();
    }

    /// <summary>GitHub #141: Search Artist Info — the Deezer account picker.</summary>
    private async void OnSearchArtistInfoClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (DataContext is not ArtistDetailViewModel vm) return;
            var http = App.Services?.GetService(typeof(HttpClient)) as HttpClient;
            var picker = vm.CreateArtistInfoSearch(http == null ? null : (url, ct) => LoadThumbnailAsync(http, url, ct));
            if (picker != null)
                await MetadataHelper.OpenArtistInfoSearchDialog(picker);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ArtistDetailView] Artist info search failed: {ex.Message}");
        }
    }

    private static async Task<Avalonia.Media.Imaging.Bitmap?> LoadThumbnailAsync(HttpClient http, string url, CancellationToken ct)
    {
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode) return null;
        var bytes = await Noctis.Services.HttpSafety.ReadBytesBoundedAsync(response.Content, Noctis.Services.HttpSafety.MaxImageBytes, ct);
        if (!Noctis.Services.HttpSafety.LooksLikeImage(bytes)) return null;
        using var ms = new MemoryStream(bytes);
        return Avalonia.Media.Imaging.Bitmap.DecodeToWidth(ms, 96);
    }

    private async void OnResetArtistInfoClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (DataContext is ArtistDetailViewModel vm)
                await vm.ResetArtistPickAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ArtistDetailView] Artist info reset failed: {ex.Message}");
        }
    }

    // ── Not in Library tiles (GitHub #277): one shared menu, Add to / Remove from Wishlist and
    // Copy Name, bound to the tile on open ──

    private ContextMenu? _missingMenu;
    private MenuItem? _missingAddWish, _missingRemoveWish, _missingCopy;
    private string? _missingMenuCulture;

    private void OnMissingTileContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is Button tile && OpenMissingMenu(tile, PlacementMode.Pointer))
            e.Handled = true;
    }

    private void OnMissingTileMoreClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control dots && dots.FindAncestorOfType<Button>() is { } tile && tile.Classes.Contains("missing-tile"))
            OpenMissingMenu(tile, PlacementMode.Pointer);
        e.Handled = true;
    }

    internal bool OpenMissingMenu(Button tile, PlacementMode placement)
    {
        if (tile.DataContext is not MissingReleaseRow row) return false;
        if (DataContext is not ArtistDetailViewModel vm) return false;

        if (_missingMenu == null || _missingMenuCulture != Loc.Instance.Culture.Name)
        {
            _missingMenuCulture = Loc.Instance.Culture.Name;
            _missingMenu = new ContextMenu();
            _missingMenu.Classes.Add(MenuV2.MenuClass);
            _missingAddWish = MenuV2.Row(this, Loc.T("ArtistDetail.AddToWishlist"), "MenuLinePlaylistAdd");
            _missingRemoveWish = MenuV2.Row(this, Loc.T("ArtistDetail.RemoveFromWishlist"), "MenuLineClose");
            _missingCopy = MenuV2.Row(this, Loc.T("ArtistDetail.CopyName"), "MenuLineText");
            _missingMenu.Items.Add(_missingAddWish);
            _missingMenu.Items.Add(_missingRemoveWish);
            _missingMenu.Items.Add(_missingCopy);
        }

        foreach (var item in new[] { _missingAddWish!, _missingRemoveWish! })
        {
            item.Command = vm.ToggleWishlistCommand;
            item.CommandParameter = row;
        }
        _missingAddWish!.IsVisible = vm.CanWishlist && !row.IsWishlisted;
        _missingRemoveWish!.IsVisible = vm.CanWishlist && row.IsWishlisted;
        _missingCopy!.Command = vm.CopyReleaseNameCommand;
        _missingCopy.CommandParameter = row;

        OpenMenu(_missingMenu, tile, placement);
        return true;
    }

    /// <summary>Tile hover dots: the same menu a right-click on the tile opens, bound
    /// afresh (the tile may still hold the shared menu from an older language or album).</summary>
    private void OnTileMoreClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        for (var c = sender as Control; c != null; c = c.Parent as Control)
        {
            if (c is Button tile && tile.Classes.Contains("album-tile"))
            {
                OpenAlbumMenu(tile);
                break;
            }
        }
        e.Handled = true;
    }
}
