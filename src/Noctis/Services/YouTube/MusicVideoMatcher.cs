using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Noctis.Services.YouTube;

/// <summary>
/// Picks a song's music video out of a YouTube search (Discord #feedback 11-25, "Automatic
/// YouTube Music Video Streaming"). Pure scoring, no I/O:
/// <list type="bullet">
/// <item>the song's title and its artist must be in the video's title (or the artist be the channel);</item>
/// <item>a length close to the song's counts for a lot (a music video may run a little long with an intro);</item>
/// <item>"Official (Music) Video", an artist/VEVO/verified channel and a big view count count for it
/// (re-uploads under the artist's name with a few hundred views were the decoys measured 11-25);</item>
/// <item>lyric videos, live takes, covers, slowed/reverb/sped-up/8D/nightcore edits, karaoke,
/// visualizers, "official audio" and "- Topic" art tracks count against, unless the song's own
/// title says the same (a song titled "… (Live)" wants the live video).</item>
/// </list>
/// Nothing under <see cref="Threshold"/> is used: no video beats a wrong one.
/// </summary>
public static partial class MusicVideoMatcher
{
    public const double Threshold = 0.6;

    /// <summary>Bumped when the scoring changes enough that remembered automatic matches should be
    /// searched again (2: 12-01, the official upload over exact-length re-uploads; 3: 12-01 b,
    /// also when the search gave no channel data; 4: 12-13, the song's version and the video's must
    /// be the same: an a cappella or live song had taken the standard video; 5: 12-13 b, results
    /// without channel data that could still win are looked up one by one, <see cref="ToLookUp"/>;
    /// 6: 12-14, GitHub #307, a still picture (an audio upload titled like the song, read from its
    /// storyboard by <see cref="StillPictureCheck"/>) is passed over for the next candidate, and a
    /// named take after the song's title, "(Scotch Mist)", is another performance, <see cref="OtherTake"/>).
    /// A bump costs one search (and its look-ups and picture checks) per automatically matched
    /// song, the next time that song plays with its video on.</summary>
    public const int Version = 6;

    /// <summary>Words that make a result a different kind of video than the song's music video.</summary>
    private static readonly string[] Decoys =
    {
        "lyrics", "lyric", "letra", "paroles", "live", "cover", "slowed", "reverb", "sped up", "speed up",
        "8d", "nightcore", "karaoke", "instrumental", "remix", "reaction", "reacts", "visualizer", "visualiser",
        "audio", "1 hour", "10 hours", "extended", "fan made", "fanmade", "tutorial", "lesson", "acoustic",
        "teaser", "trailer", "snippet", "bass boosted", "mashup", "piano", "guitar", "drum", "concert",
    };

    /// <summary>The search query for a song: its main artist, title (without remaster/edition
    /// notes) and "official music video".</summary>
    public static string SearchQuery(string? artist, string? title)
    {
        var a = PrimaryCredit(artist);
        var t = StripNotes(title ?? string.Empty).Trim();
        if (t.Length == 0) t = (title ?? string.Empty).Trim();
        return $"{a} {t} official music video".Trim();
    }

    /// <summary>A result's score for the song (higher is better; see the class remarks).</summary>
    public static double Score(YouTubeVideoInfo video, string? artist, string? title, double trackSeconds, string? album = null)
    {
        var vt = Pad(Normalize(video.Title));
        var ch = Normalize(video.Channel ?? string.Empty);
        var fullTitle = Pad(Normalize(title ?? string.Empty));
        var core = Normalize(StripNotes(title ?? string.Empty));
        if (core.Length == 0) core = fullTitle.Trim();
        var artists = MainArtists(artist).Select(Normalize).Where(a => a.Length > 0).ToList();

        double score = 0;

        // Title and artist.
        score += core.Length == 0 || vt.Contains(Pad(core), StringComparison.Ordinal) ? 0.35 : -0.4;
        var artistInTitle = artists.Any(a => vt.Contains(Pad(a), StringComparison.Ordinal));
        var artistIsChannel = artists.Any(a => SameName(a, ch) || SameName(a + " vevo", ch) || SameName(a + "vevo", ch.Replace(" ", ""))
                                               || SameName(a + " official", ch)); // "Queen Official"
        score += artistInTitle || artistIsChannel ? 0.25 : -0.35;

        // What kind of video it is.
        var official = vt.Contains(" official music video ", StringComparison.Ordinal) || vt.Contains(" official video ", StringComparison.Ordinal);
        if (official)
            score += 0.15;
        else if (vt.Contains(" music video ", StringComparison.Ordinal) || vt.Contains(" mv ", StringComparison.Ordinal))
            score += 0.05;
        // A label's title is "Artist - Title (Official Video)": nothing else outside the brackets.
        // Re-uploads add their own words ("Adele Style, Adel Music - Hello (Official Music Video)").
        var extra = ExtraWords(video.Title, artists, core);
        score += extra == 0 ? 0.1 : extra >= 2 ? -0.15 : 0;
        foreach (var word in Decoys)
        {
            var w = Pad(word);
            if (vt.Contains(w, StringComparison.Ordinal) && !fullTitle.Contains(w, StringComparison.Ordinal))
            {
                score -= 0.45;
                break; // one is enough to say "not the music video"; more only stack noise
            }
        }
        // Another performance than the song's, either way, is a gate like a far-off length (12-13):
        // an a cappella, instrumental or live recording is not the standard video's, and the
        // standard song not an "(A Cappella)", "(アカペラ)" or "(Live)" video's, however official.
        // Read with the version words Other Versions uses.
        var songPerformance = SongPerformance(title);
        if (!songPerformance.SetEquals(VideoPerformance(video.Title, core, songPerformance)))
            score -= 1.0;
        // A named take the version words do not know ("Faust Arp (Scotch Mist)", "(Choreography
        // ver.)", "| Reading Festival 2022") is another performance too (12-14), unless the
        // artist's own channel calls it the official video.
        else if (!(artistIsChannel && official) && OtherTake(video.Title, core, fullTitle, artists, album) is not null)
            score -= 1.0;

        // Who posted it.
        if (ch.EndsWith(" topic", StringComparison.Ordinal)) score -= 0.5; // auto-generated art track: a still image
        if (artistIsChannel || ch.EndsWith("vevo", StringComparison.Ordinal)) score += 0.1;
        if (video.ChannelVerified) score += 0.1;
        if (video.ViewCount is { } views)
            score += views >= 1_000_000 ? 0.05 : views < 1_000 ? -0.1 : 0;

        // Length: a gate first, then a small tie-break (12-01). An official video often runs longer
        // than the album track (an intro, an outro); a re-upload or a lyric video has the track's
        // exact length. The old +0.2 for an exact length outweighed every sign of the official
        // upload: Blinding Lights took another channel's "(Music Video)" at 204 s over the
        // official video at 263 s, Take On Me a 360p re-upload over the official 4K video.
        if (trackSeconds > 0 && video.DurationSeconds is { } secs)
        {
            var diff = Math.Abs(secs - trackSeconds);
            var longerOfficial = official && secs > trackSeconds && secs - trackSeconds <= OfficialExtraSeconds;
            // Far off is the gate: that video is something else (a film, a medley, another song).
            // An official video's intro or outro says nothing against it (review 12-01 b: a flat
            // search without channel data left only the length, and an exact-length re-upload
            // titled "Official Music video" beat the official Take On Me on it).
            score += diff <= 15 || longerOfficial ? 0.1 : diff <= 45 ? 0.05 : diff <= 90 ? -0.15 : -1.0;
        }
        return score;
    }

    /// <summary>Versions (MetadataSearch.MatchText's markers) that are another performance than the
    /// standard recording, so another picture. Edits, mixes and remasters are not: the music video
    /// is usually the radio edit.</summary>
    private static readonly HashSet<string> PerformanceMarkers = new(StringComparer.Ordinal)
    {
        "live", "acapella", "instrumental", "karaoke", "acoustic", "remix", "demo", "unplugged",
        "slowed", "sped up", "nightcore", "lullaby", "drumless", "cover", "rehearsal",
    };

    private static string PerformanceWord(string marker) => marker == "remixed" ? "remix" : marker;

    /// <summary>The performance the song's title names ("Song (A Cappella)" → acapella), from its
    /// version suffixes only: "Live Forever" is not live.</summary>
    internal static HashSet<string> SongPerformance(string? title) =>
        Noctis.Services.MetadataSearch.MatchText.AnalyzeTitle(title).Markers
            .Select(PerformanceWord).Where(PerformanceMarkers.Contains).ToHashSet(StringComparer.Ordinal);

    /// <summary>The performance a video's title names: its bracketed notes read like a song's
    /// ("(Acapella)", "(アカペラ)", "(Off Vocal)"), and a plain word anywhere that is not part of the
    /// song's own title ("Song LIVE"). A video title is "Artist - Song (…)", so its dash is not a
    /// version suffix.</summary>
    internal static HashSet<string> VideoPerformance(string videoTitle, string normalizedCore, IReadOnlySet<string> songPerformance)
    {
        var kinds = new HashSet<string>(StringComparer.Ordinal);
        foreach (System.Text.RegularExpressions.Match m in BracketNoteRegex().Matches(videoTitle))
            kinds.UnionWith(SongPerformance("x (" + m.Groups[1].Value + ")"));
        var vt = Pad(Normalize(BracketRegex().Replace(videoTitle, " ")));
        var core = Pad(normalizedCore);
        foreach (var marker in PerformanceMarkers)
        {
            var w = Pad(marker);
            // A word of the song's title counts only when the song names that version itself
            // ("Song - Live" keeps "live" in its title; "Live Forever" is not live).
            if (vt.Contains(w, StringComparison.Ordinal)
                && (songPerformance.Contains(marker) || !core.Contains(w, StringComparison.Ordinal))) kinds.Add(marker);
        }
        return kinds;
    }

    [GeneratedRegex(@"[\(\[（［【]([^\)\]）］】]*)[\)\]）］】]")]
    private static partial Regex BracketNoteRegex();

    /// <summary>Words a video title's note may carry and still be the song's own video: what it
    /// is (official video, clip officiel, Video Oficial, Offizielles Video, 公式, M/V, lyric video,
    /// visualizer, audio), its quality (HD, 4K, remastered), its edit (explicit, clean, radio
    /// edit, album version). Lyric, live, audio and the like are scored by the decoy words.</summary>
    private static readonly HashSet<string> NeutralNoteWords = new(StringComparer.Ordinal)
    {
        "official", "officiel", "officielle", "oficial", "offizielles", "offizielle", "ufficiale", "officiale",
        "music", "musik", "musica", "musique", "video", "videos", "videoclip", "clip", "musikvideo", "mv", "m", "v",
        "audio", "lyric", "lyrics", "visualizer", "visualiser", "visual", "hd", "hq", "uhd", "full", "remaster",
        "remastered", "remasterizado", "remasterise", "explicit", "clean", "dirty", "uncensored",
        "version", "ver", "radio", "edit", "single", "album", "original", "mono", "stereo", "mix",
        "the", "a", "and", "of", "de", "del", "la", "le", "el", "les", "des", "y", "et", "und", "der", "die", "das",
        "公式", "官方", "뮤직비디오",
    };

    /// <summary>A note with one of these is a subtitle / lyrics tag ("Sub. Español + Lyrics",
    /// "LEGENDADO", "English Subtitles"): neutral as a whole.</summary>
    private static readonly HashSet<string> SubtitleNoteWords = new(StringComparer.Ordinal)
    {
        "sub", "subs", "subtitle", "subtitles", "subtitled", "subtitulado", "subtitulada", "subtitulos", "legendado",
        "legendas", "traducao", "traduccion", "translation", "translated", "letra", "paroles", "cc", "romaji",
    };

    /// <summary>A note's credit: what follows is names ("ft. Kimbra", "Dir. by Cole Bennett", "prod. X").</summary>
    private static readonly HashSet<string> CreditNoteWords = new(StringComparer.Ordinal)
    {
        "feat", "ft", "featuring", "with", "prod", "produced", "dir", "directed", "con",
    };

    /// <summary>"(From The Motion Picture "Barbie")", "(From Barbie The Album)": a note that starts
    /// with "from" and names a film or a record is where the song comes from, not a take.</summary>
    private static readonly HashSet<string> FromSourceWords = new(StringComparer.Ordinal)
    {
        "album", "motion", "picture", "film", "movie", "soundtrack", "ost", "series", "original",
    };

    [GeneratedRegex(@"\s+(?:-|–|—|\||//)\s+")]
    private static partial Regex TitleSeparatorRegex();

    [GeneratedRegex(@"^(?:(?:19|20)\d\d|\d{3,4}p|\d{1,2}k|\d{2,3}fps)$")]
    private static partial Regex NeutralNumberRegex();

    /// <summary>
    /// A note in the video's title after the song's title that names a take the version words
    /// (<see cref="PerformanceMarkers"/>) do not know (12-14, owner: "Radiohead - Faust Arp (Scotch
    /// Mist)", the band's film performance, had been taken for the album track): returned, or
    /// null. Notes are brackets after the song's title and " - " / " | " / " // " tails after it.
    /// A note is neutral when every word is the song's (its full title), the artist's, the
    /// album's, a <see cref="NeutralNoteWords"/> word, a year, a resolution or frame rate, or
    /// follows a credit ("ft.", "dir."); a subtitle / lyrics tag and a "from &lt;film / album&gt;"
    /// note are neutral as a whole. Notes before the song's title (the artist's other name,
    /// "BTS (방탄소년단) 'Dynamite'") or holding it ("뚜두뚜두 (DDU-DU DDU-DU)") are not read.
    /// </summary>
    internal static string? OtherTake(string videoTitle, string normalizedCore, string paddedFullTitle, IEnumerable<string> normalizedArtists, string? album)
    {
        if (normalizedCore.Length == 0 || string.IsNullOrEmpty(videoTitle)) return null;
        var core = Pad(normalizedCore);
        var known = new HashSet<string>(paddedFullTitle.Split(' ', StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
        foreach (var a in normalizedArtists) known.UnionWith(a.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        known.UnionWith(Normalize(album ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries));

        foreach (Match m in BracketNoteRegex().Matches(videoTitle))
        {
            if (!Pad(Normalize(videoTitle[..m.Index])).Contains(core, StringComparison.Ordinal)) continue;
            if (!NeutralNote(m.Groups[1].Value, known)) return m.Groups[1].Value.Trim();
        }
        var parts = TitleSeparatorRegex().Split(BracketRegex().Replace(videoTitle, " "));
        var seen = string.Empty;
        for (var i = 0; i < parts.Length; i++)
        {
            if (Pad(Normalize(seen)).Contains(core, StringComparison.Ordinal) && !NeutralNote(parts[i], known))
                return parts[i].Trim();
            seen += " " + parts[i];
        }
        return null;
    }

    /// <summary><see cref="OtherTake(string, string, string, IEnumerable{string}, string?)"/> for a song as tagged.</summary>
    internal static string? OtherTake(string videoTitle, string? artist, string? title, string? album = null)
    {
        var core = Normalize(StripNotes(title ?? string.Empty));
        var fullTitle = Pad(Normalize(title ?? string.Empty));
        if (core.Length == 0) core = fullTitle.Trim();
        return OtherTake(videoTitle, core, fullTitle, MainArtists(artist).Select(Normalize).Where(a => a.Length > 0).ToList(), album);
    }

    private static bool NeutralNote(string note, HashSet<string> known)
    {
        var words = Normalize(note).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0 || words.Any(SubtitleNoteWords.Contains)) return true;
        if (words[0] == "from" && words.Any(FromSourceWords.Contains)) return true;
        foreach (var w in words)
        {
            if (CreditNoteWords.Contains(w)) return true;
            if (!known.Contains(w) && !NeutralNoteWords.Contains(w) && !NeutralNumberRegex().IsMatch(w)) return false;
        }
        return true;
    }

    /// <summary>How much longer than the song an official video may run (intro, outro) and still count as its length.</summary>
    public const double OfficialExtraSeconds = 150;

    /// <summary>Filler words a label's title carries besides the artist and the song.</summary>
    private static readonly HashSet<string> TitleFiller = new(StringComparer.Ordinal)
    {
        "official", "music", "video", "videos", "audio", "hd", "hq", "4k", "remastered", "remaster", "mv", "and", "the", "x", "ft", "feat",
    };

    /// <summary>Words in the video's title (outside brackets) that are neither the artist's, the
    /// song's, nor filler: 0 for "Artist - Title (Official Video)".</summary>
    internal static int ExtraWords(string videoTitle, IEnumerable<string> normalizedArtists, string normalizedCore)
    {
        var known = new HashSet<string>(normalizedCore.Split(' ', StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
        foreach (var a in normalizedArtists) known.UnionWith(a.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return Normalize(BracketRegex().Replace(videoTitle, " "))
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Count(w => !known.Contains(w) && !TitleFiller.Contains(w));
    }

    /// <summary>The best result at or above <see cref="Threshold"/> (YouTube's order breaks
    /// ties), or null.</summary>
    public static YouTubeVideoInfo? PickBest(IReadOnlyList<YouTubeVideoInfo> results, string? artist, string? title, double trackSeconds, string? album = null)
    {
        YouTubeVideoInfo? best = null;
        var bestScore = double.NegativeInfinity;
        foreach (var r in results)
        {
            var s = Score(r, artist, title, trackSeconds, album);
            if (s > bestScore + 1e-9) { best = r; bestScore = s; }
        }
        return bestScore >= Threshold ? best : null;
    }

    /// <summary>The results at or above <see cref="Threshold"/>, <see cref="PickBest"/>'s pick
    /// first, then the rest best first: the automatic match takes the first that is not a still
    /// picture (GitHub #307).</summary>
    public static IReadOnlyList<YouTubeVideoInfo> Candidates(IReadOnlyList<YouTubeVideoInfo> results, string? artist, string? title, double trackSeconds, string? album = null)
    {
        if (PickBest(results, artist, title, trackSeconds, album) is not { } best) return Array.Empty<YouTubeVideoInfo>();
        var list = new List<YouTubeVideoInfo> { best };
        list.AddRange(Rank(results, artist, title, trackSeconds, album)
            .Where(r => !ReferenceEquals(r, best) && Score(r, artist, title, trackSeconds, album) >= Threshold));
        return list;
    }

    /// <summary>Most channel-data look-ups one automatic match may make (<see cref="ToLookUp"/>).</summary>
    public const int MaxLookUps = 3;

    /// <summary>What channel data can add to a score: the artist's (or a VEVO) channel 0.1, a
    /// verified channel 0.1, a view count of a million or more 0.05.</summary>
    public const double ChannelDataWeight = 0.25;

    /// <summary>
    /// The results to look up one by one before picking (12-13 b). A flat search sometimes comes
    /// back without channel data (the "hello" fixture: no channel, no views); then the official
    /// upload and a re-upload titled like it tie on title and length, and YouTube's order picked
    /// (Take On Me's results of 12-13 without their channel data and the 314 px re-upload ranked
    /// first: the re-upload won, 0.95 against 0.95). Each one's own page has the channel, the
    /// verified flag and the views. Returned: the results without a channel that channel data
    /// could still make the pick (within <see cref="ChannelDataWeight"/> of the best, and able to
    /// reach <see cref="Threshold"/> with it), best first, at most <see cref="MaxLookUps"/>; none
    /// when there is no contest (one contender already past the threshold). Pure.
    /// </summary>
    public static IReadOnlyList<YouTubeVideoInfo> ToLookUp(IReadOnlyList<YouTubeVideoInfo> results, string? artist, string? title, double trackSeconds, string? album = null)
    {
        if (results.Count == 0) return Array.Empty<YouTubeVideoInfo>();
        var scored = results.Select((r, i) => (r, i, s: Score(r, artist, title, trackSeconds, album)))
            .OrderByDescending(x => x.s).ThenBy(x => x.i).ToList();
        var best = scored[0].s;
        var contenders = scored.Where(x => x.s >= best - ChannelDataWeight - 1e-9 && x.s + ChannelDataWeight >= Threshold - 1e-9).ToList();
        if (contenders.Count == 0 || contenders.Count == 1 && best >= Threshold) return Array.Empty<YouTubeVideoInfo>();
        return contenders.Where(x => string.IsNullOrWhiteSpace(x.r.Channel)).Take(MaxLookUps).Select(x => x.r).ToList();
    }

    /// <summary>Results best first (the "Wrong video?" list).</summary>
    public static IReadOnlyList<YouTubeVideoInfo> Rank(IReadOnlyList<YouTubeVideoInfo> results, string? artist, string? title, double trackSeconds, string? album = null) =>
        results.Select((r, i) => (r, i, s: Score(r, artist, title, trackSeconds, album)))
            .OrderByDescending(x => x.s).ThenBy(x => x.i).Select(x => x.r).ToList();

    /// <summary>
    /// "artist" + "title", lower-case, accents and punctuation gone: the key a song's choice is
    /// stored under, the same on every machine (so choices could one day be shared).
    /// </summary>
    public static string MatchKey(string? artist, string? title) =>
        Normalize(PrimaryCredit(artist)) + "|" + Normalize(StripNotes(title ?? string.Empty));

    // ── Text ──

    private static string Pad(string s) => " " + s + " ";

    private static bool SameName(string a, string b) =>
        a.Length > 0 && (a == b || a.Replace(" ", "") == b.Replace(" ", ""));

    /// <summary>Lower-case, accents dropped, "&amp;" → "and", everything but letters and digits → one space.</summary>
    public static string Normalize(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var decomposed = text.Replace("&", " and ").Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        var space = true;
        foreach (var c in decomposed)
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(c);
            if (cat == UnicodeCategory.NonSpacingMark) continue;
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(char.ToLowerInvariant(c));
                space = false;
            }
            else if (c == '\'' || c == '’')
            {
                // "don't" matches "dont"
            }
            else if (!space)
            {
                sb.Append(' ');
                space = true;
            }
        }
        return sb.ToString().Trim();
    }

    [GeneratedRegex(@"\s*[\(\[][^\)\]]*[\)\]]")]
    private static partial Regex BracketRegex();

    [GeneratedRegex(@"\s+-\s+.*\b(remaster(ed)?|version|edit|mono|stereo|mix)\b.*$", RegexOptions.IgnoreCase)]
    private static partial Regex DashNoteRegex();

    [GeneratedRegex(@"\s+(feat\.?|ft\.?|featuring)\s+.*$", RegexOptions.IgnoreCase)]
    private static partial Regex FeatRegex();

    /// <summary>The title without "(Remastered 2011)", "[feat. X]", " - Radio Edit", "feat. X".</summary>
    public static string StripNotes(string title)
    {
        var t = BracketRegex().Replace(title, string.Empty);
        t = DashNoteRegex().Replace(t, string.Empty);
        t = FeatRegex().Replace(t, string.Empty);
        return t.Trim();
    }

    [GeneratedRegex(@"\s*(?:,|;|&|/|\bfeat\.?|\bft\.?|\bfeaturing\b|\bx\b|\bwith\b|\bvs\.?)\s*", RegexOptions.IgnoreCase)]
    private static partial Regex ArtistSplitRegex();

    /// <summary>The credit without its "feat. X" part ("Simon & Garfunkel" stays whole).</summary>
    public static string PrimaryCredit(string? artist) =>
        FeatRegex().Replace(artist ?? string.Empty, string.Empty).Trim();

    /// <summary>The credit as a whole (without "feat.") and each credited artist in it
    /// ("A feat. B, C" → "A", A, B, C): any of them in the video's title counts.</summary>
    public static IEnumerable<string> MainArtists(string? artist) =>
        string.IsNullOrWhiteSpace(artist)
            ? Enumerable.Empty<string>()
            : new[] { PrimaryCredit(artist) }
                .Concat(ArtistSplitRegex().Split(artist).Select(a => a.Trim()))
                .Where(a => a.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase);
}
