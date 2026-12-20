using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;
using Noctis.Services;
using Noctis.ViewModels;

namespace Noctis.Controls;

/// <summary>
/// The recap story on screen: <see cref="RecapPainter"/> through Avalonia's Skia lease, one frame
/// per display frame while the story moves and none while it is paused, finished or closed.
/// The painter gets the control's whole size and no chrome (12-20: the controls over the story
/// are Avalonia controls in the window's corners). A click on the right half steps on, on the
/// left half back; a pointer held down pauses until it lets go (no step then).
/// </summary>
public sealed class RecapView : Control
{
    /// <summary>A press held this long is a hold (pause), not a click.</summary>
    internal const int HoldMs = 220;

    private RecapViewModel? _vm;
    private bool _running;
    private bool _attached;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _lastMs = double.NaN;
    private DispatcherTimer? _holdTimer;
    private bool _pressed;
    private bool _holding;

    public RecapView()
    {
        ClipToBounds = true;
        Focusable = false;
        Cursor = new Cursor(StandardCursorType.Hand);
    }

    public static readonly StyledProperty<double> CornerRadiusProperty =
        AvaloniaProperty.Register<RecapView, double>(nameof(CornerRadius), 20);

    /// <summary>Corner radius in story units (405 wide).</summary>
    public double CornerRadius
    {
        get => GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }

    /// <summary>The story to show and drive.</summary>
    public RecapViewModel? Player
    {
        get => _vm;
        set
        {
            if (ReferenceEquals(_vm, value)) return;
            if (_vm != null) _vm.Changed -= OnChanged;
            _vm = value;
            if (_vm != null) _vm.Changed += OnChanged;
            OnChanged(this, EventArgs.Empty);
        }
    }

    /// <summary>After each frame's tick (the window's progress segments and song corner follow it).</summary>
    internal event EventHandler? Framed;

    /// <summary>Frames drawn (tests, diagnostics).</summary>
    internal int FramesRequested { get; private set; }

    /// <summary>Pictures handed to the renderer, frame loop or not (a paused step draws one).</summary>
    internal int Renders { get; private set; }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        OnChanged(this, EventArgs.Empty);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        _running = false;
        _holdTimer?.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnChanged(object? sender, EventArgs e)
    {
        InvalidateVisual();
        EnsureRunning();
    }

    private void EnsureRunning()
    {
        if (!_attached || _running || _vm is not { IsAnimating: true }) return;
        if (TopLevel.GetTopLevel(this) is not { } top) return;
        _running = true;
        _lastMs = double.NaN;
        top.RequestAnimationFrame(OnFrame);
    }

    private void OnFrame(TimeSpan _)
    {
        if (!_running || !_attached || _vm == null) { _running = false; return; }
        var now = _clock.Elapsed.TotalMilliseconds;
        // A stalled frame must not jump the story: at most a quarter second at a time.
        var dt = double.IsNaN(_lastMs) ? 0 : Math.Clamp(now - _lastMs, 0, 250);
        _lastMs = now;
        _vm.Tick(dt);
        FramesRequested++;
        InvalidateVisual();
        Framed?.Invoke(this, EventArgs.Empty);
        if (!_vm.IsAnimating)
        {
            _running = false;
            return;
        }
        if (TopLevel.GetTopLevel(this) is { } top) top.RequestAnimationFrame(OnFrame);
        else _running = false;
    }

    public override void Render(DrawingContext context)
    {
        if (_vm?.Assets is not { } assets || _vm.Playback is not { } playback || Bounds.Width <= 0 || Bounds.Height <= 0) return;
        Renders++;
        context.Custom(new RecapDrawOp(new Rect(Bounds.Size), assets, playback.Frame, null, _vm.ReducedMotion, (float)CornerRadius));
    }

    // ── Pointer: click left / right half to step, hold to pause ──

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || _vm == null) return;
        _pressed = true;
        _holding = false;
        e.Pointer.Capture(this);
        _holdTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(HoldMs) };
        _holdTimer.Tick -= OnHoldTick;
        _holdTimer.Tick += OnHoldTick;
        _holdTimer.Stop();
        _holdTimer.Start();
        e.Handled = true;
    }

    private void OnHoldTick(object? sender, EventArgs e)
    {
        _holdTimer?.Stop();
        if (!_pressed || _vm == null) return;
        _holding = true;
        _vm.SetHeld(true);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_pressed) return;
        _pressed = false;
        _holdTimer?.Stop();
        e.Pointer.Capture(null);
        if (_vm == null) return;
        if (_holding)
        {
            _holding = false;
            _vm.SetHeld(false);
            EnsureRunning();
            return;
        }
        var x = e.GetPosition(this).X;
        var rtl = _vm.Assets?.Texts.RightToLeft == true;
        var forward = x >= Bounds.Width / 2;
        if (rtl) forward = !forward;
        if (forward) _vm.NextCommand.Execute(null);
        else _vm.PreviousCommand.Execute(null);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _pressed = false;
        _holdTimer?.Stop();
        if (_holding && _vm != null)
        {
            _holding = false;
            _vm.SetHeld(false);
            EnsureRunning();
        }
    }
}

/// <summary>Draws one story frame on the render thread; holds the assets until the compositor is done with it.</summary>
internal sealed class RecapDrawOp : ICustomDrawOperation
{
    private readonly RecapAssets? _assets;
    private readonly RecapFrame _frame;
    private readonly RecapChrome? _chrome;
    private readonly bool _reduced;
    private readonly float _radius;

    public RecapDrawOp(Rect bounds, RecapAssets assets, RecapFrame frame, RecapChrome? chrome, bool reduced, float radius)
    {
        Bounds = bounds;
        _frame = frame;
        _chrome = chrome;
        _reduced = reduced;
        _radius = radius;
        _assets = assets.TryRetain() ? assets : null;
    }

    public Rect Bounds { get; }
    public bool HitTest(Point p) => false;
    public bool Equals(ICustomDrawOperation? other) => false;
    public void Dispose() => _assets?.Release();

    public void Render(ImmediateDrawingContext context)
    {
        if (_assets is not { IsAlive: true }) return;
        var lease = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
        if (lease is null) return;
        using var api = lease.Lease();
        RecapPainter.Draw(api.SkCanvas, _assets, _frame, (float)Bounds.Width, (float)Bounds.Height, _reduced, _chrome, _radius);
    }
}
