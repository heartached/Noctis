using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Models;
using Noctis.Services.Lyrics;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;
using ShapePath = Avalonia.Controls.Shapes.Path;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-12: the check, X and stop glyphs sit dead centre in their round buttons in every
/// pop-up, as they were set up in Edit Info. Three layers: every glyph's own shape is centred in
/// its 16 px box (all pop-ups, read from the .axaml files, so a new pop-up is covered too); the
/// box is centred in the disc in a real pop-up; and, with NOCTIS_TEST_SKIA=1, the drawn pixels.
/// </summary>
public class RoundGlyphCentring1212Tests
{
    private const double Box = 16;

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (Directory.Exists(System.IO.Path.Combine(dir.FullName, "src", "Noctis", "Views"))) return dir.FullName;
        throw new DirectoryNotFoundException("repo root");
    }

    /// <summary>Every &lt;Path ... Classes="... pill-glyph ..." ... Data="..."&gt;, attributes in any order and over lines.</summary>
    private static IEnumerable<(string File, string Data)> Glyphs()
    {
        var views = System.IO.Path.Combine(RepoRoot(), "src");
        foreach (var file in Directory.EnumerateFiles(views, "*.axaml", SearchOption.AllDirectories))
        {
            if (file.Contains($"{System.IO.Path.DirectorySeparatorChar}bin{System.IO.Path.DirectorySeparatorChar}")
                || file.Contains($"{System.IO.Path.DirectorySeparatorChar}obj{System.IO.Path.DirectorySeparatorChar}")) continue;
            var text = File.ReadAllText(file);
            foreach (Match m in Regex.Matches(text, @"<Path\b[^>]*>", RegexOptions.Singleline))
            {
                var tag = m.Value;
                if (!Regex.IsMatch(tag, @"Classes=""[^""]*\bpill-glyph\b")) continue;
                var data = Regex.Match(tag, @"\bData=""([^""]+)""");
                Assert.True(data.Success, $"{System.IO.Path.GetFileName(file)}: a pill-glyph Path without Data");
                yield return (System.IO.Path.GetFileName(file), data.Groups[1].Value);
            }
        }
    }

    [AvaloniaFact]
    public void EveryRoundButtonGlyph_IsCentredInItsBox()
    {
        var glyphs = Glyphs().ToList();
        // Edit Info, the descriptions, Edit Playlist, Change Password, Fetch lyrics, Music Video,
        // Convert, Scan ReplayGain, Spectrogram and the shared run button.
        Assert.True(glyphs.Select(g => g.File).Distinct().Count() >= 11, string.Join(", ", glyphs.Select(g => g.File).Distinct()));
        foreach (var (file, data) in glyphs)
        {
            var b = Geometry.Parse(data).Bounds;
            Assert.True(Math.Abs(b.Center.X - Box / 2) < 0.06 && Math.Abs(b.Center.Y - Box / 2) < 0.06,
                $"{file}: \"{data}\" has its middle at ({b.Center.X:0.##},{b.Center.Y:0.##}), not (8,8)");
            Assert.True(b.Left >= 1.2 && b.Top >= 1.2 && b.Right <= Box - 1.2 && b.Bottom <= Box - 1.2,
                $"{file}: \"{data}\" reaches the box's edge (its stroke would be cut)");
        }
    }

    private sealed class HeldService : ILyricsBulkService
    {
        public Task<LyricsBulkSummary> FetchAsync(IReadOnlyList<Track> t, IProgress<LyricsBulkProgress>? p, CancellationToken ct)
            => new TaskCompletionSource<LyricsBulkSummary>().Task;
        public Task<int> RemoveAsync(IReadOnlyList<Track> t, IProgress<LyricsBulkProgress>? p, CancellationToken ct) => Task.FromResult(0);
    }

    private static void Settle()
    {
        for (var i = 0; i < 40; i++)
        {
            Dispatcher.UIThread.RunJobs();
            Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Thread.Sleep(8);
        }
    }

    /// <summary>The 16 px box in the middle of the 34 px disc, in a real pop-up (the shared
    /// pill-round / pill-glyph styles), for the check, the X and the stop square; with real
    /// rendering, the drawn glyph's pixels too.</summary>
    [AvaloniaFact]
    public void InAPopUp_TheBoxSitsInTheMiddleOfTheDisc_AndSoDoTheDrawnPixels()
    {
        var vm = new BulkLyricsViewModel(new[] { new Track { Title = "Janice STFU", Artist = "Drake" } },
            new HeldService(), remove: false);
        var win = new BulkLyricsDialog(vm) { Width = 900, Height = 700 };
        win.Show();
        try
        {
            Settle();
            var measured = new List<string>();
            void Check(string name)
            {
                var button = win.GetVisualDescendants().OfType<Button>().Single(b => b.Name == name);
                var glyph = button.GetVisualDescendants().OfType<ShapePath>().Single();
                var bc = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), win)!.Value;
                var gc = glyph.TranslatePoint(new Point(glyph.Bounds.Width / 2, glyph.Bounds.Height / 2), win)!.Value;
                Assert.Equal(Box, glyph.Bounds.Width);
                Assert.Equal(Box, glyph.Bounds.Height);
                Assert.True(Math.Abs(bc.X - gc.X) < 0.01 && Math.Abs(bc.Y - gc.Y) < 0.01,
                    $"{name}: box middle ({gc.X:0.##},{gc.Y:0.##}) vs disc middle ({bc.X:0.##},{bc.Y:0.##})");
                if (HeadlessTestApp.RealRendering && win.CaptureRenderedFrame() is { } frame)
                    measured.Add(name + " " + PixelOffset(frame, button.TranslatePoint(default, win)!.Value, button.Bounds.Size));
            }
            Check("StartButton");
            Check("CloseButton");
            var run = vm.StartCommand.ExecuteAsync(null);
            Settle();
            Check("StopButton");
            if (measured.Count > 0)
                File.WriteAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "noctis-round-glyphs.txt"), string.Join("\n", measured));
        }
        finally { win.Close(); }
    }

    /// <summary>Glyph pixels (far from the disc's own colour, inside its middle) and how far the
    /// middle of their box is from the disc's middle; fails past 0.75 px.</summary>
    private static string PixelOffset(Bitmap frame, Point at, Size size)
    {
        var (dx, dy) = ContentOffset(frame, at, size, inset: size.Width / 2 - 10);
        Assert.True(Math.Abs(dx) <= 0.75 && Math.Abs(dy) <= 0.75, $"drawn glyph off the middle by ({dx:+0.##;-0.##},{dy:+0.##;-0.##}) px");
        return $"({dx:+0.##;-0.##;0},{dy:+0.##;-0.##;0}) px";
    }

    /// <summary>
    /// How far the middle of a button's drawn content (icon and text: the pixels far from the
    /// button's own fill, sampled just inside its left end) is from the button's middle, in px.
    /// <paramref name="inset"/> keeps the edge (rim, hover outline) out of the search.
    /// </summary>
    internal static (double Dx, double Dy) ContentOffset(Bitmap frame, Point at, Size size, double inset = 4)
    {
        using var ms = new MemoryStream();
        frame.Save(ms);
        ms.Position = 0;
        using var wb = WriteableBitmap.Decode(ms);
        using var fb = wb.Lock();
        int stride = fb.RowBytes;
        var bytes = new byte[stride * fb.Size.Height];
        System.Runtime.InteropServices.Marshal.Copy(fb.Address, bytes, 0, bytes.Length);
        (int b, int g, int r) Px(int x, int y) { var i = y * stride + x * 4; return (bytes[i], bytes[i + 1], bytes[i + 2]); }

        double cx = at.X + size.Width / 2, cy = at.Y + size.Height / 2;
        var fill = Px((int)(at.X + Math.Min(size.Height / 2, 6)), (int)cy);
        int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
        for (var y = (int)Math.Ceiling(at.Y + 3); y < (int)(at.Y + size.Height - 3); y++)
            for (var x = (int)Math.Ceiling(at.X + inset); x < (int)(at.X + size.Width - inset); x++)
            {
                var p = Px(x, y);
                if (Math.Abs(p.r - fill.r) + Math.Abs(p.g - fill.g) + Math.Abs(p.b - fill.b) < 240) continue;
                minX = Math.Min(minX, x); maxX = Math.Max(maxX, x); minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
            }
        Assert.True(minX <= maxX, "no content pixels");
        return ((minX + maxX + 1) / 2.0 - cx, (minY + maxY + 1) / 2.0 - cy);
    }

    /// <summary>
    /// Owner 12-12: hovered round buttons in Convert lost their sides. Every Button grows to
    /// scale(1.045) on hover (Styles.axaml Button:pointerover), so a 34 px disc needs ~0.8 px
    /// of room each way; any ancestor that clips to its bounds must leave it. Walks every
    /// pill-round button's ancestors up to the window and fails on one that would cut it.
    /// </summary>
    internal static void AssertRoundButtonsHaveHoverRoom(Window win, double grow = 1.045)
    {
        var buttons = win.GetVisualDescendants().OfType<Button>()
            .Where(b => b.Classes.Contains("pill-round") && b.IsEffectivelyVisible).ToList();
        Assert.NotEmpty(buttons);
        foreach (var b in buttons)
        {
            var half = new Size(b.Bounds.Width * grow / 2, b.Bounds.Height * grow / 2);
            foreach (var a in b.GetVisualAncestors().OfType<Visual>())
            {
                if (a is TopLevel) break;
                if (!a.ClipToBounds) continue;
                var c = b.TranslatePoint(new Point(b.Bounds.Width / 2, b.Bounds.Height / 2), a)!.Value;
                var fits = c.X - half.Width >= -0.01 && c.Y - half.Height >= -0.01
                    && c.X + half.Width <= a.Bounds.Width + 0.01 && c.Y + half.Height <= a.Bounds.Height + 0.01;
                Assert.True(fits, $"{b.Name ?? b.GetType().Name}: hovered ({b.Bounds.Width * grow:0.#} px) it is cut by "
                    + $"{a.GetType().Name} {(a as Control)?.Name} ({a.Bounds.Width:0.#}x{a.Bounds.Height:0.#}, centre at {c.X:0.#},{c.Y:0.#})");
            }
        }
    }
}
