using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using System.Xml.Linq;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Every icon-only button of the phone app has a name for TalkBack. On the Android 15 emulator (12-17)
/// nineteen had none and read as "button": the mini player's Play and Next, every song row's ⋯, Back.
/// </summary>
public class MobileButtonNamesTests
{
    /// <summary>Controls that bring their own text, so the button around them has a name.</summary>
    private static readonly string[] WithText = { "TextBlock", "SongRow", "AlbumTile", "RailTile" };

    [Fact]
    public void IconOnlyButtons_HaveAnAccessibleName()
    {
        var views = Path.Combine(RepoRoot(), "src", "Noctis.Mobile", "Views");
        var nameless = new List<string>();
        foreach (var file in Directory.EnumerateFiles(views, "*.axaml", SearchOption.AllDirectories))
        {
            foreach (var button in XDocument.Load(file, LoadOptions.SetLineInfo).Descendants()
                         .Where(e => e.Name.LocalName is "Button" or "ToggleButton" or "CapsuleSlider" or "Slider"))
            {
                if (button.Attributes().Any(a => a.Name.LocalName == "AutomationProperties.Name") || button.Attribute("Content") != null) continue;
                // The initials in a picture's place are not a name ("AM" for A$AP Mob): the first text is what is read.
                var text = button.Descendants().FirstOrDefault(d => WithText.Contains(d.Name.LocalName));
                if (text != null && text.Attribute("Classes")?.Value != "initials") continue;
                nameless.Add($"{Path.GetFileName(file)}:{((IXmlLineInfo)button).LineNumber} {button.Attribute("Name")?.Value}");
            }
        }
        Assert.True(nameless.Count == 0, "No AutomationProperties.Name:\n" + string.Join("\n", nameless));
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "src", "Noctis.Mobile"))) dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("repo root");
    }
}
