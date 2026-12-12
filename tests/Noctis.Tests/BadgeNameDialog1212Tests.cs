using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Localization;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-12: "New badge" is the rounded pill pop-up every other one is (PillDialogHost: the
/// blurred app behind and the shared open/close animation), with the header's round check
/// (Add, grey until there is a name) and X, and Edit Info's filled pill field instead of the
/// white-outlined box. The menu row reads "New badge", without "…".
/// </summary>
public class BadgeNameDialog1212Tests
{
    private static void Pump(int n = 20)
    {
        for (var i = 0; i < n; i++)
        {
            Dispatcher.UIThread.RunJobs();
            Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Thread.Sleep(5);
        }
    }

    [AvaloniaFact]
    public void NewBadge_IsAPillPopUp_WithTheRoundCheckAndX_AndAFilledField()
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        Assert.Equal("New badge", Loc.T("Menu.NewBadge"));
        var win = new BadgeNameDialog { Width = 1000, Height = 700 };
        win.Show();
        try
        {
            Pump();
            var host = win.GetVisualDescendants().OfType<PillDialogHost>().Single();
            Assert.True(host.BlurBackdrop);
            var name = win.FindControl<TextBox>("NameTextBox")!;
            Assert.Contains("pill-field", name.Classes);
            Assert.DoesNotContain("crisp-input", name.Classes);
            var add = win.FindControl<Button>("AddButton")!;
            var close = win.FindControl<Button>("CloseButton")!;
            Assert.Contains("pill-round", add.Classes);
            Assert.Contains("pill-round", close.Classes);
            Assert.False(add.IsEnabled);
            RoundGlyphCentring1212Tests.AssertRoundButtonsHaveHoverRoom(win);
            if (HeadlessTestApp.RealRendering && Environment.GetEnvironmentVariable("NOCTIS_HERO_SHOTS_DIR") is { Length: > 0 } dir)
                win.CaptureRenderedFrame()!.Save(System.IO.Path.Combine(dir, "BadgeNameDialog.png"));

            name.Text = "  Banger  ";
            Pump(2);
            Assert.True(add.IsEnabled);
            add.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("Banger", win.Result);
        }
        finally { win.Close(); Pump(); }
    }
}
