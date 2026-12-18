using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Layout;
using Avalonia.Platform;
using Noctis.Helpers;
using SkiaSharp;
using Xunit;
using static Noctis.Tests.ListColumnsIssue151Tests;

namespace Noctis.Tests;

/// <summary>
/// Songs list (owner's screenshot 12-18): at their default widths the fixed columns hold their
/// widest everyday value and leave the sort arrow its room beside the label. "2492 kbps" in the
/// 72 px Bitrate column measured 61.9 px in a 60 px cell, and a TextBlock clips to its bounds, so
/// lossless bitrates read "2492 kbp"; the ReplayGain arrow sat 0.3 px from its label. Widths are
/// measured with the app's font (Inter, 12 px; headers SemiBold) through Skia, so the check does
/// not depend on the headless text stubs.
/// </summary>
public class SongsColumnFit1218Tests
{
    private static SKFont Inter(string weight)
    {
        using var stream = AssetLoader.Open(new Uri($"avares://Avalonia.Fonts.Inter/Assets/Inter-{weight}.ttf"));
        using var data = SKData.Create(stream);
        return new SKFont(SKTypeface.FromData(data), 12);
    }

    private static double Measure(SKFont font, string text) => font.MeasureText(text);

    /// <summary>The widest value each column shows in an ordinary library (lossless and hi-res
    /// included; DSD sample-rate labels are trimmed, see the view).</summary>
    private static readonly Dictionary<string, string[]> WidestValues = new()
    {
        ["Time"] = new[] { "1:23:45", "59:59" },
        ["Plays"] = new[] { "9999" },
        ["Bpm"] = new[] { "200" },
        // 16/44.1 FLAC is ~1000, 24/96 ~2500-4600, 24/192 PCM 9216, 24/384 PCM 18432, DSD128 11290.
        ["Bitrate"] = new[] { "998 kbps", "2492 kbps", "9216 kbps", "18432 kbps", "11290 kbps" },
        ["SampleRate"] = new[] { "44.1 kHz", "192 kHz", "176.4 kHz", "352.8 kHz" },
        ["Year"] = new[] { "2024" },
        ["Format"] = new[] { "FLAC", "ALAC", "OPUS", "AIFF" },
        ["ReplayGain"] = new[] { "-12.3 dB", "+10.0 dB" },
    };

    [AvaloniaFact]
    public void SongsColumns_AtDefaultWidth_HoldTheirWidestValue()
    {
        using var regular = Inter("Regular");
        var layout = LibraryColumns.CreateSongs();
        var failures = new List<string>();
        foreach (var (key, values) in WidestValues)
        {
            var spec = layout.Find(key)!;
            // HarfBuzz (the app's shaper) measured "2492 kbps" 1.3 px wider than Skia's plain
            // advances (61.9 vs 60.6): keep 2 px in hand.
            var room = spec.Width - 2 * layout.CellPadding - 2;
            foreach (var v in values)
                if (Measure(regular, v) > room)
                    failures.Add($"{key}: '{v}' is {Measure(regular, v):0.0} px, the cell {room} px");
        }
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    /// <summary>A DSD rate label ("DSD64 2.8 MHz", 91.8 px) is wider than the Sample column: it
    /// ends in an ellipsis instead of being cut through a letter (TextBlock clips to its bounds).</summary>
    [AvaloniaFact]
    public void SongsRows_BitrateAndSampleRate_TrimTextTheColumnCannotHold()
    {
        var (vm, view, win) = MountSongs(3);
        try
        {
            vm.FilteredTracks[0].SampleRate = 2_822_400;
            vm.FilteredTracks[0].FilePath = "C:/m/0.dsf";
            view.Columns.SetVisible("Bitrate", true);
            view.Columns.SetVisible("SampleRate", true);
            Settle(win, 4);
            foreach (var key in new[] { "Bitrate", "SampleRate" })
            {
                var text = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(Cell(RowPanels(view)[0], key))
                    .OfType<TextBlock>().Single();
                Assert.Equal(Avalonia.Media.TextTrimming.CharacterEllipsis, text.TextTrimming);
            }
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public void SongsHeaders_AtDefaultWidth_LeaveTheSortArrowItsGapBesideTheLabel()
    {
        using var semi = Inter("SemiBold");
        var (_, view, win) = MountSongs(3);
        try
        {
            foreach (var key in WidestValues.Keys.Concat(new[] { "DateAdded", "AlbumArtist", "Composer" }))
                view.Columns.SetVisible(key, true);
            Settle(win, 4);
            var header = Header(view);
            var layout = view.Columns;
            var failures = new List<string>();
            for (var i = 0; i < layout.Visible.Count; i++)
            {
                var spec = layout.Visible[i];
                if (spec.Pinned || spec.Star > 0) continue;
                var label = Measure(semi, spec.Label);
                // ColumnHeaderPanel.ArrangeSortArrow: 5 px after the label, 7 px wide, kept 2 px
                // clear of the divider; the clamp may take some of the 5 px, never so much that
                // the arrow touches the label. A centred label has half the spare width on its right.
                const double arrow = 2.5 + 7 + 2;
                var (l, _) = layout.CellInsets(i);
                var need = Cell(header, spec.Key).HorizontalAlignment == HorizontalAlignment.Center
                    ? label + 2 * arrow
                    : l + label + arrow;
                if (need > spec.Width)
                    failures.Add($"{spec.Key}: '{spec.Label}' {label:0.0} px needs {need:0.0}, the column is {spec.Width}");
            }
            Assert.True(failures.Count == 0, string.Join("\n", failures));
        }
        finally { win.Close(); }
    }
}
