using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Noctis.Controls;

/// <summary>
/// Draws an animated cover's current frame for <see cref="AnimatedCoverImage"/>: the part of
/// the decoder's buffer that <see cref="CoverFraming"/> names, over the whole control. A plain
/// <c>Image</c> can only draw the whole bitmap, so a loop with black bars baked in kept them
/// and a loop that is not square was drawn squashed.
/// <para>Measured like the <c>Image Stretch="UniformToFill"</c> it replaces, so no host's
/// layout moves.</para>
/// </summary>
internal sealed class AnimatedCoverSurface : Control
{
    private Bitmap? _frame;
    private CoverFraming _framing;

    static AnimatedCoverSurface()
    {
        AffectsRender<AnimatedCoverSurface>(BoundsProperty);
    }

    /// <summary>The frame on show (null = none).</summary>
    public Bitmap? Frame => _frame;

    /// <summary>The framing the frame is drawn with (tests).</summary>
    internal CoverFraming Framing => _framing;

    public void Show(Bitmap? frame, CoverFraming framing)
    {
        var hadFrame = _frame != null;
        _frame = frame;
        _framing = framing;
        // Only a first or last frame changes the desired size (see MeasureOverride).
        if (hadFrame != (frame != null)) InvalidateMeasure();
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize) =>
        _frame is { } frame ? Stretch.UniformToFill.CalculateSize(availableSize, frame.Size) : default;

    protected override Size ArrangeOverride(Size finalSize) => finalSize;

    public override void Render(DrawingContext context)
    {
        if (_frame is not { } frame) return;
        var dest = new Rect(Bounds.Size);
        if (dest.Width <= 0 || dest.Height <= 0) return;
        context.DrawImage(frame, _framing.SourceRect(frame.Size, dest.Size), dest);
    }
}
