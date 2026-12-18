using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Models;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-14: opening a 2,000-song playlist spent most of its UI-thread time styling the new
/// controls. Every class style is attached to every control of its type below where it is
/// declared, matched or not (an inactive frame that is still built, its setters instanced and
/// its class watched), so the count of attached styles is what the open pays for. Counted here
/// instead of timed: the counts do not move with the load on the machine.
/// Before (same 1600x1000 page): a row 64 controls carrying 835 styles, the page 12,246.
/// After the page's styles moved onto the part they style and the row badges were built on
/// first show: a row 61 controls and 661 styles, the page 9,580.
/// </summary>
public class PlaylistOpenStyleTests
{
    /// <summary>The hero's and the rail's own style classes, and the rows'.</summary>
    private static readonly string[] HeroRailClasses =
        { "featured-header", "featured-artist-tile", "neutral-desc-btn", "glass-pill", "suggest-add", "hero-cover-dim" };
    private static readonly string[] RowClasses =
        { "heart-btn", "faint-heart", "art-play-overlay", "album-btn", "row-body", "row-index", "row-grip" };

    private static IEnumerable<Visual> Self(Visual v) => v.GetVisualDescendants().Prepend(v);

    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly MethodInfo GetValueStore = typeof(AvaloniaObject).GetMethod("GetValueStore", Any)
        ?? throw new InvalidOperationException("Avalonia changed: no AvaloniaObject.GetValueStore");

    /// <summary>The value frames styling attached to <paramref name="v"/> (its value store's
    /// frames; Avalonia keeps them internal, so read by reflection).</summary>
    private static List<object> Frames(Visual v)
    {
        var store = GetValueStore.Invoke(v, null)!;
        var frames = store.GetType().GetProperty("Frames", Any)?.GetValue(store)
                     ?? store.GetType().GetField("_frames", Any)?.GetValue(store)
                     ?? throw new InvalidOperationException("Avalonia changed: no ValueStore frames");
        return ((System.Collections.IEnumerable)frames).Cast<object>().ToList();
    }

    private static IEnumerable<Style> AttachedStyles(Visual v) =>
        Frames(v).Select(f => f.GetType().GetProperty("Source", Any)?.GetValue(f)).OfType<Style>();

    private static int StyleFrames(IEnumerable<Visual> visuals) => visuals.Sum(v => Frames(v).Count);

    private static bool Names(Style s, IEnumerable<string> classes) =>
        s.Selector?.ToString() is { } sel && classes.Any(c => sel.Contains("." + c, StringComparison.Ordinal));

    [AvaloniaFact]
    public async Task OpeningA2000SongPlaylist_BuildsOnlyTheVisibleRows_AndEachRowStaysLean()
    {
        var tracks = PlaylistScrollLayoutCycleTests.AlbumRunTracks(2000);
        var (win, view, list, _) = await PlaylistScrollLayoutCycleTests.Mount(tracks);
        try
        {
            var rows = list.GetRealizedContainers().OfType<ListBoxItem>().ToList();
            // Virtualized at open: the rows on screen (11 at this size), not the playlist.
            Assert.InRange(rows.Count, 5, 20);

            // A plain row (no explicit, new or user badge): its badges are not built.
            var row = rows[1];
            var badges = row.GetVisualDescendants().OfType<LazyCell>().ToList();
            Assert.Equal(3, badges.Count);
            Assert.All(badges, b => Assert.False(b.IsBuilt));

            var rowVisuals = Self(row).ToList();
            var frames = StyleFrames(rowVisuals);
            // 61 controls and 661 attached styles today (64 and 835 before 12-14); a little room
            // for a new row feature, none for the old cost coming back.
            Assert.True(rowVisuals.Count <= 64, $"a row holds {rowVisuals.Count} controls");
            Assert.True(frames <= 720, $"a row's controls carry {frames} styles");

            // The hero's and the rail's styles do not reach the rows...
            var heroInRow = rowVisuals.SelectMany(AttachedStyles).Where(s => Names(s, HeroRailClasses))
                .Select(s => s.Selector!.ToString()).Distinct().ToList();
            Assert.True(heroInRow.Count == 0, "row carries: " + string.Join(", ", heroInRow));

            // ...and the rows' styles do not reach the hero or the rail.
            // 12-17e: the header and the strips after the list (the hero band and the rail before).
            // The rows' styles are the list's own (the header wears the artist page's styles, whose
            // song rows have an art-play-overlay of their own: same class, not these styles).
            var listStyles = list.Styles.OfType<Style>().ToHashSet();
            var heroAndRail = new[] { "Header", "Strips" }.SelectMany(n => Self(view.FindControl<Control>(n)!));
            var rowInPage = heroAndRail.SelectMany(AttachedStyles)
                .Where(s => listStyles.Contains(s) || (Names(s, RowClasses) && !s.Selector!.ToString()!.Contains("art-play-overlay")))
                .Select(s => s.Selector!.ToString()).Distinct().ToList();
            Assert.True(rowInPage.Count == 0, "hero / rail carry: " + string.Join(", ", rowInPage));
        }
        finally
        {
            win.Close();
        }
    }

    /// <summary>The badges still show where they apply: built the first time one is shown.</summary>
    [AvaloniaFact]
    public async Task RowBadges_AreBuiltAndShownWhereTheyApply()
    {
        var tracks = PlaylistScrollLayoutCycleTests.AlbumRunTracks(40);
        tracks[0].IsExplicit = true;
        tracks[1].Badge = "Gym";
        tracks[2].DateAdded = DateTime.UtcNow; // new to the library this week
        var (win, _, list, _) = await PlaylistScrollLayoutCycleTests.Mount(tracks);
        try
        {
            LazyCell[] BadgesOf(int index) => list.GetRealizedContainers().OfType<ListBoxItem>()
                .First(c => ReferenceEquals(c.DataContext, tracks[index]))
                .GetVisualDescendants().OfType<LazyCell>().ToArray();

            var explicitRow = BadgesOf(0);
            Assert.True(explicitRow[0].IsVisible && explicitRow[0].IsBuilt);
            Assert.Contains(explicitRow[0].GetVisualDescendants().OfType<Border>(), b => b.Classes.Contains("explicit-badge"));
            Assert.False(explicitRow[2].IsBuilt);

            var badgeRow = BadgesOf(1);
            Assert.True(badgeRow[2].IsVisible && badgeRow[2].IsBuilt);
            Assert.Contains(badgeRow[2].GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Gym");
            Assert.False(badgeRow[0].IsBuilt);

            var newRow = BadgesOf(2);
            Assert.True(newRow[1].IsVisible && newRow[1].IsBuilt);
            Assert.True(newRow[1].Bounds.Width > 0);
            Assert.False(newRow[0].IsBuilt || newRow[2].IsBuilt);
        }
        finally
        {
            win.Close();
        }
    }
}
