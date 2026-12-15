using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-01: "the light base mode doesnt seem to work when i click on it". The Light pill
/// only flipped a flag: the three colours stayed the dark defaults, so the preview stayed dark,
/// and a theme saved that way ran Fluent's Light variant (black text) on a #121212 page. The
/// base mode now belongs to the page colour: the pills switch to that mode's own colours, a
/// picked page colour moves the pill, and a derived theme takes its variant from the page.
/// </summary>
public class ThemeEditorBaseModeTests
{
    private static Color ColorOf(IBrush? brush) => Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;

    private static CustomThemeDefinition Save(ThemeEditorViewModel vm)
    {
        CustomThemeDefinition? saved = null;
        vm.Saved += d => saved = d;
        Assert.True(vm.SaveCommand.CanExecute(null));
        vm.SaveCommand.Execute(null);
        return Assert.IsType<CustomThemeDefinition>(saved);
    }

    [AvaloniaTheory]
    [InlineData("Light", "#121212", "Dark")]   // what the Light pill used to save
    [InlineData("Dark", "#FAFAFA", "Light")]
    [InlineData("Light", "#FAF1E4", "Light")]
    [InlineData("Dark", "#0E1322", "Dark")]
    public void DerivedTheme_TakesItsVariantFromThePage_NotTheStoredMode(string storedMode, string main, string variant)
    {
        var dict = ThemeDerivation.Derive(new CustomThemeDefinition
        {
            BaseMode = storedMode, MainBackgroundHex = main, SidebarBackgroundHex = main, AccentHex = "#E74856",
        });

        Assert.Equal(variant, dict["__BaseVariant"]);
        // The surface ramp follows the same polarity: white veils on a dark page, black on a light one.
        var stripe = ColorOf((IBrush)dict["TrackListStripeBrush"]);
        Assert.Equal(variant == "Dark" ? Colors.White.R : Colors.Black.R, stripe.R);
    }

    [AvaloniaFact]
    public void LightPill_SwitchesToTheLightColours_AndThePreviewTurnsLight()
    {
        var vm = new ThemeEditorViewModel(null, Array.Empty<string>());
        Assert.True(vm.IsDarkMode);

        vm.SetBaseModeCommand.Execute("Light");

        Assert.False(vm.IsDarkMode);
        Assert.Equal(ThemeDerivation.LightMainDefault, vm.MainHex);
        Assert.Equal(ThemeDerivation.LightSidebarDefault, vm.SidebarHex);
        Assert.False(ThemeDerivation.IsDarkSurface(ColorOf(vm.PreviewMain)));
        // Dark text on the light page.
        Assert.True(ThemeDerivation.ContrastRatio(ColorOf(vm.PreviewMain), ColorOf(vm.PreviewPrimaryText)) >= 4.5);

        var saved = Save(vm);
        Assert.Equal("Light", saved.BaseMode);
        Assert.Equal(ThemeDerivation.LightMainDefault, saved.MainBackgroundHex);
    }

    [AvaloniaFact]
    public void EachMode_KeepsItsOwnColours_AcrossPillSwitches()
    {
        var vm = new ThemeEditorViewModel(null, Array.Empty<string>())
        {
            MainHex = "#0E1322", SidebarHex = "#1A2238", AccentHex = "#7C8CFF",
        };

        vm.SetBaseModeCommand.Execute("Light");
        vm.MainHex = "#FAF1E4";
        vm.SetBaseModeCommand.Execute("Dark");

        Assert.Equal("#0E1322", vm.MainHex);
        Assert.Equal("#1A2238", vm.SidebarHex);
        Assert.Equal("#7C8CFF", vm.AccentHex); // the accent is not part of the mode

        vm.SetBaseModeCommand.Execute("Light");
        Assert.Equal("#FAF1E4", vm.MainHex);

        // The active pill again changes nothing.
        vm.SetBaseModeCommand.Execute("Light");
        Assert.Equal("#FAF1E4", vm.MainHex);
        Assert.False(vm.IsDarkMode);
    }

    [AvaloniaFact]
    public void PickingALightPageColour_MovesThePillToLight()
    {
        var vm = new ThemeEditorViewModel(null, Array.Empty<string>());

        vm.MainHex = "#FAF1E4";

        Assert.False(vm.IsDarkMode);
        // The untouched second colour would be a black card on the cream page: it follows.
        Assert.Equal(ThemeDerivation.LightSidebarDefault, vm.SidebarHex);
        Assert.Equal("Light", Save(vm).BaseMode);
    }

    [AvaloniaFact]
    public void PickingAPageColour_LeavesASecondColourTheUserChose()
    {
        var vm = new ThemeEditorViewModel(null, Array.Empty<string>()) { SidebarHex = "#203040" };

        vm.MainHex = "#FAF1E4";

        Assert.Equal("#203040", vm.SidebarHex);
    }

    [AvaloniaFact]
    public void AThemeSavedLightOnADarkPage_OpensAsDark()
    {
        var broken = new CustomThemeDefinition
        {
            Name = "Old", BaseMode = "Light", MainBackgroundHex = "#121212", SidebarBackgroundHex = "#1C1C1C",
        };

        var vm = new ThemeEditorViewModel(broken, Array.Empty<string>());

        Assert.True(vm.IsDarkMode);
        Assert.Equal("Dark", Save(vm).BaseMode);
    }

    [AvaloniaFact]
    public void AnEmptyName_SavesUnderTheShownDefault_MadeUnique()
    {
        var shown = Noctis.Localization.Loc.T("ThemeEditor.MyTheme"); // the name box's hint
        var first = new ThemeEditorViewModel(null, Array.Empty<string>());
        Assert.True(first.CanSave);
        Assert.Equal(shown, Save(first).Name);

        var third = new ThemeEditorViewModel(null, new[] { shown, shown.ToLowerInvariant() + " 2" });
        Assert.Equal(shown + " 3", Save(third).Name);
    }

    [AvaloniaFact]
    public void ATypedNameThatExists_StillBlocksSave()
    {
        var vm = new ThemeEditorViewModel(null, new[] { "Night Drive" }) { Name = " night drive " };

        Assert.True(vm.HasDuplicateName);
        Assert.False(vm.CanSave);
        Assert.False(vm.SaveCommand.CanExecute(null));
    }

    // The preview painted the selected sidebar item with the second colour and accent text in
    // the stub white. The app paints the selected item with the accent (SidebarView
    // ListBoxItem:selected) and takes accent text from AccentPalette (black on a pale accent).
    [AvaloniaFact]
    public void Preview_UsesTheRealAccentPalette()
    {
        var vm = new ThemeEditorViewModel(null, Array.Empty<string>()) { AccentHex = "#FFE45C" };

        Assert.Equal(Color.Parse("#FFE45C"), ColorOf(vm.PreviewAccent));
        Assert.Equal(Colors.Black, ColorOf(vm.PreviewAccentFg));
        Assert.True(ThemeDerivation.ContrastRatio(ColorOf(vm.PreviewNowPlayingRow), ColorOf(vm.PreviewNowPlayingRowFg)) >= 3.0);
    }

    [AvaloniaFact]
    public void Preview_ShowsTheSecondColourOnCardsAndMenus()
    {
        var vm = new ThemeEditorViewModel(null, Array.Empty<string>()) { SidebarHex = "#203040" };

        Assert.Equal(Color.Parse("#203040"), ColorOf(vm.PreviewCard));
        Assert.Equal(Color.Parse("#203040"), ColorOf(vm.PreviewMenu));
    }

    // A content pack flags its own mode; one that flags Dark on a white page (or the reverse)
    // got the derived keys for the page but Fluent's other variant: white text on white.
    [AvaloniaTheory]
    [InlineData(false, "#FFFFFF", true)]
    [InlineData(true, "#101010", false)]
    [InlineData(true, "#FAF1E4", true)]
    public void PackTheme_TakesItsVariantFromThePage(bool flaggedLight, string main, bool light)
    {
        var app = new Noctis.App();
        app.Initialize();
        var pack = new Noctis.Services.Plugins.PackTheme("variantpack", "Variant Pack", "t", "t", flaggedLight, "#E74856",
            new System.Collections.Generic.Dictionary<string, Color> { ["AppMainBackground"] = Color.Parse(main) });
        app.PackThemeResolver = key => key == pack.Key ? pack : null;

        app.SetTheme(Noctis.App.PackThemePrefix + pack.Key);

        Assert.Equal(light ? Avalonia.Styling.ThemeVariant.Light : Avalonia.Styling.ThemeVariant.Dark, app.RequestedThemeVariant);
    }

    private static void EnsureAppStyles()
    {
        var app = Application.Current!;
        if (app.Resources.TryGetResource("HeartFillIcon", null, out _)) return;
        app.Resources["InterSemiBold"] = FontFamily.Default;
        app.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
        app.Styles.Add(new StyleInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Styles.axaml") });
    }

    // The colour could only be opened from its 26px swatch; the whole row opens it now.
    [AvaloniaFact]
    public void AColourRow_OpensItsPicker()
    {
        EnsureAppStyles();
        var dialog = new ThemeEditorDialog(new ThemeEditorViewModel(null, Array.Empty<string>()));
        dialog.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var rows = dialog.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("color-row")).ToList();
            Assert.Equal(3, rows.Count);
            var picker = Assert.Single(rows[1].GetVisualDescendants().OfType<ColorPickerFlyout>());
            Assert.False(picker.IsOpen);

            rows[1].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();

            Assert.True(picker.IsOpen);
        }
        finally
        {
            dialog.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }
}
