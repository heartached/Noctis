using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Localization;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;
using ShapePath = Avalonia.Controls.Shapes.Path;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-18: the genre Rename / Merge Into pop-up has no Cancel + Merge (or Rename) buttons at
/// the bottom; a round check (Merge / Rename, grey until there is something to do) and a round X
/// (closes, nothing changes) sit at the top right of the header, as in Edit Info. The hint line
/// stays under the field or the list. Enter (in the name field) and Escape work as before.
/// </summary>
public class GenreRuleDialogButtons1218Tests
{
    private static readonly GenreChoiceRow[] Others = { new("Hip-Hop", 3), new("Rock", 1) };

    private static void Pump(int frames = 6)
    {
        for (var i = 0; i < frames; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static GenreRuleDialog Open(GenreRuleDialogViewModel vm)
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var win = new GenreRuleDialog(vm) { Width = 1100, Height = 820 };
        win.Show();
        Pump();
        return win;
    }

    private static Button Named(Window win, string name) =>
        win.GetVisualDescendants().OfType<Button>().Single(b => b.Name == name);

    /// <summary>The genre menu's Rename and Merge Into carry no dots in any language.</summary>
    [Fact]
    public void MenuRows_HaveNoEllipsis_InEveryLanguage()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "src", "Noctis.UI", "Localization"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var files = Directory.GetFiles(Path.Combine(dir!.FullName, "src", "Noctis.UI", "Localization"), "Strings*.resx");
        Assert.Equal(13, files.Length);
        foreach (var file in files)
        {
            var doc = System.Xml.Linq.XDocument.Load(file);
            foreach (var key in new[] { "Genres.Rename", "Genres.MergeInto" })
            {
                var value = doc.Root!.Elements("data").Single(d => (string?)d.Attribute("name") == key).Element("value")!.Value;
                Assert.False(value.Length == 0 || value.EndsWith("…") || value.EndsWith("..."), $"{Path.GetFileName(file)} {key}: \"{value}\"");
            }
        }
    }

    [AvaloniaTheory]
    [InlineData(GenreRuleDialogMode.Merge)]
    [InlineData(GenreRuleDialogMode.Rename)]
    public void NoFooterButtons_TheCheckAndTheXSitTopRight(GenreRuleDialogMode mode)
    {
        var vm = new GenreRuleDialogViewModel(mode, "Hip Hop", Others);
        var win = Open(vm);
        try
        {
            // The only buttons besides the genre rows are the round check and X.
            var buttons = win.GetVisualDescendants().OfType<Button>()
                .Where(b => b.IsEffectivelyVisible && !b.Classes.Contains("grd-row")).ToList();
            Assert.Equal(new[] { "ConfirmButton", "CloseButton" }, buttons.Select(b => b.Name));
            Assert.All(buttons, b => Assert.Contains("pill-round", b.Classes));
            Assert.Contains("pill-round-save", buttons[0].Classes);
            Assert.DoesNotContain(buttons, b => b.Content is string);

            var check = buttons[0];
            var x = buttons[1];
            Assert.Equal(Loc.T(mode == GenreRuleDialogMode.Merge ? "Genres.MergeButton" : "Genres.RenameButton"),
                AutomationProperties.GetName(check));
            Assert.Equal(Loc.T("Common.Close"), AutomationProperties.GetName(x));

            // Top right: X right of the check, both above the field and the hint line.
            var field = win.FindControl<TextBox>(mode == GenreRuleDialogMode.Merge ? "SearchBox" : "NameBox")!;
            var line = win.FindControl<TextBlock>("ConfirmLine")!;
            // Corners in window space (the card may still be scaling in from its open animation).
            Point At(Visual v) => v.TranslatePoint(default, win)!.Value;
            Point End(Visual v) => v.TranslatePoint(new Point(v.Bounds.Width, v.Bounds.Height), win)!.Value;
            Assert.True(At(x).X > End(check).X);
            Assert.True(Math.Abs(End(x).X - End(field).X) < 1.5, $"X ends at {End(x).X:0.#}, the field at {End(field).X:0.#}");
            Assert.True(End(check).Y < At(field).Y);
            Assert.True(At(line).Y > End(field).Y);
            Assert.True(line.IsEffectivelyVisible);
            Assert.Equal(vm.ConfirmText, line.Text);

            // The glyph's 16 px box sits in the middle of each disc, and hovered discs are not cut.
            foreach (var b in buttons)
            {
                var glyph = b.GetVisualDescendants().OfType<ShapePath>().Single();
                var bc = b.TranslatePoint(new Point(b.Bounds.Width / 2, b.Bounds.Height / 2), win)!.Value;
                var gc = glyph.TranslatePoint(new Point(glyph.Bounds.Width / 2, glyph.Bounds.Height / 2), win)!.Value;
                Assert.Equal(16, glyph.Bounds.Width);
                Assert.True(Math.Abs(bc.X - gc.X) < 0.01 && Math.Abs(bc.Y - gc.Y) < 0.01, $"{b.Name} glyph off centre");
            }
            RoundGlyphCentring1212Tests.AssertRoundButtonsHaveHoverRoom(win);
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public void Merge_TheCheckIsGreyUntilAGenreIsPicked_ThenMerges()
    {
        var vm = new GenreRuleDialogViewModel(GenreRuleDialogMode.Merge, "Hip Hop", Others);
        var closes = 0;
        vm.CloseRequested += (_, _) => closes++;
        var win = Open(vm);
        try
        {
            var check = Named(win, "ConfirmButton");
            Assert.False(check.IsEffectivelyEnabled);
            Assert.Equal(Loc.T("Genres.MergePick"), win.FindControl<TextBlock>("ConfirmLine")!.Text);
            check.Command!.Execute(null);
            Assert.Null(vm.Result);
            Assert.Equal(0, closes);

            var rows = win.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("grd-row")).ToList();
            rows[1].Command!.Execute(rows[1].CommandParameter);
            Pump();
            Assert.True(check.IsEffectivelyEnabled);
            Assert.Equal(Loc.T("Genres.MergeExplain", "Hip Hop", "Rock"), win.FindControl<TextBlock>("ConfirmLine")!.Text);
            check.Command!.Execute(null);
            Assert.Equal(("Rock", true), (vm.Result, vm.ResultIsMerge));
            Assert.Equal(1, closes);
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public void TheX_ClosesWithoutAnAnswer_EvenWithAGenrePicked()
    {
        var vm = new GenreRuleDialogViewModel(GenreRuleDialogMode.Merge, "Hip Hop", Others);
        var closes = 0;
        vm.CloseRequested += (_, _) => closes++;
        var win = Open(vm);
        try
        {
            vm.SelectCommand.Execute(Others[0]);
            Pump();
            var x = Named(win, "CloseButton");
            Assert.True(x.IsEffectivelyEnabled);
            x.Command!.Execute(null);
            Assert.Null(vm.Result);
            Assert.Equal(1, closes);
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public void Escape_Cancels()
    {
        var vm = new GenreRuleDialogViewModel(GenreRuleDialogMode.Merge, "Hip Hop", Others);
        var closes = 0;
        vm.CloseRequested += (_, _) => closes++;
        var win = Open(vm);
        try
        {
            vm.SelectCommand.Execute(Others[1]);
            Pump();
            win.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Pump();
            Assert.Null(vm.Result);
            Assert.Equal(1, closes);
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public void Rename_EnterInTheNameField_Confirms()
    {
        var vm = new GenreRuleDialogViewModel(GenreRuleDialogMode.Rename, "Hip Hop", Others);
        var closes = 0;
        vm.CloseRequested += (_, _) => closes++;
        var win = Open(vm);
        try
        {
            var box = win.FindControl<TextBox>("NameBox")!;
            Assert.False(Named(win, "ConfirmButton").IsEffectivelyEnabled); // the same name: nothing to do
            box.Focus();
            vm.NewName = "Rap";
            Pump();
            Assert.True(Named(win, "ConfirmButton").IsEffectivelyEnabled);
            win.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Pump();
            Assert.Equal(("Rap", false), (vm.Result, vm.ResultIsMerge));
            Assert.Equal(1, closes);
        }
        finally { win.Close(); }
    }
}
