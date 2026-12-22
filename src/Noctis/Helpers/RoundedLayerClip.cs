using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Noctis.Helpers;

/// <summary>
/// Clips a control and everything in it to a rounded rectangle ONCE, after it is drawn: an
/// OpacityMask of the rounded shape at the control's size, so the content is composited first and
/// then cut. Set <c>helpers:RoundedLayerClip.Radius="12"</c> instead of ClipToBounds on a rounded
/// Border whose children are stacked layers that differ a lot (a cover under a dark scrim).
/// </summary>
/// <remarks>
/// ClipToBounds on a rounded Border clips each child draw on its own, anti-aliased: on the curve's
/// edge pixels a cover and the scrim over it each get the same partial coverage, so the scrim no
/// longer darkens the cover there and the cover shows through as a light rim (owner 12-18, the Home
/// Highlights cards' bottom corners: 111 on a 88 card over a 37 page at 125 %). Masked once, an edge
/// pixel is the finished card at that coverage over the page. Costs an offscreen layer each time
/// the control redraws: for still cards, not for anything that animates every frame.
/// </remarks>
public static class RoundedLayerClip
{
    public static readonly AttachedProperty<double> RadiusProperty =
        AvaloniaProperty.RegisterAttached<Control, double>("Radius", typeof(RoundedLayerClip));

    public static double GetRadius(Control control) => control.GetValue(RadiusProperty);
    public static void SetRadius(Control control, double value) => control.SetValue(RadiusProperty, value);

    static RoundedLayerClip()
    {
        RadiusProperty.Changed.AddClassHandler<Control>((control, e) =>
        {
            control.PropertyChanged -= OnPropertyChanged;
            if (e.NewValue is double r && r > 0) control.PropertyChanged += OnPropertyChanged;
            Apply(control);
        });
    }

    private static void OnPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Visual.BoundsProperty && sender is Control control
            && ((Rect)e.OldValue!).Size != ((Rect)e.NewValue!).Size)
            Apply(control);
    }

    /// <summary>The mask for the control's size now: opaque inside the rounded rectangle, nothing outside.</summary>
    internal static void Apply(Control control)
    {
        var radius = GetRadius(control);
        var size = control.Bounds.Size;
        if (radius <= 0 || size.Width <= 0 || size.Height <= 0)
        {
            control.ClearValue(Visual.OpacityMaskProperty);
            return;
        }
        control.OpacityMask = new DrawingBrush(new GeometryDrawing
        {
            Geometry = new RectangleGeometry(new Rect(size), radius, radius),
            Brush = Brushes.Black,
        })
        {
            Stretch = Stretch.None,
            AlignmentX = AlignmentX.Left,
            AlignmentY = AlignmentY.Top,
        };
    }
}
