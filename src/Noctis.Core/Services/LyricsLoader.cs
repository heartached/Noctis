using System.Net;
using System.Text.RegularExpressions;
using Noctis.Helpers;
using Noctis.Models;

namespace Noctis.Services;

public enum LyricsSource { None, SidecarTtml, SidecarElrc, SidecarLrc, EmbeddedSynced, EmbeddedSylt, EmbeddedPlain, SidecarUnparsed, Online, Instrumental }

/// <summary>What <see cref="LyricsLoader.Load"/> found. Plain lines are pre-activated.</summary>
public sealed record LoadedLyrics(IReadOnlyList<LyricLine> Lines, bool IsSynced, LyricsSource Source)
{
    public static LoadedLyrics None { get; } = new(Array.Empty<LyricLine>(), false, LyricsSource.None);

    /// <summary>The song's lyrics only say it is instrumental (GitHub #236: LRCGET's
    /// "[au: instrumental]"): nothing to show, and nothing to look up online.</summary>
    public static LoadedLyrics Instrumental { get; } = new(Array.Empty<LyricLine>(), false, LyricsSource.Instrumental);
}

/// <summary>
/// Finds and parses a track's lyrics without UI or network: sidecars (.ttml, .elrc, .lrc —
/// the desktop order minus the desktop-only .lyricsfile), then the lyrics store, then an LRC
/// in the plain field, then the file's own tags (SYLT, SYNCEDLYRICS, UNSYNCEDLYRICS), then plain text. Blocking I/O: call it off the UI
/// thread. The desktop keeps its own probe (it adds .lyricsfile and the online cache).
/// The phone's list shows every line it is given, so at most <see cref="LrcParser.ListMaxLines"/>
/// are parsed here — the cap every parser had before the desktop learned to window long transcripts.
/// </summary>
public static class LyricsLoader
{
    private static readonly string[] SidecarOrder = [".ttml", ".elrc", ".lrc"];

    /// <param name="lookups">Optional: what earlier loads learned about the file (no sidecar beside
    /// it, its tags' lyrics), so this one skips that I/O, and where this one adds to it.</param>
    /// <param name="preferredLanguage">UI language tag: a TTML with several translations shows that one.</param>
    public static LoadedLyrics Load(Track track, ITrackFileAccess files, bool joinSplitWords, LyricsLookupCache? lookups = null,
        string? preferredLanguage = null)
    {
        var known = lookups?.Get(track);
        var findings = new Findings { NoSidecar = known is { NoSidecar: true }, Embedded = known?.Embedded };
        var result = Load(track, files, joinSplitWords, findings, preferredLanguage);
        lookups?.Set(track, findings.NoSidecar, findings.Embedded);
        return result;
    }

    /// <summary>What one load learned about the file (see <see cref="LyricsLookupCache"/>).</summary>
    private sealed class Findings
    {
        /// <summary>Every sidecar format was asked for and none was there (one that would not
        /// parse is not "none": the search runs again next time).</summary>
        public bool NoSidecar;

        /// <summary>The tags' lyrics, once read (null: not read).</summary>
        public EmbeddedLyricsText? Embedded;
    }

    private static LoadedLyrics Load(Track track, ITrackFileAccess files, bool joinSplitWords, Findings findings, string? preferredLanguage)
    {
        var remaining = findings.NoSidecar ? Array.Empty<string>() : SidecarOrder;
        string? unparsedTtml = null;
        while (remaining.Length > 0)
        {
            var hit = files.ReadSidecar(track.FilePath, remaining);
            if (hit == null)
            {
                if (ReferenceEquals(remaining, SidecarOrder)) findings.NoSidecar = true;
                break;
            }
            var text = LyricsTextDecoder.Decode(hit.Bytes);
            if (hit.Extension != ".ttml" && LyricsSearchSelector.IsInstrumentalPlaceholder(text)) return LoadedLyrics.Instrumental;
            var parsed = hit.Extension == ".ttml"
                ? FromTtml(text, joinSplitWords, preferredLanguage, LyricsSource.SidecarTtml)
                : FromLrc(text, hit.Extension == ".elrc" ? LyricsSource.SidecarElrc : LyricsSource.SidecarLrc);
            if (parsed != null) return parsed;
            if (hit.Extension == ".ttml") unparsedTtml ??= text;
            // Unusable (malformed TTML, empty file): try the next format, as the desktop probe does.
            var index = Array.IndexOf(remaining, hit.Extension);
            remaining = index < 0 ? Array.Empty<string>() : remaining[(index + 1)..];
        }

        var synced = track.SyncedLyrics;
        var plain = track.Lyrics;
        if (IsInstrumental(synced, plain)) return LoadedLyrics.Instrumental;
        if (!string.IsNullOrWhiteSpace(synced) && FromLrc(synced, LyricsSource.EmbeddedSynced) is { } stored)
            return stored;

        if (!string.IsNullOrWhiteSpace(plain) && LrcParser.ContainsTimestamp(plain)
            && FromLrc(plain, LyricsSource.EmbeddedSynced) is { } legacy)
            return legacy;

        // A whole TTML document as the lyrics text (pasted into a tagger's lyrics field, GitHub
        // #132) is timed lyrics, read as the .ttml sidecar is — not markup to print.
        if (TtmlParser.LooksLikeTtml(plain) && FromTtml(plain, joinSplitWords, preferredLanguage, LyricsSource.EmbeddedSynced) is { } ttmlField)
            return ttmlField;

        // The file's own tags, read now: SYLT and SYNCEDLYRICS, and the UNSYNCEDLYRICS-style
        // aliases a row scanned before GitHub #135 never stored.
        EmbeddedLyricsText embedded;
        if (findings.Embedded is { } read) embedded = read;
        else
        {
            embedded = ReadEmbedded(track, files, out var opened);
            if (opened) findings.Embedded = embedded;
        }
        if (IsInstrumental(embedded.Synced, string.IsNullOrWhiteSpace(plain) ? embedded.Text : null)) return LoadedLyrics.Instrumental;
        if (!string.IsNullOrWhiteSpace(embedded.Synced)
            && FromLrc(embedded.Synced, embedded.SyncedFromSylt ? LyricsSource.EmbeddedSylt : LyricsSource.EmbeddedSynced) is { IsSynced: true } fileSynced)
            return fileSynced;

        if (string.IsNullOrWhiteSpace(plain) && !string.IsNullOrWhiteSpace(embedded.Text))
        {
            if (LrcParser.ContainsTimestamp(embedded.Text) && FromLrc(embedded.Text, LyricsSource.EmbeddedSynced) is { IsSynced: true } timed)
                return timed;
            if (TtmlParser.LooksLikeTtml(embedded.Text) && FromTtml(embedded.Text, joinSplitWords, preferredLanguage, LyricsSource.EmbeddedSynced) is { } ttmlTag)
                return ttmlTag;
            plain = embedded.Text;
        }

        if (!string.IsNullOrWhiteSpace(plain))
            return Plain(LrcParser.SplitPlain(plain, LrcParser.ListMaxLines), LyricsSource.EmbeddedPlain);

        // Spec §7: a TTML that would not parse, with nothing else found, still shows its words
        // (unsynced, under "No synced lyrics") rather than "No lyrics".
        if (unparsedTtml is { Length: <= MaxRawTextChars } && RawTextLines(unparsedTtml) is { Count: > 0 } raw)
            return Plain(raw, LyricsSource.SidecarUnparsed);

        return LoadedLyrics.None;
    }

    /// <summary>Lyrics an online source returned (LRC, synced or plain lines) for a song that had
    /// none of its own, parsed as an .lrc sidecar is; null when the text yields no line.</summary>
    public static LoadedLyrics? FromOnlineText(string text) =>
        string.IsNullOrWhiteSpace(text) ? null : FromLrc(text, LyricsSource.Online);

    /// <summary>The timed lyrics, or with none the plain ones, only say the song is instrumental.</summary>
    private static bool IsInstrumental(string? synced, string? plain) =>
        string.IsNullOrWhiteSpace(synced)
            ? LyricsSearchSelector.IsInstrumentalPlaceholder(plain)
            : LyricsSearchSelector.IsInstrumentalPlaceholder(synced);

    /// <summary>A real lyric TTML is tens of KB; past this the raw fallback is not attempted.</summary>
    private const int MaxRawTextChars = 1_000_000;

    // NonBacktracking: the input is any sidecar a user (or a download) put next to the song,
    // and with backtracking an unclosed "<head" or "<br" makes each pattern quadratic — 40 KB
    // took seconds, a few hundred KB minutes of a pool thread with the page on "Loading lyrics…".
    private const RegexOptions RawOptions = RegexOptions.IgnoreCase | RegexOptions.NonBacktracking;

    /// <summary>
    /// The readable text of a TTML the parser rejected: the doctype and the head (metadata,
    /// Apple's translation tables) dropped, line-level tags (prefixed or not) turned into
    /// breaks, every other tag removed, entities decoded. Works on malformed XML, which is
    /// the point.
    /// </summary>
    internal static List<string> RawTextLines(string markup)
    {
        var text = Regex.Replace(markup, @"<!DOCTYPE[^\[>]*(\[[^\]]*\])?[^>]*>", string.Empty, RawOptions);
        text = Regex.Replace(text, @"<head\b.*?</head\s*>", string.Empty, RawOptions | RegexOptions.Singleline);
        text = Regex.Replace(text, @"<\s*(br\b[^>]*|/(\w+:)?p|/(\w+:)?div)\s*>", "\n", RawOptions);
        text = Regex.Replace(text, @"<[^>]*>", string.Empty, RawOptions);
        text = WebUtility.HtmlDecode(text);
        return text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
    }

    private static LoadedLyrics? FromTtml(string text, bool joinSplitWords, string? preferredLanguage, LyricsSource source)
    {
        var (lines, _) = TtmlParser.Parse(text, joinSplitWords, preferredLanguage, LrcParser.ListMaxLines);
        return lines is { Count: > 0 } ? Synced(lines, source) : null;
    }

    /// <summary>An LRC with stamps is synced; one without is unsynced text (still a hit, so an
    /// .lrc of plain words is shown rather than skipped). Null only when it yields no line.</summary>
    private static LoadedLyrics? FromLrc(string text, LyricsSource source)
    {
        var lines = LrcParser.Parse(text, LrcParser.ListMaxLines);
        if (lines.Count == 0) return null;
        if (lines.Any(l => l.IsSynced)) return Synced(lines, source);
        foreach (var line in lines) line.IsActive = true;
        return new LoadedLyrics(lines, false, source);
    }

    private static LoadedLyrics Synced(List<LyricLine> lines, LyricsSource source)
    {
        LrcParser.InsertIntroPlaceholderIfNeeded(lines);
        // The desktop's break dots too (GitHub #284): the phone page draws any placeholder.
        LrcParser.InsertInterludePlaceholders(lines);
        return new LoadedLyrics(lines, true, source);
    }

    private static LoadedLyrics Plain(IEnumerable<string> rows, LyricsSource source) =>
        new(rows.Select(r => new LyricLine { Text = LrcParser.SoftWrap(r), IsActive = true }).ToList(), false, source);

    /// <summary>The file's tags need TagLib to pick a reader from the file name; a SAF URI's last
    /// segment is the percent-encoded document id, whose tail is the display name on the
    /// external-storage provider. An opaque id has no extension, TagLib refuses it, and the
    /// read is simply empty.</summary>
    /// <param name="opened">The audio opened, so the result is what its tags hold (not a file
    /// that could not be read).</param>
    private static EmbeddedLyricsText ReadEmbedded(Track track, ITrackFileAccess files, out bool opened)
    {
        var stream = files.OpenAudio(track.FilePath);
        opened = stream != null;
        if (stream == null) return EmbeddedLyricsText.Empty;
        var name = files.AudioFileName(track.FilePath) ?? Path.GetFileName(Uri.UnescapeDataString(track.FilePath));
        return EmbeddedLyrics.ReadStream(stream, name);
    }
}
