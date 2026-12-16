using Noctis.Models;

namespace Noctis.Services;

public enum AnimatedCoverScope
{
    Track,
    Album
}

public interface IAnimatedCoverService
{
    /// <summary>
    /// Returns the absolute path of the best animated cover for the track, or null.
    /// Lookup priority:
    ///   1. Track sidecar: <track>.mp4 / <track>.webm next to the audio file
    ///   2. Album sidecar: cover.mp4 / cover.webm in the track's folder
    ///   3. Track-scoped managed cache
    ///   4. Album-scoped managed cache
    ///   5. Automatically fetched (size-capped, evictable) cache — GitHub #167
    /// </summary>
    string? Resolve(Track track);

    /// <summary>
    /// <see cref="Resolve"/> without touching the music's drive (12-16: a sleeping external
    /// drive held the UI thread for seconds when an album page opened or a song started): the
    /// loops Noctis keeps itself are looked at, the music folder's own cover.mp4 / cover.webm is
    /// taken as it was when <see cref="Resolve"/> last looked there (none when never). For the UI
    /// thread, followed by <see cref="Resolve"/> off it.
    /// </summary>
    string? ResolveKnown(Track track) => Resolve(track);

    /// <summary>
    /// Copies sourcePath into the managed cache for the given scope, overwriting any existing entry.
    /// Returns the cache path. The songs of one album share one file (GitHub #287): with
    /// <see cref="AnimatedCoverScope.Track"/> the loop is saved for the album when the album has
    /// none of its own, nothing is copied when it is the album's loop already, and only a loop
    /// that differs from the album's is kept for that song alone.
    /// </summary>
    Task<string> ImportAsync(Track track, string sourcePath, AnimatedCoverScope scope);

    /// <summary>
    /// Removes the track's managed-cache entries — both the track-scoped and the
    /// album-scoped file, since <see cref="Resolve"/> falls back across scopes and
    /// removing only one would leave the cover showing. Retries briefly so a file
    /// still held open by a winding-down player session is not skipped silently.
    /// Sidecar files are NEVER deleted.
    /// </summary>
    Task RemoveAsync(Track track, AnimatedCoverScope scope);

    /// <summary>
    /// True when the album has an animated cover Noctis stored itself (saved, per-song or
    /// fetched automatically) — the kind "Remove Animated Artwork" can delete. A cover.mp4
    /// beside the music is the user's own file and does not count.
    /// </summary>
    bool HasStoredCover(IReadOnlyList<Track> albumTracks) => false;
}
