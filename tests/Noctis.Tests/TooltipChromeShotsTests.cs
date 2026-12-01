using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Helpers;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Discord 11-29 (Halil, "Hover Popup small infobox"): the tooltip card under real Skia at
/// Interface Size 100..200 %, Liquid Glass off and on, in the main window (overlay layer).
/// Explicit only: NOCTIS_TEST_SKIA=1 and NOCTIS_TIP_SHOTS = output folder.
/// </summary>
public class TooltipChromeShotsTests
{
    private readonly ITestOutputHelper _o;
    public TooltipChromeShotsTests(ITestOutputHelper o) => _o = o;

    private static void Pump(int ms = 120)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Thread.Sleep(5);
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static Border Stripe(string hex) => new() { Background = new SolidColorBrush(Color.Parse(hex)) };

    [AvaloniaFact]
    public void Shots_TooltipAtEachScale_GlassOffAndOn()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_TIP_SHOTS");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        var app = Application.Current!;
        ArtistOverviewShotsTests.EnsureAppStyles();   // Styles.axaml with the real Inter SemiBold
        UiScale.Install();
        var wasTheme = app.RequestedThemeVariant;
        app.RequestedThemeVariant = ThemeVariant.Dark;
        var log = new StringBuilder();
        try
        {
            foreach (var render in new[] { 1.0, 1.25 })
            foreach (var glass in new[] { false, true })
            foreach (var pct in new[] { 100, 125, 150, 163, 200 })
            {
                UiScale.SetFactor(pct / 100.0);
                if (glass) AppGlass.Set(true, Color.Parse("#141414"), Color.Parse("#141414")); else AppGlass.Clear();
                var button = new Button { Content = "Filter", Width = 90, Height = 40, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 30, 0, 0) };
                var tip = new ToolTip { Content = "Filter · All · All" };
                ToolTip.SetTip(button, tip);
                ToolTip.SetPlacement(button, PlacementMode.Bottom);
                var grid = new Grid
                {
                    Background = new SolidColorBrush(Color.Parse("#2A2228")),
                    Children =
                    {
                        new Border { Height = 1, Background = new SolidColorBrush(Color.Parse("#60FFFFFF")), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 86, 0, 0) },
                        new Border { Width = 60, Background = new SolidColorBrush(Color.Parse("#E00000")), HorizontalAlignment = HorizontalAlignment.Left },
                        // A busy backdrop under the card (Halil's shot: the album hero): stripes
                        // show anything the card paints past its rounded outline.
                        new UniformGrid
                        {
                            Columns = 12, Margin = new Thickness(0, 74, 0, 0), Width = 240, Height = 60, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false,
                            Children =
                            {
                                Stripe("#D0D0D0"), Stripe("#202020"), Stripe("#C03060"), Stripe("#F0F0F0"), Stripe("#303090"), Stripe("#E0E0E0"),
                                Stripe("#101010"), Stripe("#F4D03F"), Stripe("#E8E8E8"), Stripe("#2E7D32"), Stripe("#FFFFFF"), Stripe("#000000"),
                            },
                        },
                        button,
                    },
                };
                var win = new Window { Width = 700, Height = 360, Content = grid, FontFamily = new FontFamily("fonts:Inter#Inter"), RequestedThemeVariant = ThemeVariant.Dark };
                GlassMenus.SetHost(win, true);
                win.Show();
                win.SetRenderScaling(render);
                Pump();
                var name0 = $"tip-r{render * 100:0}-{(glass ? "glass" : "plain")}-{pct}";
                win.CaptureRenderedFrame()!.Save(Path.Combine(dir, name0 + "-closed.png"));
                ToolTip.SetIsOpen(button, true);
                Pump(400);
                var name = $"tip-r{render * 100:0}-{(glass ? "glass" : "plain")}-{pct}";
                log.AppendLine($"== {name}  renderScaling={win.RenderScaling}");
                foreach (var v in new Visual[] { tip }.Concat(tip.GetVisualAncestors().TakeWhile(a => a is not Window)).Reverse().Concat(tip.GetVisualDescendants()))
                {
                    var origin = v.TranslatePoint(default, win);
                    var extra = v switch
                    {
                        TemplatedControl t => $" pad={t.Padding} bt={t.BorderThickness} cr={t.CornerRadius} bg={t.Background}",
                        Border b => $" pad={b.Padding} bt={b.BorderThickness} cr={b.CornerRadius}",
                        Decorator d => $" pad={d.Padding}",
                        _ => "",
                    };
                    var lt = v is LayoutTransformControl ltc ? $" LT={ltc.LayoutTransform?.Value}" : "";
                    log.AppendLine($"  {v.GetType().Name}#{(v as Control)?.Name} at={origin} bounds={v.Bounds} desired={(v as Layoutable)?.DesiredSize} layoutScale={(v is Layoutable lv ? LayoutHelper.GetLayoutScale(lv) : 0)} clip={v.ClipToBounds} rt={v.RenderTransform?.Value}{lt}{extra}");
                }
                var frame = win.CaptureRenderedFrame()!;
                frame.Save(Path.Combine(dir, name + ".png"));
                ToolTip.SetIsOpen(button, false);
                win.Close();
                Pump();
            }
        }
        finally
        {
            UiScale.SetFactor(1.0);
            AppGlass.Clear();
            app.RequestedThemeVariant = wasTheme;
            File.WriteAllText(Path.Combine(dir, "tree.txt"), log.ToString());
            _o.WriteLine(log.ToString());
        }
    }
}
