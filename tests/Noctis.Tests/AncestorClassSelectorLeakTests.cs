using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Styling;
using Avalonia.Threading;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// RAM pass 11-30, 12-minute growth run: the managed heap grew ~5 MB per song played (after a full
/// collection, 264 -> 337 MB over 19 rounds). gcdump: ~840 controls per song from Home's chart rows
/// (TopSongRow, HeartIcon, CachedImage, Viewbox ...); gcroot of a removed row: HomeView's root
/// Classes -> StyleClassActivator -> StyleInstance of ".wide-album-gap :is(Control).home-album-row"
/// -> the Viewbox's private container -> the whole row. A descendant selector watches the
/// ancestors' classes for every control its type part matches; the Viewbox container kept that
/// watch after its row left. Narrowed to the types that carry the class, nothing is pinned.
/// </summary>
public class AncestorClassSelectorLeakTests
{
    private static void Collect()
    {
        for (var i = 0; i < 3; i++)
        {
            Dispatcher.UIThread.RunJobs();
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
    }

    /// <summary>A row with a Viewbox, shown under a root that has the ancestor class, then removed.</summary>
    private static WeakReference ShowAndRemoveRow(Window window, Func<Selector?, Selector> selector)
    {
        var host = new StackPanel();
        var root = new UserControl { Content = host };
        root.Classes.Add("wide-album-gap");
        root.Styles.Add(new Style(selector) { Setters = { new Setter(Control.MarginProperty, new Avalonia.Thickness(1)) } });
        window.Content = root;
        var row = new Border { Child = new Viewbox { Child = new TextBlock { Text = "row" } } };
        host.Children.Add(row);
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        var weak = new WeakReference(row);
        host.Children.Remove(row);
        window.UpdateLayout();
        return weak;
    }

    [AvaloniaFact]
    public void ARemovedRowWithAViewbox_IsCollected_UnderTheNarrowedSelector()
    {
        var window = new Window { Width = 400, Height = 300 };
        window.Show();
        try
        {
            var weak = ShowAndRemoveRow(window, x => x.Class("wide-album-gap").Descendant().OfType<ItemsControl>().Class("home-album-row"));
            Collect();
            Assert.False(weak.IsAlive);
        }
        finally { window.Close(); }
    }

    /// <summary>Why the guard below exists: the same row under ":is(Control)" stays alive
    /// (Avalonia 12.1.6). If this starts failing, Avalonia fixed it and the guard may go.</summary>
    [AvaloniaFact]
    public void ARemovedRowWithAViewbox_IsPinned_ByAnAncestorClassSelectorOnIsControl()
    {
        var window = new Window { Width = 400, Height = 300 };
        window.Show();
        try
        {
            var weak = ShowAndRemoveRow(window, x => x.Class("wide-album-gap").Descendant().Is<Control>().Class("home-album-row"));
            Collect();
            Assert.True(weak.IsAlive);
        }
        finally { window.Close(); }
    }

    [Fact]
    public void NoStyle_CombinesAnAncestorPart_WithAnIsControlTarget()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Noctis.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var offenders = new List<string>();
        foreach (var file in new[] { "Noctis", "Noctis.UI" }
                     .SelectMany(p => Directory.EnumerateFiles(Path.Combine(dir!.FullName, "src", p), "*.axaml", SearchOption.AllDirectories))
                     .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")
                                 && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")))
        {
            foreach (var style in XDocument.Load(file).Descendants().Where(e => e.Name.LocalName == "Style"))
            {
                var selector = (string?)style.Attribute("Selector") ?? "";
                foreach (var part in selector.Split(','))
                {
                    // "<ancestor> :is(Control)..." — a descendant combinator (space) right before the target. A child
                    // combinator (">") is fine: the Viewbox container's parent is the Viewbox, never the parent type.
                    if (Regex.IsMatch(part.Trim(), @"[^\s>]\s+:is\(Control\)[^\s>]*$"))
                        offenders.Add($"{Path.GetFileName(file)}: {part.Trim()}");
                }
            }
        }
        Assert.True(offenders.Count == 0, "descendant selectors on :is(Control) pin Viewbox containers: " + string.Join("; ", offenders));
    }
}
