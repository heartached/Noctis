namespace Noctis.Services;

/// <summary>What a delete did: files trashed, removed copies whose releases now list the kept
/// copy instead, and the bytes the trashed files took.</summary>
public sealed record DeleteLinkResult(int Trashed, int Linked, long FreedBytes);

/// <summary>
/// Finds duplicate tracks in the local library and deletes user-selected copies.
/// Deletion is preview-driven: the caller decides exactly which track IDs to remove.
/// </summary>
public interface IDuplicateFinderService
{
    /// <summary>Scans the local library for duplicate groups off the UI thread.</summary>
    Task<IReadOnlyList<DuplicateGroup>> FindAsync(
        int durationToleranceSeconds = DuplicateMatcher.DefaultDurationToleranceSeconds,
        CancellationToken ct = default);

    /// <summary>Link &amp; Save Space: the same song on different releases (<see cref="ReleaseLinkMatcher"/>).</summary>
    Task<ReleaseLinkScan> FindReleaseCopiesAsync(CancellationToken ct = default)
        => Task.FromResult(ReleaseLinkScan.Empty);

    /// <summary>
    /// Deletes the given tracks' files (to the recycle bin on Windows, permanently elsewhere)
    /// and removes them from the library. Returns the number of files deleted.
    /// </summary>
    Task<int> DeleteAsync(IReadOnlyList<Guid> trackIds, CancellationToken ct = default);

    /// <summary>
    /// <see cref="DeleteAsync"/>, then for every copy that really left and has a kept copy in
    /// <paramref name="keptCopyOf"/> on another release: that release (and any other that listed
    /// the copy) lists the kept copy at the removed copy's place, in one link call. A removed
    /// favourite makes the kept copy a favourite; its plays (count, last played, logged plays) and
    /// a higher rating go to the kept copy too. <paramref name="moveLyrics"/>: a removed copy's
    /// lyric sidecars go to a kept copy that has none. <paramref name="carryExplicit"/> (Link &amp;
    /// Save Space, whose matcher pairs an explicit copy with an untagged one only on agreeing
    /// evidence): a removed explicit copy leaves its kept copy marked explicit, in the file too.
    /// </summary>
    async Task<DeleteLinkResult> DeleteAndLinkAsync(IReadOnlyList<Guid> trackIds, IReadOnlyDictionary<Guid, Guid> keptCopyOf,
        bool moveLyrics, bool carryExplicit = false, CancellationToken ct = default)
        => new(await DeleteAsync(trackIds, ct), 0, 0);
}
