using System.Xml.Linq;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// A tooltip placed on top of its control keeps Avalonia's default 20 px drop unless told
/// otherwise, and so lies over the control itself: it hid the volume bar and closed it (Discord
/// 12-15) and swallowed first clicks (#52). Each one must set its own offset.
/// </summary>
public class TopTooltipOffsetTests
{
    [Fact]
    public void EveryTooltipPlacedOnTop_SetsItsOffset()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "Noctis.sln"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        var found = 0;
        foreach (var file in Directory.EnumerateFiles(Path.Combine(dir!, "src", "Noctis", "Views"), "*.axaml"))
            foreach (var e in XDocument.Load(file).Descendants())
            {
                var set = (string?)e.Attribute("ToolTip.Placement") == "Top"
                    ? e.Attribute("ToolTip.VerticalOffset") != null
                    : (string?)e.Attribute("Property") == "ToolTip.Placement" && (string?)e.Attribute("Value") == "Top"
                        ? e.Parent!.Elements().Any(s => (string?)s.Attribute("Property") == "ToolTip.VerticalOffset")
                        : (bool?)null;
                if (set is null) continue;
                found++;
                Assert.True(set, $"{Path.GetFileName(file)}: a tooltip on top without ToolTip.VerticalOffset ({e.Name.LocalName})");
            }
        Assert.True(found >= 3, $"only {found} found: has the markup changed?");
    }
}
