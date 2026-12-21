using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Noctis.Controls;

namespace Noctis.Helpers;

/// <summary>
/// Settings ▸ Appearance ▸ Interface Size (GitHub #145): the whole UI drawn larger or smaller
/// on every platform, applied live. The OS text-size settings never reach an Avalonia app
/// (macOS "Larger Text" has no effect), and Avalonia has no per-window render-scaling
/// override, so the scale is a layout transform:
/// <list type="bullet">
/// <item>Every window gets a <see cref="UiScaleHost"/> (a LayoutTransformControl) spliced
/// into its template around PART_ContentPresenter, once, when the template is applied. One
/// hook covers the main window and every pop-up window without touching their XAML, and the
/// window's own content, names, DataContext and code-behind stay exactly as they were.
/// Text, icons, list rows, spacing and hit-testing all scale together, because layout
/// itself runs at the smaller size and the result is transformed.</item>
/// <item>Popups (menus, flyouts, combo drop-downs, tooltips) are separate hosts outside that
/// transform. While the scale is not 100% a global style turns on Popup.InheritsTransform,
/// Avalonia's own mechanism: the popup host takes the scale of its placement target and
/// sizes itself to match. At 100% it is off (the default), so popups behave as before.</item>
/// <item>A window can ask to keep a designed size on screen (<see cref="FitSizeProperty"/>:
/// the main window's minimum layout size, a pop-up's card); the host then scales only as far
/// as that still fits, never below 100%.</item>
/// </list>
/// At 100% the host carries no transform at all (verified pixel-identical by
/// UiScaleTests). UI thread only.
/// </summary>
public static class UiScale
{
    /// <summary>Sanity bounds; the Settings choices are AppSettings.UiScaleChoices.</summary>
    public const double MinFactor = 0.5;
    public const double MaxFactor = 3.0;

    private static double _factor = 1.0;
    private static bool _installed;
    private static Application? _styledApp;
    private static readonly List<WeakReference<UiScaleHost>> Hosts = new();

    /// <summary>The scale the user asked for (1 = 100%).</summary>
    public static double Factor => _factor;

    /// <summary>Raised after <see cref="Factor"/> changed.</summary>
    public static event EventHandler? Changed;

    /// <summary>
    /// Opt a window out (set in its XAML before it is shown): it keeps 1:1 layout. For a
    /// window whose code sizes the window from its content's own sizes (the mini player).
    /// </summary>
    public static readonly AttachedProperty<bool> ExcludeProperty =
        AvaloniaProperty.RegisterAttached<Window, bool>("Exclude", typeof(UiScale));
    public static bool GetExclude(Window w) => w.GetValue(ExcludeProperty);
    public static void SetExclude(Window w, bool value) => w.SetValue(ExcludeProperty, value);

    /// <summary>
    /// A size, in unscaled DIPs, that has to stay on screen inside the window: the scale is
    /// capped at what still fits it (but never pushed below 100% by it). A NaN or zero side
    /// is ignored.
    /// </summary>
    public static readonly AttachedProperty<Size> FitSizeProperty =
        AvaloniaProperty.RegisterAttached<Window, Size>("FitSize", typeof(UiScale));
    public static Size GetFitSize(Window w) => w.GetValue(FitSizeProperty);
    public static void SetFitSize(Window w, Size value) => w.SetValue(FitSizeProperty, value);

    /// <summary>
    /// The scale actually applied to a window's content right now (the host writes it).
    /// Code that sizes content from the window's ClientSize divides by it — see
    /// <see cref="ContentSize"/> — and can watch it for changes.
    /// </summary>
    public static readonly AttachedProperty<double> AppliedProperty =
        AvaloniaProperty.RegisterAttached<Window, double>("Applied", typeof(UiScale), 1.0);
    public static double GetApplied(Window w) => w.GetValue(AppliedProperty);

    internal static void SetApplied(Window w, double value) => w.SetValue(AppliedProperty, value);

    /// <summary>The room the window's content lays out in: ClientSize in scaled units.</summary>
    public static Size ContentSize(Window w)
    {
        var f = GetApplied(w);
        return f > 0 && f != 1 ? w.ClientSize / f : w.ClientSize;
    }

    /// <summary>
    /// Device pixels per layout unit for a control: the platform's render scaling times the
    /// interface size its window applies. Artwork decode sizes use it so a scaled-up cover is
    /// decoded at the size it is drawn, not upscaled from the 100% decode.
    /// </summary>
    public static double DeviceScaling(Visual? visual)
    {
        var top = visual is null ? null : TopLevel.GetTopLevel(visual);
        var render = top?.RenderScaling ?? 1.0;
        // A popup root takes its target's scale through InheritsTransform: the global
        // factor is what it carries (the pop-up windows' fit cap only ever lowers it).
        var ui = top is Window w ? GetApplied(w) : _factor;
        return render * ui;
    }

    /// <summary>Splices a host into every window from now on. Idempotent (a second
    /// Application instance, as the headless tests make, gets the popup style too).</summary>
    public static void Install()
    {
        if (!_installed)
        {
            _installed = true;
            TemplatedControl.TemplateAppliedEvent.AddClassHandler<Window>(OnWindowTemplateApplied);
            TemplatedControl.TemplateAppliedEvent.AddClassHandler<OverlayPopupHost>(OnPopupHostTemplateApplied);
            TemplatedControl.TemplateAppliedEvent.AddClassHandler<PopupRoot>(OnPopupHostTemplateApplied);
        }
        UpdatePopupStyle();
    }

    /// <summary>Applies a new scale to every open window, live.</summary>
    public static void SetFactor(double factor)
    {
        if (!double.IsFinite(factor)) factor = 1.0;
        factor = Math.Clamp(factor, MinFactor, MaxFactor);
        if (factor == _factor) return;
        _factor = factor;
        UpdatePopupStyle();
        for (var i = Hosts.Count - 1; i >= 0; i--)
        {
            if (Hosts[i].TryGetTarget(out var host) && !host.IsClosed) host.Requested = factor;
            else Hosts.RemoveAt(i);
        }
        Changed?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>
    /// The scale a window applies: the requested one, capped so <paramref name="fit"/> still
    /// fits in <paramref name="available"/> — but a cap never takes it below 100% (or below
    /// the request, when that is under 100%).
    /// </summary>
    public static double Effective(double requested, Size available, Size fit)
    {
        var eff = requested;
        if (fit.Width > 0 && double.IsFinite(fit.Width) && double.IsFinite(available.Width))
            eff = Math.Min(eff, available.Width / fit.Width);
        if (fit.Height > 0 && double.IsFinite(fit.Height) && double.IsFinite(available.Height))
            eff = Math.Min(eff, available.Height / fit.Height);
        var floor = Math.Min(1.0, requested);
        // Hundredths: a fit cap that wobbles in the last digits must not re-run layout.
        return Math.Round(Math.Max(eff, floor), 2);
    }

    /// <summary>
    /// Where a window goes, and the client size it gets, so its whole frame (the client area plus
    /// <paramref name="frameExtra"/>, the title bar and borders, in DIPs) lies inside
    /// <paramref name="workingArea"/> (pixels, at <paramref name="scaling"/>): moved back first,
    /// made smaller only when it cannot fit. Interface Size 200% doubled the minimum and the
    /// window grew right and down from where it stood, off its screen (GitHub #145).
    /// </summary>
    public static (PixelPoint Position, Size ClientSize) FitInWorkingArea(PixelPoint position, Size clientSize,
        Size frameExtra, double scaling, PixelRect workingArea)
    {
        if (!(scaling > 0) || workingArea.Width <= 0 || workingArea.Height <= 0) return (position, clientSize);
        var width = Math.Max(1, Math.Min(clientSize.Width, workingArea.Width / scaling - frameExtra.Width));
        var height = Math.Max(1, Math.Min(clientSize.Height, workingArea.Height / scaling - frameExtra.Height));
        // Hair of tolerance: 1200 x 1.5 is 1800 px, not 1801.
        var frameWidth = (int)Math.Ceiling((width + frameExtra.Width) * scaling - 1e-6);
        var frameHeight = (int)Math.Ceiling((height + frameExtra.Height) * scaling - 1e-6);
        var x = Math.Max(workingArea.X, Math.Min(position.X, workingArea.Right - frameWidth));
        var y = Math.Max(workingArea.Y, Math.Min(position.Y, workingArea.Bottom - frameHeight));
        return (new PixelPoint(x, y), new Size(width, height));
    }

    private static void OnWindowTemplateApplied(Window window, TemplateAppliedEventArgs e)
    {
        if (GetExclude(window)) return;
        // The theme's window template ends in VisualLayerManager > PART_ContentPresenter (the
        // layers above it — overlay popups, adorners — stay unscaled; popups scale themselves
        // through InheritsTransform). A template of another shape is left alone.
        if (e.NameScope.Find<ContentPresenter>("PART_ContentPresenter") is not { } presenter
            || presenter.GetVisualParent() is not Decorator decorator
            || !ReferenceEquals(decorator.Child, presenter))
            return;

        var host = new UiScaleHost(window) { Requested = _factor };
        decorator.Child = null;
        host.Child = presenter;
        decorator.Child = host;
        Hosts.Add(new WeakReference<UiScaleHost>(host));
    }

    /// <summary>
    /// Splices a <see cref="PopupScaleFit"/> between a popup host's LayoutTransformControl (the
    /// Fluent OverlayPopupHost / PopupRoot templates: LayoutTransformControl &gt; content) and its
    /// content, once, when the template is applied. A template of another shape is left alone.
    /// </summary>
    private static void OnPopupHostTemplateApplied(TemplatedControl host, TemplateAppliedEventArgs e)
    {
        if (host.GetVisualChildren().OfType<LayoutTransformControl>().FirstOrDefault() is not { } scaler
            || scaler.Child is not { } content || content is PopupScaleFit)
            return;
        scaler.Child = null;
        // The LayoutTransformControl gave its child the scale as a RenderTransform; the fit
        // takes it over (Child changed), the content must not keep a second copy.
        content.ClearValue(Visual.RenderTransformProperty);
        content.ClearValue(Visual.RenderTransformOriginProperty);
        scaler.Child = new PopupScaleFit { Child = content };
    }

    /// <summary>
    /// The popups' InheritsTransform switch. A style added to or removed from the application
    /// later does not reach a popup that was already styled (a ContextMenu keeps its Popup
    /// across opens — measured in UiScaleTests), so the style is installed once and its
    /// setter is bound to this switch instead.
    /// </summary>
    private sealed class PopupSwitch : IObservable<bool>
    {
        private readonly List<IObserver<bool>> _observers = new();
        private bool _value;

        public bool Value
        {
            get => _value;
            set
            {
                if (_value == value) return;
                _value = value;
                foreach (var o in _observers.ToArray()) o.OnNext(value);
            }
        }

        public IDisposable Subscribe(IObserver<bool> observer)
        {
            _observers.Add(observer);
            observer.OnNext(_value);
            return new Unsubscriber(() => _observers.Remove(observer));
        }

        private sealed class Unsubscriber(Action dispose) : IDisposable
        {
            public void Dispose() => dispose();
        }
    }

    private static readonly PopupSwitch PopupInherit = new();

    private static void UpdatePopupStyle()
    {
        PopupInherit.Value = _factor != 1.0;
        if (!_installed || Application.Current is not { } app || ReferenceEquals(app, _styledApp)) return;
        _styledApp = app;
        app.Styles.Add(new Style(x => x.OfType<Popup>())
        {
            Setters =
            {
                new Setter(Popup.InheritsTransformProperty, PopupInherit.ToBinding()),
            },
        });
    }
}

/// <summary>
/// Keeps a scaled popup's content inside the host that clips it (Discord 11-29: the tooltip's
/// right and bottom edge sliced at Interface Size 125 / 150 / 163 %; menus and flyouts too).
///
/// The popup host is its content's size times the scale, rounded up to whole pixels. Its
/// LayoutTransformControl arranges the content at that size divided by the scale, which is off
/// the layout-rounding grid (146 / 1.5 = 97.33), and layout rounding then rounded the content
/// UP to the next whole unit (98): scaled, it came out up to one unit times the scale larger
/// than the host. This decorator takes the LayoutTransformControl's arrange unrounded and hands
/// its content the largest on-grid size within it (97), never less than the content measured:
/// the content still fills its host (a drop-down as wide as its box, a popup with a set size)
/// and never overshoots it. Without a transform (100 %) the host size is already on the grid,
/// so the content gets exactly what it got before.
/// </summary>
internal sealed class PopupScaleFit : Decorator
{
    public PopupScaleFit()
    {
        // Its own arrange stays as the LayoutTransformControl gave it; the snap happens below.
        UseLayoutRounding = false;
    }

    /// <summary>UseLayoutRounding is inherited: off here, it went off for the whole popup, so a
    /// tooltip's text kept a fractional width (41.74), the popup window came out a pixel short and
    /// the text wrapped its last letters out of sight ("Shuffl", "Repeat:" in the mini player's
    /// menu, 12-10, logged live). It also kept the snap in ArrangeOverride from ever running. The
    /// content keeps the app's rounding.</summary>
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ChildProperty && change.NewValue is Layoutable child)
            child.UseLayoutRounding = true;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Child is not { } child) return finalSize;
        var size = finalSize;
        if (child.UseLayoutRounding)
        {
            var scale = Avalonia.Layout.LayoutHelper.GetLayoutScale(child);
            size = new Size(
                Math.Max(Floor(finalSize.Width, scale), child.DesiredSize.Width),
                Math.Max(Floor(finalSize.Height, scale), child.DesiredSize.Height));
        }
        child.Arrange(new Rect(size));
        return finalSize;
    }

    /// <summary>The largest value on the 1/<paramref name="scale"/> grid at or under
    /// <paramref name="value"/> (a hair of tolerance so 97.0000001 stays 97).</summary>
    internal static double Floor(double value, double scale) =>
        double.IsFinite(value) && scale > 0 ? Math.Floor(value * scale + 1e-6) / scale : value;
}
