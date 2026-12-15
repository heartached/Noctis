using Noctis.Models;

namespace Noctis.Services;

/// <summary>
/// Persistent log of playback events (plays and skips), used by the
/// Statistics page for the play log, hourly heatmap, and skip rates.
/// </summary>
public interface IPlayHistoryService
{
    /// <summary>Snapshot of all recorded events, oldest first.</summary>
    IReadOnlyList<PlayHistoryEvent> Events { get; }

    /// <summary>
    /// Loads the log off the calling thread. Call once during startup so the first
    /// <see cref="Events"/> access — which happens on the UI thread — doesn't pay for
    /// the file read.
    /// </summary>
    Task PreloadAsync();

    /// <summary>Records that playback of a track started.</summary>
    void RecordPlay(Track track);

    /// <summary>
    /// Records a play that started at <paramref name="playedUtc"/> (a phone's play, reported on its
    /// next sync: offline, that can be days later). The log stays oldest first. The default stamps
    /// it now (test doubles).
    /// </summary>
    void RecordPlay(Track track, DateTime playedUtc) => RecordPlay(track);

    /// <summary>Records that playback of a track started from a playlist (Statistics › Top
    /// Playlists). The default drops the playlist (test doubles).</summary>
    void RecordPlay(Track track, Guid playlistId, string playlistName) => RecordPlay(track);

    /// <summary>As above, logged by <paramref name="device"/> (a phone's sync device id; null: this
    /// computer). The default ignores the device (test doubles).</summary>
    void RecordPlay(Track track, DateTime playedUtc, string? device) => RecordPlay(track, playedUtc);

    /// <summary>Plays of a time span (UTC, first and last play) left the log (false) or came in
    /// from a linked computer (true). The default never raises it (test doubles).</summary>
    event Action<DateTime, DateTime, bool>? PlaysChanged { add { } remove { } }

    /// <summary>The plays that left the log (removed here or by a linked computer), raised with
    /// <see cref="PlaysChanged"/>: a Wrap day saved before the log trimmed part of it still holds
    /// them and takes them out (WrapArchiveService.PlaysLeftSavedDays). The default never raises
    /// it (test doubles).</summary>
    event Action<IReadOnlyList<PlayHistoryEvent>>? PlaysLeft { add { } remove { } }

    /// <summary>The cap took the oldest plays out of the log: the log as it was just before (a
    /// snapshot that still holds them, oldest first, never changed again) and how many of its first
    /// plays left. Raised outside the log's lock; the Wrap saves those days from it
    /// (WrapArchiveService.ArchiveDays). The default never raises it (test doubles).</summary>
    event Action<IReadOnlyList<PlayHistoryEvent>, int>? PlaysTrimmed { add { } remove { } }

    /// <summary>Plays removed from the log (Statistics › Play History), kept so the removal
    /// reaches a linked computer. The default has none (test doubles).</summary>
    IReadOnlyList<Sync.RemovedPlay> RemovedPlays => Array.Empty<Sync.RemovedPlay>();

    /// <summary>Names of the devices plays came from, by sync device id. The default has none.</summary>
    IReadOnlyDictionary<string, string> DeviceNames => EmptyNames;

    private static readonly IReadOnlyDictionary<string, string> EmptyNames = new Dictionary<string, string>();

    /// <summary>Remembers device names (a phone's on its plays, a linked computer's). The default does nothing.</summary>
    void NameDevices(IReadOnlyDictionary<string, string> names) { }

    /// <summary>
    /// Removes the plays with these ids (Statistics › Play History: one play, a day, or all) and
    /// remembers each removal, so it reaches a linked computer and the play never comes back from
    /// there. Returns the plays removed. The default removes nothing (test doubles).
    /// </summary>
    IReadOnlyList<PlayHistoryEvent> RemovePlays(IReadOnlyCollection<Guid> ids) => Array.Empty<PlayHistoryEvent>();

    /// <summary>
    /// Merges a linked computer's plays and removals (<see cref="Sync.PlaySync"/>): a play this log
    /// lacks is added in its place unless it was removed here; one it has takes the other's skip and
    /// longer listening time; a removal takes the play out. A play of <paramref name="ownDevice"/>
    /// becomes this computer's again. The default merges nothing (test doubles).
    /// </summary>
    Sync.PlayMergeResult MergePlays(IReadOnlyList<PlayHistoryEvent> plays, IReadOnlyList<Sync.RemovedPlay> removed, string? ownDevice)
        => Sync.PlayMergeResult.None;

    /// <summary>Marks the most recent play of the track as skipped.</summary>
    void RecordSkip(Track track);

    /// <summary>Sets how long the latest play of the track was actually heard (the phone's
    /// listening time). The default does nothing (test doubles).</summary>
    void SetListened(Track track, TimeSpan listened) { }

    /// <summary>Writes any pending events to disk immediately.</summary>
    Task FlushAsync();

    /// <summary>
    /// Points logged plays at the new ids of moved tracks (a track's id is derived from its
    /// path, so Organize Files and renames change it), as the playlists already are. Without
    /// it every moved song's history lost its album, genre and length in the statistics.
    /// The default does nothing (test doubles).
    /// </summary>
    void RemapTrackIds(IReadOnlyDictionary<Guid, Guid> remap) { }

    /// <summary>
    /// Drops every event older than <paramref name="cutoffUtc"/> (the phone's Keep History).
    /// Returns how many went. The default does nothing (test doubles).
    /// </summary>
    int PruneOlderThan(DateTime cutoffUtc) => 0;

    /// <summary>Forgets every event (the phone's Clear Listening History, Reset) and writes the empty
    /// log, removals and device names included: a fresh start, not a removal that travels.
    /// The default does nothing (test doubles).</summary>
    Task ClearAsync() => Task.CompletedTask;
}
