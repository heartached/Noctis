using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Noctis.Controls;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Discord 12-10 (2mono7, "Do something with these black bars?"): Apple's square loop for
/// "Life After Death" is a 486×404 picture inside a 486×486 frame, so the cover played with a
/// black band above and below. Measured on the way: a loop that is not square was squashed
/// into the decoder's square buffer (an 800×600 clip's 200×200 block came out 150×200).
/// The picture now fills the cover: baked bars are cut away, a wide or tall loop keeps its shape.
/// </summary>
public class AnimatedCoverFramingTests
{
    private const int Size = 600;
    private const int Stride = Size * 4;

    /// <summary>A grey picture between the given black bars.</summary>
    private static byte[] Frame(int top = 0, int bottom = 0, int left = 0, int right = 0, byte level = 150)
    {
        var px = new byte[Stride * Size];
        Fill(px, left, top, Size - left - right, Size - top - bottom, level);
        return px;
    }

    private static void Fill(byte[] px, int x, int y, int w, int h, byte level)
    {
        for (var row = y; row < y + h; row++)
            for (var col = x; col < x + w; col++)
            {
                var i = row * Stride + col * 4;
                px[i] = px[i + 1] = px[i + 2] = level;
                px[i + 3] = 255;
            }
    }

    private static CoverBarMeasure? Measure(byte[] px) => CoverBars.Measure(px, Size, Size, Stride);

    private static CoverFraming FramingAfter(params byte[][] frames)
    {
        var bars = new CoverBars();
        foreach (var f in frames) bars.Add(Measure(f), Size, Size);
        return bars.Framing(1, Size, Size);
    }

    [Fact]
    public void BakedBars_AreMeasured()
    {
        // The real file's proportions at the decoder's size: 53 rows above, 50 below.
        var m = Measure(Frame(top: 53, bottom: 50));

        Assert.Equal(new CoverBarMeasure(53, 50, 0, 0, SharpRows: true, SharpColumns: true), m);
    }

    [Fact]
    public void BakedBars_AreCutAway_AndTheSidesThatNoLongerFit()
    {
        var framing = FramingAfter(Frame(top: 53, bottom: 50));

        Assert.True(framing.Top > 53.0 / Size && framing.Top < 58.0 / Size);
        Assert.True(framing.Bottom > 50.0 / Size && framing.Bottom < 55.0 / Size);
        Assert.Equal(0, framing.Left);

        // On a square cover: the picture's full height, and as much of its width.
        var src = framing.SourceRect(new Size(Size, Size), new Size(420, 420));
        Assert.Equal(framing.Top * Size, src.Y, 3);
        Assert.Equal(Size - (framing.Top + framing.Bottom) * Size, src.Height, 3);
        Assert.Equal(src.Height, src.Width, 3);
        Assert.Equal((Size - src.Width) / 2, src.X, 3);
    }

    [Fact]
    public void BarsLeftAndRight_AreCutAwayToo()
    {
        var framing = FramingAfter(Frame(left: 70, right: 70));

        var src = framing.SourceRect(new Size(Size, Size), new Size(300, 300));
        Assert.True(src.X >= 70 && src.Right <= Size - 70);
        Assert.Equal(src.Width, src.Height, 3);
    }

    [Fact]
    public void ABlackBorderAllTheWayRound_IsPartOfTheCover_AndStays()
    {
        // A photo set in black on all four sides, clear edges: a design, not a letterbox.
        var framing = FramingAfter(Frame(top: 40, bottom: 40, left: 40, right: 40));

        Assert.Equal(new Rect(0, 0, Size, Size), framing.SourceRect(new Size(Size, Size), new Size(420, 420)));
    }

    [Fact]
    public void ACoverWithoutBars_IsDrawnWhole()
    {
        var framing = FramingAfter(Frame());

        Assert.Equal(new Rect(0, 0, Size, Size), framing.SourceRect(new Size(Size, Size), new Size(420, 420)));
    }

    [Fact]
    public void ThinDarkBorderLines_AreNotBars()
    {
        var framing = FramingAfter(Frame(top: 5, bottom: 5, left: 5, right: 5));

        Assert.Equal(new Rect(0, 0, Size, Size), framing.SourceRect(new Size(Size, Size), new Size(420, 420)));
    }

    [Fact]
    public void ADarkCover_WithASmallPictureInTheMiddle_IsNotZoomedInto()
    {
        // A logo on black: black above and below, but no lit line across the picture's width.
        var logo = new byte[Stride * Size];
        Fill(logo, 250, 100, 100, 400, 200);
        // A small photo on black: a clear edge, but the "bars" would be most of the cover.
        var inset = Frame(top: 200, bottom: 200, left: 200, right: 200);

        Assert.Equal(CoverFraming.Whole with { AspectRatio = 1 }, FramingAfter(logo));
        Assert.Equal(CoverFraming.Whole with { AspectRatio = 1 }, FramingAfter(inset));
    }

    [Fact]
    public void UnevenBlackBands_AreNotBars()
    {
        // A dark sky above and a thin dark strip below: a picture, not a letterbox.
        Assert.Equal(CoverFraming.Whole with { AspectRatio = 1 }, FramingAfter(Frame(top: 120, bottom: 40)));
    }

    [Fact]
    public void ABlackFrame_SaysNothing()
    {
        var black = new byte[Stride * Size];
        Assert.Null(Measure(black));

        // A fade to black in the middle of the loop keeps the bars found before it.
        var before = FramingAfter(Frame(top: 53, bottom: 50));
        var after = FramingAfter(Frame(top: 53, bottom: 50), black);
        Assert.Equal(before, after);
    }

    [Fact]
    public void Bars_OnlyEverShrink()
    {
        var found = FramingAfter(Frame(top: 53, bottom: 50));

        // A darker scene (the picture's own top is black): the bars do not grow.
        Assert.Equal(found, FramingAfter(Frame(top: 53, bottom: 50), Frame(top: 90, bottom: 90)));

        // A frame that draws a little into the bars shortens them.
        var shorter = FramingAfter(Frame(top: 53, bottom: 50), Frame(top: 40, bottom: 45));
        Assert.True(shorter.Top < found.Top && shorter.Bottom < found.Bottom && shorter.Top > 0);
    }

    [Fact]
    public void AFrameThatReachesTheEdge_EndsTheCropping_ForGood()
    {
        var framing = FramingAfter(Frame(top: 53, bottom: 50), Frame(), Frame(top: 53, bottom: 50));

        Assert.Equal(0, framing.Top);
        Assert.Equal(0, framing.Bottom);
    }

    [Fact]
    public void AStrayLitPixelInABar_DoesNotHideIt()
    {
        var px = Frame(top: 53, bottom: 50);
        Fill(px, 300, 10, 2, 1, 255); // compression noise

        Assert.Equal(53, Measure(px)!.Value.Top);
    }

    [Theory]
    [InlineData(4.0 / 3, 75, 0, 450, 600)]   // wide: its middle square
    [InlineData(3.0 / 4, 0, 75, 600, 450)]   // tall (Apple's 3:4 loop): its middle square
    [InlineData(1.0, 0, 0, 600, 600)]
    [InlineData(1078.0 / 1080, 0, 0, 600, 600)] // as good as square: untouched
    [InlineData(0.0, 0, 0, 600, 600)]           // unknown: as before
    public void ALoopThatIsNotSquare_KeepsItsShape(double aspect, double x, double y, double w, double h)
    {
        var src = new CoverFraming(aspect, 0, 0, 0, 0).SourceRect(new Size(Size, Size), new Size(420, 420));

        Assert.Equal(x, src.X, 3);
        Assert.Equal(y, src.Y, 3);
        Assert.Equal(w, src.Width, 3);
        Assert.Equal(h, src.Height, 3);
    }

    [Fact]
    public void AControlThatIsNotSquare_IsFilledAsAnImageFilledIt()
    {
        // Image Stretch="UniformToFill" drew the middle 600×300 of the frame into 200×100.
        var src = CoverFraming.Whole.SourceRect(new Size(Size, Size), new Size(200, 100));

        Assert.Equal(new Rect(0, 150, 600, 300), src);
    }

    /// <summary>The real decoder (LibVLC) on clips made by ffmpeg: a square clip with baked
    /// bars and a wide one. Skipped on a machine without ffmpeg.</summary>
    [AvaloniaFact]
    public void TheRealDecoder_CutsBakedBars_AndKeepsAWideLoopsShape()
    {
        var ffmpeg = new AudioConverterService(() => string.Empty, new MetadataService()).GetFfmpegPath();
        Assert.SkipWhen(ffmpeg == null, "no ffmpeg on this machine");
        var dir = Path.Combine(Path.GetTempPath(), "noctis-coverframing-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var windows = new List<Window>();
        try
        {
            var barred = Path.Combine(dir, "barred.mp4");
            var wide = Path.Combine(dir, "wide.mp4");
            Make(ffmpeg!, "color=c=black:s=480x480:r=24:d=4,drawbox=x=0:y=48:w=480:h=384:color=gray:t=fill", barred);
            Make(ffmpeg!, "color=c=gray:s=640x480:r=24:d=4", wide);

            var barredCover = Show(barred, windows);
            var wideCover = Show(wide, windows);
            Assert.True(PumpUntil(() => barredCover.HasFrame && wideCover.HasFrame, 20000), "no picture");
            PumpUntil(() => false, 500); // a few more frames

            // 48 of 480 rows above and below.
            Assert.InRange(barredCover.Framing.Top, 0.095, 0.115);
            Assert.InRange(barredCover.Framing.Bottom, 0.095, 0.115);
            Assert.Equal(0, barredCover.Framing.Left);
            Assert.Equal(1, barredCover.Framing.EffectiveAspect, 2);

            Assert.Equal(640.0 / 480, wideCover.Framing.EffectiveAspect, 2);
            Assert.Equal(0, wideCover.Framing.Top);
        }
        finally
        {
            foreach (var w in windows) w.Close();
            PumpUntil(() => false, 600); // the decoders let go of the files
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static AnimatedCoverImage Show(string clip, List<Window> windows)
    {
        var cover = new AnimatedCoverImage { Source = clip, IsActive = true };
        var window = new Window { Width = 300, Height = 300, Content = cover };
        windows.Add(window);
        window.Show();
        return cover;
    }

    private static void Make(string ffmpeg, string source, string path)
    {
        var psi = new ProcessStartInfo(ffmpeg, $"-v error -y -f lavfi -i \"{source}\" -an -c:v libx264 -pix_fmt yuv420p \"{path}\"")
        { UseShellExecute = false, CreateNoWindow = true };
        using (var p = Process.Start(psi)!) p.WaitForExit(60_000);
        Assert.True(File.Exists(path));
    }

    private static bool PumpUntil(Func<bool> done, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            Dispatcher.UIThread.RunJobs();
            if (done()) return true;
            Thread.Sleep(20);
        }
        return done();
    }
}
