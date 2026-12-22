namespace Noctis.Services;

/// <summary>
/// The sections of the Home page by key, in their default order, and the rules for the order
/// and the hidden list Settings keeps (each section's ⌄ menu: Move up, Move down, Hide).
/// Saved lists are read through <see cref="NormalizeOrder"/> and <see cref="NormalizeHidden"/>,
/// so a key this build does not know (a section that was taken off Home) leaves no entry behind.
/// </summary>
public static class HomeSections
{
    public const string Highlights = "Highlights";
    public const string LastPlayed = "LastPlayed";
    public const string MostPlayed = "MostPlayed";
    public const string TopArtists = "TopArtists";
    public const string TimeRotation = "TimeRotation";
    public const string HeavyRotation = "HeavyRotation";
    public const string Rediscovered = "Rediscovered";
    public const string LastFm = "LastFm";
    public const string LastFmDiscover = "LastFmDiscover";

    /// <summary>Every section, top to bottom as a new profile shows them.</summary>
    public static IReadOnlyList<string> DefaultOrder { get; } = new[]
    {
        Highlights, LastPlayed, MostPlayed, TopArtists, TimeRotation, HeavyRotation, Rediscovered, LastFm, LastFmDiscover,
    };

    public static bool IsKnown(string? key) => key != null && DefaultOrder.Contains(key, StringComparer.Ordinal);

    /// <summary>
    /// The full order from a saved one: its known keys in the saved order (repeats dropped),
    /// then any section it does not name placed after the section that comes before it by
    /// default (at the top when none does). Null or empty gives <see cref="DefaultOrder"/>.
    /// </summary>
    public static List<string> NormalizeOrder(IEnumerable<string>? saved)
    {
        var order = new List<string>();
        if (saved != null)
            foreach (var key in saved)
                if (IsKnown(key) && !order.Contains(key)) order.Add(key);
        for (var i = 0; i < DefaultOrder.Count; i++)
        {
            var key = DefaultOrder[i];
            if (order.Contains(key)) continue;
            var after = i == 0 ? -1 : order.IndexOf(DefaultOrder[i - 1]);
            order.Insert(after + 1, key);
        }
        return order;
    }

    /// <summary>The known keys of a saved hidden list, each once, in <see cref="DefaultOrder"/>.</summary>
    public static List<string> NormalizeHidden(IEnumerable<string>? saved)
    {
        var set = saved == null ? new HashSet<string>() : new HashSet<string>(saved.Where(IsKnown), StringComparer.Ordinal);
        return DefaultOrder.Where(set.Contains).ToList();
    }

    /// <summary>
    /// <paramref name="order"/> with <paramref name="key"/> swapped with the nearest section
    /// above (<paramref name="direction"/> &lt; 0) or below that <paramref name="isShown"/> says is
    /// on the page: sections the page does not show (hidden, or with nothing to show) are
    /// stepped over, so every move visibly moves the section. Unchanged when there is none.
    /// </summary>
    public static List<string> Move(IReadOnlyList<string> order, string key, int direction, Func<string, bool> isShown)
    {
        var result = NormalizeOrder(order);
        var from = result.IndexOf(key);
        if (from < 0 || direction == 0) return result;
        var step = Math.Sign(direction);
        for (var i = from + step; i >= 0 && i < result.Count; i += step)
        {
            if (!isShown(result[i])) continue;
            result.RemoveAt(from);
            result.Insert(i, key);
            break;
        }
        return result;
    }

    /// <summary>Whether <see cref="Move"/> would move <paramref name="key"/>.</summary>
    public static bool CanMove(IReadOnlyList<string> order, string key, int direction, Func<string, bool> isShown)
    {
        var from = order.ToList().IndexOf(key);
        if (from < 0 || direction == 0) return false;
        var step = Math.Sign(direction);
        for (var i = from + step; i >= 0 && i < order.Count; i += step)
            if (isShown(order[i])) return true;
        return false;
    }
}
