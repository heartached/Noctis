using Avalonia;
using Avalonia.Controls;

namespace Noctis.Controls;

/// <summary>
/// Equal columns filled from the top down, one after the other: the artist page's Top Songs
/// (owner 12-17, design B), so the first song is at the top left and the ranking reads down a
/// column. Rows are all as high as the highest child. A short list keeps at least
/// <see cref="MinRows"/> in a column before the next one starts, at the same column width.
/// </summary>
public sealed class ColumnFlowPanel : Panel
{
    public static readonly StyledProperty<int> ColumnsProperty =
        AvaloniaProperty.Register<ColumnFlowPanel, int>(nameof(Columns), 1);

    public static readonly StyledProperty<int> MinRowsProperty =
        AvaloniaProperty.Register<ColumnFlowPanel, int>(nameof(MinRows), 1);

    public static readonly StyledProperty<double> ColumnSpacingProperty =
        AvaloniaProperty.Register<ColumnFlowPanel, double>(nameof(ColumnSpacing));

    static ColumnFlowPanel() =>
        AffectsMeasure<ColumnFlowPanel>(ColumnsProperty, MinRowsProperty, ColumnSpacingProperty);

    public int Columns { get => GetValue(ColumnsProperty); set => SetValue(ColumnsProperty, value); }
    public int MinRows { get => GetValue(MinRowsProperty); set => SetValue(MinRowsProperty, value); }
    public double ColumnSpacing { get => GetValue(ColumnSpacingProperty); set => SetValue(ColumnSpacingProperty, value); }

    private double _rowHeight;

    /// <summary>Rows per column for <paramref name="count"/> items.</summary>
    internal static int RowsFor(int count, int columns, int minRows)
    {
        columns = Math.Max(1, columns);
        return Math.Min(count, Math.Max(Math.Max(1, minRows), (count + columns - 1) / columns));
    }

    private double ColumnWidth(double width) =>
        Math.Max(0, (width - (Math.Max(1, Columns) - 1) * ColumnSpacing) / Math.Max(1, Columns));

    protected override Size MeasureOverride(Size availableSize)
    {
        var bounded = double.IsFinite(availableSize.Width);
        var slot = new Size(bounded ? ColumnWidth(availableSize.Width) : double.PositiveInfinity, double.PositiveInfinity);
        double widest = 0;
        _rowHeight = 0;
        foreach (var child in Children)
        {
            child.Measure(slot);
            widest = Math.Max(widest, child.DesiredSize.Width);
            _rowHeight = Math.Max(_rowHeight, child.DesiredSize.Height);
        }
        var columns = Math.Max(1, Columns);
        var width = bounded ? availableSize.Width : widest * columns + (columns - 1) * ColumnSpacing;
        return new Size(width, RowsFor(Children.Count, columns, MinRows) * _rowHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var rows = RowsFor(Children.Count, Columns, MinRows);
        var width = ColumnWidth(finalSize.Width);
        for (var i = 0; i < Children.Count; i++)
            Children[i].Arrange(new Rect(i / rows * (width + ColumnSpacing), i % rows * _rowHeight, width, _rowHeight));
        return finalSize;
    }
}
