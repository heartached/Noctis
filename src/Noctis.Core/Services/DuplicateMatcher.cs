using System.Text;
using Noctis.Models;

namespace Noctis.Services;

/// <summary>A set of tracks judged to be duplicates, with a suggested copy to keep.</summary>
public sealed record DuplicateGroup(IReadOnlyList<Track> Tracks, Guid SuggestedKeepId);

/// <summary>
/// Pure duplicate detection: groups tracks that share a normalized artist+title and have
/// durations within a tolerance, then nominates the highest-quality copy to keep. No I/O —
/// all inputs come from the already-scanned <see cref="Track"/> metadata.
/// </summary>
public static class DuplicateMatcher
{
    public const int DefaultDurationToleranceSeconds = 2;

    public static IReadOnlyList<DuplicateGroup> FindDuplicates(
        IEnumerable<Track> tracks, int durationToleranceSeconds = DefaultDurationToleranceSeconds)
    {
        var groups = new List<DuplicateGroup>();

        var byKey = tracks
            .Where(t => t is not null && !string.IsNullOrWhiteSpace(t.FilePath))
            .GroupBy(NormalizeKey);

        foreach (var keyGroup in byKey)
        {
            if (string.IsNullOrEmpty(keyGroup.Key)) continue;

            // Within a title/artist key, split into clusters whose durations are close.
            // The cluster anchor is its first (shortest) member, which prevents a long
            // chain of small steps from merging genuinely different-length recordings.
            var ordered = keyGroup.OrderBy(t => t.Duration).ToList();
            var cluster = new List<Track>();
            var anchor = TimeSpan.Zero;

            foreach (var t in ordered)
            {
                if (cluster.Count == 0)
                {
                    cluster.Add(t);
                    anchor = t.Duration;
                }
                else if (Math.Abs((t.Duration - anchor).TotalSeconds) <= durationToleranceSeconds)
                {
                    cluster.Add(t);
                }
                else
                {
                    FlushCluster(cluster, groups);
                    cluster = new List<Track> { t };
                    anchor = t.Duration;
                }
            }
            FlushCluster(cluster, groups);
        }

        return groups;
    }

    private static void FlushCluster(List<Track> cluster, List<DuplicateGroup> groups)
    {
        if (cluster.Count < 2) return;
        groups.Add(new DuplicateGroup(cluster.ToList(), PickKeep(cluster).Id));
    }

    /// <summary>Best copy to keep: lossless first, then depth/rate/bitrate, then largest file,
    /// then by path (the same copies always give the same answer, whatever order they came in).</summary>
    public static Track PickKeep(IEnumerable<Track> tracks) => KeepOrder(tracks).First();

    /// <summary>The copies in <see cref="PickKeep"/>'s order: the one to keep first.</summary>
    internal static IOrderedEnumerable<Track> KeepOrder(IEnumerable<Track> tracks) => ByQuality(tracks)
        .ThenByDescending(t => t.FileSize)
        .ThenBy(t => t.FilePath, StringComparer.OrdinalIgnoreCase)
        .ThenBy(t => t.Id);

    /// <summary>True when <paramref name="a"/> comes before <paramref name="b"/> in <see cref="KeepOrder"/>.</summary>
    internal static bool KeepsBefore(Track a, Track b) => ReferenceEquals(KeepOrder(new[] { b, a }).First(), a);

    /// <summary>The copies best audio first: lossless, then bit depth, sample rate, bitrate.</summary>
    internal static IOrderedEnumerable<Track> ByQuality(IEnumerable<Track> tracks) => tracks
        .OrderByDescending(t => t.IsLossless)
        .ThenByDescending(t => t.BitsPerSample)
        .ThenByDescending(t => t.SampleRate)
        .ThenByDescending(t => t.Bitrate);

    /// <summary>The key Find Duplicates groups by: artist, title and album edition; empty when the
    /// artist or title is unknown.</summary>
    internal static string SongKey(Track t) => NormalizeKey(t);

    private static string NormalizeKey(Track t)
    {
        var artist = Normalize(t.PrimaryArtist);
        var title = Normalize(t.Title);
        if (artist.Length == 0 || title.Length == 0) return string.Empty;
        // Album is part of the key. Without it, a song that appears on its studio album
        // AND on a greatest-hits / soundtrack / deluxe release matched on artist+title
        // with an identical duration and landed in one group — where the dialog pre-ticks
        // every non-keep row for deletion. Those are different releases, not duplicates.
        //
        // The edition suffix is normalized away first, so "Album" and
        // "Album (Deluxe Edition)" still group together — that IS a genuine duplicate.
        var album = Normalize(Helpers.AlbumTitle.NormalizeForEdition(t.Album));
        return artist + "" + title + "" + album;
    }

    /// <summary>
    /// "Skip songs you already have" (Settings › Folders and scanning): <paramref name="a"/> and
    /// <paramref name="b"/> are the same song on the same release. Find Duplicates' rule (the
    /// same artist, title and album edition, lengths within the tolerance) and, because nobody
    /// looks at the pair before a file is left out: both lengths known, the same disc, the same
    /// explicit mark, a release named clean / edited / censored only with another one, and a
    /// single or EP only with a single or EP. "Song (Live)" or "Song (Remix)" is another title.
    /// </summary>
    public static bool IsSameSong(Track a, Track b, int durationToleranceSeconds = DefaultDurationToleranceSeconds)
    {
        var key = NormalizeKey(a);
        return key.Length > 0 && key == NormalizeKey(b) && SameSongOnKey(a, b, durationToleranceSeconds);
    }

    /// <summary><see cref="IsSameSong"/> for two tracks already known to share <see cref="NormalizeKey"/>.</summary>
    internal static bool SameSongOnKey(Track a, Track b, int durationToleranceSeconds)
        => a.Duration > TimeSpan.Zero && b.Duration > TimeSpan.Zero
           && Math.Abs((a.Duration - b.Duration).TotalSeconds) <= durationToleranceSeconds
           && Disc(a) == Disc(b)
           && a.IsExplicit == b.IsExplicit
           && NamedClean(a) == NamedClean(b)
           && SingleOrEp(a) == SingleOrEp(b);

    private static int Disc(Track t) => t.DiscNumber <= 0 ? 1 : t.DiscNumber;

    private static readonly System.Text.RegularExpressions.Regex CleanWords =
        new(@"(?<![A-Za-z0-9])(clean|edited|censored)(?![A-Za-z0-9])",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static readonly System.Text.RegularExpressions.Regex SingleSuffix =
        new(@"(?:\s-\s*(single|ep)|[\(\[]\s*(single|ep)\s*[\)\]])\s*$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static bool NamedClean(Track t) => CleanWords.IsMatch(t.Album ?? string.Empty);

    /// <summary>Tagged (or set) a single or EP, or named one ("Song - Single", "Song (EP)"): the
    /// album key reads both as the album of the same name.</summary>
    private static bool SingleOrEp(Track t)
        => ((t.ReleaseTypeFromTag || t.IsReleaseTypeOverridden) && t.ReleaseType is ReleaseType.Single or ReleaseType.EP)
           || SingleSuffix.IsMatch(t.Album ?? string.Empty);

    /// <summary>Lower case, letters and digits only: "Song (Live)" stays apart from "Song".</summary>
    internal static string Normalize(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return string.Empty;
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s.ToLowerInvariant())
            if (char.IsLetterOrDigit(ch)) sb.Append(ch);
        return sb.ToString();
    }
}

/// <summary>
/// The songs a scan or import already has, by <see cref="DuplicateMatcher"/>'s song key, for
/// "Skip songs you already have". A kept song (in the library) always stays; a new one (found
/// by this pass) gives way to a better copy of it found later in the same pass, by
/// <see cref="DuplicateMatcher.PickKeep"/>'s order. One dictionary lookup per file, no pairwise pass.
/// <para>On top of <see cref="DuplicateMatcher.IsSameSong"/>, track numbers (lead review 12-16: an
/// album's "Interlude" 3 and 9, same title and length, are two songs):</para>
/// <list type="bullet">
/// <item>Two files in one folder whose track numbers are both known and differ are two songs, and
/// a folder's new files never stay out for each other.</item>
/// <item>When either folder holds more than one song on the key (the library's album, or the new
/// folder: <see cref="CountPending"/> counts a pass's files before it decides any), a copy matches
/// only the one with its own track number.</item>
/// <item>One song on the key on both sides: the numbers do not matter (a deluxe edition numbers it
/// differently and is still the same song).</item>
/// </list>
/// Not thread-safe: the caller locks.
/// </summary>
public sealed class KnownSongIndex
{
    private sealed record Entry(Track Track, bool Kept, string Folder);

    private readonly Dictionary<string, List<Entry>> _byKey = new(StringComparer.Ordinal);
    /// <summary>Songs per key in each folder, library and new apart. Only ever grows: a file that
    /// stayed out is still in its folder, so the answer does not depend on the order of decisions.</summary>
    private readonly Dictionary<(string Key, string Folder, bool Kept), int> _folderCounts = new();
    private readonly HashSet<(Guid Id, bool Kept)> _counted = new();
    private readonly int _tolerance;

    public KnownSongIndex(int durationToleranceSeconds = DuplicateMatcher.DefaultDurationToleranceSeconds)
        => _tolerance = durationToleranceSeconds;

    public int Count { get; private set; }

    /// <summary>A song in the library: never given up for another copy.</summary>
    public void AddKept(Track track) => Add(track, kept: true);

    /// <summary>A song this pass found: a better copy found later replaces it.</summary>
    public void AddNew(Track track) => Add(track, kept: false);

    /// <summary>A file this pass will offer: counted in its folder before anything is decided.</summary>
    public void CountPending(Track track)
    {
        var key = KeyOf(track);
        if (key.Length > 0) CountIn(track, key, FolderOf(track), kept: false);
    }

    private void Add(Track track, bool kept)
    {
        var key = KeyOf(track);
        if (key.Length == 0) return;
        var folder = FolderOf(track);
        CountIn(track, key, folder, kept);
        if (!_byKey.TryGetValue(key, out var list)) _byKey[key] = list = new List<Entry>(1);
        list.Add(new Entry(track, kept, folder));
        Count++;
    }

    private void CountIn(Track track, string key, string folder, bool kept)
    {
        if (!_counted.Add((track.Id, kept))) return;
        _folderCounts[(key, folder, kept)] = _folderCounts.GetValueOrDefault((key, folder, kept)) + 1;
    }

    private static string KeyOf(Track track)
        => track.Duration > TimeSpan.Zero ? DuplicateMatcher.SongKey(track) : string.Empty;

    private static string FolderOf(Track track)
    {
        var folder = Path.GetDirectoryName(track.FilePath) ?? string.Empty;
        return OperatingSystem.IsLinux() ? folder : folder.ToUpperInvariant();
    }

    public void Remove(Track track)
    {
        var key = DuplicateMatcher.SongKey(track);
        if (_byKey.TryGetValue(key, out var list) && list.RemoveAll(e => ReferenceEquals(e.Track, track)) > 0)
            Count--;
    }

    /// <summary>Whether <paramref name="candidate"/> (a new file) is the same song as the library's
    /// <paramref name="kept"/>, by this index's folder counts.</summary>
    public bool SameSong(Track candidate, Track kept)
    {
        var key = KeyOf(candidate);
        return key.Length > 0 && key == KeyOf(kept)
               && SameSong(candidate, FolderOf(candidate), kept, FolderOf(kept), otherKept: true, key);
    }

    private bool SameSong(Track candidate, string candidateFolder, Track other, string otherFolder, bool otherKept, string key)
    {
        if (!DuplicateMatcher.SameSongOnKey(candidate, other, _tolerance)) return false;
        var known = candidate.TrackNumber > 0 && other.TrackNumber > 0;
        if (string.Equals(candidateFolder, otherFolder, StringComparison.Ordinal))
        {
            if (!otherKept) return false;
            if (known && candidate.TrackNumber != other.TrackNumber) return false;
        }
        var several = _folderCounts.GetValueOrDefault((key, candidateFolder, false)) > 1
                      || _folderCounts.GetValueOrDefault((key, otherFolder, otherKept)) > 1;
        return !several || (known && candidate.TrackNumber == other.TrackNumber);
    }

    /// <summary>The copy <paramref name="candidate"/> is the same song as, or null: a kept song
    /// first (the first in keep order), then a new one. A copy with the candidate's own id (the
    /// same file reached twice through two music folders) is not another copy.
    /// <paramref name="isPresent"/>, when given, is asked about kept songs only.</summary>
    public Track? Match(Track candidate, Func<Track, bool>? isPresent = null)
        => Find(candidate, isPresent).Track;

    /// <summary>As <see cref="Match"/>, saying whether the copy is a kept one.</summary>
    public (Track? Track, bool Kept) Find(Track candidate, Func<Track, bool>? isPresent = null)
    {
        var key = KeyOf(candidate);
        if (key.Length == 0 || !_byKey.TryGetValue(key, out var list)) return (null, false);
        var folder = FolderOf(candidate);
        Track? kept = null, fresh = null;
        foreach (var e in list)
        {
            var t = e.Track;
            if (t.Id == candidate.Id || !SameSong(candidate, folder, t, e.Folder, e.Kept, key)) continue;
            if (e.Kept)
            {
                if (kept != null && !DuplicateMatcher.KeepsBefore(t, kept)) continue;
                if (isPresent != null && !isPresent(t)) continue;
                kept = t;
            }
            else if (fresh == null || DuplicateMatcher.KeepsBefore(t, fresh))
            {
                fresh = t;
            }
        }
        return kept != null ? (kept, true) : (fresh, false);
    }

    /// <summary>
    /// A pass offers a file it found: null when it goes in (and is now known), else the copy it
    /// stays out for. A new copy it is better than goes out in its stead (<paramref name="replaced"/>).
    /// </summary>
    public Track? Offer(Track candidate, out Track? replaced, Func<Track, bool>? isPresent = null)
    {
        replaced = null;
        var (match, kept) = Find(candidate, isPresent);
        if (match == null)
        {
            AddNew(candidate);
            return null;
        }
        if (kept || !DuplicateMatcher.KeepsBefore(candidate, match)) return match;
        Remove(match);
        AddNew(candidate);
        replaced = match;
        return null;
    }
}
