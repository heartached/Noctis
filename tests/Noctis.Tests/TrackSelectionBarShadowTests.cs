using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-07 (Light theme, Songs): "a square shadow on the pop up at the bottom middle". The
/// floating pills above the island (the selection bar, the "Playing Next" toast, "Continue from
/// your phone") are UserControls exactly as big as their pill, and a UserControl clips to its
/// bounds by default (TemplatedControl overrides ClipToBounds to true): the pill's drop shadow
/// was cut at that rectangle, so only the four corners outside the rounded shape showed, as grey
/// squares on a light page. Needs real Skia rendering (NOCTIS_TEST_SKIA=1).
/// </summary>
public class TrackSelectionBarShadowTests
{
    private sealed class Nothing : IDisposable { public void Dispose() { } }

    private static WriteableBitmap Shot(Window w, string name)
    {
        for (var i = 0; i < 60; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Thread.Sleep(15);
        }
        using var frame = w.CaptureRenderedFrame()!;
        var dir = Environment.GetEnvironmentVariable("NOCTIS_SELBAR_SHOTS");
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
            frame.Save(Path.Combine(dir, name + ".png"));
        }
        using var ms = new MemoryStream();
        frame.Save(ms);
        ms.Position = 0;
        return WriteableBitmap.Decode(ms);
    }

    private static Color PixelAt(WriteableBitmap bmp, int x, int y)
    {
        using var fb = bmp.Lock();
        var px = new byte[4];
        System.Runtime.InteropServices.Marshal.Copy(fb.Address + y * fb.RowBytes + x * 4, px, 0, 4);
        return fb.Format == Avalonia.Platform.PixelFormat.Rgba8888
            ? Color.FromArgb(px[3], px[0], px[1], px[2])
            : Color.FromArgb(px[3], px[2], px[1], px[0]);
    }

    // The selection bar wears the player island's surface since 12-17, and the island casts no
    // shadow (SelectionBarLaneTests.Bar_WearsTheIslandsSurface); it keeps ClipToBounds="False".
    [AvaloniaTheory]
    [InlineData("queue-toast")]
    [InlineData("handoff-prompt")]
    public void TheFloatingPill_KeepsItsShadow_OutsideItsOwnRectangle(string kind)
    {
        if (!HeadlessTestApp.RealRendering) Assert.Skip("needs real Skia rendering (NOCTIS_TEST_SKIA=1)");
        AddToPlaylistDialogTests.EnsureAppStyles();
        Control content;
        switch (kind)
        {
            case "selection-bar":
                content = new TrackSelectionBar { DataContext = new TrackSelectionState { Count = 2 } };
                break;
            case "queue-toast":
                var toast = new QueueToastViewModel((_, _) => new Nothing());
                content = new QueueToastView { DataContext = toast, Margin = new Thickness(0, 0, 0, 80) };
                toast.Show("Playing Next", "A Song");
                break;
            default:
                content = new HandoffPromptView
                {
                    DataContext = new HandoffPromptViewModel((_, _) => new Nothing()) { Headline = "Continue from your phone", Detail = "A Song", IsShown = true },
                    Margin = new Thickness(0, 0, 0, 80),
                };
                break;
        }
        var window = new Window { Width = 800, Height = 300, Background = Brushes.White, Content = new Grid { Children = { content } } };
        try
        {
            window.Show();
            var bmp = Shot(window, kind);
            var pill = content.GetVisualDescendants().OfType<Border>().First(b => b.BoxShadow.Count > 0);
            Assert.True(pill.IsEffectivelyVisible);
            var topLeft = pill.TranslatePoint(new Point(0, 0), window)!.Value;
            var scale = bmp.PixelSize.Width / window.Bounds.Width;
            var shadow = pill.BoxShadow[0];
            // Under the pill's middle, half the shadow's offset below its bottom edge: inside the
            // shadow, outside the pill's own rectangle.
            var x = (int)((topLeft.X + pill.Bounds.Width / 2) * scale);
            var y = (int)((topLeft.Y + pill.Bounds.Height + shadow.OffsetY / 2) * scale);
            var under = PixelAt(bmp, x, y);
            Assert.True(under.R < 245, $"{kind}: no shadow under the pill at {x},{y}: {under} (cut at the control's rectangle)");
            // Far from the pill the page is untouched.
            Assert.Equal(Colors.White, PixelAt(bmp, 20, 20));
        }
        finally
        {
            window.Close();
        }
    }
}
