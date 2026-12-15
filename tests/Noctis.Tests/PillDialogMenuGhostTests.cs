using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using Noctis.Controls;
using Noctis.Helpers;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Lead 12-01 b (live, Debug): island ⋯ ▸ Lyrics Background Video ▸ Music Video from YouTube
/// showed the menu and its submenu, blurred and dimmed, in the dialog's backdrop for the
/// dialog's whole life. The main window's menus open in its overlay layer (11-06, 97ce15ab),
/// which the owner snapshot includes, and the menu item opens the dialog before its menu has
/// closed (the close also plays a short fade). The snapshot now waits for those menus to go.
/// </summary>
public class PillDialogMenuGhostTests
{
    private static void EnsureAppStyles()
    {
        var app = Application.Current!;
        if (app.Resources.TryGetResource("HeartFillIcon", null, out _)) return;
        app.Resources["InterSemiBold"] = FontFamily.Default;
        app.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
        app.Styles.Add(new StyleInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Styles.axaml") });
    }

    private static bool PumpUntil(Func<bool> condition, int budgetMs = 3000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < budgetMs)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            if (condition()) return true;
            var frame = new DispatcherFrame();
            using (DispatcherTimer.RunOnce(() => frame.Continue = false, TimeSpan.FromMilliseconds(5), DispatcherPriority.Send))
                Dispatcher.UIThread.PushFrame(frame);
        }
        Dispatcher.UIThread.RunJobs();
        return condition();
    }

    /// <summary>Pop-up hosts drawn inside the window itself (what its snapshot includes).</summary>
    private static int OverlayPopups(TopLevel top) => top.GetVisualDescendants().OfType<OverlayPopupHost>().Count();

    /// <summary>The menu item's command opens a pill dialog over the owner, as the app's do.</summary>
    private static Window OpenDialog(Window owner)
    {
        var dialog = new Window
        {
            Width = owner.Width, Height = owner.Height,
            Content = new PillDialogHost { Content = new TextBlock { Text = "dialog" } },
        };
        dialog.Show(owner);
        return dialog;
    }

    [AvaloniaTheory]
    [InlineData(false)] // a MenuFlyout's own item
    [InlineData(true)]  // an item of its submenu (the lead's case)
    public void SnapshotOfTheOwner_HoldsNoMenu_ThatOpenedTheDialog(bool submenu)
    {
        EnsureAppStyles();
        var popupsAtCapture = new List<int>();
        var captureBefore = PillDialogHost.CaptureOwnerForTests;
        PillDialogHost.CaptureOwnerForTests = top =>
        {
            popupsAtCapture.Add(OverlayPopups(top));
            return Task.FromResult<WriteableBitmap?>(null);
        };
        var radiusBefore = BackdropSnapshot.BlurRadius;
        BackdropSnapshot.BlurRadius = BackdropSnapshot.DefaultBlurRadius;

        var button = new Button { Content = "…", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top };
        var owner = new Window { Width = 900, Height = 700, Content = button };
        GlassMenus.SetHost(owner, true); // the main window: menus open in its overlay layer
        Window? dialog = null;
        var open = new RelayCommand(() => dialog = OpenDialog(owner));
        var leaf = new MenuItem { Header = "Music Video from YouTube", Command = open };
        var flyout = new MenuFlyout();
        MenuOpenAnimation.SetEnableFlyoutClose(flyout, true); // the app's close fade
        MenuItem? parent = null;
        if (submenu)
        {
            parent = new MenuItem { Header = "Lyrics Background Video" };
            parent.Items.Add(leaf);
            flyout.Items.Add(parent);
        }
        else flyout.Items.Add(leaf);
        button.Flyout = flyout;
        try
        {
            owner.Show();
            PumpUntil(() => false, 50);
            flyout.ShowAt(button);
            Assert.True(PumpUntil(() => leaf.IsEffectivelyVisible || parent?.IsEffectivelyVisible == true));
            if (parent != null)
            {
                parent.IsSubMenuOpen = true;
                Assert.True(PumpUntil(() => leaf.IsEffectivelyVisible));
            }
            Assert.True(OverlayPopups(owner) >= 1, "the menu is not drawn in the owner window");

            var at = leaf.TranslatePoint(new Point(leaf.Bounds.Width / 2, leaf.Bounds.Height / 2), owner)!.Value;
            owner.MouseMove(at);
            owner.MouseDown(at, MouseButton.Left);
            owner.MouseUp(at, MouseButton.Left);
            Assert.True(PumpUntil(() => popupsAtCapture.Count > 0, 3000), "no snapshot was taken");
            Assert.NotNull(dialog);
            Assert.Equal(0, popupsAtCapture[0]);
        }
        finally
        {
            PillDialogHost.CaptureOwnerForTests = captureBefore;
            BackdropSnapshot.BlurRadius = radiusBefore;
            dialog?.Close();
            flyout.Hide();
            PumpUntil(() => OverlayPopups(owner) == 0, 1000);
            owner.Close();
        }
    }

    /// <summary>A dialog opened with no menu up captures at once, as before; with Background
    /// Blur off nothing is captured and nothing waits.</summary>
    [AvaloniaFact]
    public void NoMenu_CapturesAtOnce_BlurOff_CapturesNothing()
    {
        EnsureAppStyles();
        var captures = 0;
        var captureBefore = PillDialogHost.CaptureOwnerForTests;
        PillDialogHost.CaptureOwnerForTests = _ => { captures++; return Task.FromResult<WriteableBitmap?>(null); };
        var radiusBefore = BackdropSnapshot.BlurRadius;
        var owner = new Window { Width = 900, Height = 700, Content = new Button { Content = "open" } };
        GlassMenus.SetHost(owner, true);
        try
        {
            owner.Show();
            BackdropSnapshot.BlurRadius = BackdropSnapshot.DefaultBlurRadius;
            var dialog = OpenDialog(owner);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(1, captures); // same turn as the open: no wait added
            dialog.Close();

            BackdropSnapshot.BlurRadius = 0;
            var dimOnly = OpenDialog(owner);
            var host = (PillDialogHost)dimOnly.Content!;
            Assert.True(PumpUntil(() => host.IsOpenStarted, 1000));
            Assert.Equal(1, captures);
            dimOnly.Close();
        }
        finally
        {
            PillDialogHost.CaptureOwnerForTests = captureBefore;
            BackdropSnapshot.BlurRadius = radiusBefore;
            owner.Close();
        }
    }
}
