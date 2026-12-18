using Noctis.Models;

namespace Noctis.Services;

/// <summary>
/// Pure ranking logic for the Home page's time-aware rows, computed entirely
/// from the local play log (no cloud).
/// </summary>
public static class HomeRowsBuilder
{
    /// <summary>
    /// Minimum number of tracks a history row needs to be worth showing;
    /// rows shorter than this are hidden entirely.
    /// </summary>
    public const int MinRowItems = 4;

    /// <summary>The string key of the time-of-day rotation's title for the current hour
    /// ("Morning rotation"); the app reads it in its language.</summary>
    public static string DaypartKey(int hour) => hour switch
    {
        >= 5 and < 12 => "Home.MorningRotation",
        >= 12 and < 17 => "Home.AfternoonRotation",
        >= 17 and < 22 => "Home.EveningRotation",
        _ => "Home.LateNightRotation",
    };

    /// <summary>
    /// Tracks the user keeps playing around this time of day: non-skipped plays
    /// within ±2 hours of the current hour over the past 90 days, at least 2 plays.
    /// </summary>
    public static List<Guid> BuildTimeOfDayRotation(
        IReadOnlyList<PlayHistoryEvent> events, DateTime nowLocal, int top = 6,
        ISet<Guid>? exclude = null)
    {
        var cutoff = nowLocal.AddDays(-90);
        int center = nowLocal.Hour;

        bool InWindow(int hour)
        {
            var diff = Math.Abs(hour - center);
            return Math.Min(diff, 24 - diff) <= 2;
        }

        return events
            .Where(e => !e.Skipped && (exclude == null || !exclude.Contains(e.TrackId)))
            .Select(e => new { e.TrackId, Local = e.PlayedAtUtc.ToLocalTime() })
            .Where(x => x.Local >= cutoff && InWindow(x.Local.Hour))
            .GroupBy(x => x.TrackId)
            .Where(g => g.Count() >= 2)
            .OrderByDescending(g => g.Count())
            .Take(top)
            .Select(g => g.Key)
            .ToList();
    }

    /// <summary>Most-played tracks of the last two weeks (min 3 non-skipped plays).</summary>
    public static List<Guid> BuildHeavyRotation(
        IReadOnlyList<PlayHistoryEvent> events, DateTime nowLocal, int top = 6,
        ISet<Guid>? exclude = null)
    {
        var cutoff = nowLocal.AddDays(-14);
        return events
            .Where(e => !e.Skipped && e.PlayedAtUtc.ToLocalTime() >= cutoff
                        && (exclude == null || !exclude.Contains(e.TrackId)))
            .GroupBy(e => e.TrackId)
            .Where(g => g.Count() >= 3)
            .OrderByDescending(g => g.Count())
            .Take(top)
            .Select(g => g.Key)
            .ToList();
    }

    /// <summary>
    /// Tracks recently played again after a long break: a non-skipped play within
    /// the last two weeks whose previous play was at least 60 days earlier.
    /// Ordered by gap length, longest rediscovery first.
    /// </summary>
    public static List<Guid> BuildRediscovered(
        IReadOnlyList<PlayHistoryEvent> events, DateTime nowLocal, int top = 6,
        ISet<Guid>? exclude = null)
    {
        var recentCutoff = nowLocal.AddDays(-14);
        var minGap = TimeSpan.FromDays(60);

        return events
            .Where(e => !e.Skipped && (exclude == null || !exclude.Contains(e.TrackId)))
            .GroupBy(e => e.TrackId)
            .Select(g =>
            {
                var plays = g.Select(e => e.PlayedAtUtc.ToLocalTime()).OrderBy(t => t).ToList();
                var firstRecent = plays.FirstOrDefault(t => t >= recentCutoff);
                if (firstRecent == default) return (TrackId: g.Key, Gap: TimeSpan.Zero);
                var lastBefore = plays.LastOrDefault(t => t < firstRecent);
                if (lastBefore == default) return (TrackId: g.Key, Gap: TimeSpan.Zero);
                return (TrackId: g.Key, Gap: firstRecent - lastBefore);
            })
            .Where(x => x.Gap >= minGap)
            .OrderByDescending(x => x.Gap)
            .Take(top)
            .Select(x => x.TrackId)
            .ToList();
    }

    /// <summary>
    /// The newest <paramref name="scan"/> play-log events (the log is oldest-first) as tracks,
    /// newest first; unresolved ids are skipped. Duplicates are left in — callers dedupe by
    /// track or album themselves. Shared by the desktop Home and the phone Library/Home.
    /// </summary>
    public static List<Track> BuildRecentFromLog(IReadOnlyList<PlayHistoryEvent> events, Func<Guid, Track?> resolve, int scan)
    {
        var result = new List<Track>(Math.Min(scan, events.Count));
        var floor = Math.Max(0, events.Count - scan);
        for (var i = events.Count - 1; i >= floor; i--)
        {
            var track = resolve(events[i].TrackId);
            if (track != null) result.Add(track);
        }
        return result;
    }

    /// <summary>
    /// The library's newest album by date added (an album's newest track, as the Albums page's
    /// Date Added sort), played or not: Home's "Recently added" card. Ties fall back to the
    /// album name so a folder added in one go gives the same album every time. Null when no
    /// album has a song.
    /// </summary>
    public static (Album Album, DateTime Added)? NewestAlbum(IEnumerable<Album> albums)
    {
        (Album Album, DateTime Added)? best = null;
        foreach (var a in albums)
        {
            if (a.ActionTracks is not { Count: > 0 } tracks) continue;
            var added = tracks.Max(t => t.DateAdded);
            if (best is not { } b || added > b.Added
                || (added == b.Added && StringComparer.CurrentCultureIgnoreCase.Compare(a.Name, b.Album.Name) < 0))
                best = (a, added);
        }
        return best;
    }

    /// <summary>An album and how often it was played.</summary>
    public readonly record struct AlbumPlays(Guid AlbumId, long Plays);

    /// <summary>
    /// The album played most in the last seven local days (today and the six before, the
    /// window Listening History calls "This Week"): plays that were not skipped, counted by the
    /// album of the song <paramref name="albumOf"/> resolves (songs it can't place are left out).
    /// Ties go to the album played most recently. Null when nothing was played this week.
    /// </summary>
    /// <param name="events">The play log, oldest first.</param>
    public static AlbumPlays? TopAlbumThisWeek(IReadOnlyList<PlayHistoryEvent> events, Func<Guid, Guid?> albumOf,
        DateTime nowUtc, TimeZoneInfo? zone = null)
    {
        zone ??= TimeZoneInfo.Local;
        var today = TimeZoneInfo.ConvertTimeFromUtc(AsUtc(nowUtc), zone).Date;
        var first = today.AddDays(-6);
        var stopBefore = AsUtc(first).AddDays(-1);
        var plays = new Dictionary<Guid, (long Plays, int Newest)>();
        var order = 0;
        // Oldest first: walk back from the newest play and stop once past the window.
        for (var i = events.Count - 1; i >= 0; i--)
        {
            var e = events[i];
            var utc = AsUtc(e.PlayedAtUtc);
            if (utc < stopBefore) break;
            var day = TimeZoneInfo.ConvertTimeFromUtc(utc, zone).Date;
            if (day < first || day > today || e.Skipped) continue;
            if (albumOf(e.TrackId) is not { } album || album == Guid.Empty) continue;
            order++;
            plays[album] = plays.TryGetValue(album, out var p) ? (p.Plays + 1, p.Newest) : (1, order);
        }
        if (plays.Count == 0) return null;
        var top = plays.OrderByDescending(kv => kv.Value.Plays).ThenBy(kv => kv.Value.Newest).First();
        return new AlbumPlays(top.Key, top.Value.Plays);
    }

    /// <summary>
    /// The album with the most plays of all time (its songs' play counts added up): the
    /// fallback for the "Most played" card in a week with no plays. Ties go to the album name.
    /// Null when nothing was ever played.
    /// </summary>
    public static AlbumPlays? TopAlbumAllTime(IEnumerable<Track> tracks)
    {
        var plays = new Dictionary<Guid, long>();
        foreach (var t in tracks)
        {
            if (t.PlayCount <= 0 || t.AlbumId == Guid.Empty) continue;
            plays[t.AlbumId] = plays.GetValueOrDefault(t.AlbumId) + t.PlayCount;
        }
        if (plays.Count == 0) return null;
        var top = plays.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key).First();
        return new AlbumPlays(top.Key, top.Value);
    }

    /// <summary>An artist, their plays (all their songs' play counts) and how many songs they have.</summary>
    public readonly record struct ArtistPlays(string Name, long Plays, int Songs);

    /// <summary>
    /// Artists by total play count across their songs (the album-artist grouping the library
    /// keeps), the "Unknown Artist" sentinel left out; at most <paramref name="max"/>. Each
    /// carries how many songs the library has by them, played or not.
    /// </summary>
    public static List<ArtistPlays> RankArtists(IEnumerable<Track> tracks, int max)
    {
        var plays = new Dictionary<string, (long Plays, int Songs)>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in tracks)
        {
            var name = t.GroupingArtist;
            if (string.IsNullOrWhiteSpace(name) ||
                string.Equals(name, "Unknown Artist", StringComparison.OrdinalIgnoreCase))
                continue;
            var c = plays.GetValueOrDefault(name);
            plays[name] = (c.Plays + Math.Max(0, t.PlayCount), c.Songs + 1);
        }
        return plays
            .Where(kv => kv.Value.Plays > 0)
            .OrderByDescending(kv => kv.Value.Plays)
            .Take(Math.Max(0, max))
            .Select(kv => new ArtistPlays(kv.Key, kv.Value.Plays, kv.Value.Songs))
            .ToList();
    }

    private static DateTime AsUtc(DateTime d) => d.Kind == DateTimeKind.Utc ? d : DateTime.SpecifyKind(d, DateTimeKind.Utc);

    /// <summary>
    /// The most recent distinct tracks from a newest-first history: a track that was played
    /// twice keeps only its newest position.
    /// </summary>
    public static List<Track> BuildLastPlayed(IEnumerable<Track> historyNewestFirst, int max)
    {
        var seen = new HashSet<Guid>();
        var result = new List<Track>(max);
        foreach (var t in historyNewestFirst)
        {
            if (!seen.Add(t.Id)) continue;
            result.Add(t);
            if (result.Count >= max) break;
        }
        return result;
    }
}
