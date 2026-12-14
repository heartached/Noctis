using System.IO;
using System.Text.RegularExpressions;
using Avalonia.Headless.XUnit;
using SkiaSharp;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// The desktop's rule for round pop-up buttons (RoundGlyphCentring1212Tests, owner 12-12: the
/// check, X and stop sit dead centre) on the phone's round buttons: the glass circles in the page
/// headers, the sheets' close circles and the ⋯ / + / × / ✓ glyphs they hold. The phone's glyphs
/// are drawn on a 24-unit grid whose corners each geometry carries ("M0 0ZM24 24Z", zero-area), so
/// PathIcon's uniform stretch keeps the grid: a glyph is centred in its button exactly when its
/// ink is centred in the grid. Read from the .axaml files, so a redrawn glyph is covered too.
/// Left out: the play triangle (optically centred, as Apple's), the arrows and the person and
/// computer pictograms, whose weight sits on one side, and the desktop's own heart, star and
/// funnel (PhHeart, PhStar, PhFilter: off by 0.25 to 0.8 units up or down, kept as the desktop
/// draws them, MobileDesktopIconParityTests). The round Done uses PhRoundCheck: the desktop's
/// check (PhCheck, kept as drawn for the lists) moved to the middle.
/// </summary>
public class MobileRoundGlyphCentringTests(ITestOutputHelper output)
{
    private const double Grid = 24;

    /// <summary>The symmetric glyphs the phone puts in a round button (Button.round, glass-round,
    /// sheet-close, the round Done and close).</summary>
    private static readonly string[] Centred =
    {
        "PhClose", "PhRoundCheck", "PhPlus", "PhMore", "PhSort", "PhSelect", "PhList", "PhShuffle",
        "QueueCloseIcon", "LibMoreIcon",
    };

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (Directory.Exists(Path.Combine(dir.FullName, "src", "Noctis.Mobile", "Views"))) return dir.FullName;
        throw new DirectoryNotFoundException("repo root");
    }

    private static Dictionary<string, string> Geometries()
    {
        var all = new Dictionary<string, string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(RepoRoot(), "src", "Noctis.Mobile", "Views"), "*Icons.axaml"))
            foreach (Match m in Regex.Matches(File.ReadAllText(file), @"<StreamGeometry\s+x:Key=""([^""]+)""\s*>([^<]+)</StreamGeometry>"))
                all[m.Groups[1].Value] = m.Groups[2].Value.Trim();
        return all;
    }

    /// <summary>The ink's tight bounds (Skia's, exact on arcs: the headless geometry's bounds are
    /// not), without the grid's zero-area corner marks and the fill-rule prefix.</summary>
    internal static SKRect InkBounds(string data)
    {
        var ink = Regex.Replace(data, @"M\s*0[ ,]0\s*Z\s*M\s*24[ ,]24\s*Z", " ", RegexOptions.IgnoreCase);
        ink = Regex.Replace(ink.Trim(), @"^F[01]\s*", "");
        using var path = SKPath.ParseSvgPathData(ink);
        Assert.NotNull(path);
        return path.TightBounds;
    }

    [AvaloniaFact]
    public void EveryRoundButtonGlyph_IsCentredOnItsGrid()
    {
        var geometries = Geometries();
        var off = new List<string>();
        foreach (var key in Centred)
        {
            Assert.True(geometries.TryGetValue(key, out var data), $"{key} not found in the phone's icon dictionaries");
            var b = InkBounds(data!);
            var (x, y) = (b.MidX, b.MidY);
            output.WriteLine($"{key}: ink {b.Left:0.##},{b.Top:0.##} .. {b.Right:0.##},{b.Bottom:0.##}, middle ({x:0.###},{y:0.###})");
            if (Math.Abs(x - Grid / 2) > 0.1 || Math.Abs(y - Grid / 2) > 0.1)
                off.Add($"{key} middle ({x:0.##},{y:0.##})");
        }
        Assert.True(off.Count == 0, "off the grid's middle (12,12): " + string.Join("; ", off));
    }
}
