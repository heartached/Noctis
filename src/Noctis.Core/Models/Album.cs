using CommunityToolkit.Mvvm.ComponentModel;

namespace Noctis.Models;

/// <summary>
/// Represents an album, aggregated from tracks sharing the same AlbumId.
/// Not persisted directly — rebuilt from track data on load.
/// Observable so favorite-derived bindings (tile heart overlay, context-menu
/// Favorites items) can be re-evaluated in real time when favorites change.
/// </summary>
public class Album : ObservableObject
{
    /// <summary>Deterministic ID computed from AlbumArtist + Album name.</summary>
    public Guid Id { get; set; }

    /// <summary>Album title.</summary>
    public string Name
    {
        get => _name;
        set { _name = value; _searchNameKey = null; }
    }
    private string _name = "Unknown Album";

    /// <summary>Album artist. "Various Artists" if tracks have mixed artists.</summary>
    public string Artist
    {
        get => _artist;
        set { _artist = value; _searchArtistKey = null; }
    }
    private string _artist = "Unknown Artist";

    private string? _searchNameKey;
    private string? _searchArtistKey;

    /// <summary>Lazily cached <see cref="Noctis.Helpers.SearchText.Normalize"/> key for
    /// Name, mirroring <see cref="Track.SearchTitleKey"/>: the Albums-view search used to
    /// re-normalize every album and track string per keystroke. The setters above
    /// invalidate on reassignment.</summary>
    public string SearchNameKey => _searchNameKey ??= Helpers.SearchText.Normalize(_name);

    /// <summary>Lazily cached normalized search key for Artist. See <see cref="SearchNameKey"/>.</summary>
    public string SearchArtistKey => _searchArtistKey ??= Helpers.SearchText.Normalize(_artist);

    /// <summary>Release year (from the first track that has one).</summary>
    public int Year { get; set; }

    /// <summary>Genre (from the first track that has one).</summary>
    public string Genre { get; set; } = "Unknown";

    /// <summary>The album's genres for the header line, each one separate like the artist
    /// page's GENRE fact ("Alternative Rock · Alt-Pop · Indie", GitHub #136); empty for the
    /// "Unknown" placeholder.</summary>
    public string GenreDisplay => string.Equals(Genre?.Trim(), "Unknown", StringComparison.OrdinalIgnoreCase)
        ? string.Empty
        : Track.DotGenres(Genre);

    /// <summary>Number of tracks in this album.</summary>
    public int TrackCount { get; set; }

    /// <summary>Sum of all track durations.</summary>
    public TimeSpan TotalDuration { get; set; }

    /// <summary>
    /// Path to cached artwork file on disk (%APPDATA%\Noctis\artwork\{id}.jpg).
    /// Null if no artwork was found.
    /// </summary>
    public string? ArtworkPath { get; set; }

    /// <summary>Tracks in this album, ordered by disc then track number. Only the songs whose
    /// own <see cref="Track.AlbumId"/> is this album: everything that edits, converts, moves or
    /// deletes "the album" acts on these. Songs linked in from another album are in
    /// <see cref="EditionTracks"/>.</summary>
    public List<Track> Tracks { get; set; } = new();

    private List<Track>? _editionTracks;

    /// <summary>What the album page lists and plays: <see cref="Tracks"/> plus the songs linked
    /// in from other albums (<see cref="Services.AlbumLinks"/>), in album order. The same list as
    /// <see cref="Tracks"/> when nothing is linked.</summary>
    public List<Track> EditionTracks
    {
        get => _editionTracks ?? Tracks;
        set => _editionTracks = value;
    }

    /// <summary>The songs <see cref="EditionTracks"/> borrows from other albums (same Track
    /// instances as on their own album); empty when nothing is linked.</summary>
    public List<Track> LinkedTracks { get; set; } = new();

    /// <summary>The albums whose songs this one lists too (Unlink Tracks From).</summary>
    public List<Guid> LinkedAlbumIds { get; set; } = new();

    /// <summary>Some of <see cref="EditionTracks"/> belong to another album.</summary>
    public bool HasLinkedTracks => LinkedTracks.Count > 0;

    /// <summary><see cref="EditionTracks"/> is in an order the songs' own track numbers do not
    /// give (the linked songs' numbers named the same places as this album's own: see
    /// <see cref="Services.AlbumLinks"/>). The album page then plays in that order and shows
    /// each row's place on its disc instead of the tag's number.</summary>
    public bool EditionRenumbered { get; set; }

    /// <summary>The songs this album lists one by one from other releases
    /// (<see cref="AlbumSongLink"/>): what Unlink Song acts on. Empty when there are none.</summary>
    public HashSet<Guid> SongLinkedIds { get; set; } = new();

    /// <summary>Where a linked song stands on this album when its link says so (track id →
    /// disc, number): the place of the copy it stands in for, which its own tag does not name.</summary>
    public Dictionary<Guid, (int Disc, int Number)> EditionPlaces { get; set; } = new();

    /// <summary>Discord (Halil, 12-17): the facts of a release kept by its song links after its
    /// last own file went (<see cref="Models.LinkedRelease"/>); null for every album built from
    /// its own files.</summary>
    public LinkedRelease? LinkedRelease { get; set; }

    /// <summary>A release with no file of its own that lists songs of other releases only
    /// (<see cref="LinkedRelease"/>): <see cref="Tracks"/> is empty, so whatever edits, moves,
    /// converts or shows "the album's files" has nothing here; play, queue, favourite and the
    /// quality badge go by the songs it lists (<see cref="ActionTracks"/>).</summary>
    public bool IsLinkedOnly => LinkedRelease != null && (Tracks == null || Tracks.Count == 0);

    /// <summary>The songs a whole-album action that does not touch files acts on (favourite,
    /// quality): the own files, or for a <see cref="IsLinkedOnly"/> release the songs it lists.</summary>
    public List<Track> ActionTracks => IsLinkedOnly ? EditionTracks : Tracks;

    /// <summary>The disc and number <paramref name="track"/> has on this album: its link's place
    /// (<see cref="EditionPlaces"/>), else its own tag (disc 0 reads as 1).</summary>
    public (int Disc, int Number) PlaceOf(Track track)
        => EditionPlaces.TryGetValue(track.Id, out var place)
            ? place
            : (track.DiscNumber <= 0 ? 1 : track.DiscNumber, track.TrackNumber);

    private bool _isCurrent;
    private bool _isNowPlaying;

    /// <summary>The player's loaded track belongs to this album (PlayerViewModel keeps it in sync).</summary>
    public bool IsCurrent { get => _isCurrent; set => SetProperty(ref _isCurrent, value); }

    /// <summary>IsCurrent and the player is playing: the tile's hover button shows Pause.</summary>
    public bool IsNowPlaying { get => _isNowPlaying; set => SetProperty(ref _isNowPlaying, value); }

    /// <summary>Whether all tracks in this album are marked as favorites.</summary>
    public bool IsAllTracksFavorite => ActionTracks?.Count > 0 && ActionTracks.All(t => t.IsFavorite);

    /// <summary>Whether at least one track in this album is marked as a favorite.</summary>
    public bool HasFavoriteTrack => ActionTracks?.Any(t => t.IsFavorite) == true;

    /// <summary>Re-raises change notifications for the favorite-derived computed
    /// properties. Called by LibraryService whenever favorites change so bound
    /// album tiles update live instead of waiting for a view rebuild.</summary>
    public void NotifyFavoriteStateChanged()
    {
        OnPropertyChanged(nameof(HasFavoriteTrack));
        OnPropertyChanged(nameof(IsAllTracksFavorite));
    }

    /// <summary>Whether two builds of one album hold the same songs (the same Track objects in
    /// the same order) and the same album fields, so the older object can stand in for the
    /// newer one (GitHub #225, LibraryService's index rebuilds).</summary>
    public static bool SameContent(Album a, Album b) =>
        a.Id == b.Id
        && a.Name == b.Name
        && a.Artist == b.Artist
        && a.Year == b.Year
        && a.Genre == b.Genre
        && a.TrackCount == b.TrackCount
        && a.TotalDuration == b.TotalDuration
        && a.ArtworkPath == b.ArtworkPath
        && a.Tracks.Count == b.Tracks.Count
        && a.Tracks.Zip(b.Tracks).All(p => ReferenceEquals(p.First, p.Second));

    /// <summary>Grid-tile subtitle: "Artist · Year"; artist alone when the year is unknown.</summary>
    public string TileSubtitle => Year > 0 ? $"{ArtistDisplay} · {Year}" : ArtistDisplay;

    /// <summary>Artist as shown: separators read as commas (<see cref="ArtistCredit.Display"/>).</summary>
    public string ArtistDisplay => ArtistCredit.Display(Artist);

    /// <summary>Formatted total duration.</summary>
    // Rounded to the nearest minute (a 40-second album read "0 min" and 3:59 read "3 min"),
    // and never 0 for an album that has any length.
    public string TotalDurationFormatted =>
        TotalDuration.TotalHours >= 1
            ? DurationUnits("Duration.HoursMinutes", (int)TotalDuration.TotalHours, TotalDuration.Minutes)
            : DurationUnits("Duration.Minutes", TotalDuration > TimeSpan.Zero ? Math.Max(1, (int)Math.Round(TotalDuration.TotalMinutes, MidpointRounding.AwayFromZero)) : 0);

    // ── Duration units (11-30: "1h 10m", "55m 51s" read English in every language) ──

    private static readonly Dictionary<string, string> EnglishDurationUnits = new()
    {
        ["Duration.HoursMinutes"] = "{0}h {1}m",
        ["Duration.Minutes"] = "{0} min",
        ["Duration.MinutesSeconds"] = "{0}m {1:00}s",
    };

    private static string EnglishDurationText(string key, object[] args) =>
        string.Format(System.Globalization.CultureInfo.CurrentCulture, EnglishDurationUnits[key], args);

    private static Func<string, object[], string> s_durationText = EnglishDurationText;

    /// <summary>
    /// How the album durations spell their units: the app passes its string lookup (the
    /// Duration.* keys: "{0}h {1}m", "{0} min", "{0}m {1:00}s" in the user's language), like
    /// <see cref="SetDisplayTextFormats"/>. The lookup reads the current language each time, so a
    /// switch only needs <see cref="NotifyCaptionChanged"/>. Null restores English.
    /// </summary>
    public static void SetDurationText(Func<string, object[], string>? text) =>
        s_durationText = text ?? EnglishDurationText;

    private static string DurationUnits(string key, params object[] args) => s_durationText(key, args);

    public const string MixedQualityBadge = "Mixed";
    public const string MixedQualityDescription =
        "This album mixes lossless and compressed tracks.";

    /// <summary>Audio quality badge for the album, determined from its tracks:
    /// "Lossless"/"Hi-Res Lossless", the best lossy track's codec (e.g. "AAC"), or
    /// "Mixed" when lossless and lossy tracks sit on the same album.</summary>
    public string AudioQualityBadge => IsMixedQuality
        ? Track.QualityText("Statistics.MixedQuality")
        : GetRepresentativeQualityTrack()?.AudioQualityBadge ?? string.Empty;

    /// <summary>Tooltip sentence explaining the badge kind; empty when no badge.</summary>
    public string AudioQualityDescription => IsMixedQuality
        ? Track.QualityText("Statistics.MixedMeaning")
        : GetRepresentativeQualityTrack()?.AudioQualityDescription ?? string.Empty;

    /// <summary>The desktop hover's title: <see cref="Track.AudioQualityHoverTitle"/> of the
    /// representative track (none for lossless), "Mixed" on a mixed album.</summary>
    public string AudioQualityHoverTitle => IsMixedQuality
        ? Track.QualityText("Statistics.MixedQuality")
        : GetRepresentativeQualityTrack()?.AudioQualityHoverTitle ?? string.Empty;

    /// <summary>
    /// True when the album has at least one lossless track and at least one badged
    /// lossy track. A single lossless track used to label the whole album "Lossless".
    /// </summary>
    public bool IsMixedQuality
    {
        get
        {
            var tracks = ActionTracks;
            if (tracks == null || tracks.Count == 0) return false;
            bool lossless = false, lossy = false;
            foreach (var track in tracks)
            {
                if (track.IsLossless) lossless = true;
                else if (track.CodecShortName.Length > 0) lossy = true;
                if (lossless && lossy) return true;
            }
            return false;
        }
    }

    /// <summary>Detailed audio quality info for tooltip (e.g. "16-bit/44.1 kHz FLAC"
    /// or "256 kbps 44.1 kHz AAC" for lossy albums, "8 lossless · 2 lossy (MP3)" for mixed).</summary>
    public string AudioQualityDetailedInfo
    {
        get
        {
            if (IsMixedQuality) return MixedQualityDetailedInfo();

            return GetRepresentativeQualityTrack()?.QualityDetailLine ?? string.Empty;
        }
    }

    private string MixedQualityDetailedInfo()
    {
        var losslessCount = ActionTracks.Count(t => t.IsLossless);
        var lossy = ActionTracks.Where(t => !t.IsLossless && t.CodecShortName.Length > 0).ToList();
        var codecs = string.Join(", ", lossy.Select(t => t.CodecShortName).Distinct());
        return Track.QualityText("Statistics.MixedQualityDetail", losslessCount, lossy.Count, codecs);
    }

    /// <summary>Gets the representative track for quality display:
    /// Hi-Res Lossless > Lossless > best (highest-bitrate) badged lossy track.</summary>
    private Track? GetRepresentativeQualityTrack()
    {
        var tracks = ActionTracks;
        if (tracks == null || tracks.Count == 0) return null;
        Track? hiResTrack = null;
        Track? losslessTrack = null;
        Track? lossyTrack = null;
        foreach (var track in tracks)
        {
            if (track.IsHiResLossless) { hiResTrack ??= track; }
            else if (track.IsLossless) { losslessTrack ??= track; }
            else if (track.CodecShortName.Length > 0 &&
                     (lossyTrack == null || track.Bitrate > lossyTrack.Bitrate))
            {
                lossyTrack = track;
            }
        }
        return hiResTrack ?? losslessTrack ?? lossyTrack;
    }

    /// <summary>
    /// Album is explicit when at least one track has ITUNESADVISORY=1.
    /// Matches Apple Music's explicit album badge behavior.
    /// </summary>
    public bool IsExplicit => IsLinkedOnly ? LinkedRelease!.IsExplicit : Tracks?.Any(t => t.IsExplicit) == true;

    /// <summary>
    /// Resolved release classification for the whole album. Priority:
    ///   1. Any track with <see cref="Track.IsReleaseTypeOverridden"/> wins.
    ///   2. The first non-Album <see cref="Track.ReleaseType"/> drawn from a tag (<see cref="Track.ReleaseTypeFromTag"/>).
    ///   3. Any explicit "Album" tag short-circuits the heuristic.
    ///   4. Track-count fallback on <see cref="KnownTrackTotal"/>: ≤2 → Single, 3–6 → EP, 7+ → Album.
    /// </summary>
    public ReleaseType ReleaseType
    {
        get
        {
            // A release kept by its links: the type it had when its last file went.
            if (Tracks == null || Tracks.Count == 0) return LinkedRelease?.ReleaseType ?? ReleaseType.Album;

            // 1. User override always wins.
            var overridden = Tracks.FirstOrDefault(t => t.IsReleaseTypeOverridden);
            if (overridden != null) return overridden.ReleaseType;

            // 2. First track with a non-default tag-derived type.
            var tagged = Tracks.FirstOrDefault(t => t.ReleaseTypeFromTag && t.ReleaseType != ReleaseType.Album);
            if (tagged != null) return tagged.ReleaseType;

            // 3. Explicit "Album" tag short-circuits the heuristic.
            if (Tracks.Any(t => t.ReleaseTypeFromTag && t.ReleaseType == ReleaseType.Album))
                return ReleaseType.Album;

            // 4. Track-count fallback (IsCompilation also handled here so the
            //    Albums view can filter compilations even without tags).
            if (IsCompilation) return ReleaseType.Compilation;
            var count = KnownTrackTotal;
            if (count <= 2) return ReleaseType.Single;
            if (count <= 6) return ReleaseType.EP;
            return ReleaseType.Album;
        }
    }

    /// <summary>
    /// How many tracks the release is known to have: the files present, or more when the
    /// tags say so (TRACKTOTAL, or a track number past the files present). A partially
    /// downloaded 12-track album with 3 files is still an album, not an EP.
    /// </summary>
    private int KnownTrackTotal
    {
        get
        {
            var count = Tracks!.Count;
            foreach (var t in Tracks)
            {
                if (t.TrackCount > count) count = t.TrackCount;
                if (t.TrackNumber > count) count = t.TrackNumber;
            }
            return count;
        }
    }

    /// <summary>Whether this album is composed entirely of compilation-flagged tracks.</summary>
    public bool IsCompilation => Tracks?.Count > 0 ? Tracks.All(t => t.IsCompilation) : LinkedRelease?.IsCompilation == true;

    /// <summary>Copyright notice from the first track that has one.</summary>
    public string Copyright =>
        Tracks?.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.Copyright))?.Copyright
        ?? (IsLinkedOnly ? LinkedRelease!.Copyright : null)
        ?? string.Empty;

    /// <summary>Whether copyright info is available for display.</summary>
    public bool HasCopyright => !string.IsNullOrWhiteSpace(Copyright);

    /// <summary>Record label from the first track whose tags name one (<see cref="Track.Label"/>);
    /// empty when none does. Unlike <see cref="LabelName"/>, never guessed from the copyright
    /// notice, whose holder is often the artist rather than the label.</summary>
    public string RecordLabel =>
        Tracks?.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.Label))?.Label.Trim()
        ?? (IsLinkedOnly ? LinkedRelease!.Label?.Trim() : null)
        ?? string.Empty;

    /// <summary>
    /// Record label extracted from the copyright notice: strips ℗/©/(P)/(C) marks,
    /// years, and joiners from the front, then cuts at the first clause break — so
    /// "℗ 2014 Big Machine Records, LLC, under exclusive license…" yields
    /// "Big Machine Records". Empty when nothing name-like remains, so callers can
    /// hide the field instead of showing legalese.
    /// </summary>
    public string LabelName
    {
        get
        {
            var notice = Copyright;
            if (string.IsNullOrWhiteSpace(notice))
                return string.Empty;

            var s = System.Text.RegularExpressions.Regex.Replace(
                notice.Trim(),
                @"^(\s*(℗|©|\(\s*[PpCc]\s*\)|(19|20)\d{2}|[&+,.\-–—:]))+\s*",
                string.Empty);

            var cut = s.Length;
            foreach (var marker in new[]
            {
                ",", ";", " under ", " a division", " division of", " distributed",
                " marketed", " manufactured", " all rights", " ℗", " ©", " (p)", " (c)"
            })
            {
                var i = s.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
                if (i > 0 && i < cut) cut = i;
            }

            s = s.Substring(0, cut).Trim().TrimEnd('.', ',', ';');
            return s.Length is > 1 and <= 48 ? s : string.Empty;
        }
    }

    /// <summary>Whether a clean label name could be derived from the copyright tag.</summary>
    public bool HasLabelName => !string.IsNullOrEmpty(LabelName);

    /// <summary>
    /// Formatted release date string. Prefers full date from RELEASETIME tag
    /// (formatted as "Month Day, Year"), falls back to just year.
    /// </summary>
    public string ReleaseDateFormatted => FormatReleaseDate("MMMM d, yyyy");

    /// <summary>Compact variant ("Oct 27, 2014") for tight surfaces like the
    /// description dialog's facts grid, where the full month name truncates.</summary>
    public string ReleaseDateShortFormatted => FormatReleaseDate("MMM d, yyyy");

    private string FormatReleaseDate(string format)
    {
        // Try to get a full date from the first track that has a RELEASETIME value
        var releaseDate = Tracks?.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.ReleaseDate))?.ReleaseDate
            ?? (IsLinkedOnly ? LinkedRelease!.ReleaseDate : null);
        if (Track.TryParseReleaseDate(releaseDate, out var parsed))
            return parsed.ToString(format, System.Globalization.CultureInfo.InvariantCulture);

        // Fall back to year only
        return Year > 0 ? Year.ToString() : string.Empty;
    }

    /// <summary>The release date in <paramref name="culture"/>'s own words and order (owner 11-30:
    /// "May 14, 2026" showed in English in every language); the year when the tags carry no
    /// full date. The two properties above stay in English (tests and English-only uses).</summary>
    public string FormatReleaseDate(System.Globalization.CultureInfo culture, bool shortMonth)
    {
        var releaseDate = Tracks?.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.ReleaseDate))?.ReleaseDate
            ?? (IsLinkedOnly ? LinkedRelease!.ReleaseDate : null);
        if (Track.TryParseReleaseDate(releaseDate, out var parsed))
            return LocalDateFormat.Date(parsed, culture, shortMonth);
        return Year > 0 ? Year.ToString(System.Globalization.CultureInfo.InvariantCulture) : string.Empty;
    }

    /// <summary>Whether release date info is available.</summary>
    public bool HasReleaseDate => !string.IsNullOrWhiteSpace(ReleaseDateFormatted);

    /// <summary>
    /// Kicker above the album title ("ALBUM" / "SINGLE" / "EP" …), from the resolved
    /// <see cref="ReleaseType"/>: an explicit RELEASETYPE / MusicBrainz tag or user
    /// override first, then the iTunes "- Single" / "- EP" title suffix, then the
    /// track count (1–2 Single, 3–6 EP, 7+ Album). "Other" reads as a plain album.
    /// </summary>
    public string ReleaseKindLabel => ReleaseType switch
    {
        ReleaseType.Single => "SINGLE",
        ReleaseType.EP => "EP",
        ReleaseType.Compilation => "COMPILATION",
        ReleaseType.Live => "LIVE ALBUM",
        ReleaseType.Remix => "REMIX ALBUM",
        ReleaseType.Soundtrack => "SOUNDTRACK",
        _ => "ALBUM",
    };

    /// <summary>Title-case kind for tile captions on the artist page ("Album · 2024",
    /// "Single", "EP", "Live Album"); the kicker keeps its upper-case form. Every word is
    /// capitalised: "Live album" read as a typo next to the other title-case captions
    /// (GitHub #122, 2026-10-10).</summary>
    public string ReleaseKindTitle => s_kindTitleFormat(ReleaseKindLabel);

    /// <summary>English title case of a <see cref="ReleaseKindLabel"/> ("LIVE ALBUM" to
    /// "Live Album"); the default until the app passes its localized kinds.</summary>
    private static string DefaultKindTitle(string label) => label == "EP"
        ? label
        : string.Join(' ', label.Split(' ').Select(w => char.ToUpperInvariant(w[0]) + w[1..].ToLowerInvariant()));

    private static Func<string, string> s_kindTitleFormat = DefaultKindTitle;

    /// <summary>Artist-page tile caption: "Album · 1982"; the kind alone when the year is unknown.</summary>
    public string ReleaseKindYearLine => Year > 0 ? $"{ReleaseKindTitle} · {Year}" : ReleaseKindTitle;

    /// <summary>Album-page related tile caption: "1982 · 8 songs"; the count alone when the year is unknown.</summary>
    public string YearSongsLine => Year > 0 ? $"{Year} · {SongCountText}" : SongCountText;

    private string SongCountText => SongCountFor(TrackCount);

    /// <summary>Album card caption (Albums grid, Home, More By Artist; GitHub #258):
    /// <see cref="TileSubtitle"/> plus the song count, "Artist · 1982 · 12 songs", on the same
    /// one line so tile heights stay put. The count is <see cref="TrackCount"/>: the songs the
    /// album page lists, not the tags' track total.</summary>
    public string CardCaption => WithSongCount(TileSubtitle);

    /// <summary>Artist-page card caption: <see cref="ReleaseKindYearLine"/> plus the song count,
    /// "Album · 1982 · 12 songs" (GitHub #258).</summary>
    public string KindCardCaption => WithSongCount(ReleaseKindYearLine);

    private string WithSongCount(string line)
        => ShowSongCountOnCards ? $"{line} · {SongCountText}" : line;

    /// <summary>Settings "Show song count on album cards" (GitHub #258), set by the app; on by
    /// default. Changing it calls <see cref="NotifyCaptionChanged"/> on the shown albums.</summary>
    public static bool ShowSongCountOnCards { get; set; } = true;

    private static Func<int, string> s_songCountFormat = DefaultSongCount;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, string> s_songCountTexts = new();

    private static string DefaultSongCount(int n) => n == 1 ? "1 song" : $"{n} songs";
    private static string DefaultTrackCount(int n) => n == 1 ? "1 track" : $"{n} tracks";
    private static Func<int, string> s_trackCountFormat = DefaultTrackCount;

    /// <summary>How a song count reads ("12 songs" in the user's language); the app passes
    /// its localized plural, and sets it again on a language switch to drop the texts made in
    /// the old language. Null restores the English default.</summary>
    public static void SetSongCountFormat(Func<int, string>? format)
    {
        s_songCountFormat = format ?? DefaultSongCount;
        s_songCountTexts.Clear();
    }

    /// <summary>
    /// Owner 11-30: the album page's "12 tracks" and the release kind on the artist page
    /// ("Single · 2026") read English in every language. The app passes its localized track
    /// count (plural forms) and kind title (given the <see cref="ReleaseKindLabel"/>, "SINGLE"),
    /// and again on a language switch, then re-raises the shown albums
    /// (<see cref="NotifyCaptionChanged"/>). Null restores the English defaults.
    /// </summary>
    public static void SetDisplayTextFormats(Func<int, string>? trackCount, Func<string, string>? kindTitle)
    {
        s_trackCountFormat = trackCount ?? DefaultTrackCount;
        s_kindTitleFormat = kindTitle ?? DefaultKindTitle;
    }

    /// <summary>The song count text for <paramref name="count"/>, made once per count: card
    /// captions are read on every realized tile, so they only look a ready string up.</summary>
    public static string SongCountFor(int count) => s_songCountTexts.GetOrAdd(count, s_songCountFormat);

    /// <summary>Re-raises the caption properties after <see cref="ShowSongCountOnCards"/> or
    /// the language changes, so shown cards update in place.</summary>
    public void NotifyCaptionChanged()
    {
        OnPropertyChanged(nameof(CardCaption));
        OnPropertyChanged(nameof(KindCardCaption));
        OnPropertyChanged(nameof(YearSongsLine));
        OnPropertyChanged(nameof(ReleaseKindTitle));
        OnPropertyChanged(nameof(ReleaseKindYearLine));
        OnPropertyChanged(nameof(TrackCountText));
        OnPropertyChanged(nameof(TotalDurationFormatted));
        OnPropertyChanged(nameof(HeaderDurationFormatted));
        OnPropertyChanged(nameof(AudioQualityBadge));
        OnPropertyChanged(nameof(AudioQualityDescription));
        OnPropertyChanged(nameof(AudioQualityHoverTitle));
        OnPropertyChanged(nameof(AudioQualityDetailedInfo));
    }

    /// <summary>
    /// Album year from its tracks in album order: the first track's, or the first dated
    /// track's when that one has none, so an undated WAV copy in first place (Discord
    /// Tangent, Coda kept as MP3 + WAV) no longer leaves the whole album at year 0.
    /// </summary>
    public static int ResolveYear(IReadOnlyList<Track> tracks)
    {
        foreach (var t in tracks)
            if (t.Year > 0) return t.Year;
        return 0;
    }

    /// <summary>
    /// Album genre from its tracks in album order: the first tagged track's, as
    /// <see cref="Genre"/> documents. The first track's alone left an album whose opener is
    /// untagged (a bonus intro, an undated WAV copy) with no genre at all.
    /// </summary>
    public static string ResolveGenre(IReadOnlyList<Track> tracks)
    {
        foreach (var t in tracks)
            if (!string.IsNullOrWhiteSpace(t.Genre)) return t.Genre;
        return string.Empty;
    }

    /// <summary>"12 tracks" / "1 track" for the album header's facts line, in the user's language
    /// (<see cref="SetDisplayTextFormats"/>).</summary>
    public string TrackCountText => s_trackCountFormat(TrackCount);

    /// <summary>Header duration with seconds ("55m 51s"), hours when long ("1h 12m").</summary>
    public string HeaderDurationFormatted => FormatHeaderDuration(TotalDuration);

    /// <summary>"55m 51s", or "1h 12m" from an hour up; the Artists list's Time column too.</summary>
    public static string FormatHeaderDuration(TimeSpan duration) =>
        duration.TotalHours >= 1
            ? DurationUnits("Duration.HoursMinutes", (int)duration.TotalHours, duration.Minutes)
            : DurationUnits("Duration.MinutesSeconds", (int)duration.TotalMinutes, duration.Seconds);

    public override string ToString() => $"{Artist} - {Name}";

    /// <summary>
    /// Deterministically selects the track whose embedded/folder art represents the album,
    /// using the same ordering as the album track list (lowest disc, then track, then title;
    /// disc/track 0 sink appropriately). Returns null for an empty set. Keeping this stable
    /// ensures the cached cover does not vary between scans for mixed-art albums.
    /// </summary>
    public static Track? SelectArtworkRepresentative(IReadOnlyList<Track>? tracks)
    {
        if (tracks == null || tracks.Count == 0) return null;
        return tracks
            .OrderBy(t => t.DiscNumber <= 0 ? 1 : t.DiscNumber)
            .ThenBy(t => t.TrackNumber <= 0 ? int.MaxValue : t.TrackNumber)
            .ThenBy(t => t.Title, StringComparer.OrdinalIgnoreCase)
            .First();
    }
}
