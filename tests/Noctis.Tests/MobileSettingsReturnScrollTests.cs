using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Noctis.Mobile.ViewModels;
using Noctis.Mobile.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Phone bug 9 (S23, 12-14): Settings scrolled so the Theme row sat half under the header; Theme,
/// then Back, and Settings came back 61 px (about 20 dp) lower, the Theme row now wholly in view.
/// A row wholly in view, or Settings at its top, came back pixel-identical. The top level must
/// come back exactly where it was left, whatever row was tapped.
/// </summary>
public class MobileSettingsReturnScrollTests
{
    [AvaloniaFact]
    public async Task BackFromASubPage_TappedOnAHalfHiddenRow_LeavesTheScrollWhereItWas()
    {
        using var rig = MobileFixtures.MakeRig();
        var window = MobileFixtures.Mount(rig.Shell, out var view);
        try
        {
            rig.Shell.OpenSettingsCommand.Execute(null);
            var vm = (SettingsPageViewModel)rig.Shell.CurrentPage!;
            await vm.Loaded;
            MobileFixtures.Land(window);

            var settings = MobileFixtures.Find<SettingsPage>(view);
            var scroll = MobileFixtures.Named<ScrollViewer>(settings, "MainScroll");
            var row = MobileFixtures.Named<Button>(settings, "ThemeRow");
            // Scroll so the Theme row's top third is under the header (clipped by the pane).
            var rowTop = row.TranslatePoint(default, scroll)!.Value.Y + scroll.Offset.Y;
            scroll.Offset = new Vector(0, rowTop + row.Bounds.Height / 3);
            window.UpdateLayout();
            var before = scroll.Offset;
            Assert.True(row.TranslatePoint(default, scroll)!.Value.Y < 0, "the row starts above the viewport");

            // A real tap on the row's visible part.
            var tap = row.TranslatePoint(new Point(row.Bounds.Width / 2, row.Bounds.Height * 0.8), window)!.Value;
            // (The headless mouse focuses the row on press, Android's touch on release, Avalonia
            // FocusManager.CanPointerFocus; either way before the push, and the old ScrollViewer
            // rule scrolled it fully into view: 246.3 → 229 here.)
            window.MouseDown(tap, MouseButton.Left);
            window.MouseUp(tap, MouseButton.Left);
            Assert.True(row.IsFocused);
            Assert.Equal(before, scroll.Offset);
            MobileFixtures.Land(window);
            Assert.Equal(SettingsPane.Theme, vm.Pane);

            // The system Back.
            Assert.True(rig.Shell.TryHandleBackKey());
            MobileFixtures.Land(window);
            await Task.Delay(50);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.Equal(SettingsPane.Main, vm.Pane);
            Assert.Equal(before, scroll.Offset);
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>The S23's first Escape (adb keyevent 111) on Settings › Theme did nothing: the
    /// tapped row slid away hidden with its pane, nothing was focused, and the key was raised on
    /// the TopLevel alone, outside the shell's handler. One Escape goes back now.</summary>
    [AvaloniaFact]
    public async Task Escape_WithNothingFocused_GoesBackFromASubPage()
    {
        using var rig = MobileFixtures.MakeRig();
        var window = MobileFixtures.Mount(rig.Shell, out var view);
        try
        {
            rig.Shell.OpenSettingsCommand.Execute(null);
            var vm = (SettingsPageViewModel)rig.Shell.CurrentPage!;
            await vm.Loaded;
            MobileFixtures.Land(window);
            var row = MobileFixtures.Named<Button>(MobileFixtures.Find<SettingsPage>(view), "ThemeRow");
            var tap = row.TranslatePoint(new Point(row.Bounds.Width / 2, row.Bounds.Height / 2), window)!.Value;
            window.MouseDown(tap, MouseButton.Left);
            window.MouseUp(tap, MouseButton.Left);
            MobileFixtures.Land(window);
            Assert.Equal(SettingsPane.Theme, vm.Pane);
            Assert.Null(window.FocusManager!.GetFocusedElement());

            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            MobileFixtures.Land(window);
            Assert.Equal(SettingsPane.Main, vm.Pane);
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>A hardware keyboard's Tab still brings the focused row into view.</summary>
    [AvaloniaFact]
    public async Task KeyboardFocus_StillScrollsTheRowIntoView()
    {
        using var rig = MobileFixtures.MakeRig();
        var window = MobileFixtures.Mount(rig.Shell, out var view);
        try
        {
            rig.Shell.OpenSettingsCommand.Execute(null);
            await ((SettingsPageViewModel)rig.Shell.CurrentPage!).Loaded;
            MobileFixtures.Land(window);
            var settings = MobileFixtures.Find<SettingsPage>(view);
            var scroll = MobileFixtures.Named<ScrollViewer>(settings, "MainScroll");
            var row = MobileFixtures.Named<Button>(settings, "ThemeRow");
            var rowTop = row.TranslatePoint(default, scroll)!.Value.Y + scroll.Offset.Y;
            scroll.Offset = new Vector(0, rowTop + row.Bounds.Height / 3);
            window.UpdateLayout();

            row.Focus(NavigationMethod.Tab);
            window.UpdateLayout();
            Assert.Equal(0, row.TranslatePoint(default, scroll)!.Value.Y, 1);
        }
        finally
        {
            window.Close();
        }
    }
}
