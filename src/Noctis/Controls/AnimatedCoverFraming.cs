using System;
using Avalonia;

namespace Noctis.Controls;

/// <summary>
/// Which part of a decoded cover frame is the picture, and its real shape.
/// <para>
/// The decoder scales every frame into one square buffer (<see cref="AnimatedCoverFeed"/>), so
/// a loop that is not square arrives squashed: <see cref="AspectRatio"/> is the video's real
/// width / height, used to draw it at its own shape again. The bars are black bands baked into
/// the file itself (Apple's square loop for "Life After Death" is a 486×404 picture inside a
/// 486×486 frame), as fractions of the buffer's width or height.
/// </para>
/// <c>default</c> is the whole buffer, drawn as a square picture: what a cover was before.
/// </summary>
internal readonly record struct CoverFraming(double AspectRatio, double Left, double Top, double Right, double Bottom)
{
    /// <summary>The whole buffer is the picture and it is square.</summary>
    public static readonly CoverFraming Whole = default;

    /// <summary>A real shape this close to square is drawn as square (1078×1080 and the like).</summary>
    private const double SquareTolerance = 0.01;

    /// <summary>The real width / height, 1 for an unknown or near-square one.</summary>
    public double EffectiveAspect =>
        AspectRatio > 0 && double.IsFinite(AspectRatio) && Math.Abs(AspectRatio - 1) > SquareTolerance ? AspectRatio : 1;

    /// <summary>
    /// The part of the <paramref name="buffer"/> to draw over the whole of a
    /// <paramref name="dest"/>-sized control: the picture without its bars, at its real shape,
    /// filling the control and cut evenly on the two sides that do not fit (what
    /// Stretch="UniformToFill" does for a picture that is not squashed).
    /// </summary>
    public Rect SourceRect(Size buffer, Size dest)
    {
        var whole = new Rect(buffer);
        if (buffer.Width <= 0 || buffer.Height <= 0 || dest.Width <= 0 || dest.Height <= 0) return whole;

        var x = Clamp(Left) * buffer.Width;
        var y = Clamp(Top) * buffer.Height;
        var w = buffer.Width - x - Clamp(Right) * buffer.Width;
        var h = buffer.Height - y - Clamp(Bottom) * buffer.Height;
        if (w <= 0 || h <= 0) return whole;

        // The picture's real size, in units where the whole buffer is aspect × 1.
        var aspect = EffectiveAspect;
        var realW = w / buffer.Width * aspect;
        var realH = h / buffer.Height;
        var destAspect = dest.Width / dest.Height;
        if (realW / realH > destAspect)
        {
            var keep = realH * destAspect / aspect * buffer.Width;
            x += (w - keep) / 2;
            w = keep;
        }
        else
        {
            var keep = realW / destAspect * buffer.Height;
            y += (h - keep) / 2;
            h = keep;
        }
        return new Rect(x, y, w, h);
    }

    private static double Clamp(double fraction) => double.IsFinite(fraction) ? Math.Clamp(fraction, 0, 0.45) : 0;
}

/// <summary>What one frame shows at its four edges (<see cref="CoverBars.Measure"/>): how many
/// rows or columns in from each edge are black, and whether the picture starts with a clear
/// full-width edge right after them.</summary>
internal readonly record struct CoverBarMeasure(int Top, int Bottom, int Left, int Right, bool SharpRows, bool SharpColumns);

/// <summary>
/// Finds black bars baked into a cover loop, one frame at a time, and keeps the answer for the
/// file. Careful by design, because a wrong answer zooms into a cover that had no bars:
/// <list type="bullet">
/// <item>bars are taken up only from a frame where both sides are black to nearly the same
/// depth, each at least <see cref="MinBarFraction"/> deep, together at most
/// <see cref="MaxBarsFraction"/>, and the picture begins with a lit line across most of its
/// width (a dark cover with a small picture in the middle has no such line);</item>
/// <item>after that they only ever shrink: a later frame that draws inside a bar shortens it,
/// and one that reaches the edge ends the cropping for good;</item>
/// <item>bars on one axis only. Black on all four sides is a border the cover was designed
/// with (a photo set in black), not a letterbox: it stays, so the loop keeps the size of the
/// still cover it plays over.</item>
/// </list>
/// A black frame (a fade) says nothing and is skipped.
/// </summary>
internal sealed class CoverBars
{
    /// <summary>A channel above this is picture, not bar (ffmpeg's cropdetect uses 24).</summary>
    internal const int BlackLevel = 28;

    /// <summary>Shallowest band that counts as a bar, as a fraction of the side (thin dark
    /// border lines on a cover are not bars).</summary>
    internal const double MinBarFraction = 0.02;

    /// <summary>Most of a side two bars may take together: 16:9 in a square is 44%.</summary>
    internal const double MaxBarsFraction = 0.5;

    /// <summary>Extra pixels cut into the picture, past the soft edge scaling leaves on a bar.</summary>
    private const int EdgeInset = 2;

    private const int SampleStep = 2;

    // Per direction: null = not decided yet; (0, 0) = the picture reaches an edge, never crop.
    private (int First, int Second)? _rows;
    private (int First, int Second)? _columns;

    /// <summary>Whether a frame has been judged in both directions (tests).</summary>
    internal bool IsDecided => _rows != null && _columns != null;

    /// <summary>The bars as fractions of a <paramref name="width"/>×<paramref name="height"/>
    /// buffer, with the video's real <paramref name="aspectRatio"/>.</summary>
    public CoverFraming Framing(double aspectRatio, int width, int height)
    {
        var rows = Inset(_rows, height);
        var columns = Inset(_columns, width);
        // A border all the way round is part of the cover (see the class notes).
        if (rows.First > 0 && columns.First > 0) rows = columns = (0, 0);
        return new CoverFraming(aspectRatio,
            Left: columns.First / (double)width, Top: rows.First / (double)height,
            Right: columns.Second / (double)width, Bottom: rows.Second / (double)height);
    }

    private static (int First, int Second) Inset((int First, int Second)? bars, int size)
    {
        if (bars is not { First: > 0, Second: > 0 } b) return (0, 0);
        return (Math.Min(b.First + EdgeInset, size / 2 - 1), Math.Min(b.Second + EdgeInset, size / 2 - 1));
    }

    /// <summary>Takes one frame's measure into the answer. Returns whether the answer changed.</summary>
    public bool Add(CoverBarMeasure? measure, int width, int height)
    {
        if (measure is not { } m) return false; // a black frame
        var rows = Judge(_rows, m.Top, m.Bottom, m.SharpRows, height);
        var columns = Judge(_columns, m.Left, m.Right, m.SharpColumns, width);
        var changed = rows != _rows || columns != _columns;
        _rows = rows;
        _columns = columns;
        return changed;
    }

    private static (int, int)? Judge((int First, int Second)? known, int first, int second, bool sharp, int size)
    {
        var min = Math.Max(2, (int)Math.Ceiling(size * MinBarFraction));
        // The picture reaches an edge: there are no bars on this axis, whatever was seen before.
        if (first < min || second < min) return (0, 0);
        if (known is { } k)
        {
            if (k.First == 0) return k;
            return (Math.Min(k.First, first), Math.Min(k.Second, second));
        }
        var even = Math.Abs(first - second) <= Math.Max(4, Math.Max(first, second) * 0.15);
        var plausible = first + second <= size * MaxBarsFraction;
        return even && plausible && sharp ? (first, second) : null;
    }

    /// <summary>
    /// Measures one BGRA frame (<paramref name="stride"/> bytes a row). Null for a frame that is
    /// black all over. Reads every second pixel; a band is black when at most 1% of what was
    /// read is lit (compression leaves the odd stray pixel in a bar).
    /// </summary>
    public static CoverBarMeasure? Measure(ReadOnlySpan<byte> bgra, int width, int height, int stride)
    {
        if (width < 16 || height < 16 || bgra.Length < stride * (height - 1) + width * 4) return null;

        var rowBudget = Math.Max(1, width / SampleStep / 100);
        var columnBudget = Math.Max(1, height / SampleStep / 100);

        var top = 0;
        while (top < height && LitInRow(bgra, top, width, stride) <= rowBudget) top++;
        if (top == height) return null;
        var bottom = 0;
        while (LitInRow(bgra, height - 1 - bottom, width, stride) <= rowBudget) bottom++;

        var left = 0;
        while (left < width && LitInColumn(bgra, left, height, stride) <= columnBudget) left++;
        if (left == width) return null;
        var right = 0;
        while (LitInColumn(bgra, width - 1 - right, height, stride) <= columnBudget) right++;

        // A clear edge: a few pixels into the picture, most of the line is lit.
        const int into = 3;
        var sharpRows = top + into < height - bottom - into
            && LitInRow(bgra, top + into, width, stride) * 2 >= width / SampleStep
            && LitInRow(bgra, height - 1 - bottom - into, width, stride) * 2 >= width / SampleStep;
        var sharpColumns = left + into < width - right - into
            && LitInColumn(bgra, left + into, height, stride) * 2 >= height / SampleStep
            && LitInColumn(bgra, width - 1 - right - into, height, stride) * 2 >= height / SampleStep;
        return new CoverBarMeasure(top, bottom, left, right, sharpRows, sharpColumns);
    }

    private static int LitInRow(ReadOnlySpan<byte> bgra, int y, int width, int stride)
    {
        var lit = 0;
        var row = bgra.Slice(y * stride, width * 4);
        for (var i = 0; i < row.Length; i += SampleStep * 4)
            if (row[i] > BlackLevel || row[i + 1] > BlackLevel || row[i + 2] > BlackLevel) lit++;
        return lit;
    }

    private static int LitInColumn(ReadOnlySpan<byte> bgra, int x, int height, int stride)
    {
        var lit = 0;
        for (var y = 0; y < height; y += SampleStep)
        {
            var i = y * stride + x * 4;
            if (bgra[i] > BlackLevel || bgra[i + 1] > BlackLevel || bgra[i + 2] > BlackLevel) lit++;
        }
        return lit;
    }
}
