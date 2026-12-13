using Noctis.Models;

namespace Noctis.Services;

/// <summary>
/// One-time repair (12-13) of play counts a sync with another computer left short. Until 12-13 a
/// play arriving from the other computer was not counted (the songs' state was to bring the count,
/// and the higher count won), so a song played on both computers between two syncs kept one of the
/// two plays in its count while both plays are in the log. A song's count holds every play of it
/// in the log (plus a base no log holds), so a count below them is short.
/// <para>Safe: a count is only ever raised, never lowered (the base is unknown); to at most the
/// plays logged, and by at most the plays of the song that came from another device (only those
/// can be the uncounted ones). So a count the user reset (Track info › Reset play count keeps the
/// log) or set lower with a "replace" import comes back no higher than its plays from other
/// devices allow, and a song only ever played on this computer is never touched. Runs once
/// (<see cref="AppSettings.PlayCountRepairVersion"/>); the raised counts are saved as user state,
/// so the sync ledger records them and they travel as any change does.</para>
/// </summary>
public static class PlayCountRepair
{
    public const int Version = 1;

    /// <summary>The songs whose count is below their plays in the log: the count they get.</summary>
    public static List<(Track Track, int Count, DateTime LatestPlay)> ShortOfTheLog(IEnumerable<Track> tracks, IReadOnlyList<PlayHistoryEvent> events)
    {
        var byTrack = new Dictionary<Guid, (int Logged, int Other, DateTime Latest)>();
        var seen = new HashSet<Guid>();
        foreach (var e in events)
        {
            if (e is null) continue;
            if (e.Id is { } id && !seen.Add(id)) continue; // a play once, whatever the log holds
            byTrack.TryGetValue(e.TrackId, out var n);
            byTrack[e.TrackId] = (n.Logged + 1, n.Other + (e.Device is null ? 0 : 1), e.PlayedAtUtc > n.Latest ? e.PlayedAtUtc : n.Latest);
        }
        var result = new List<(Track, int, DateTime)>();
        foreach (var t in tracks)
        {
            if (t.IsExternal || !byTrack.TryGetValue(t.Id, out var n) || n.Other == 0 || t.PlayCount >= n.Logged) continue;
            var count = (int)Math.Min(n.Logged, (long)t.PlayCount + n.Other);
            result.Add((t, count, n.Latest));
        }
        return result;
    }

    /// <summary>
    /// Runs the repair once, after the library and the log have loaded: the counting off the
    /// calling thread, the counts written through <paramref name="onLibraryThread"/> (the UI
    /// thread in the app: PlayCount is observable), then saved. Not stamped done while the library
    /// or the log is empty (a library that failed to load must not use up the one run). Returns
    /// the songs raised.
    /// </summary>
    public static async Task<int> RunOnceAsync(ILibraryService library, IPlayHistoryService history, IPersistenceService persistence,
        Func<Action, Task> onLibraryThread)
    {
        var settings = await persistence.LoadSettingsAsync().ConfigureAwait(false);
        if (settings.PlayCountRepairVersion >= Version) return 0;
        var tracks = library.Tracks.ToList();
        var events = history.Events;
        if (tracks.Count == 0 || events.Count == 0) return 0;

        var shortOf = ShortOfTheLog(tracks, events);
        var changed = new List<Track>();
        if (shortOf.Count > 0)
            await onLibraryThread(() =>
            {
                foreach (var (t, count, latest) in shortOf)
                {
                    if (t.PlayCount >= count) continue; // counted meanwhile
                    t.PlayCount = count;
                    if (t.LastPlayed is not { } last || latest > Utc(last)) t.LastPlayed = latest;
                    changed.Add(t);
                }
            }).ConfigureAwait(false);
        if (changed.Count > 0)
        {
            await library.SaveTrackUserStateAsync(changed).ConfigureAwait(false);
            await onLibraryThread(library.NotifyMetadataChanged).ConfigureAwait(false);
            DebugLogger.Info(DebugLogger.Category.State, "PlayCountRepair", $"raised {changed.Count} songs to their logged plays");
        }
        await persistence.UpdateSettingsAsync(s => s.PlayCountRepairVersion = Math.Max(s.PlayCountRepairVersion, Version)).ConfigureAwait(false);
        return changed.Count;
    }

    private static DateTime Utc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };
}
