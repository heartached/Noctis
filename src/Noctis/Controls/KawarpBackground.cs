using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;
using Noctis.Services;
using SkiaSharp;

namespace Noctis.Controls;

/// <summary>
/// Kawarp (GitHub #58, after better-lyrics/shaders' effect of the same name): the current
/// cover, downscaled and box-blurred once per artwork, then continuously domain-warped by a
/// Skia runtime shader so it flows like liquid behind the lyrics, optionally swelling on each
/// beat from <see cref="BeatMeter"/>. One of the Flowing Lyrics Background styles; the
/// lyrics page shows it in place of the built-in Drift layers. Ships in the app so every
/// install has it — <c>plugins/Noctis.Plugins.Kawarp</c> keeps the same code as the sample
/// visual-layer plugin.
/// </summary>
public sealed class KawarpBackground : Control
{
    private const int ArtSize = 160;

    public static readonly StyledProperty<string?> ArtworkPathProperty =
        AvaloniaProperty.Register<KawarpBackground, string?>(nameof(ArtworkPath));

    /// <summary>Runs the frame loop and draws; off parks it (nothing rendered, no RAF ticks).</summary>
    public static readonly StyledProperty<bool> IsActiveProperty =
        AvaloniaProperty.Register<KawarpBackground, bool>(nameof(IsActive));

    /// <summary>Whether the song plays. Off (paused, stopped), the warp holds its pace for a
    /// moment, slows to a stop and the frame loop parks on that frame (GitHub #283: the fans ran
    /// with the lyrics page open and nothing playing); on, it picks up from there. Default on.</summary>
    public static readonly StyledProperty<bool> IsPlayingProperty =
        AvaloniaProperty.Register<KawarpBackground, bool>(nameof(IsPlaying), true);

    public static readonly StyledProperty<bool> BeatReactiveProperty =
        AvaloniaProperty.Register<KawarpBackground, bool>(nameof(BeatReactive), true);

    /// <summary>0–3: how far the artwork is pushed around.</summary>
    public static readonly StyledProperty<double> WarpIntensityProperty =
        AvaloniaProperty.Register<KawarpBackground, double>(nameof(WarpIntensity), 1.0);

    /// <summary>1–16: separable box-blur passes on the source; more = dreamier.</summary>
    public static readonly StyledProperty<int> BlurPassesProperty =
        AvaloniaProperty.Register<KawarpBackground, int>(nameof(BlurPasses), 6);

    public static readonly StyledProperty<double> AnimationSpeedProperty =
        AvaloniaProperty.Register<KawarpBackground, double>(nameof(AnimationSpeed), 1.0);

    public static readonly StyledProperty<double> SaturationProperty =
        AvaloniaProperty.Register<KawarpBackground, double>(nameof(Saturation), 1.3);

    /// <summary>0–1: how dark the result is kept so lyrics stay readable.</summary>
    public static readonly StyledProperty<double> DimProperty =
        AvaloniaProperty.Register<KawarpBackground, double>(nameof(Dim), 0.55);

    public string? ArtworkPath { get => GetValue(ArtworkPathProperty); set => SetValue(ArtworkPathProperty, value); }
    public bool IsActive { get => GetValue(IsActiveProperty); set => SetValue(IsActiveProperty, value); }
    public bool IsPlaying { get => GetValue(IsPlayingProperty); set => SetValue(IsPlayingProperty, value); }
    public bool BeatReactive { get => GetValue(BeatReactiveProperty); set => SetValue(BeatReactiveProperty, value); }
    public double WarpIntensity { get => GetValue(WarpIntensityProperty); set => SetValue(WarpIntensityProperty, value); }
    public int BlurPasses { get => GetValue(BlurPassesProperty); set => SetValue(BlurPassesProperty, value); }
    public double AnimationSpeed { get => GetValue(AnimationSpeedProperty); set => SetValue(AnimationSpeedProperty, value); }
    public double Saturation { get => GetValue(SaturationProperty); set => SetValue(SaturationProperty, value); }
    public double Dim { get => GetValue(DimProperty); set => SetValue(DimProperty, value); }

    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private SharedImage? _art;
    private string? _artPath;
    private int _artPasses;
    private int _artGeneration;
    private double _beat;
    private bool _running;
    /// <summary>The shader's clock, s: advanced each frame by the frame's time times <see cref="_play"/>.</summary>
    private double _motionS;
    private double _lastFrameS = double.NaN;
    /// <summary>Share of the pace in effect: 1 while playing, down to 0 after a pause.</summary>
    private double _play = 1;
    private double _lastPlayingS = double.NaN;
    /// <summary>Parked on its last frame because nothing plays.</summary>
    private bool _restingPaused;
    private bool _attached;
    private readonly Helpers.HostWindowWatch _hostWindow;

    public KawarpBackground()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
        // Minimized parks the frame loop (OnFrame); restoring restarts it here.
        _hostWindow = new Helpers.HostWindowWatch(this, SyncState);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        SyncState();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Unpark();
        _attached = false;
        _running = false;
        _art?.Release();
        _art = null;
        _artPath = null;
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ArtworkPathProperty || change.Property == BlurPassesProperty ||
            change.Property == IsActiveProperty || change.Property == IsVisibleProperty ||
            change.Property == IsPlayingProperty)
            SyncState();
    }

    /// <summary>Loads/refreshes the artwork and starts or parks the frame loop to match the properties.</summary>
    private void SyncState()
    {
        if (!_attached) return;
        var active = IsActive && IsVisible;
        if (!active)
        {
            Unpark();
            _running = false;
            return;
        }
        LoadArtwork(ArtworkPath, Math.Clamp(BlurPasses, 1, 16));
        if (_restingPaused && IsPlaying) _restingPaused = false;
        if (!_running && !_parked && !_restingPaused && !_hostWindow.IsMinimized && TopLevel.GetTopLevel(this) is { } top)
        {
            _running = true;
            _lastFrameS = double.NaN; // the time it was parked never happened for the motion
            top.RequestAnimationFrame(OnFrame);
        }
    }

    // Owner 11-30: under the Settings sheet's still copy (SheetCover) the warp holds the frame it
    // is on: no frames are asked for, a render (the copy's retake) draws that same moment, and the
    // motion resumes from it once the copy comes down (the covered time taken out of the clock).
    private bool _parked;

    /// <summary>The shader's clock: the frames' time while running, so it stands still while parked.</summary>
    private double MotionSeconds => _motionS;

    private void Park()
    {
        if (_parked) return;
        _parked = true;
        Helpers.SheetCover.Changed += OnSheetCoverChanged;
    }

    private void Unpark()
    {
        if (!_parked) return;
        _parked = false;
        Helpers.SheetCover.Changed -= OnSheetCoverChanged;
    }

    private void OnSheetCoverChanged(object? sender, EventArgs e)
    {
        if (Helpers.SheetCover.IsCovered(this)) return;
        Unpark();
        SyncState();
    }

    private void LoadArtwork(string? path, int passes)
    {
        if (path == _artPath && passes == _artPasses && (_art is not null || string.IsNullOrEmpty(path))) return;
        _artPath = path;
        _artPasses = passes;
        var generation = ++_artGeneration;
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            _art?.Release();
            _art = null;
            InvalidateVisual();
            return;
        }
        _ = Task.Run(() =>
        {
            try
            {
                // The store keeps originals (5000px covers are common); the shader
                // works from ArtSize, so decode subsampled instead of at native size.
                using var decoded = Helpers.SkiaArtworkDecoder.DecodeSubsampled(path, ArtSize * 4);
                if (decoded is null) return;
                using var prepared = KawarpShader.PrepareArtwork(decoded, ArtSize, passes);
                var image = new SharedImage(SKImage.FromBitmap(prepared));
                Dispatcher.UIThread.Post(() =>
                {
                    if (generation != _artGeneration || !_attached) { image.Release(); return; }
                    _art?.Release();
                    _art = image;
                    InvalidateVisual();
                });
            }
            catch (Exception ex)
            {
                DebugLogger.Error(DebugLogger.Category.State, "Kawarp", "artwork failed: " + ex.Message);
            }
        });
    }

    private void OnFrame(TimeSpan _)
    {
        if (!_running) return;
        if (_hostWindow.IsMinimized)
        {
            _running = false;
            return;
        }
        if (Helpers.SheetCover.IsCovered(this))
        {
            _running = false;
            Park();
            return;
        }
        var nowS = _clock.Elapsed.TotalSeconds;
        // A stalled frame must not teleport the warp (the old wall clock did the same up to here).
        var dtS = double.IsNaN(_lastFrameS) ? 0 : Math.Clamp(nowS - _lastFrameS, 0, 0.25);
        _lastFrameS = nowS;
        var playing = IsPlaying;
        if (playing || double.IsNaN(_lastPlayingS)) _lastPlayingS = nowS;
        if (playing)
            _play = Helpers.FlowingArtworkAnimator.ResumeEaseMs <= 0 ? 1 : Math.Min(1, _play + dtS * 1000 / Helpers.FlowingArtworkAnimator.ResumeEaseMs);
        else if ((nowS - _lastPlayingS) * 1000 >= Helpers.FlowingArtworkAnimator.PauseHoldMs)
            _play = Helpers.FlowingArtworkAnimator.PauseEaseMs <= 0 ? 0 : Math.Max(0, _play - dtS * 1000 / Helpers.FlowingArtworkAnimator.PauseEaseMs);
        _motionS += dtS * _play;

        var target = BeatReactive && BeatMeter.Shared.TryRead(BeatMeter.Shared.NowMs, out var pulse) ? pulse : 0;
        _beat += (target - _beat) * (target > _beat ? 0.5 : 0.08);
        InvalidateVisual();
        if (!playing && _play <= 0 && _beat < 0.002)
        {
            // Still and nothing playing: this frame is what every further one would draw.
            _running = false;
            _restingPaused = true;
            return;
        }
        if (TopLevel.GetTopLevel(this) is { } top) top.RequestAnimationFrame(OnFrame);
        else _running = false;
    }

    public override void Render(DrawingContext context)
    {
        if (_art is null || !(_running || _parked || _restingPaused) || Bounds.Width <= 0 || Bounds.Height <= 0) return;
        var time = MotionSeconds * AnimationSpeed;
        context.Custom(new KawarpDrawOp(new Rect(Bounds.Size), _art, (float)time,
            (float)WarpIntensity, (float)Saturation, (float)Dim, (float)_beat));
    }
}

/// <summary>The SkSL program and the CPU-side prep it needs. Static so the effect compiles once.</summary>
public static class KawarpShader
{
    /// <summary>
    /// Domain warp: two layers of drifting sines displace the sample position; the cover is
    /// sampled with mirrored tiling so the edges never show. Then saturation and dimming.
    /// Written against SkiaSharp 3's SkSL dialect (<c>uniform shader</c> + <c>shader.eval()</c>; 2.88 spelled it <c>sample()</c>).
    /// </summary>
    public const string Source = """
        uniform shader art;
        uniform float2 iResolution;
        uniform float2 iArtSize;
        uniform float iTime;
        uniform float iWarp;
        uniform float iSaturation;
        uniform float iDim;
        uniform float iBeat;

        half4 main(float2 fragCoord) {
            float2 uv = fragCoord / iResolution;
            float2 q = uv * 2.0 - 1.0;
            float t = iTime;
            float2 d = float2(sin(q.y * 3.1 + t * 0.70) + sin(q.x * 2.3 - t * 0.50),
                              cos(q.x * 2.7 + t * 0.60) + cos(q.y * 1.9 - t * 0.40));
            d += 0.5 * float2(sin((q.x + q.y) * 4.0 + t * 1.30), cos((q.x - q.y) * 3.5 - t * 1.10));
            float amount = 0.12 * iWarp * (1.0 + 0.45 * iBeat);
            float2 w = uv + d * amount;
            // Slow drift so a still image never looks frozen even at zero warp.
            w += float2(0.03 * sin(t * 0.21), 0.03 * cos(t * 0.17));
            half4 c = art.eval(w * iArtSize);
            half l = dot(c.rgb, half3(0.299, 0.587, 0.114));
            c.rgb = mix(half3(l), c.rgb, half(iSaturation));
            c.rgb *= half(iDim);
            return half4(c.rgb, 1.0);
        }
        """;

    private static SKRuntimeEffect? _effect;
    private static string? _error;

    /// <summary>The compiled effect, or null with <paramref name="error"/> set when Skia rejects it.</summary>
    public static SKRuntimeEffect? Get(out string? error)
    {
        if (_effect is null && _error is null)
        {
            _effect = SKRuntimeEffect.CreateShader(Source, out var err);
            if (_effect is null) _error = string.IsNullOrEmpty(err) ? "unknown shader error" : err;
        }
        error = _error;
        return _effect;
    }

    /// <summary>Downscales the cover to <paramref name="size"/> px and runs <paramref name="passes"/> separable box blurs. Once per artwork, off the UI thread.</summary>
    public static SKBitmap PrepareArtwork(SKBitmap source, int size, int passes)
    {
        var small = new SKBitmap(size, size, SKColorType.Rgba8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(small))
        using (var paint = new SKPaint { FilterQuality = SKFilterQuality.High })
        {
            canvas.Clear(SKColors.Black);
            canvas.DrawBitmap(source, new SKRect(0, 0, size, size), paint);
        }
        var px = small.Pixels;
        var tmp = new SKColor[px.Length];
        for (var p = 0; p < passes; p++)
        {
            BoxBlur(px, tmp, size, horizontal: true);
            BoxBlur(tmp, px, size, horizontal: false);
        }
        small.Pixels = px;
        return small;
    }

    /// <summary>3-tap box blur along one axis with mirrored edges (pure; tests).</summary>
    public static void BoxBlur(SKColor[] src, SKColor[] dst, int size, bool horizontal)
    {
        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
        {
            int r = 0, g = 0, b = 0;
            for (var k = -1; k <= 1; k++)
            {
                var xx = horizontal ? Mirror(x + k, size) : x;
                var yy = horizontal ? y : Mirror(y + k, size);
                var c = src[yy * size + xx];
                r += c.Red; g += c.Green; b += c.Blue;
            }
            dst[y * size + x] = new SKColor((byte)(r / 3), (byte)(g / 3), (byte)(b / 3));
        }
    }

    private static int Mirror(int i, int n) => i < 0 ? -i : i >= n ? 2 * n - i - 2 : i;
}

/// <summary>
/// A Skia image shared between the UI thread (which swaps covers and tears the control down)
/// and the compositor's render thread (which draws queued <see cref="KawarpDrawOp"/>s a frame
/// or two later). Disposing the <see cref="SKImage"/> the moment the UI thread was done with it
/// crashed the process in native <c>sk_image_make_shader</c> whenever a frame was still in
/// flight — so the image lives until its last holder lets go. Starts with one reference for
/// the creator; every draw op retains it and releases it in its own Dispose.
/// </summary>
public sealed class SharedImage
{
    private SKImage? _image;
    private int _refs = 1;

    public SharedImage(SKImage image) => _image = image;

    /// <summary>The image, or null once every reference is gone.</summary>
    public SKImage? Image => _image;
    public int Width => _image?.Width ?? 0;
    public bool IsAlive => Volatile.Read(ref _refs) > 0;

    /// <summary>Adds a holder. False (nothing retained) when the image has already been freed.</summary>
    public bool TryRetain()
    {
        while (true)
        {
            var current = Volatile.Read(ref _refs);
            if (current <= 0) return false;
            if (Interlocked.CompareExchange(ref _refs, current + 1, current) == current) return true;
        }
    }

    /// <summary>Drops a holder; the last one out disposes the Skia image.</summary>
    public void Release()
    {
        if (Interlocked.Decrement(ref _refs) != 0) return;
        Interlocked.Exchange(ref _image, null)?.Dispose();
    }
}

/// <summary>Draws the shader through Avalonia's Skia lease; a no-op on renderers without one.</summary>
internal sealed class KawarpDrawOp : ICustomDrawOperation
{
    private readonly SharedImage? _art;
    private readonly float _time, _warp, _saturation, _dim, _beat;

    public KawarpDrawOp(Rect bounds, SharedImage art, float time, float warp, float saturation, float dim, float beat)
    {
        Bounds = bounds; _time = time; _warp = warp; _saturation = saturation; _dim = dim; _beat = beat;
        // Hold the cover for as long as this op can still be rendered; a failed retain means the
        // UI thread already freed it, and Render then simply draws nothing.
        _art = art.TryRetain() ? art : null;
    }

    public Rect Bounds { get; }
    public bool HitTest(Point p) => false;
    public bool Equals(ICustomDrawOperation? other) => false;

    /// <summary>Called by the compositor once the op is retired — the render thread is done with the image.</summary>
    public void Dispose() => _art?.Release();

    public void Render(ImmediateDrawingContext context)
    {
        var image = _art?.Image;
        if (image is null) return;
        var lease = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
        if (lease is null) return;
        var effect = KawarpShader.Get(out _);
        if (effect is null) return;

        using var api = lease.Lease();
        var canvas = api.SkCanvas;

        using var artShader = image.ToShader(SKShaderTileMode.Mirror, SKShaderTileMode.Mirror);
        // Disposed here, every frame: the uniforms own a native SKData that was otherwise freed only
        // by its finalizer (12-14, native memory growing on the lyrics page; ToShader copies it).
        using var uniforms = new SKRuntimeEffectUniforms(effect)
        {
            ["iResolution"] = new[] { (float)Bounds.Width, (float)Bounds.Height },
            ["iArtSize"] = new[] { (float)image.Width, (float)image.Height },
            ["iTime"] = _time,
            ["iWarp"] = _warp,
            ["iSaturation"] = _saturation,
            ["iDim"] = _dim,
            ["iBeat"] = _beat,
        };
        using var children = new SKRuntimeEffectChildren(effect) { ["art"] = artShader };
        using var shader = effect.ToShader(uniforms, children);
        using var paint = new SKPaint { Shader = shader };
        canvas.DrawRect(new SKRect((float)Bounds.X, (float)Bounds.Y, (float)Bounds.Right, (float)Bounds.Bottom), paint);
    }
}
