using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Noctis.Helpers;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Sidebar rows carry their label as a tooltip. Seen 12-01 in the running app: with the
/// sidebar expanded the "Visualizer" tooltip repeated the label next to it and covered the
/// "Lyrics Studio" row below. <see cref="LabelTip"/> lets the tooltip open only while the
/// label is hidden (sidebar collapsed) or cut short.
/// </summary>
public class LabelTipTests
{
    private static (Window window, DockPanel host, TextBlock label) Build(double width, string text = "Visualizer")
    {
        var label = new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis };
        var host = new DockPanel { Width = width, Children = { label } };
        ToolTip.SetTip(host, text);
        LabelTip.SetOnlyWhenCut(host, true);
        var window = new Window { Width = 400, Height = 200, Content = host };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (window, host, label);
    }

    [AvaloniaFact]
    public void LabelFullyShown_TooltipDoesNotOpen()
    {
        var (window, host, _) = Build(width: 300);
        try
        {
            Assert.True(LabelTip.LabelIsReadable(host));
            ToolTip.SetIsOpen(host, true);
            Dispatcher.UIThread.RunJobs();
            Assert.False(ToolTip.GetIsOpen(host));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void LabelHidden_TooltipOpens()
    {
        var (window, host, label) = Build(width: 300);
        try
        {
            label.IsVisible = false; // the sidebar collapsed to icons
            Dispatcher.UIThread.RunJobs();
            Assert.False(LabelTip.LabelIsReadable(host));
            ToolTip.SetIsOpen(host, true);
            Dispatcher.UIThread.RunJobs();
            Assert.True(ToolTip.GetIsOpen(host));
            ToolTip.SetIsOpen(host, false);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void LabelCutShort_TooltipOpens()
    {
        var (window, host, _) = Build(width: 40, text: "A playlist with a very long name that cannot fit");
        try
        {
            Assert.False(LabelTip.LabelIsReadable(host));
            ToolTip.SetIsOpen(host, true);
            Dispatcher.UIThread.RunJobs();
            Assert.True(ToolTip.GetIsOpen(host));
            ToolTip.SetIsOpen(host, false);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void WithoutTheSwitch_TooltipOpensAsBefore()
    {
        var (window, host, _) = Build(width: 300);
        try
        {
            LabelTip.SetOnlyWhenCut(host, false);
            ToolTip.SetIsOpen(host, true);
            Dispatcher.UIThread.RunJobs();
            Assert.True(ToolTip.GetIsOpen(host));
            ToolTip.SetIsOpen(host, false);
        }
        finally { window.Close(); }
    }
}
