using System;
using System.Collections.Generic;
using System.Linq;
using Noctis.Services.MetadataSearch;

namespace Noctis.Services;

/// <summary>
/// Discord 12-15 (Otter): which songs of a partly owned album the library lacks, for the album
/// page's quiet "N more songs on this album" line. A song listed as missing that the user owns
/// is the worst outcome, so every doubt shows nothing at all:
/// <list type="bullet">
/// <item>Not looked up: no album or artist tag, a compilation, a multi-disc set, track totals
/// that disagree, two songs with one number, neither numbers nor a total, or an album the
/// tag's total says is complete.</item>
/// <item>A Deezer release is a candidate when it is the same album (<see
/// cref="DiscographyMatcher.Key"/>: editions, remasters, explicit and clean fold together), an
/// album or EP (never a single or a compilation), on one disc, and as long as the tag's track
/// total says when there is one (that picks standard, deluxe or anniversary).</item>
/// <item>It fits when EVERY owned song is on it: at its own number when it has one, the title
/// alike (featured credits and version words off, small spelling differences allowed) and the
/// length within 8 s or 5 %; without a number, by title alone and only when
/// one song alone answers. An owned song the release does not have means another release (or
/// a name the matcher cannot read, such as another script): that release is out.</item>
/// <item>The songs shown are those missing from every release that fits, at the same place on
/// each; a song placed elsewhere on another fitting release (a reversed collector's edition)
/// makes the answer unsure. A song the library has elsewhere by its base title (a single, a
/// live album) is left out.</item>
/// </list>
/// Pure and thread-safe.
/// </summary>
public static class AlbumGapMatcher
{
    /// <summary>One song of the album as the library has it (its tags).</summary>
    public sealed record OwnedSong(string? Title, int Number, int Disc = 1, int DiscCount = 1, int TrackTotal = 0,
        TimeSpan Duration = default, bool IsCompilation = false);

    /// <summary>One song of a release on Deezer.</summary>
    public sealed record ReleaseSong(string Title, int Position, int Disc, TimeSpan Duration, bool Explicit);

    /// <summary>A release on Deezer with its track list.</summary>
    public sealed record Release(long Id, string Title, string Kind, bool Explicit, string CoverUrl, IReadOnlyList<ReleaseSong> Songs);

    /// <summary>A song the album has and the library does not.</summary>
    public sealed record MissingSong(int Number, string Title, TimeSpan Duration, bool Explicit);

    public enum Verdict
    {
        /// <summary><see cref="Result.Songs"/> holds the songs to show.</summary>
        Missing,
        /// <summary>The library has every song (by the tag's total, or by the release).</summary>
        Complete,
        /// <summary>Not looked up: the tags give nothing to compare (no album, no numbers).</summary>
        NoTags,
        Compilation,
        MultiDisc,
        /// <summary>No release fits every owned song.</summary>
        NoMatch,
        /// <summary>The tags or the fitting releases disagree.</summary>
        Unsure,
    }

    public sealed record Result(Verdict Verdict, IReadOnlyList<MissingSong> Songs, Release? Release, string Reason)
    {
        public static Result Of(Verdict verdict, string reason) => new(verdict, Array.Empty<MissingSong>(), null, reason);
    }

    /// <summary>How far an owned song's length may be from the release's: 8 s, or 5 % of the
    /// longer one (a download from a video carries a second or two of silence).</summary>
    internal static bool LengthsAgree(TimeSpan a, TimeSpan b)
    {
        if (a <= TimeSpan.Zero || b <= TimeSpan.Zero) return true;
        var diff = Math.Abs((a - b).TotalSeconds);
        return diff <= Math.Max(8, 0.05 * Math.Max(a.TotalSeconds, b.TotalSeconds));
    }

    /// <summary>Whether an album is worth a lookup: null when it is, else why not (nothing is
    /// fetched for it). Runs on the tags alone.</summary>
    public static Result? Precheck(string? albumTitle, string? albumArtist, IReadOnlyList<OwnedSong> owned)
    {
        var title = albumTitle?.Trim() ?? string.Empty;
        if (title.Length == 0 || title.Equals("Unknown Album", StringComparison.OrdinalIgnoreCase))
            return Result.Of(Verdict.NoTags, "no album title");
        var artist = albumArtist?.Trim() ?? string.Empty;
        if (artist.Equals("Various Artists", StringComparison.OrdinalIgnoreCase)
            || artist.Equals("Various", StringComparison.OrdinalIgnoreCase)
            || artist.Equals("VA", StringComparison.OrdinalIgnoreCase))
            return Result.Of(Verdict.Compilation, "various artists");
        if (!ArtistDiscographyService.IsLookupName(artist)) return Result.Of(Verdict.NoTags, "no album artist");
        if (owned.Count == 0) return Result.Of(Verdict.NoTags, "no songs");
        if (owned.Any(o => o.IsCompilation)) return Result.Of(Verdict.Compilation, "compilation flag");
        if (owned.Any(o => o.Disc > 1 || o.DiscCount > 1)) return Result.Of(Verdict.MultiDisc, "more than one disc");
        if (owned.Any(o => DiscographyMatcher.SongKey(o.Title).Length == 0)) return Result.Of(Verdict.NoTags, "a song without a title");

        var totals = owned.Select(o => o.TrackTotal).Where(t => t > 0).Distinct().ToList();
        if (totals.Count > 1) return Result.Of(Verdict.Unsure, "track totals disagree");
        var total = totals.Count == 1 ? totals[0] : 0;
        if (total > 0 && owned.Count >= total) return Result.Of(Verdict.Complete, "the tag's total is reached");
        if (total > 0 && owned.Any(o => o.Number > total)) return Result.Of(Verdict.Unsure, "a number past the total");
        if (total == 0 && owned.Any(o => o.Number <= 0)) return Result.Of(Verdict.NoTags, "neither numbers nor a total");
        var numbers = owned.Where(o => o.Number > 0).Select(o => o.Number).ToList();
        if (numbers.Count != numbers.Distinct().Count()) return Result.Of(Verdict.Unsure, "two songs with one number");
        return null;
    }

    /// <summary>The songs to show for <paramref name="owned"/>, comparing Deezer's
    /// <paramref name="releases"/> (the artist's, any title: the matching ones are picked here).
    /// <paramref name="ownedElsewhere"/>: titles of the artist's other songs in the library.</summary>
    public static Result Find(string? albumTitle, string? albumArtist, IReadOnlyList<OwnedSong> owned,
        IReadOnlyList<Release> releases, IEnumerable<string?> ownedElsewhere)
    {
        if (Precheck(albumTitle, albumArtist, owned) is { } stop) return stop;
        var total = owned.Select(o => o.TrackTotal).FirstOrDefault(t => t > 0);
        var albumKey = DiscographyMatcher.Key(albumTitle);

        var candidates = releases
            .Where(r => r.Kind is "album" or "ep")
            .Where(r => r.Songs.Count > 0 && r.Songs.All(s => s.Disc <= 1))
            .Where(r => DiscographyMatcher.Key(r.Title) == albumKey)
            .Where(r => total <= 0 || r.Songs.Count == total)
            .ToList();
        if (candidates.Count == 0) return Result.Of(Verdict.NoMatch, "no release of this album and size");

        var fits = new List<(Release Release, bool[] Matched, double Likeness)>();
        foreach (var r in candidates)
            if (TryFit(owned, r) is { } fit) fits.Add((r, fit.Matched, fit.Likeness));
        if (fits.Count == 0) return Result.Of(Verdict.NoMatch, "no release has every owned song");

        // The release whose titles read most like the user's own names the songs ("Style", not
        // "Style (Taylor's Version)" for someone who has the 2014 album); then the shorter one.
        var shown = fits.OrderByDescending(f => f.Likeness).ThenBy(f => f.Release.Songs.Count).First();
        var others = fits.Where(f => !ReferenceEquals(f.Release, shown.Release)).ToList();

        var ownedKeys = owned.Select(o => DiscographyMatcher.SongKey(o.Title)).ToHashSet(StringComparer.Ordinal);
        var elsewhere = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in ownedElsewhere)
        {
            var k = DiscographyMatcher.SongKey(t);
            if (k.Length > 0) elsewhere.Add(k);
        }

        var result = new List<MissingSong>();
        for (var i = 0; i < shown.Release.Songs.Count; i++)
        {
            if (shown.Matched[i]) continue;
            var song = shown.Release.Songs[i];
            var key = DiscographyMatcher.SongKey(song.Title);
            var onEvery = true;
            foreach (var other in others)
            {
                var place = MissingPlace(other.Release, other.Matched, key);
                if (place == null) { onEvery = false; break; }
                if (place != song.Position) return Result.Of(Verdict.Unsure, "fitting releases place a song differently");
            }
            if (!onEvery) continue;
            if (ownedKeys.Contains(key) || elsewhere.Contains(key)) continue;
            result.Add(new MissingSong(song.Position, song.Title.Trim(), song.Duration, song.Explicit));
        }
        if (result.Count == 0) return Result.Of(Verdict.Complete, "nothing missing on every fitting release");
        return new Result(Verdict.Missing, result.OrderBy(s => s.Number).ToList(), shown.Release, "");
    }

    /// <summary>Where a song with this key sits among the release's unmatched songs; null when
    /// it is not there unmatched.</summary>
    private static int? MissingPlace(Release r, bool[] matched, string key)
    {
        for (var i = 0; i < r.Songs.Count; i++)
            if (!matched[i] && DiscographyMatcher.SongKey(r.Songs[i].Title) == key) return r.Songs[i].Position;
        return null;
    }

    /// <summary>Which of the release's songs the owned ones are; null when any owned song is
    /// not on it. Likeness: how close the written titles are (for picking the release whose
    /// names are shown).</summary>
    private static (bool[] Matched, double Likeness)? TryFit(IReadOnlyList<OwnedSong> owned, Release r)
    {
        var songs = r.Songs;
        var positions = songs.Select(s => s.Position).Where(p => p > 0).ToList();
        if (positions.Count != positions.Distinct().Count()) return null;
        var matched = new bool[songs.Count];
        double likeness = 0;
        foreach (var o in owned.OrderByDescending(o => o.Number > 0))
        {
            int index;
            if (o.Number > 0)
            {
                index = -1;
                for (var i = 0; i < songs.Count; i++)
                    if (songs[i].Position == o.Number) { index = i; break; }
                if (index < 0 || matched[index] || !SameSong(o, songs[index], anchored: true)) return null;
            }
            else
            {
                var hits = Enumerable.Range(0, songs.Count).Where(i => !matched[i] && SameSong(o, songs[i], anchored: false)).ToList();
                if (hits.Count != 1) return null;
                index = hits[0];
            }
            matched[index] = true;
            likeness += MatchText.Ratio(
                MatchText.Fold(o.Title), MatchText.Fold(songs[index].Title));
        }
        return (matched, likeness);
    }

    /// <summary>The owned song is this release song: base titles alike (equal, close spelling, or
    /// at its own number one holding the other) and the lengths agree.</summary>
    internal static bool SameSong(OwnedSong o, ReleaseSong s, bool anchored)
    {
        if (!LengthsAgree(o.Duration, s.Duration)) return false;
        var a = DiscographyMatcher.SongKey(o.Title);
        var b = DiscographyMatcher.SongKey(s.Title);
        if (a.Length == 0 || b.Length == 0) return false;
        if (a == b) return true;
        if (MatchText.Ratio(a, b) >= 0.8) return true;
        if (!anchored) return false;
        var (shorter, longer) = a.Length <= b.Length ? (a, b) : (b, a);
        return shorter.Length >= 5 && longer.Contains(shorter, StringComparison.Ordinal);
    }
}
