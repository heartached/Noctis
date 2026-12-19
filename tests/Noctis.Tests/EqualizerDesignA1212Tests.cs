using System.Xml.Linq;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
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

    // ── Dragging a point (step two) ──

    [Theory]
    [InlineData(20)]
    [InlineData(170)]
    [InlineData(1000)]
    [InlineData(16000)]
    public void APointsPlace_ReadsBackAsItsFrequencyAndLevel(double hz)
    {
        Assert.Equal(hz, EqCurveView.HzAt(EqCurveView.XOf(hz, 600), 600), 6);
        foreach (var db in new[] { -12.0, -3.5, 0, 7, 12 })
            Assert.Equal(db, EqCurveView.DbAt(EqCurveView.YOf(db, 170), 170), 6);
        // Past the box: held at the ends.
        Assert.Equal(20, EqCurveView.HzAt(-50, 600), 6);
        Assert.Equal(20000, EqCurveView.HzAt(900, 600), 6);
        Assert.Equal(12, EqCurveView.DbAt(-40, 170));
        Assert.Equal(-12, EqCurveView.DbAt(400, 170));
    }

    [Theory]
    [InlineData(61.37, 61.4)]
    [InlineData(172.6, 173)]
    [InlineData(1234.5, 1230)]
    [InlineData(12345, 12300)]
    [InlineData(3, 20)]         // inside the bands' range
    [InlineData(99999, 20000)]
    public void ADraggedFrequency_IsATidyNumber(double hz, double expected)
        => Assert.Equal(expected, EqCurveView.RoundHz(hz), 6);

    [Fact]
    public void ThePointer_TakesTheNearestPointWithinReach()
    {
        var points = new[] { new Point(100, 80), new Point(120, 80), new Point(400, 40) };

        Assert.Equal(0, EqCurveView.PointAt(points, new Point(104, 84)));
        Assert.Equal(1, EqCurveView.PointAt(points, new Point(113, 80)));   // nearer the second
        Assert.Equal(2, EqCurveView.PointAt(points, new Point(400 + EqCurveView.GrabRadius, 40)));
        Assert.Equal(-1, EqCurveView.PointAt(points, new Point(400 + EqCurveView.GrabRadius + 1, 40)));
        Assert.Equal(-1, EqCurveView.PointAt(points, new Point(250, 80)));
    }

    [Fact]
    public void ADraggedPointsGain_IsWhatTheOtherBandsLeave()
    {
        var bands = new List<ParametricEqBand>
        {
            new() { FrequencyHz = 1000, GainDb = 0, Q = 1.41 },
            new() { FrequencyHz = 1200, GainDb = 6, Q = 1.41 },   // a neighbour lifting 1 kHz too
        };
        var neighbour = ParametricEqMath.PeakingResponseDb(1200, 6, 1.41, 1000);
        Assert.True(neighbour > 3);

        var gain = EqCurveView.GainForPoint(bands, 0, 1000, 8);
        Assert.Equal(Math.Round((8 - neighbour) * 10) / 10, gain, 6);
        // So the curve at the point reads what the pointer asked for (to the 0.1 dB a gain is kept at).
        bands[0].GainDb = gain;
        Assert.Equal(8, ParametricEqMath.CompositeResponseDb(bands, 1000), 0.06);
        // Never past what a band can do.
        Assert.Equal(-12, EqCurveView.GainForPoint(bands, 0, 1000, -12));
        Assert.Equal(12, EqCurveView.GainForPoint([new() { FrequencyHz = 1000, GainDb = 0, Q = 1.41 }], 0, 1000, 30));
    }

    [AvaloniaFact]
    public void APoint_IsDragged_SidewaysForItsFrequency_UpAndDownForItsGain()
    {
        var edits = 0;
        var bands = new System.Collections.ObjectModel.ObservableCollection<EqBandViewModel>
        {
            new(100, 0, 1.41, () => edits++),
            new(1000, 0, 1.41, () => edits++),
            new(8000, 3, 1.41, () => edits++),
        };
        var curve = new EqCurveView { Bands = bands };
        var window = new Avalonia.Controls.Window { Width = 600, Height = 170, Content = curve };
        window.Show();
        try
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var w = curve.Bounds.Width;
            var h = curve.Bounds.Height;
            Assert.True(w > 500 && h > 150, $"curve {curve.Bounds}");
            Point At(double hz, double db) => curve.TranslatePoint(new Point(EqCurveView.XOf(hz, w), EqCurveView.YOf(db, h)), window)!.Value;

            // Press beside the curve: nothing is taken.
            window.MouseDown(At(300, -9), Avalonia.Input.MouseButton.Left);
            window.MouseMove(At(500, 9));
            window.MouseUp(At(500, 9), Avalonia.Input.MouseButton.Left);
            Assert.Equal(0, edits);

            // The 1 kHz point, dragged to 2 kHz and +6 dB.
            window.MouseDown(At(1000, 0), Avalonia.Input.MouseButton.Left);
            window.MouseMove(At(2000, 6));
            window.MouseUp(At(2000, 6), Avalonia.Input.MouseButton.Left);

            Assert.Equal(EqCurveView.RoundHz(EqCurveView.HzAt(EqCurveView.XOf(2000, w), w)), bands[1].FrequencyHz);
            Assert.InRange(bands[1].FrequencyHz, 1980, 2020);
            var snapshot = bands.Select(b => new ParametricEqBand { FrequencyHz = b.FrequencyHz, GainDb = b.GainDb, Q = b.Q }).ToList();
            Assert.Equal(6, ParametricEqMath.CompositeResponseDb(snapshot, bands[1].FrequencyHz), 0.1);
            Assert.True(edits > 0);
            // The others were not touched.
            Assert.Equal((100.0, 0.0), (bands[0].FrequencyHz, bands[0].GainDb));
            Assert.Equal((8000.0, 3.0), (bands[2].FrequencyHz, bands[2].GainDb));

            // Released: moving on changes nothing more.
            var kept = (bands[1].FrequencyHz, bands[1].GainDb);
            window.MouseMove(At(5000, -6));
            Assert.Equal(kept, (bands[1].FrequencyHz, bands[1].GainDb));

            // Dragged past the box: held at what a band can be.
            window.MouseDown(At(8000, 3), Avalonia.Input.MouseButton.Left);
            window.MouseMove(new Point(w + 200, -80));
            window.MouseUp(new Point(w + 200, -80), Avalonia.Input.MouseButton.Left);
            Assert.Equal(20000, bands[2].FrequencyHz);
            Assert.InRange(bands[2].GainDb, 11, 12);

            // The equalizer off (the card's controls disabled): the points stay put.
            curve.IsEnabled = false;
            kept = (bands[0].FrequencyHz, bands[0].GainDb);
            window.MouseDown(At(100, 0), Avalonia.Input.MouseButton.Left);
            window.MouseMove(At(200, 6));
            window.MouseUp(At(200, 6), Avalonia.Input.MouseButton.Left);
            Assert.Equal(kept, (bands[0].FrequencyHz, bands[0].GainDb));
        }
        finally
        {
            window.Close();
        }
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

    // ── Owner 12-12: "make the circle center/middle and make the boxes for the Hz and Q
    //    actually in the center/middle of the value" ──

    [AvaloniaFact]
    public async Task TheLine_RunsThroughTheMiddleOfTheCircle_AndTheNumbersSitInTheMiddleOfTheirBoxes()
    {
        ArtistOverviewShotsTests.EnsureAppStyles();
        var vm = new SettingsViewModel(new PersistenceService(_root), new FakeLibraryService(), new FakeHistoryLog());
        await vm.LoadAsync();
        vm.EqualizerEnabled = true;
        var view = new Noctis.Views.SettingsView { DataContext = vm };
        var window = new Avalonia.Controls.Window { Width = 920, Height = 720, Content = view };
        window.Show();
        try
        {
            vm.ShowSettingsTab(SettingsViewModel.TabAudio, SettingsViewModel.SubAudioEqualizer);
            for (var i = 0; i < 6; i++)
            {
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
            }

            var tracks = view.GetVisualDescendants().OfType<BipolarTrack>().Where(t => t.IsEffectivelyVisible).ToList();
            Assert.True(tracks.Count >= 6, $"{tracks.Count} tracks laid out");   // the pre-amp and at least five bands
            foreach (var track in tracks)
            {
                var slider = Assert.Single(((Avalonia.Controls.Panel)track.Parent!).Children.OfType<Avalonia.Controls.Slider>());
                var thumb = slider.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.Thumb>().First();
                var centre = thumb.TranslatePoint(new Point(0, thumb.Bounds.Height / 2), track)!.Value.Y;
                // The line is where the circle's middle is, wherever the slider's template puts it
                // (3 px under the middle of the control in this theme: the line used to pass over
                // the circle's upper third).
                Assert.Equal(centre, track.LineY, 0.51);
                Assert.Equal(slider.Bounds.Width, track.Bounds.Width, 0.5);
            }

            // Frequency and Q: no fixed width, so the box (shown when pointed at or edited) is the
            // number plus the same room on both sides, with the number in its middle.
            var numbers = view.GetVisualDescendants().OfType<Avalonia.Controls.NumericUpDown>()
                .Where(n => n.Classes.Contains("eq-plain") && n.IsEffectivelyVisible).ToList();
            Assert.True(numbers.Count >= 10, $"{numbers.Count} numbers laid out");
            foreach (var number in numbers)
            {
                Assert.True(double.IsNaN(number.Width));
                var box = number.GetVisualDescendants().OfType<Avalonia.Controls.TextBox>().First();
                Assert.Equal(Avalonia.Media.TextAlignment.Center, box.TextAlignment);
                Assert.Equal(box.Padding.Left, box.Padding.Right);
                Assert.Equal(box.Padding.Top, box.Padding.Bottom);
                Assert.True(number.Bounds.Width < 90, $"box {number.Bounds.Width} wide");   // hugging, not the column
            }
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

        // The curve reads the bands (and listens to them itself); its points take the pointer.
        var curve = Named("EqCurve");
        Assert.Equal("EqCurveView", curve.Name.LocalName);
        Assert.Equal("{Binding EqBands}", (string?)curve.Attribute("Bands"));
        Assert.Null(curve.Attribute("IsHitTestVisible"));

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
