using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-17: design B for the New / Edit Custom Theme pop-up. A wide live preview on top
/// (its heading is the theme's name), the three colours as one row of equal tiles (a large
/// bar that opens the picker, the name, the hint and an editable hex code), the name, Dark |
/// Light and Save along the bottom, a Reset link, the round X; one Save, no Cancel.
/// </summary>
public class ThemeEditorDesignB1217Tests
{
    private static Color ColorOf(IBrush? brush) => Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;

    // ── View model: the hex fields ──

    [Theory]
    [InlineData("#abc", "#AABBCC")]
    [InlineData("abc", "#AABBCC")]
    [InlineData("E74856", "#E74856")]
    [InlineData("#e74856", "#E74856")]
    [InlineData("  #E74856 ", "#E74856")]
    [InlineData("#FfF", "#FFFFFF")]
    [InlineData("#E7485", null)]
    [InlineData("#abcd", null)]
    [InlineData("#GGGGGG", null)]
    [InlineData("##abc", null)]
    [InlineData("#", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    [InlineData("#E74856FF", null)]
    public void NormalizeHex_TakesRgbAndRrggbb_WithOrWithoutHash_AnyCase(string? text, string? expected)
        => Assert.Equal(expected, ThemeEditorViewModel.NormalizeHex(text));

    [AvaloniaFact]
    public void TypingAValidHex_SetsTheColourAndThePreview_AndLeavesTheTypedText()
    {
        var vm = new ThemeEditorViewModel(null, Array.Empty<string>());

        vm.AccentHexText = "#ffe45c";

        Assert.Equal("#FFE45C", vm.AccentHex);
        Assert.Equal(Color.Parse("#FFE45C"), ColorOf(vm.PreviewAccent));
        Assert.False(vm.IsAccentHexInvalid);
        Assert.Equal("#ffe45c", vm.AccentHexText); // not rewritten under the caret

        vm.CommitHexText(ThemeEditorViewModel.Accent);
        Assert.Equal("#FFE45C", vm.AccentHexText);
    }

    [AvaloniaFact]
    public void TypingALightPageHex_MovesThePill_AndTheSecondColourFieldFollows()
    {
        var vm = new ThemeEditorViewModel(null, Array.Empty<string>());

        vm.MainHexText = "fff";

        Assert.Equal("#FFFFFF", vm.MainHex);
        Assert.False(vm.IsDarkMode);
        Assert.Equal(ThemeDerivation.LightSidebarDefault, vm.SidebarHex);
        Assert.Equal(ThemeDerivation.LightSidebarDefault, vm.SidebarHexText);
        Assert.False(ThemeDerivation.IsDarkSurface(ColorOf(vm.PreviewMain)));
    }

    [AvaloniaFact]
    public void InvalidText_KeepsTheColour_MarksTheField_AndSnapsBackOnCommit()
    {
        var vm = new ThemeEditorViewModel(null, Array.Empty<string>());
        var before = ColorOf(vm.PreviewMain);

        vm.MainHexText = "#12";

        Assert.True(vm.IsMainHexInvalid);
        Assert.Equal(ThemeDerivation.DarkMainDefault, vm.MainHex);
        Assert.Equal(before, ColorOf(vm.PreviewMain));

        vm.CommitHexText(ThemeEditorViewModel.Main);
        Assert.False(vm.IsMainHexInvalid);
        Assert.Equal(ThemeDerivation.DarkMainDefault, vm.MainHexText);
    }

    [AvaloniaFact]
    public void APickedColour_ShowsInItsHexField()
    {
        var vm = new ThemeEditorViewModel(null, Array.Empty<string>());
        vm.SidebarHexText = "zz"; // a half-typed field is replaced by a picked colour

        vm.SidebarHex = "#203040";

        Assert.Equal("#203040", vm.SidebarHexText);
        Assert.False(vm.IsSidebarHexInvalid);
    }

    [AvaloniaFact]
    public void AnEditedTheme_ShowsItsColoursInTheFields()
    {
        var vm = new ThemeEditorViewModel(new CustomThemeDefinition
        {
            Name = "Navy", MainBackgroundHex = "#0e1322", SidebarBackgroundHex = "#1A2238", AccentHex = "#4C8DFF",
        }, Array.Empty<string>());

        Assert.Equal("#0E1322", vm.MainHexText);
        Assert.Equal("#1A2238", vm.SidebarHexText);
        Assert.Equal("#4C8DFF", vm.AccentHexText);
    }

    // ── View model: Reset ──

    [AvaloniaFact]
    public void Reset_NewTheme_PutsBackTheChosenModesDefaults()
    {
        var vm = new ThemeEditorViewModel(null, Array.Empty<string>())
        {
            MainHex = "#0E1322", SidebarHex = "#1A2238", AccentHex = "#4C8DFF",
        };
        vm.ResetCommand.Execute(null);
        Assert.True(vm.IsDarkMode);
        Assert.Equal(ThemeDerivation.DarkMainDefault, vm.MainHex);
        Assert.Equal(ThemeDerivation.DarkSidebarDefault, vm.SidebarHex);
        Assert.Equal(ThemeEditorViewModel.DefaultAccentHex, vm.AccentHex);

        vm.SetBaseModeCommand.Execute("Light");
        vm.MainHex = "#FAF1E4";
        vm.SidebarHex = "#E6DDCF";
        vm.AccentHex = "#B4532A";
        vm.ResetCommand.Execute(null);

        Assert.False(vm.IsDarkMode);
        Assert.Equal(ThemeDerivation.LightMainDefault, vm.MainHex);
        Assert.Equal(ThemeDerivation.LightSidebarDefault, vm.SidebarHex);
        Assert.Equal(ThemeEditorViewModel.DefaultAccentHex, vm.AccentHex);
        Assert.Equal(ThemeDerivation.LightMainDefault, vm.MainHexText);
        Assert.Equal(Color.Parse(ThemeDerivation.LightMainDefault), ColorOf(vm.PreviewMain));
    }

    [AvaloniaFact]
    public void Reset_EditedTheme_PutsBackItsSavedColours_AndItsMode()
    {
        var saved = new CustomThemeDefinition
        {
            Name = "Navy", BaseMode = "Dark", MainBackgroundHex = "#0E1322", SidebarBackgroundHex = "#1A2238", AccentHex = "#4C8DFF",
        };
        var vm = new ThemeEditorViewModel(saved, Array.Empty<string>()) { AccentHex = "#FFE45C" };
        vm.SetBaseModeCommand.Execute("Light");
        vm.MainHexText = "#FAF1E4";

        vm.ResetCommand.Execute(null);

        Assert.True(vm.IsDarkMode);
        Assert.Equal("#0E1322", vm.MainHex);
        Assert.Equal("#1A2238", vm.SidebarHex);
        Assert.Equal("#4C8DFF", vm.AccentHex);
        Assert.Equal("#4C8DFF", vm.AccentHexText);
        Assert.Equal(Color.Parse("#0E1322"), ColorOf(vm.PreviewMain));
        Assert.Equal("Dark", Save(vm).BaseMode);
    }

    // ── View model: the preview's heading ──

    [AvaloniaFact]
    public void PreviewTitle_IsTheName_OrThePlaceholderWhenEmpty()
    {
        var vm = new ThemeEditorViewModel(null, Array.Empty<string>());
        Assert.Equal(Loc.T("ThemeEditor.MyTheme"), vm.PreviewTitle);

        var raised = false;
        vm.PropertyChanged += (_, e) => raised |= e.PropertyName == nameof(ThemeEditorViewModel.PreviewTitle);
        vm.Name = "  Night Drive ";

        Assert.True(raised);
        Assert.Equal("Night Drive", vm.PreviewTitle);
    }

    private static CustomThemeDefinition Save(ThemeEditorViewModel vm)
    {
        CustomThemeDefinition? saved = null;
        vm.Saved += d => saved = d;
        vm.SaveCommand.Execute(null);
        return Assert.IsType<CustomThemeDefinition>(saved);
    }

    // ── The dialog ──

    private static void EnsureAppStyles()
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var app = Application.Current!;
        if (!app.Resources.TryGetResource("ErrorTextBrush", ThemeVariant.Dark, out _))
            app.Resources.MergedDictionaries.Add(new Avalonia.Markup.Xaml.Styling.ResourceInclude(new Uri("avares://Noctis/"))
                { Source = new Uri("avares://Noctis.UI/Assets/StatusBrushes.axaml") });
    }

    private static void Pump(int ms = 120)
    {
        var end = Environment.TickCount64 + ms;
        do
        {
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
        } while (Environment.TickCount64 < end);
    }

    private static ThemeEditorDialog Open(ThemeEditorViewModel vm, double w = 1280, double h = 860)
    {
        EnsureAppStyles();
        var dialog = new ThemeEditorDialog(vm) { Width = w, Height = h };
        dialog.Show();
        Pump();
        return dialog;
    }

    private static Rect BoundsIn(Visual v, Visual root)
        => new(v.TranslatePoint(default, root)!.Value, v.Bounds.Size);

    [AvaloniaFact]
    public void Layout_PreviewOnTop_ThreeEqualTilesInOneRow_BottomRowInOrder_OneSaveOneX()
    {
        var vm = new ThemeEditorViewModel(null, Array.Empty<string>());
        var dialog = Open(vm);
        try
        {
            // Measured in the card's own space: the host's open animation scales the card.
            var card = dialog.FindControl<Grid>("EditorCard")!;
            Assert.Equal(960, card.Bounds.Width, 0.5);
            Assert.Equal(660, card.Bounds.Height, 0.5);

            var preview = BoundsIn(dialog.FindControl<Border>("PreviewCard")!, card);
            var tiles = dialog.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("color-tile"))
                .Select(t => BoundsIn(t, card)).OrderBy(r => r.X).ToList();
            Assert.Equal(3, tiles.Count);
            Assert.All(tiles, t => Assert.True(t.Top > preview.Bottom, $"tile at {t.Top} is not under the preview ({preview.Bottom})"));
            Assert.All(tiles, t => Assert.Equal(tiles[0].Top, t.Top, 0.5));
            Assert.All(tiles, t => Assert.Equal(tiles[0].Width, t.Width, 1.0));
            // The preview is wide: as wide as the three tiles together.
            Assert.True(Math.Abs(tiles[2].Right - tiles[0].Left - preview.Width) <= 1.0,
                $"tiles {string.Join(" ", tiles)} preview {preview}");
            Assert.True(preview.Height >= ThemeEditorDialog.PreviewMinHeight, $"preview {preview.Height}");

            // Each tile: its bar is the picker (it spans the tile), and a hex field.
            foreach (var tile in dialog.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("color-tile")))
            {
                var picker = Assert.Single(tile.GetVisualDescendants().OfType<ColorPickerFlyout>());
                Assert.True(picker.Bounds.Width > tile.Bounds.Width - 20, $"bar {picker.Bounds.Width} of {tile.Bounds.Width}");
                Assert.Single(tile.GetVisualDescendants().OfType<TextBox>(), b => b.Classes.Contains("hex-field"));
            }

            // Bottom row, left to right: Name, its box, Base mode, Dark, Light, Save; under the tiles.
            var name = dialog.FindControl<TextBox>("NameTextBox")!;
            var dark = dialog.FindControl<Button>("DarkModeButton")!;
            var light = dialog.FindControl<Button>("LightModeButton")!;
            var save = dialog.FindControl<Button>("SaveButton")!;
            var footer = dialog.FindControl<Grid>("FooterRow")!;
            var labels = footer.Children.OfType<TextBlock>().ToList();
            var order = new Visual[] { labels[0], name, labels[1], dark, light, save }.Select(v => BoundsIn(v, card)).ToList();
            for (var i = 1; i < order.Count; i++) Assert.True(order[i].Left > order[i - 1].Left, $"item {i} is not right of item {i - 1}");
            Assert.All(order, r => Assert.True(r.Top > tiles[0].Bottom));
            Assert.Equal(Loc.T("ThemeEditor.Name"), labels[0].Text);
            Assert.Equal(Loc.T("ThemeEditor.BaseMode"), labels[1].Text);

            // One Save, one X, no Cancel.
            var buttons = dialog.GetVisualDescendants().OfType<Button>().ToList();
            Assert.Single(buttons, b => ReferenceEquals(b.Command, vm.SaveCommand));
            Assert.Single(buttons, b => ReferenceEquals(b.Command, vm.CancelCommand));
            var x = dialog.FindControl<Button>("CloseButton")!;
            Assert.Contains("pill-round", x.Classes);
            Assert.True(BoundsIn(x, card).Left > tiles[2].Left && BoundsIn(x, card).Bottom < preview.Top, "the X sits at the top right");
            Assert.DoesNotContain(buttons, b => b.Content is string s && s == Loc.T("Common.Cancel"));
            Assert.Equal(Loc.T("ThemeEditor.Reset"), dialog.FindControl<Button>("ResetButton")!.Content);

            // The preview's heading is the theme's name.
            Assert.Equal(Loc.T("ThemeEditor.MyTheme"), dialog.FindControl<TextBlock>("PreviewTitleText")!.Text);
            vm.Name = "Night Drive";
            Pump(30);
            Assert.Equal("Night Drive", dialog.FindControl<TextBlock>("PreviewTitleText")!.Text);
            RoundGlyphCentring1212Tests.AssertRoundButtonsHaveHoverRoom(dialog);
        }
        finally { dialog.Close(); }
    }

    /// <summary>The app's least window (MainWindow MinWidth 780 x MinHeight 500): the card
    /// shrinks to the room, Save stays on screen, and the middle scrolls.</summary>
    [AvaloniaFact]
    public void AtTheAppsMinimumWindow_TheCardFits_AndTheMiddleScrolls()
    {
        var vm = new ThemeEditorViewModel(null, Array.Empty<string>());
        var dialog = Open(vm, 780, 500);
        try
        {
            var editor = dialog.FindControl<Grid>("EditorCard")!;
            var card = new Rect(editor.Bounds.Size);
            Assert.True(card.Width <= 780 - 40 && card.Height <= 500 - 40, $"card {card}");
            foreach (var n in new[] { "SaveButton", "CloseButton", "DarkModeButton", "LightModeButton" })
            {
                var b = BoundsIn(dialog.FindControl<Button>(n)!, editor);
                Assert.True(b.Left >= card.Left && b.Right <= card.Right && b.Top >= card.Top && b.Bottom <= card.Bottom, $"{n} {b} outside {card}");
            }
            var name = BoundsIn(dialog.FindControl<TextBox>("NameTextBox")!, editor);
            Assert.True(name.Width >= 120, $"name box {name.Width}");

            var scroll = dialog.FindControl<ScrollViewer>("BodyScroll")!;
            Assert.True(scroll.Extent.Height > scroll.Viewport.Height + 1, $"extent {scroll.Extent.Height} viewport {scroll.Viewport.Height}");
            Assert.True(dialog.FindControl<Border>("PreviewCard")!.Bounds.Height >= ThemeEditorDialog.PreviewMinHeight - 0.5);
            // Scrolled to the end, the tiles are all there.
            scroll.Offset = new Vector(0, scroll.Extent.Height);
            Pump(30);
            var tiles = dialog.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("color-tile")).ToList();
            Assert.Equal(3, tiles.Count);
            var view = BoundsIn(scroll, editor);
            Assert.All(tiles, t => Assert.True(BoundsIn(t, editor).Bottom <= view.Bottom + 0.5, $"tile cut at {BoundsIn(t, editor).Bottom} vs {view.Bottom}"));
        }
        finally { dialog.Close(); }
    }

    private static TextBox HexBox(Window dialog, string name) => dialog.FindControl<TextBox>(name)!;

    private static void TypeInto(Window dialog, TextBox box, string text)
    {
        box.Focus();
        Pump(20);
        box.SelectAll();
        dialog.KeyTextInput(text);
        Pump(20);
    }

    [AvaloniaFact]
    public void TheHexField_IsEditable_ValidUpdatesLive_InvalidShowsAndSnapsBack()
    {
        var vm = new ThemeEditorViewModel(null, Array.Empty<string>());
        var dialog = Open(vm);
        try
        {
            var accent = HexBox(dialog, "AccentHexBox");
            Assert.Equal(ThemeEditorViewModel.DefaultAccentHex, accent.Text);

            TypeInto(dialog, accent, "ffe45c");
            Assert.Equal("#FFE45C", vm.AccentHex);
            Assert.Equal(Color.Parse("#FFE45C"), ColorOf(vm.PreviewAccent));
            Assert.DoesNotContain("invalid", accent.Classes);

            TypeInto(dialog, accent, "#zz");
            Assert.Equal("#FFE45C", vm.AccentHex);
            Assert.Contains("invalid", accent.Classes);

            // Leaving the field snaps it back to the colour.
            dialog.FindControl<TextBox>("NameTextBox")!.Focus();
            Pump(20);
            Assert.Equal("#FFE45C", accent.Text);
            Assert.DoesNotContain("invalid", accent.Classes);

            // Enter in a hex field applies it and does not save.
            var saved = false;
            vm.Saved += _ => saved = true;
            var main = HexBox(dialog, "MainHexBox");
            TypeInto(dialog, main, "#FAF1E4");
            dialog.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Pump(20);
            Assert.False(saved);
            Assert.Equal("#FAF1E4", main.Text);
            Assert.False(vm.IsDarkMode);
            Assert.Contains("active", dialog.FindControl<Button>("LightModeButton")!.Classes);
        }
        finally { dialog.Close(); }
    }

    [AvaloniaFact]
    public async Task TheHexField_TakesAPaste()
    {
        var vm = new ThemeEditorViewModel(null, Array.Empty<string>());
        var dialog = Open(vm);
        try
        {
            var side = HexBox(dialog, "SidebarHexBox");
            side.Focus();
            side.SelectAll();
            await dialog.Clipboard!.SetTextAsync("  #203040 ");
            side.Paste();
            for (var i = 0; i < 20 && vm.SidebarHex != "#203040"; i++) { Pump(10); await Task.Delay(10); }
            Assert.Equal("#203040", vm.SidebarHex);
        }
        finally { dialog.Close(); }
    }

    private static void Click(Window dialog, Visual target)
    {
        Pump(400); // past the open animation, so the point lands where it is drawn
        var at = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), dialog)!.Value;
        dialog.MouseDown(at, MouseButton.Left);
        dialog.MouseUp(at, MouseButton.Left);
        Pump(40);
    }

    // Was AColourRow_OpensItsPicker (ThemeEditorBaseModeTests): the rows became tiles in design B.
    [AvaloniaFact]
    public void AColourTile_OpensItsPicker_ButItsHexFieldDoesNot()
    {
        var dialog = Open(new ThemeEditorViewModel(null, Array.Empty<string>()));
        try
        {
            var tiles = dialog.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("color-tile")).ToList();
            var picker = Assert.Single(tiles[1].GetVisualDescendants().OfType<ColorPickerFlyout>());
            var hex = tiles[1].GetVisualDescendants().OfType<TextBox>().Single();

            Click(dialog, hex);
            Assert.False(picker.IsOpen);

            // The tile's name / hint, away from the bar and the field.
            var hint = tiles[1].GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == Loc.T("ThemeEditor.MenusAndCardsHint"));
            Click(dialog, hint);
            Assert.True(picker.IsOpen);
        }
        finally { dialog.Close(); }
    }

    [AvaloniaFact]
    public void Enter_SavesWhenValid_Escape_Closes()
    {
        var vm = new ThemeEditorViewModel(null, new[] { "Night Drive" });
        var dialog = Open(vm);
        try
        {
            var saved = 0;
            var cancelled = 0;
            vm.Saved += _ => saved++;
            vm.Cancelled += () => cancelled++;
            var name = dialog.FindControl<TextBox>("NameTextBox")!;
            name.Focus();
            Pump(20);

            dialog.KeyTextInput("Night Drive");
            Pump(20);
            Assert.True(dialog.FindControl<TextBlock>("DuplicateNameText")!.IsVisible);
            Assert.False(dialog.FindControl<Button>("SaveButton")!.IsEffectivelyEnabled);
            dialog.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Pump(20);
            Assert.Equal(0, saved);

            dialog.KeyTextInput(" 2");
            Pump(20);
            dialog.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Pump(20);
            Assert.Equal(1, saved);

            dialog.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Pump(20);
            Assert.Equal(1, cancelled);
        }
        finally { dialog.Close(); }
    }

    /// <summary>NOCTIS_TEST_SKIA=1: PNGs of the dialog for the lead to hold against the mockup
    /// (G:/NoctisWT/scripts-1217e-theme, or NOCTIS_THEME_EDITOR_SHOTS_DIR).</summary>
    [AvaloniaFact]
    public void Shots_SavePngs()
    {
        if (!HeadlessTestApp.RealRendering) return;
        var dir = Environment.GetEnvironmentVariable("NOCTIS_THEME_EDITOR_SHOTS_DIR") ?? "G:/NoctisWT/scripts-1217e-theme";
        if (!Directory.Exists(Path.GetPathRoot(dir))) return;
        Directory.CreateDirectory(dir);
        EnsureAppStyles();

        var scenes = new (string Name, bool Light, double W, double H, string Lang, bool Edit, bool Dup)[]
        {
            ("b-dark", false, 1280, 860, "en", false, false),
            ("b-light", true, 1280, 860, "en", false, false),
            ("b-dark-dup-invalid", false, 1280, 860, "en", false, true),
            ("b-dark-edit", false, 1280, 860, "en", true, false),
            ("b-min-780x500", false, 780, 500, "en", false, false),
            ("b-de", false, 1280, 860, "de", false, false),
            ("b-fa", false, 1280, 860, "fa", false, false),
            ("b-de-min", false, 780, 500, "de", false, false),
        };
        try
        {
            foreach (var s in scenes)
            {
                Loc.Instance.SetCulture(s.Lang);
                var variant = s.Light ? ThemeVariant.Light : ThemeVariant.Dark;
                AccentTestHarness.WithAccent("#E74856", variant, () =>
                {
                    var existing = s.Edit
                        ? new CustomThemeDefinition { Name = "Navy", MainBackgroundHex = "#0E1322", SidebarBackgroundHex = "#1A2238", AccentHex = "#4C8DFF" }
                        : null;
                    var vm = new ThemeEditorViewModel(existing, new[] { "Sunset" });
                    if (s.Light) vm.SetBaseModeCommand.Execute("Light");
                    var dialog = new ThemeEditorDialog(vm) { Width = s.W, Height = s.H, RequestedThemeVariant = variant };
                    dialog.Show();
                    try
                    {
                        Pump(400);
                        if (s.Dup)
                        {
                            vm.Name = "Sunset";
                            dialog.FindControl<TextBox>("AccentHexBox")!.Focus();
                            vm.AccentHexText = "#E748";
                        }
                        Pump(600);
                        dialog.CaptureRenderedFrame()!.Save(Path.Combine(dir, s.Name + ".png"));
                    }
                    finally { dialog.Close(); }
                });
            }
        }
        finally { Loc.Instance.SetCulture("en"); }
    }
}
