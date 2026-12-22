using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Noctis.Controls;

/// <summary>
/// A header's covers as a tilted wall (the genre page's design C, 12-16; the playlist page's
/// "many covers" header, 12-17): 200 px covers with a 5 px margin and round corners, in a grid
/// turned -5° about its centre, larger than the band so its edges never show. The control fills
/// the band; it sizes and centres the grid on itself (<see cref="WallSizeFor"/>) and fills every
/// slot from <see cref="Covers"/> in turn (<see cref="BuildWall"/>).
/// <para>
/// The slots are built again only when the covers or the number of slots change: a page that
/// hands the same covers again (a play count, a library update) or a resize that keeps the grid's
/// size costs nothing. Each cover is a <see cref="CachedImage"/> capped at 400 px, so a cover
/// repeated across the wall is one decode (the ArtworkCache shares it), and the images let go of
/// their bitmaps when the page leaves the window; the slots themselves are dropped then too.
/// </para>
/// Shared by GenreDetailView and PlaylistView. Not hit-testable: the header's own controls (and a
/// right-click on the header) sit over it.
/// </summary>
public sealed class CoverWall : Canvas
{
    /// <summary>A cover's side.</summary>
    public const double CoverSize = 200;

    /// <summary>The margin round a cover.</summary>
    public const double CoverMargin = 5;

    /// <summary>A cover and its margin (200 + 2 × 5).</summary>
    public const double Tile = CoverSize + 2 * CoverMargin;

    /// <summary>The wall's turn, in degrees.</summary>
    public const double TurnDegrees = -5;

    /// <summary>The covers' decode ceiling (twice the cover's side, for a 2x screen).</summary>
    public const int CoverDecodeWidth = 400;

    private const double Turn = 5 * Math.PI / 180;

    public static readonly StyledProperty<IReadOnlyList<string>?> CoversProperty =
        AvaloniaProperty.Register<CoverWall, IReadOnlyList<string>?>(nameof(Covers));

    /// <summary>The covers to show (paths); empty or null shows nothing.</summary>
    public IReadOnlyList<string>? Covers
    {
        get => GetValue(CoversProperty);
        set => SetValue(CoversProperty, value);
    }

    /// <summary>The turned grid of covers (its size and place follow the band).</summary>
    internal UniformGrid Grid { get; }

    /// <summary>Covers a line and lines of the grid now (0 before the first layout).</summary>
    public int Columns { get; private set; }
    public int Rows { get; private set; }

    /// <summary>How many times the slots were built (tests: no rebuild for the same covers).</summary>
    internal int BuildCount { get; private set; }

    private IReadOnlyList<string>? _builtCovers;

    public CoverWall()
    {
        IsHitTestVisible = false;
        Grid = new UniformGrid { RenderTransform = new RotateTransform(TurnDegrees) };
        Children.Add(Grid);
        SizeChanged += (_, _) => Layout();
    }

    /// <summary>Covers a line and lines of the wall: a grid that, turned 5°, still covers the whole
    /// band (its bounding box: w·cos + h·sin across, w·sin + h·cos down), one cover spare.</summary>
    public static (int Columns, int Rows) WallSizeFor(double bandWidth, double bandHeight)
    {
        var across = bandWidth * Math.Cos(Turn) + bandHeight * Math.Sin(Turn);
        var down = bandWidth * Math.Sin(Turn) + bandHeight * Math.Cos(Turn);
        return (Math.Clamp((int)Math.Ceiling(across / Tile) + 1, 3, 40), Math.Clamp((int)Math.Ceiling(down / Tile) + 1, 2, 16));
    }

    /// <summary>The wall's slots, every one filled: the covers in turn, each line starting a few
    /// covers on, so a list of few covers does not show columns of one cover.</summary>
    public static IReadOnlyList<string> BuildWall(IReadOnlyList<string> covers, int columns, int rows)
    {
        if (covers.Count == 0) return Array.Empty<string>();
        var wall = new string[columns * rows];
        for (var r = 0; r < rows; r++)
            for (var c = 0; c < columns; c++)
                wall[r * columns + c] = covers[(r * columns + c + r * 3) % covers.Count];
        return wall;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == CoversProperty) Fill();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Fill();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        // The page left the window: no slot (and so no bitmap) stays behind; built again on return.
        Grid.Children.Clear();
        _builtCovers = null;
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>Sizes the grid for the band and centres it on the band (the turn is about its centre).</summary>
    private void Layout()
    {
        var width = Bounds.Width;
        var height = Bounds.Height;
        if (width <= 0 || height <= 0) return;
        var (columns, rows) = WallSizeFor(width, height);
        Grid.Width = columns * Tile;
        Grid.Height = rows * Tile;
        SetLeft(Grid, (width - Grid.Width) / 2);
        SetTop(Grid, (height - Grid.Height) / 2);
        if (columns == Columns && rows == Rows) return;
        Columns = columns;
        Rows = rows;
        _builtCovers = null;
        Fill();
    }

    /// <summary>Puts the covers into the slots, unless they already hold these covers.</summary>
    private void Fill()
    {
        if (VisualRoot == null || Columns == 0) return;
        var covers = Covers ?? Array.Empty<string>();
        if (_builtCovers != null && _builtCovers.SequenceEqual(covers, StringComparer.Ordinal)) return;
        _builtCovers = covers.ToArray();
        BuildCount++;
        var slots = BuildWall(covers, Columns, Rows);
        Grid.Rows = slots.Count == 0 ? 0 : Rows;
        var children = Grid.Children;
        while (children.Count > slots.Count) children.RemoveAt(children.Count - 1);
        for (var i = 0; i < slots.Count; i++)
        {
            if (i < children.Count)
                ((CachedImage)((Border)children[i]).Child!).SourcePath = slots[i];
            else
                children.Add(MakeSlot(slots[i]));
        }
    }

    private static Border MakeSlot(string path)
    {
        var image = new CachedImage
        {
            SourcePath = path,
            DecodeWidth = CoverDecodeWidth,
            Stretch = Stretch.UniformToFill,
        };
        RenderOptions.SetBitmapInterpolationMode(image, BitmapInterpolationMode.HighQuality);
        var slot = new Border
        {
            Width = CoverSize,
            Height = CoverSize,
            Margin = new Thickness(CoverMargin),
            CornerRadius = new CornerRadius(12),
            ClipToBounds = true,
            Child = image,
        };
        slot.Bind(Border.BackgroundProperty, slot.GetResourceObservable("ChipBackground"));
        return slot;
    }
}
