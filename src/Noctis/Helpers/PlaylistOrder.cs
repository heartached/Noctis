using System.Globalization;
using Noctis.Localization;
using Noctis.Models;

namespace Noctis.Helpers;

/// <summary>
/// GitHub #285: the order of the playlists wherever they are listed to open or to pick from:
/// the Playlists page, the Add to Playlist dialog and the sidebar. One setting
/// (AppSettings.PlaylistsSortMode) with the Playlists page's Sort choices: "default" (the
/// user's own order: drags, New Playlist position), "name", "created", "modified", "tracks".
/// Every sort is stable, so playlists that tie keep the user's own order.
/// </summary>
public static class PlaylistOrder
{
    public const string Default = "default";

    /// <summary>The choices in menu order.</summary>
    public static IReadOnlyList<string> Modes { get; } = new[] { Default, "name", "created", "modified", "tracks" };

    /// <summary>A known mode, else "default" (an older or hand-edited settings file).</summary>
    public static string Normalize(string? mode)
        => mode is "name" or "created" or "modified" or "tracks" ? mode : Default;

    /// <summary>The Playlists page's Sort menu label of <paramref name="mode"/>.</summary>
    public static string Label(string? mode) => Normalize(mode) switch
    {
        "name" => Loc.T("Main.Name"),
        "created" => Loc.T("Main.RecentlyCreated"),
        "modified" => Loc.T("Main.RecentlyModified"),
        "tracks" => Loc.T("Main.TrackCount"),
        _ => Loc.T("Main.Default"),
    };

    /// <summary>Names as a person reads them: case-insensitive, by the current culture's
    /// alphabet ("Éclair" with the E's), numbers by value ("Mix 2" before "Mix 10").</summary>
    public static IComparer<string?> NameComparer { get; } = new NameOrder();

    /// <summary>
    /// <paramref name="items"/> in <paramref name="mode"/>'s order, as a new list: Name A to Z,
    /// the dates newest first, Track count most first; "default" keeps the given order.
    /// </summary>
    public static List<T> Sort<T>(IEnumerable<T> items, string? mode, Func<T, string> name,
        Func<T, DateTime> created, Func<T, DateTime> modified, Func<T, int> tracks)
        => Normalize(mode) switch
        {
            "name" => items.OrderBy(name, NameComparer).ToList(),
            "created" => items.OrderByDescending(created).ToList(),
            "modified" => items.OrderByDescending(modified).ToList(),
            "tracks" => items.OrderByDescending(tracks).ToList(),
            _ => items.ToList(),
        };

    /// <summary>Playlist rows: the name and the song count they show, the dates of their
    /// playlist (<paramref name="playlistOf"/>; none = oldest).</summary>
    public static List<PlaylistNavItem> Sort(IEnumerable<PlaylistNavItem> items, string? mode, Func<PlaylistNavItem, Playlist?> playlistOf)
        => Sort(items, mode, i => i.Label,
            i => playlistOf(i)?.CreatedAt ?? DateTime.MinValue,
            i => playlistOf(i)?.ModifiedAt ?? DateTime.MinValue,
            i => i.TrackCount);

    /// <summary>Looks rows' playlists up by id, once per list.</summary>
    public static Func<PlaylistNavItem, Playlist?> Lookup(IEnumerable<Playlist> playlists)
    {
        var byId = new Dictionary<Guid, Playlist>();
        foreach (var p in playlists) byId.TryAdd(p.Id, p);
        return i => i.PlaylistId is { } id ? byId.GetValueOrDefault(id) : null;
    }

    private sealed class NameOrder : IComparer<string?>
    {
        /// <summary>Set once the culture compare refused numeric ordering (NLS or invariant
        /// globalization mode): the ordinal natural compare takes over.</summary>
        private static bool _numericUnsupported;

        public int Compare(string? x, string? y)
        {
            if (!_numericUnsupported)
            {
                try
                {
                    return CultureInfo.CurrentCulture.CompareInfo.Compare(x, y,
                        CompareOptions.IgnoreCase | CompareOptions.NumericOrdering);
                }
                catch (Exception e) when (e is ArgumentException or PlatformNotSupportedException)
                {
                    _numericUnsupported = true;
                }
            }
            return NaturalStringComparer.Instance.Compare(x, y);
        }
    }
}
