using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Memory guards from the 11-29 RAM pass (Release, throwaway profile, Settings pages visited one
/// by one with a full collection after each):
/// <list type="bullet">
/// <item>An image named in XAML is decoded at its full size for every element that names it, and
/// stays decoded while the page lives. The About page's two 40 px logos were a 2260 px PNG (19.5 MB
/// each, decoded) and the ListenBrainz tile a 1200x1500 one: visiting About added 80-86 MB of
/// private memory, Integrations ~30 MB.</item>
/// <item>The class part of a style selector is matched live, so every control the type part matches
/// gets an instance of the style, and of its animations. ":is(Control).update-fade" in the
/// SettingsView's own styles put 7,354 animation instances on Settings (one per control).</item>
/// </list>
/// </summary>
public class RetainedMemoryGuardTests
{
    /// <summary>Largest side of an image a XAML file may name: a 128 px icon at 400 % scale.</summary>
    internal const int MaxXamlImagePixels = 512;

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Noctis.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repo root from " + AppContext.BaseDirectory);
    }

    private static IEnumerable<string> DesktopXamlFiles(string root) =>
        new[] { Path.Combine(root, "src", "Noctis"), Path.Combine(root, "src", "Noctis.UI") }
            .SelectMany(d => Directory.EnumerateFiles(d, "*.axaml", SearchOption.AllDirectories))
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar)
                        && !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar));

    /// <summary>Width and height from a PNG's IHDR chunk.</summary>
    private static (int Width, int Height) PngSize(string path)
    {
        var header = new byte[24];
        using (var stream = File.OpenRead(path))
            stream.ReadExactly(header);
        Assert.True(header[1] == 'P' && header[2] == 'N' && header[3] == 'G', $"{path} is not a PNG");
        static int BigEndian(byte[] b, int i) => (b[i] << 24) | (b[i + 1] << 16) | (b[i + 2] << 8) | b[i + 3];
        return (BigEndian(header, 16), BigEndian(header, 20));
    }

    [Fact]
    public void ImagesNamedInXaml_AreIconSized()
    {
        var root = FindRepoRoot();
        var asset = new Regex(@"avares://(?<assembly>Noctis(?:\.UI)?)/(?<path>[^""]+?\.png)""", RegexOptions.IgnoreCase);
        var checkedAny = false;
        var tooLarge = new List<string>();
        foreach (var file in DesktopXamlFiles(root))
        {
            foreach (Match m in asset.Matches(File.ReadAllText(file)))
            {
                var relative = Uri.UnescapeDataString(m.Groups["path"].Value).Replace('/', Path.DirectorySeparatorChar);
                var png = Path.Combine(root, "src", m.Groups["assembly"].Value, relative);
                Assert.True(File.Exists(png), $"{Path.GetFileName(file)} names a missing asset: {m.Value}");
                checkedAny = true;
                var (w, h) = PngSize(png);
                if (Math.Max(w, h) > MaxXamlImagePixels)
                    tooLarge.Add($"{Path.GetFileName(file)}: {m.Groups["path"].Value} is {w}x{h}");
            }
        }
        Assert.True(checkedAny, "no XAML image found: the scan is broken");
        Assert.True(tooLarge.Count == 0, "decoded at full size per element: " + string.Join("; ", tooLarge));
    }

    /// <summary>Largest Windows display scale the icons must stay sharp at (4K at 300 %).</summary>
    internal const double MaxDisplayScale = 3.0;

    /// <summary>
    /// The other side of <see cref="ImagesNamedInXaml_AreIconSized"/>: an image with a known box
    /// (its own Width/Height, or its parent's) has the pixels it is drawn with at the largest
    /// Interface Size on a 300 % display, so the small copies never turn soft on a 4K screen.
    /// </summary>
    [Fact]
    public void ImagesNamedInXaml_HaveThePixelsOfTheirLargestDrawnSize()
    {
        var root = FindRepoRoot();
        var factor = Noctis.Models.AppSettings.UiScaleChoices.Max() / 100.0 * MaxDisplayScale;
        var soft = new List<string>();
        var checkedAny = false;
        foreach (var file in DesktopXamlFiles(root))
        {
            var doc = XDocument.Load(file);
            foreach (var image in doc.Descendants().Where(e => e.Name.LocalName == "Image"))
            {
                var source = (string?)image.Attribute("Source");
                var m = source is null ? null : Regex.Match(source, @"^avares://(?<assembly>Noctis(?:\.UI)?)/(?<path>.+\.png)$", RegexOptions.IgnoreCase);
                if (m is null || !m.Success) continue;
                static double? Size(XElement? e, string name) =>
                    double.TryParse((string?)e?.Attribute(name), System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : null;
                var boxW = Size(image, "Width") ?? Size(image.Parent, "Width");
                var boxH = Size(image, "Height") ?? Size(image.Parent, "Height");
                if (boxW is null || boxH is null) continue;
                var png = Path.Combine(root, "src", m.Groups["assembly"].Value,
                    Uri.UnescapeDataString(m.Groups["path"].Value).Replace('/', Path.DirectorySeparatorChar));
                var (w, h) = PngSize(png);
                // Stretch="Uniform" (the default): the image fills the box on its tighter side.
                var drawn = Math.Min(boxW.Value / w, boxH.Value / h);
                var needW = w * drawn * factor;
                var needH = h * drawn * factor;
                checkedAny = true;
                if (w + 0.5 < needW || h + 0.5 < needH)
                    soft.Add($"{Path.GetFileName(file)}: {m.Groups["path"].Value} is {w}x{h}, drawn up to {needW:F0}x{needH:F0}");
            }
        }
        Assert.True(checkedAny, "no sized XAML image found: the scan is broken");
        Assert.True(soft.Count == 0, "soft at the largest scale: " + string.Join("; ", soft));
    }

    /// <summary>The fade style lives in the About page's styles: every control that carries
    /// the class must be inside that page, or it would lose its fade.</summary>
    [Fact]
    public void UpdateFade_IsOnlyUsedInsideTheAboutPage()
    {
        var root = FindRepoRoot();
        var users = new List<string>();
        foreach (var file in DesktopXamlFiles(root))
        {
            var doc = XDocument.Load(file);
            foreach (var e in doc.Descendants())
            {
                var classes = ((string?)e.Attribute("Classes") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (!classes.Contains("update-fade")) continue;
                var inAbout = e.Ancestors().Any(a => (string?)a.Attributes().FirstOrDefault(x => x.Name.LocalName == "Name")?.Value == "AboutTabPanel");
                users.Add($"{Path.GetFileName(file)}:{e.Name.LocalName}:{(inAbout ? "about" : "OUTSIDE")}");
            }
        }
        Assert.NotEmpty(users);
        Assert.DoesNotContain(users, u => u.EndsWith(":OUTSIDE", StringComparison.Ordinal));
    }

    [Fact]
    public void AnimatedStylesMatchingEveryControl_AreNotInAViewsOwnStyles()
    {
        var root = FindRepoRoot();
        var offenders = new List<string>();
        foreach (var file in DesktopXamlFiles(root))
        {
            var doc = XDocument.Load(file);
            if (doc.Root is null) continue;
            foreach (var style in doc.Descendants().Where(e => e.Name.LocalName == "Style"))
            {
                var selector = (string?)style.Attribute("Selector") ?? "";
                if (!selector.TrimStart().StartsWith(":is(Control)", StringComparison.Ordinal)) continue;
                if (!style.Elements().Any(e => e.Name.LocalName == "Style.Animations")) continue;
                // <Root><Root.Styles><Style/>: applies to every control of the view.
                if (style.Parent?.Parent == doc.Root)
                    offenders.Add($"{Path.GetFileName(file)}: {selector}");
            }
        }
        Assert.True(offenders.Count == 0,
            "animated ':is(Control)' styles in a view's root styles give every control of the view an animation instance: "
            + string.Join("; ", offenders));
    }
}
