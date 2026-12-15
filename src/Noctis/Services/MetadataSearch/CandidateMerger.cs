namespace Noctis.Services.MetadataSearch;

/// <summary>
/// Folds the same recording/release found by several providers into one candidate holding the
/// union of their fields (owner 10-08: Search metadata revamp — one row per real result, not
/// three near-identical ones).
///
/// Same entity (members always from different providers):
///   track — same ISRC, or same base title + primary artist + album and durations within 3 s —
///     and never two different editions (track/disc totals disagree): an ISRC names the
///     recording, so "Apple 17-track deluxe + Deezer 15-track standard" would mix one edition's
///     counts with the other's date, label and cover (owner 10-08: deluxe track count 17→15);
///   album — same barcode, or same album + artist with equal track count and year.
/// Never one entity (lead review 11-30, <see cref="DifferentRelease"/>): the explicit and the
///   clean edition, two different barcodes, two ISRC sets with nothing in common, or two
///   different edition words ("Deluxe") in the album title or the source's edition text. A row
///   of unknown edition joins the group it shares an ISRC with, then a barcode, then the
///   largest.
///
/// Field precedence (first source that has a value wins):
///   title/artist/album/album artist, genre, track/disc numbers+counts, explicit, duration:
///     Apple Music → Deezer → MusicBrainz (store-clean text, one curated genre);
///   release date/year: MusicBrainz (release-group original date) → Apple → Deezer (Deezer's
///     album date can be a re-delivery date);
///   label, barcode: MusicBrainz → Deezer (Apple exposes neither); catalog number: MusicBrainz;
///   ISRC: Deezer → MusicBrainz (Deezer's is per-release; MB lists several per recording);
///   composer: MusicBrainz; copyright: Apple; BPM: Deezer;
///   artwork: Apple (3000 px) → Cover Art Archive original → Deezer (1000 px), thumb with it;
///     a Cover Art Archive release-group front (a stand-in) only when no source has its own;
///   track list: Apple → Deezer → MusicBrainz (first non-empty);
///   edition text: MusicBrainz (the only source naming explicit/clean/vinyl editions).
/// </summary>
public static class CandidateMerger
{
    private static readonly string[] PresentationOrder = { ProviderNames.AppleMusic, ProviderNames.Deezer, ProviderNames.MusicBrainz };
    private static readonly string[] DateOrder = { ProviderNames.MusicBrainz, ProviderNames.AppleMusic, ProviderNames.Deezer };
    private static readonly string[] CatalogOrder = { ProviderNames.MusicBrainz, ProviderNames.Deezer, ProviderNames.AppleMusic };
    private static readonly string[] IsrcOrder = { ProviderNames.Deezer, ProviderNames.MusicBrainz, ProviderNames.AppleMusic };
    private static readonly string[] ArtworkOrder = { ProviderNames.AppleMusic, ProviderNames.MusicBrainz, ProviderNames.Deezer };

    /// <summary>Groups duplicates (input should be scored, best first) and merges each group.</summary>
    public static IReadOnlyList<IReadOnlyList<MetadataCandidate>> Group(IEnumerable<MetadataCandidate> candidates, bool albumScope)
    {
        var groups = new List<List<MetadataCandidate>>();
        foreach (var c in candidates)
        {
            // Several editions can look alike by text; join the group sharing an ISRC/barcode
            // with it if any, else the one most sources already agree on.
            var home = groups
                .Where(g => g.All(m => m.Provider != c.Provider) && g.Any(m => SameEntity(m, c, albumScope))
                            // A member without counts or an edition can't vouch for one of
                            // another edition.
                            && (albumScope || g.All(m => !EditionMatch.Conflict(m, c)))
                            && g.All(m => !DifferentRelease(m, c, albumScope)))
                // A row whose edition is unknown goes where its strongest identifier is:
                // the same ISRC, then the same UPC (lead review 11-30).
                .OrderByDescending(g => g.Any(m => SameCode(m, c, albumScope)))
                .ThenByDescending(g => g.Any(m => MatchText.SameBarcode(m.Barcode, c.Barcode)))
                .ThenByDescending(g => g.Count)
                .FirstOrDefault();
            if (home is null) groups.Add(new List<MetadataCandidate> { c });
            else home.Add(c);
        }
        return groups;
    }

    /// <summary>
    /// Two rows that can't be one release whatever their text says (lead review 11-30: a
    /// Deezer row merged with the wrong one of Apple's clean and explicit "Good Riddance
    /// (Deluxe)"): one is the explicit edition and the other the clean one, or both carry a
    /// barcode and they differ, or (track scope) both carry an ISRC and they differ. Deezer
    /// gives both "Good Riddance" editions the same ISRC, so the barcode is checked as well.
    /// </summary>
    public static bool DifferentRelease(MetadataCandidate a, MetadataCandidate b, bool albumScope = false)
    {
        if (a.ExplicitEdition is { } ea && b.ExplicitEdition is { } eb && ea != eb) return true;
        // Edition words of the title or the source's edition text ("xx" vs MusicBrainz's
        // "xx" disambiguated "deluxe"): with the barcode rule below, the plain "xx" no longer
        // joined Deezer's, and the 2025 deluxe took its place with its date (bench 11-30).
        if (!EditionMatch.Words(EditionText(a)).SetEquals(EditionMatch.Words(EditionText(b)))) return true;
        if (MatchText.NormalizeCode(a.Barcode).Length > 0 && MatchText.NormalizeCode(b.Barcode).Length > 0
            && !MatchText.SameBarcode(a.Barcode, b.Barcode)) return true;
        if (albumScope) return false;
        var x = CodesOf(a);
        var y = CodesOf(b);
        return x.Count > 0 && y.Count > 0 && !x.Any(i => y.Any(j => MatchText.SameIsrc(i, j)));
    }

    /// <summary>Every ISRC a row knows for its recording (MusicBrainz lists several:
    /// "One More Time" carries GBAHT1305744 and Deezer's GBDUW0000053).</summary>
    private static List<string> CodesOf(MetadataCandidate c)
        => c.Isrcs.Append(c.Isrc).Where(i => MatchText.NormalizeCode(i).Length > 0).ToList();

    private static string EditionText(MetadataCandidate c)
        => c.Edition.Length > 0 ? $"{c.Album} ({c.Edition})" : c.Album;

    public static bool SameEntity(MetadataCandidate a, MetadataCandidate b, bool albumScope)
    {
        if (DifferentRelease(a, b, albumScope)) return false;
        if (albumScope)
        {
            if (MatchText.SameBarcode(a.Barcode, b.Barcode)) return true;
            if (a.TrackCount is { } ta && b.TrackCount is { } tb && ta != tb) return false;
            if (a.Year is { } ya && b.Year is { } yb && ya != yb) return false;
            return SameText(Album(a), Album(b)) && SameArtist(a.AlbumArtist.Length > 0 ? a.AlbumArtist : a.Artist,
                                                              b.AlbumArtist.Length > 0 ? b.AlbumArtist : b.Artist);
        }

        if (EditionMatch.Conflict(a, b)) return false;
        if (CodesOf(a).Any(i => CodesOf(b).Any(j => MatchText.SameIsrc(i, j)))) return true;
        if (a.Duration is { } da && b.Duration is { } db && Math.Abs((da - db).TotalSeconds) > 3) return false;
        var ta2 = MatchText.AnalyzeTitle(a.Title);
        var tb2 = MatchText.AnalyzeTitle(b.Title);
        if (ta2.Base.Length == 0 || ta2.Base != tb2.Base || !ta2.Markers.SetEquals(tb2.Markers)) return false;
        if (!SameArtist(a.Artist, b.Artist)) return false;
        return a.Album.Length == 0 || b.Album.Length == 0 || SameText(Album(a), Album(b));
    }

    private static bool SameCode(MetadataCandidate a, MetadataCandidate b, bool albumScope)
        => albumScope ? MatchText.SameBarcode(a.Barcode, b.Barcode) : CodesOf(a).Any(i => CodesOf(b).Any(j => MatchText.SameIsrc(i, j)));

    private static string Album(MetadataCandidate c) => MatchText.Fold(AlbumTitleNormalizer.Normalize(c.Album));
    private static bool SameText(string a, string b) => a.Length > 0 && a == b;

    private static bool SameArtist(string a, string b)
    {
        var x = MatchText.SplitArtists(a);
        var y = MatchText.SplitArtists(b);
        return x.Count > 0 && y.Count > 0 && x[0] == y[0];
    }

    /// <summary>Merges one group into a single candidate (a lone member is returned as-is).</summary>
    public static MetadataCandidate Merge(IReadOnlyList<MetadataCandidate> group)
    {
        if (group.Count == 1) return group[0];

        // Id and web link come from the first-named provider, so "Apple Music + Deezer" opens
        // (and de-duplicates) as the Apple Music entry.
        var lead = Ordered(group, PresentationOrder).First();
        // A MusicBrainz release group's front is a stand-in (any edition's cover, or none):
        // a source's own cover of this release comes first.
        var art = Ordered(group, ArtworkOrder).OrderBy(m => MusicBrainzProvider.IsReleaseGroupCover(m.ArtworkUrl))
            .FirstOrDefault(m => m.ArtworkUrl is not null);
        return new MetadataCandidate
        {
            Provider = string.Join(" + ", Ordered(group, PresentationOrder).Select(m => m.Provider)),
            ProviderId = lead.ProviderId,
            WebUrl = lead.WebUrl ?? group.Select(m => m.WebUrl).FirstOrDefault(u => u is not null),
            Confidence = group.Max(m => m.Confidence),
            Title = Text(group, PresentationOrder, m => m.Title),
            Artist = Text(group, PresentationOrder, m => m.Artist),
            Album = Text(group, PresentationOrder, m => m.Album),
            AlbumArtist = Text(group, PresentationOrder, m => m.AlbumArtist),
            ReleaseDate = Text(group, DateOrder, m => m.ReleaseDate),
            Year = Value(group, DateOrder, m => m.ReleaseDate.Length > 0 ? m.Year : null)
                   ?? Value(group, DateOrder, m => m.Year),
            Genre = Text(group, PresentationOrder, m => m.Genre),
            TrackNumber = Value(group, PresentationOrder, m => m.TrackNumber),
            TrackCount = Value(group, PresentationOrder, m => m.TrackCount),
            DiscNumber = Value(group, PresentationOrder, m => m.DiscNumber),
            DiscCount = Value(group, PresentationOrder, m => m.DiscCount),
            Composer = Text(group, CatalogOrder, m => m.Composer),
            Label = Text(group, CatalogOrder, m => m.Label),
            Copyright = Text(group, PresentationOrder, m => m.Copyright),
            Isrc = Text(group, IsrcOrder, m => m.Isrc),
            Isrcs = group.SelectMany(m => m.Isrcs).Distinct().ToList(),
            Barcode = Text(group, CatalogOrder, m => m.Barcode),
            CatalogNumber = Text(group, CatalogOrder, m => m.CatalogNumber),
            Explicit = Value(group, PresentationOrder, m => m.Explicit),
            Bpm = Value(group, IsrcOrder, m => m.Bpm),
            Duration = Value(group, PresentationOrder, m => m.Duration),
            ArtworkUrl = art?.ArtworkUrl,
            ArtworkThumbUrl = art?.ArtworkThumbUrl ?? group.Select(m => m.ArtworkThumbUrl).FirstOrDefault(u => u is not null),
            ArtworkSize = art?.ArtworkSize,
            Edition = Text(group, CatalogOrder, m => m.Edition),
            ExplicitEdition = Value(group, PresentationOrder, m => m.ExplicitEdition),
            Tracks = Ordered(group, PresentationOrder).Select(m => m.Tracks).FirstOrDefault(t => t.Count > 0)
                     ?? Array.Empty<CandidateTrack>(),
        };
    }

    private static IEnumerable<MetadataCandidate> Ordered(IEnumerable<MetadataCandidate> group, string[] order)
        => group.OrderBy(m => Rank(m.Provider, order));

    private static int Rank(string provider, string[] order)
    {
        var i = Array.IndexOf(order, provider);
        return i < 0 ? order.Length : i;
    }

    private static string Text(IEnumerable<MetadataCandidate> group, string[] order, Func<MetadataCandidate, string> pick)
        => Ordered(group, order).Select(pick).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)) ?? string.Empty;

    private static T? Value<T>(IEnumerable<MetadataCandidate> group, string[] order, Func<MetadataCandidate, T?> pick) where T : struct
        => Ordered(group, order).Select(pick).FirstOrDefault(v => v.HasValue);
}
