using System.Xml.Linq;
using Avalonia;
using Avalonia.Headless.XUnit;
using Noctis.Controls;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-12: "give me 4 designs for the equalizer cause right now it looks very bland and
/// messy with the buttons", then "lets do A": a response curve on top, sliders that fill
/// from 0 dB, frequency and Q as plain numbers, one quiet X on the row under the pointer
/// (ten red discs before), Save a round button like Reset with a dot while the curve is
/// not a saved preset.
/// </summary>
public class EqualizerDesignA1212Tests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", "eq-a-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    // ── The curve ──

    [Theory]
    [InlineData(20, 0)]
    [InlineData(20000, 600)]
    [InlineData(632.4555, 300)]   // the middle of a logarithmic axis: sqrt(20 * 20000)
    [InlineData(5, 0)]            // held at the ends
    [InlineData(48000, 600)]
    public void TheCurvesAxis_IsLogarithmic_From20HzTo20kHz(double hz, double x)
        => Assert.Equal(x, EqCurveView.XOf(hz, 600), 2);

    [Theory]
    [InlineData(12, 12)]          // the pad at the top
    [InlineData(0, 85)]           // the middle of a 170 px box
    [InlineData(-12, 158)]
    [InlineData(30, 12)]          // more than the bands can give: held at the pad
    [InlineData(-30, 158)]
    public void TheCurvesHeight_RunsFromPlus12ToMinus12(double db, double y)
        => Assert.Equal(y, EqCurveView.YOf(db, 170), 2);

    [Fact]
    public void AFlatEqualizer_IsALineAtZero_AndABoostLiftsTheCurveAtItsBand()
    {
        var flat = EqCurveView.CurvePoints([new ParametricEqBand { FrequencyHz = 1000, GainDb = 0, Q = 1.41 }], 600, 170);
        Assert.Equal(EqCurveView.Samples + 1, flat.Length);
        Assert.All(flat, p => Assert.Equal(85, p.Y, 3));
        Assert.Equal(0, flat[0].X, 3);
        Assert.Equal(600, flat[^1].X, 3);

        var boosted = EqCurveView.CurvePoints([new ParametricEqBand { FrequencyHz = 1000, GainDb = 6, Q = 1.41 }], 600, 170);
        var peak = boosted.MinBy(p => p.Y);
        // The peak is at the band's frequency and as high as its gain; the ends stay near 0 dB.
        Assert.Equal(EqCurveView.XOf(1000, 600), peak.X, 4.0);
        Assert.Equal(EqCurveView.YOf(6, 170), peak.Y, 1.0);
        Assert.InRange(boosted[0].Y, 84, 85.01);

        var cut = EqCurveView.CurvePoints([new ParametricEqBand { FrequencyHz = 1000, GainDb = -6, Q = 1.41 }], 600, 170);
        Assert.Equal(EqCurveView.YOf(-6, 170), cut.MaxBy(p => p.Y).Y, 1.0);
    }

    // ── The slider's track ──

    [Theory]
    [InlineData(0, 109, 109)]      // 0 dB: nothing filled
    [InlineData(6, 109, 159)]      // a boost fills to the right of the middle
    [InlineData(-6, 59, 109)]      // a cut fills to the left of it
    [InlineData(12, 109, 209)]     // the thumb's centre stops half a thumb before the end
    [InlineData(-12, 9, 109)]
    public void AGainSlider_FillsFromZero(double gain, double from, double to)
    {
        var span = BipolarTrack.FillSpan(gain, 0, -12, 12, 218);

        Assert.Equal(from, span.From, 3);
        Assert.Equal(to, span.To, 3);
    }

    [Fact]
    public void ThePreampsZero_IsWhereItsRangePutsIt()
    {
        // -12 .. +6: 0 dB is two thirds along, and the fill grows from there both ways.
        var zero = 9 + 200 * (12.0 / 18);
        Assert.Equal(zero, BipolarTrack.XOf(0, -12, 6, 218), 3);
        Assert.Equal((zero, 209.0), BipolarTrack.FillSpan(6, 0, -12, 6, 218));
        Assert.Equal(9, BipolarTrack.FillSpan(-12, 0, -12, 6, 218).From, 3);
    }

    // ── The view model ──

    [AvaloniaFact]
    public async Task TheCurveFollowsEveryEdit_AndSaveShowsItsDot_OnlyForAnUnsavedCurve()
    {
        var vm = new SettingsViewModel(new PersistenceService(_root), new FakeLibraryService(), new FakeHistoryLog());
        await vm.LoadAsync();
        vm.ResetEqualizerCommand.Execute(null);
        Assert.False(vm.HasUnsavedEqCurve);   // flat: nothing to save

        // The curve listens to the bands itself, while it is on screen.
        var curve = new EqCurveView { Bands = vm.EqBands };
        var window = new Avalonia.Controls.Window { Width = 400, Height = 200, Content = curve };
        window.Show();
        try
        {
            var changes = new List<string?>();
            vm.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
            var before = curve.RedrawRequests;

            vm.EqBands[0].GainDb = 4;
            Assert.True(curve.RedrawRequests > before);
            Assert.Contains(nameof(SettingsViewModel.HasUnsavedEqCurve), changes);
            Assert.Equal("Custom", vm.SelectedEqPresetName);
            Assert.True(vm.HasUnsavedEqCurve);

            // Frequency and Q move the curve too; removing and adding a band as well, and
            // the band that came is listened to like the others.
            foreach (var edit in new Action[]
                     {
                         () => vm.EqBands[0].FrequencyHz = 80,
                         () => vm.EqBands[0].Q = 2,
                         () => vm.RemoveEqBandCommand.Execute(vm.EqBands[^1]),
                         () => vm.AddEqBandCommand.Execute(null),
                         () => vm.EqBands[^1].GainDb = -2,
                     })
            {
                before = curve.RedrawRequests;
                edit();
                Assert.True(curve.RedrawRequests > before);
            }

            // A built-in preset is already kept: no dot. Its bands replace the list: the curve redraws.
            before = curve.RedrawRequests;
            vm.SelectedEqPresetName = vm.VisibleEqPresets.First(n => n != "Custom" && n != "Flat");
            Assert.True(curve.RedrawRequests > before);
            Assert.False(vm.HasUnsavedEqCurve);

            // Reset picks Flat; a pre-amp moved over a built-in rides on top of it: still no dot.
            vm.ResetEqualizerCommand.Execute(null);
            vm.EqPreampDb = -3;
            Assert.Equal("Flat", vm.SelectedEqPresetName);
            Assert.False(vm.HasUnsavedEqCurve);
            // A band moved: Custom, and with the pre-amp alone set it would be worth saving too.
            vm.EqBands[1].GainDb = 1;
            Assert.Equal("Custom", vm.SelectedEqPresetName);
            vm.EqBands[1].GainDb = 0;
            Assert.True(vm.HasUnsavedEqCurve);
            vm.EqPreampDb = 0;
            Assert.False(vm.HasUnsavedEqCurve);

            // Off screen it lets go of the bands: an edit asks for nothing.
            window.Content = null;
            before = curve.RedrawRequests;
            vm.EqBands[0].GainDb = 9;
            Assert.Equal(before, curve.RedrawRequests);
        }
        finally
        {
            window.Close();
        }
    }

    // ── The card's markup ──

    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static XDocument Settings() =>
        XDocument.Load(Path.Combine(RepoRoot(), "src", "Noctis", "Views", "SettingsView.axaml"));

    private static bool HasClass(XElement e, string cls) =>
        ((string?)e.Attribute("Classes") ?? string.Empty).Split(' ').Contains(cls);

    [Fact]
    public void TheCard_HasTheCurve_QuietRows_AndNoPillBoxesOrHeaderRow()
    {
        var doc = Settings();
        XElement Named(string name) => doc.Descendants().Single(e => (string?)e.Attribute(X + "Name") == name);

        // The curve reads the bands (and listens to them itself); it takes no input.
        var curve = Named("EqCurve");
        Assert.Equal("EqCurveView", curve.Name.LocalName);
        Assert.Equal("{Binding EqBands}", (string?)curve.Attribute("Bands"));
        Assert.Equal("False", (string?)curve.Attribute("IsHitTestVisible"));

        // Save is a round button like Reset (it was the accent pill), with the dot beside it.
        var save = Named("EqSavePresetButton");
        Assert.True(HasClass(save, "icon-chip"));
        Assert.False(HasClass(save, "accent-pill"));
        Assert.True(HasClass(Named("EqResetButton"), "icon-chip"));
        Assert.DoesNotContain(save.Descendants().Where(e => e.Name.LocalName != "Flyout" && !e.Ancestors().Any(a => a.Name.LocalName == "Flyout")),
            e => e.Name.LocalName == "TextBlock");
        Assert.NotNull(save.Element(save.Name.Namespace + "Button.Flyout"));   // the name box still opens from it
        Assert.Equal("{Binding HasUnsavedEqCurve}", (string?)Named("EqUnsavedDot").Attribute("IsVisible"));
        Assert.Same(save.Parent, Named("EqUnsavedDot").Parent);

        // A band's row: both numbers plain, the slider over a track that fills from 0 dB, one X.
        var row = Named("EqBandRows").Descendants().Single(e => e.Name.LocalName == "Border" && HasClass(e, "eq-row"));
        var numbers = row.Descendants().Where(e => e.Name.LocalName == "NumericUpDown").ToList();
        Assert.Equal(2, numbers.Count);
        Assert.All(numbers, n => Assert.True(HasClass(n, "eq-plain")));
        Assert.Equal(new[] { "{Binding FrequencyHz}", "{Binding Q}" }, numbers.Select(n => (string?)n.Attribute("Value")));
        var slider = row.Descendants().Single(e => e.Name.LocalName == "Slider");
        Assert.True(HasClass(slider, "eq-gain"));
        var track = row.Descendants().Single(e => e.Name.LocalName == "BipolarTrack");
        Assert.Same(slider.Parent, track.Parent);
        Assert.True(track.IsBefore(slider));   // under the slider
        Assert.Equal((string?)slider.Attribute("Value"), (string?)track.Attribute("Value"));
        Assert.Equal("False", (string?)track.Attribute("IsHitTestVisible"));
        var remove = row.Descendants().Single(e => e.Name.LocalName == "Button");
        Assert.True(HasClass(remove, "eq-remove"));
        Assert.Equal("{loc:T Settings.RemoveBandTip}", (string?)remove.Attribute("AutomationProperties.Name"));

        // The pre-amp has the same track, with its own range.
        var preamp = Named("EqPreampSlider");
        var preampTrack = preamp.Parent!.Elements().Single(e => e.Name.LocalName == "BipolarTrack");
        Assert.Equal(((string?)preamp.Attribute("Minimum"), (string?)preamp.Attribute("Maximum")),
            ((string?)preampTrack.Attribute("Minimum"), (string?)preampTrack.Attribute("Maximum")));

        // No FREQUENCY / GAIN / Q header row any more: the units stand by the numbers.
        var card = curve.Ancestors().First(a => a.Name.LocalName == "Border" && HasClass(a, "setting-card"));
        Assert.DoesNotContain(card.Descendants(), e => e.Name.LocalName == "TextBlock" && (string?)e.Attribute("Text") == "{loc:T Settings.FREQUENCY}");
        Assert.Contains(row.Descendants(), e => e.Name.LocalName == "TextBlock" && (string?)e.Attribute("Text") == "Hz");
    }

    [Fact]
    public void TheX_ShowsOnlyOnTheRowUnderThePointer_AndIsNotTheAccentDisc()
    {
        var doc = Settings();
        XElement Style(string selector) => doc.Descendants().Single(e => e.Name.LocalName == "Style" && (string?)e.Attribute("Selector") == selector);
        string? Value(XElement style, string property) =>
            (string?)style.Elements().Single(s => (string?)s.Attribute("Property") == property).Attribute("Value");

        Assert.Equal("0", Value(Style("StackPanel#AudioTabPanel Border.eq-row Button.eq-remove"), "Opacity"));
        Assert.Equal("1", Value(Style("StackPanel#AudioTabPanel Border.eq-row:pointerover Button.eq-remove"), "Opacity"));
        Assert.Equal("1", Value(Style("StackPanel#AudioTabPanel Border.eq-row Button.eq-remove:focus-visible"), "Opacity"));

        // The disc's fill is set on the template's presenter, after the shared close-button
        // rule that paints Button.eq-remove in the accent colour (later rules win).
        var quiet = Style("StackPanel#AudioTabPanel Border.eq-row Button.eq-remove /template/ ContentPresenter");
        Assert.Equal("{DynamicResource PillFieldBackground}", Value(quiet, "Background"));
        var accent = doc.Descendants().Single(e => e.Name.LocalName == "Style"
            && ((string?)e.Attribute("Selector"))?.StartsWith("Button.settings-close /template/ ContentPresenter, Button.eq-remove", StringComparison.Ordinal) == true);
        Assert.True(accent.IsBefore(quiet));
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Noctis.sln")) && !Directory.Exists(Path.Combine(dir.FullName, "src", "Noctis")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}
